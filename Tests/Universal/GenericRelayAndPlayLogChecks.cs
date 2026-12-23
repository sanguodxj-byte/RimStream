using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using Verse;

internal static class GenericRelayAndPlayLogChecks
{
    private const BindingFlags AllStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Run(Action<string, Action> runTest)
    {
        runTest("WorldEventSync_PlayLogEntryAdded_WireCodecAndBounds", CheckPlayLogWireCodec);
        runTest("WorldEventSync_PlayLogEntryAdded_SerializeHooksApplyAndDedup", CheckPlayLogHooksAndDedup);
        runTest("UniversalRelayCodec_AsyncRpcEnvelopes_RoundTripAndBounds", CheckAsyncRpcCodecs);
        runTest("UniversalActionRelay_CustomArgEncoderResolver_And_Callbacks", CheckCustomArgEncoderResolverAndCallbacks);
        runTest("UniversalActionRelay_AsyncHostService_EndToEnd_SuccessFailureAndReset", CheckAsyncHostServiceEndToEnd);
        runTest("UniversalConfigDialogRelay_SyncOpenPawnHediffBaselines_PreventsEcho", CheckSyncOpenPawnHediffBaselines);
        runTest("UniversalConfigDialogRelay_LiveTargetSwitch_And_HostPersonaBaseline", CheckLiveTargetSwitchAndHostPersonaBaseline);
        runTest("WorldEventSync_PlayLogEntryAdded_RecipientGuards_ExactAndMany", CheckPlayLogRecipientGuards);
        runTest("UniversalConfigDialogRelay_UseWorkPriorities_EmitsUnifiedPlaySettingsToggle", CheckUnifiedPlaySettingsToggle);
        runTest("ContainerFishingPortalSync_RejectsLegacyPipeFishingPayload", CheckFishingZoneRejectsLegacyPipe);
    }

    private static void Require(bool cond, string message)
    {
        if (!cond) throw new Exception(message);
    }

    private static void CheckPlayLogWireCodec()
    {
        var msg = new WorldEventMessage(
            HostEpoch: 701L,
            Kind: WorldEventKind.PlayLogEntryAdded,
            PrimaryId: 4201,
            SecondaryId: 1850,
            MapId: 3,
            CellX: 0,
            CellZ: 0,
            Flag: false,
            DefName: typeof(FakeCustomPlayLogEntry).FullName!,
            Title: "companion-meta",
            Text: "<RimCoopDeep><item /></RimCoopDeep>");

        byte[] raw = WorldEventProtocol.Encode(msg);
        Require(WorldEventProtocol.TryDecode(raw, out var dec), "PlayLogEntryAdded failed to decode");
        Require(dec.HostEpoch == 701L &&
                dec.Kind == WorldEventKind.PlayLogEntryAdded &&
                dec.PrimaryId == 4201 &&
                dec.SecondaryId == 1850 &&
                dec.MapId == 3 &&
                dec.DefName == msg.DefName &&
                dec.Title == "companion-meta" &&
                dec.Text == msg.Text,
            "PlayLogEntryAdded round-trip mismatch");

        byte[] badKind = (byte[])raw.Clone();
        badKind[8] = (byte)WorldEventKind.PlayLogEntryAdded + 1;
        Require(!WorldEventProtocol.TryDecode(badKind, out _), "Out-of-range WorldEventKind must be rejected");
    }

    private static void CheckPlayLogHooksAndDedup()
    {
        var prevGame = Current.Game;
        const string hookKey = "GenericRelayAndPlayLogChecks.TestHook";
        var events = new List<string>();
        try
        {
            var hostEntry = (FakeCustomPlayLogEntry)RuntimeHelpers.GetUninitializedObject(typeof(FakeCustomPlayLogEntry));
            hostEntry.Note = "hello-colony";
            hostEntry.RuntimeCompanion = string.Empty;
            typeof(LogEntry).GetField("logID", AllInstance)!.SetValue(hostEntry, 8801);
            typeof(LogEntry).GetField("ticksAbs", AllInstance)!.SetValue(hostEntry, 360420);

            WorldEventSync.RegisterPlayLogHooks(
                hookKey,
                beforeHostPublish: entry =>
                {
                    if (entry is not FakeCustomPlayLogEntry custom) return null;
                    events.Add("publish:" + custom.Note);
                    return "runtime-tag|" + custom.Note;
                },
                beforeClientAdd: (entry, companion, spokenTick) =>
                {
                    if (entry is not FakeCustomPlayLogEntry custom) return;
                    int countBefore = Find.PlayLog?.AllEntries?.Count ?? -1;
                    events.Add($"before:{countBefore}:{spokenTick}:{companion}");
                    custom.RuntimeCompanion = companion;
                },
                afterClientAdd: (entry, companion, spokenTick) =>
                {
                    if (entry is not FakeCustomPlayLogEntry) return;
                    int countAfter = Find.PlayLog?.AllEntries?.Count ?? -1;
                    events.Add($"after:{countAfter}:{spokenTick}");
                });

            Require(WorldEventSync.TryBuildPlayLogEntryMessage(hostEntry, hostEpoch: 55L, spokenTick: 1900, out var msg),
                "TryBuildPlayLogEntryMessage must serialize custom LogEntry");
            Require(msg.Kind == WorldEventKind.PlayLogEntryAdded &&
                    msg.PrimaryId == 8801 &&
                    msg.SecondaryId == 1900 &&
                    msg.Title == "runtime-tag|hello-colony" &&
                    msg.Text.Contains("<RimCoopDeep>", StringComparison.Ordinal),
                "Built PlayLogEntryAdded message fields mismatch");

            byte[] wire = WorldEventProtocol.Encode(msg);
            Require(WorldEventProtocol.TryDecode(wire, out var decoded), "Encoded PlayLog message must decode");

            var clientGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            clientGame.playLog = new PlayLog();
            clientGame.tickManager = new TickManager();
            clientGame.uniqueIDsManager = new RimWorld.UniqueIDsManager();
            typeof(Game).GetField("maps", AllInstance)!.SetValue(clientGame, new List<Map>());
            typeof(Game).GetField("currentMapIndex", AllInstance)!.SetValue(clientGame, (sbyte)-1);
            Current.Game = clientGame;

            Require(WorldEventSync.ApplyPlayLogEntryAddedOnClient(decoded), "First ApplyPlayLogEntryAddedOnClient must succeed");
            Require(clientGame.playLog.AllEntries.Count == 1, "Client PlayLog must contain exactly 1 entry");

            var applied = clientGame.playLog.AllEntries[0] as FakeCustomPlayLogEntry;
            Require(applied != null &&
                    applied.Note == "hello-colony" &&
                    applied.RuntimeCompanion == "runtime-tag|hello-colony" &&
                    (int)typeof(LogEntry).GetField("logID", AllInstance)!.GetValue(applied)! == 8801,
                "Applied custom LogEntry state mismatch");

            Require(events.SequenceEqual(new[]
            {
                "publish:hello-colony",
                "before:0:1900:runtime-tag|hello-colony",
                "after:1:1900"
            }), $"Unexpected hook order: {string.Join(", ", events)}");

            Require(!WorldEventSync.ApplyPlayLogEntryAddedOnClient(decoded),
                "Duplicate PlayLogEntryAdded with same logID must be deduplicated");
            Require(clientGame.playLog.AllEntries.Count == 1 && events.Count == 3,
                "Deduplicated PlayLog entry must not re-add or re-run hooks");
        }
        finally
        {
            WorldEventSync.UnregisterPlayLogHooks(hookKey);
            Current.Game = prevGame;
        }
    }

    private static void CheckAsyncRpcCodecs()
    {
        var call = new RelayCallEnvelope(
            "FakeService::Generate(Verse.Pawn)",
            RelayMode.HostOnly,
            RelayArgValue.NullValue,
            new[] { RelayArgValue.FromThing(2, 505), RelayArgValue.FromString("ctx") });
        var req = new AsyncRpcRequestEnvelope(42, 2, call);
        byte[] reqWire = UniversalRelayCodec.EncodeAsyncRequest(req);
        Require(UniversalRelayCodec.TryDecodeAsyncRequest(reqWire, out var reqDec), "Decode AsyncRpcRequest failed");
        Require(reqDec.RequestId == 42 &&
                reqDec.MapId == 2 &&
                reqDec.Call.MethodKey == call.MethodKey &&
                reqDec.Call.Args.Length == 2 &&
                reqDec.Call.Args[0].IntB == 505 &&
                reqDec.Call.Args[1].StrA == "ctx",
            "AsyncRpcRequest round-trip mismatch");

        Require(!UniversalRelayCodec.TryDecodeAsyncRequest(reqWire[..^1], out _), "Truncated AsyncRpcRequest must fail");
        byte[] trailingReq = new byte[reqWire.Length + 1];
        Array.Copy(reqWire, trailingReq, reqWire.Length);
        Require(!UniversalRelayCodec.TryDecodeAsyncRequest(trailingReq, out _), "Trailing bytes on AsyncRpcRequest must fail");

        bool threwReqId = false;
        try { UniversalRelayCodec.EncodeAsyncRequest(new AsyncRpcRequestEnvelope(0, -1, call)); }
        catch (ArgumentOutOfRangeException) { threwReqId = true; }
        Require(threwReqId, "Non-positive RequestId must throw on encode");

        var listVal = RelayArgValue.FromList("System.Object", new[]
        {
            RelayArgValue.FromString("Stoic engineer"),
            RelayArgValue.FromFloat(0.42f)
        });
        var resp = new AsyncRpcResponseEnvelope(42, true, listVal);
        byte[] respWire = UniversalRelayCodec.EncodeAsyncResponse(resp);
        Require(UniversalRelayCodec.TryDecodeAsyncResponse(respWire, out var respDec), "Decode AsyncRpcResponse failed");
        Require(respDec.RequestId == 42 &&
                respDec.Success &&
                respDec.Result.Kind == RelayArgKind.List &&
                respDec.Result.Items is { Length: 2 } &&
                respDec.Result.Items[0].StrA == "Stoic engineer" &&
                MathF.Abs((float)respDec.Result.Items[1].DoubleVal - 0.42f) < 1e-5f,
            "AsyncRpcResponse round-trip mismatch");

        var failResp = new AsyncRpcResponseEnvelope(42, false, RelayArgValue.NullValue);
        byte[] failWire = UniversalRelayCodec.EncodeAsyncResponse(failResp);
        Require(UniversalRelayCodec.TryDecodeAsyncResponse(failWire, out var failDec) &&
                failDec.RequestId == 42 && !failDec.Success && failDec.Result.Kind == RelayArgKind.Null,
            "Failure AsyncRpcResponse round-trip mismatch");

        byte[] badSuccess = (byte[])respWire.Clone();
        badSuccess[5] = 2;
        Require(!UniversalRelayCodec.TryDecodeAsyncResponse(badSuccess, out _), "Invalid success byte must fail");
        Require(!UniversalRelayCodec.TryDecodeAsyncResponse(respWire[..^1], out _), "Truncated AsyncRpcResponse must fail");
    }

    private static void CheckCustomArgEncoderResolverAndCallbacks()
    {
        var method = typeof(FakeCustomArgRelayTarget).GetMethod(nameof(FakeCustomArgRelayTarget.Dispatch), AllStatic)!;
        string key = UniversalRelayCodec.BuildMethodKey(method);
        int remoteCallbacks = 0;

        bool registered = UniversalActionRelay.Register(
            method,
            RelayMode.HostAndBroadcast,
            callGuard: static (_, args) => args is { Length: 2 } && args[1] is string s && !string.IsNullOrWhiteSpace(s),
            afterRemoteApply: (_, _) => remoteCallbacks++,
            customArgEncoder: static (int idx, object? val, out RelayArgValue encoded, ref int _) =>
            {
                if (idx == 0 && val is FakeVirtualActor actor)
                {
                    encoded = RelayArgValue.FromString("VIRTUAL:" + actor.Name);
                    return true;
                }
                encoded = default;
                return false;
            },
            customArgResolver: static (int idx, in RelayArgValue encoded, Type _, int _, out object? resolved) =>
            {
                if (idx == 0 && encoded.Kind == RelayArgKind.String &&
                    encoded.StrA.StartsWith("VIRTUAL:", StringComparison.Ordinal))
                {
                    resolved = new FakeVirtualActor(encoded.StrA.Substring("VIRTUAL:".Length));
                    return true;
                }
                resolved = null;
                return false;
            });
        Require(registered, "Register with customArgEncoder/customArgResolver must succeed");

        FakeCustomArgRelayTarget.Calls.Clear();
        var env = new RelayCallEnvelope(
            key,
            RelayMode.HostAndBroadcast,
            RelayArgValue.NullValue,
            new[] { RelayArgValue.FromString("VIRTUAL:Commander"), RelayArgValue.FromString("Hold the gate") });
        var act = new ColonyStateActionPayload(
            1L, -1, 1, ColonyStateActionKind.UniversalMethodRelay, 0, (int)RelayMode.HostAndBroadcast,
            string.Empty, UniversalRelayCodec.EncodeEnvelopeToBase64(env));

        Require(UniversalActionRelay.TryApplyAction(act, isHost: true), "Host TryApplyAction with custom arg resolver failed");
        Require(FakeCustomArgRelayTarget.Calls.Count == 1 &&
                FakeCustomArgRelayTarget.Calls[0] == ("Commander", "Hold the gate") &&
                remoteCallbacks == 1,
            "Custom arg resolver or afterRemoteApply did not execute as expected");

        // Guard rejects empty message on Host
        var badEnv = new RelayCallEnvelope(
            key,
            RelayMode.HostAndBroadcast,
            RelayArgValue.NullValue,
            new[] { RelayArgValue.FromString("VIRTUAL:Commander"), RelayArgValue.FromString("   ") });
        var badAct = act with { XmlPayload = UniversalRelayCodec.EncodeEnvelopeToBase64(badEnv) };
        Require(!UniversalActionRelay.TryApplyAction(badAct, isHost: true), "callGuard must reject blank text after custom arg resolution");
        Require(FakeCustomArgRelayTarget.Calls.Count == 1 && remoteCallbacks == 1, "Rejected call must not execute method or callback");
    }

    private static void CheckAsyncHostServiceEndToEnd()
    {
        var method = typeof(FakeAsyncPersonaService).GetMethod(nameof(FakeAsyncPersonaService.GenerateAsync), AllStatic)!;
        bool registered = UniversalActionRelay.RegisterAsyncHostService(
            method,
            resultEncoder: static obj =>
            {
                if (obj is not FakeAsyncPersona p) return RelayArgValue.NullValue;
                return RelayArgValue.FromList("System.Object", new[]
                {
                    RelayArgValue.FromString(p.Persona),
                    RelayArgValue.FromFloat(p.Chattiness)
                });
            },
            resultResolver: static val =>
            {
                if (val.Kind != RelayArgKind.List || val.Items is not { Length: 2 }) return null;
                return new FakeAsyncPersona(val.Items[0].StrA, (float)val.Items[1].DoubleVal);
            },
            callGuard: static (_, args) => args is { Length: 1 } && args[0] is string tag && tag != "blocked");
        Require(registered, "RegisterAsyncHostService must succeed");

        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        var prevRole = RimCoopSession.Role;
        var prevClientConn = RimCoopSession.ClientConnection;
        var prevHostServer = RimCoopSession.HostServer;
        var prevClientHs = typeof(RimCoopSession).GetField("_clientHandshake", AllStatic)!.GetValue(null);
        var prevHostHs = typeof(RimCoopSession).GetField("_hostHandshake", AllStatic)!.GetValue(null);
        var prevClientSession = UniversalActionRelay.ScopedAsyncSessionForTest;
        var prevReceipt = UniversalActionRelay.ScopedReceiptForTest;
        var prevClientSend = UniversalActionRelay.ScopedClientSendForTest;
        var prevHostSend = UniversalActionRelay.ScopedHostSendForTest;
        var prevSpectator = CoopPresenceManager.LocalSpectatorOverrideForTest;
        var asyncTestHarmony = new HarmonyLib.Harmony("rimcoop.tests.async.hostservice");
        var asyncPrefix = new HarmonyLib.HarmonyMethod(typeof(UniversalActionRelay), "AsyncHostService_Prefix") { priority = HarmonyLib.Priority.First };
        asyncTestHarmony.Patch(method, prefix: asyncPrefix);

        try
        {
            const long epoch = 919L;
            var serverId = Guid.NewGuid();
            var clientNonce = Guid.NewGuid();
            var runIdBytes = System.Security.Cryptography.SHA256.HashData(
                serverId.ToByteArray().Concat(BitConverter.GetBytes(epoch)).Concat(clientNonce.ToByteArray()).ToArray());
            long runId = BitConverter.ToInt64(runIdBytes);
            if (runId == 0) runId = 1;
            var sentToHost = new List<(string Channel, byte[] Data)>();
            var sentToPeer = new List<(int Peer, long Epoch, string Channel, byte[] Data)>();
            UniversalActionRelay.ScopedAsyncSessionForTest = () => new(epoch, 2, 1, runId);
            UniversalActionRelay.ScopedReceiptForTest = pid => pid == 2 ? new AsyncConnectionReceipt(2, clientNonce, 0) : default;
            UniversalActionRelay.ScopedClientSendForTest = (ch, data) => { sentToHost.Add((ch, data)); return true; };
            UniversalActionRelay.ScopedHostSendForTest = (peer, ch, data) => sentToPeer.Add((peer, epoch, ch, data));

            var fakeGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", AllInstance)!.SetValue(fakeGame, new List<Map>());
            typeof(Game).GetField("currentMapIndex", AllInstance)!.SetValue(fakeGame, (sbyte)-1);
            Current.Game = fakeGame;
            Current.ProgramState = ProgramState.Playing;

            var fakeClientConn = (StreamClientConnection)RuntimeHelpers.GetUninitializedObject(typeof(StreamClientConnection));
            typeof(StreamClientConnection).GetField("_gate", AllInstance)!.SetValue(fakeClientConn, new object());
            var linkType = typeof(StreamClientConnection).GetNestedType("Link", AllInstance)!;
            var fakeLink = Activator.CreateInstance(linkType, new object?[] { 1, null, new System.Collections.Concurrent.ConcurrentQueue<IncomingPacket>() });
            typeof(StreamClientConnection).GetField("_active", AllInstance)!.SetValue(fakeClientConn, fakeLink);

            var testManifest = new ModManifest("1.7", new[] { new ModEntry("ludeon.rimworld", "Core", new string('a', 64)) });
            var clientHs = new ClientHandshakeCoordinator(testManifest, "test");
            typeof(ClientHandshakeCoordinator).GetProperty("BoundGeneration", AllInstance)!.SetValue(clientHs, 1);
            typeof(ClientHandshakeCoordinator).GetProperty("Phase", AllInstance)!.SetValue(clientHs, ClientHandshakePhase.Authenticated);
            typeof(ClientHandshakeCoordinator).GetProperty("CurrentWelcome", AllInstance)!.SetValue(clientHs,
                new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, Guid.NewGuid(), epoch, 2, "1.7", 1, Guid.NewGuid(), new string('0', 64)));

            var hostHs = new HostHandshakeCoordinator(serverId, epoch, testManifest);
            var authPeers = (Dictionary<int, AuthenticatedPeer>)typeof(HostHandshakeCoordinator).GetField("_authenticated", AllInstance)!.GetValue(hostHs)!;
            authPeers[2] = new AuthenticatedPeer(2, clientNonce, "test-peer-2", 0, Guid.NewGuid());
            var readyPeers = (HashSet<int>)typeof(MirrorWorldBootstrap).GetField("ReadyPeers", AllStatic)!.GetValue(null)!;
            var startedPeers = (HashSet<int>)typeof(MirrorWorldBootstrap).GetField("SnapshotStartedPeers", AllStatic)!.GetValue(null)!;
            readyPeers.Add(2);
            startedPeers.Add(2);
            PeerPermissionManager.Shared.RegisterPeer(2, PeerPermissions.Default);

            void EnterClientMode()
            {
                typeof(RimCoopSession).GetProperty("Role", AllStatic)!.SetValue(null, RimCoopRole.Client);
                typeof(RimCoopSession).GetProperty("ClientConnection", AllStatic)!.SetValue(null, fakeClientConn);
                typeof(RimCoopSession).GetField("_clientHandshake", AllStatic)!.SetValue(null, clientHs);
                typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", AllStatic)!.SetValue(null, new System.WeakReference<Game>(fakeGame));
                typeof(MirrorWorldBootstrap).GetField("_readyGeneration", AllStatic)!.SetValue(null, 1);
            }

            var fakeHostServer = (StreamHostServer)RuntimeHelpers.GetUninitializedObject(typeof(StreamHostServer));

            void EnterHostMode()
            {
                MirrorWorldBootstrap.ClearMirrorGameBinding();
                typeof(RimCoopSession).GetProperty("Role", AllStatic)!.SetValue(null, RimCoopRole.Host);
                typeof(RimCoopSession).GetProperty("HostServer", AllStatic)!.SetValue(null, fakeHostServer);
                typeof(RimCoopSession).GetField("_hostHandshake", AllStatic)!.SetValue(null, hostHs);
                UniversalIntentRouter.Shared.BindHostEpoch(epoch);
            }

            // 1. Success round-trip
            FakeAsyncPersonaService.HostInvocations = 0;
            EnterClientMode();
            Task<FakeAsyncPersona?> clientTask = FakeAsyncPersonaService.GenerateAsync("alice");
            Require(!clientTask.IsCompleted && FakeAsyncPersonaService.HostInvocations == 0,
                "Mirror Client call must intercept locally without invoking host service");
            Require(sentToHost.Count == 1 && sentToHost[0].Channel == AsyncServiceWire.RequestChannel,
                "Mirror Client must emit one scoped async RPC request");

            EnterHostMode();
            UniversalIntentRouter.Shared.HandleHostPacket(2, PacketType.CustomModSync,
                UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(epoch, 1, sentToHost[0].Channel, sentToHost[0].Data)));
            // Wait briefly for Task.FromResult continuation to enqueue response
            var deadline = Environment.TickCount64 + 3000;
            while (sentToPeer.Count == 0 && Environment.TickCount64 < deadline)
            {
                UniversalActionRelay.PumpAsyncExchange();
                if (sentToPeer.Count == 0) Thread.Sleep(5);
            }
            Require(FakeAsyncPersonaService.HostInvocations == 1 &&
                    sentToPeer.Count == 1 &&
                    sentToPeer[0].Peer == 2 &&
                    sentToPeer[0].Channel == AsyncServiceWire.ResponseChannel,
                "Host must execute async method and drain response packet to peer");

            EnterClientMode();
            UniversalIntentRouter.Shared.HandleClientPacket(epoch, PacketType.CustomModSync,
                UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(epoch, 1, sentToPeer[0].Channel, sentToPeer[0].Data)));
            var clientDeadline = Environment.TickCount64 + 3000;
            while (!clientTask.IsCompleted && Environment.TickCount64 < clientDeadline)
            {
                UniversalActionRelay.PumpAsyncExchange();
                if (!clientTask.IsCompleted) Thread.Sleep(5);
            }
            Require(clientTask.IsCompletedSuccessfully &&
                    clientTask.Result != null &&
                    clientTask.Result.Persona == "Persona:alice" &&
                    MathF.Abs(clientTask.Result.Chattiness - 0.65f) < 1e-5f,
                $"Client Task<FakeAsyncPersona?> must complete with Host result (done={clientTask.IsCompletedSuccessfully}, persona={clientTask.Result?.Persona}, chat={clientTask.Result?.Chattiness})");

            // 2. CallGuard rejection completes immediately with null without sending
            sentToHost.Clear();
            Task<FakeAsyncPersona?> blockedTask = FakeAsyncPersonaService.GenerateAsync("blocked");
            Require(blockedTask.IsCompletedSuccessfully && blockedTask.Result == null && sentToHost.Count == 0,
                "Blocked async call must complete with default result without network send");

            // 3. Host faulted task returns failure envelope and resolves client task to null
            sentToHost.Clear();
            sentToPeer.Clear();
            Task<FakeAsyncPersona?> faultTask = FakeAsyncPersonaService.GenerateAsync("fault");
            Require(!faultTask.IsCompleted && sentToHost.Count == 1, "Fault test request must be sent");
            EnterHostMode();
            UniversalIntentRouter.Shared.HandleHostPacket(2, PacketType.CustomModSync,
                UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(epoch, 2, sentToHost[0].Channel, sentToHost[0].Data)));
            deadline = Environment.TickCount64 + 3000;
            while (sentToPeer.Count == 0 && Environment.TickCount64 < deadline)
            {
                UniversalActionRelay.PumpAsyncExchange();
                if (sentToPeer.Count == 0) Thread.Sleep(5);
            }
            Require(sentToPeer.Count == 1, "Host fault must enqueue failure response");
            EnterClientMode();
            UniversalIntentRouter.Shared.HandleClientPacket(epoch, PacketType.CustomModSync,
                UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(epoch, 2, sentToPeer[0].Channel, sentToPeer[0].Data)));
            var faultDeadline = Environment.TickCount64 + 3000;
            while (!faultTask.IsCompleted && Environment.TickCount64 < faultDeadline)
            {
                UniversalActionRelay.PumpAsyncExchange();
                if (!faultTask.IsCompleted) Thread.Sleep(5);
            }
            Require(faultTask.IsCompletedSuccessfully && faultTask.Result == null,
                "Host task fault must complete client task cleanly with null");

            // 4. ResetAsyncExchange resolves in-flight client tasks with default null
            sentToHost.Clear();
            Task<FakeAsyncPersona?> danglingTask = FakeAsyncPersonaService.GenerateAsync("hang");
            Require(!danglingTask.IsCompleted && sentToHost.Count == 1, "In-flight request should stay pending");
            UniversalActionRelay.ResetAsyncExchange();
            Require(danglingTask.IsCompletedSuccessfully && danglingTask.Result == null,
                "ResetAsyncExchange must complete pending client tasks with default value");

            // 5. #199-R2: Transport send failure must immediately cancel pending TCS (no 60s hang/leak)
            UniversalActionRelay.ScopedClientSendForTest = null;
            typeof(StreamClientConnection).GetField("_inboxOverflowed", AllInstance)!.SetValue(fakeClientConn, 1);
            EnterClientMode();
            Require(!CommandSessionBridge.SendCustomModToHost(UniversalActionRelay.ChannelAsyncRpcReq, new byte[] { 1 }),
                "SendCustomModToHost must return false when client transport link cannot send");
            Task<FakeAsyncPersona?> sendFailTask = FakeAsyncPersonaService.GenerateAsync("sendfail");
            Require(sendFailTask.IsCompletedSuccessfully && sendFailTask.Result == null,
                "AsyncHostService_Prefix must complete immediately with default result on transport send failure");
            var scopedCallsDict = (System.Collections.IDictionary)typeof(UniversalActionRelay).GetField("ScopedClientCalls", AllStatic)!.GetValue(null)!;
            Require(scopedCallsDict.Count == 0, $"Failed send must not leak pending async RPC entry; pending={scopedCallsDict.Count}");

            // 6. EDGE-20: A spectator must finish locally without creating a ScopedClientCalls entry or sending.
            sentToHost.Clear();
            UniversalActionRelay.ScopedClientSendForTest = (ch, data) => { sentToHost.Add((ch, data)); return true; };
            CoopPresenceManager.LocalSpectatorOverrideForTest = true;
            Task<FakeAsyncPersona?> spectatorTask = FakeAsyncPersonaService.GenerateAsync("spectator");
            Require(spectatorTask.IsCompletedSuccessfully && spectatorTask.Result == null && sentToHost.Count == 0 && scopedCallsDict.Count == 0,
                "Spectator AsyncRpc must return its default result immediately without network send or pending timeout");
        }
        finally
        {
            var readyPeersClean = (HashSet<int>)typeof(MirrorWorldBootstrap).GetField("ReadyPeers", AllStatic)!.GetValue(null)!;
            var startedPeersClean = (HashSet<int>)typeof(MirrorWorldBootstrap).GetField("SnapshotStartedPeers", AllStatic)!.GetValue(null)!;
            readyPeersClean.Remove(2);
            startedPeersClean.Remove(2);
            UniversalActionRelay.ResetAsyncExchange();
            UniversalActionRelay.ScopedAsyncSessionForTest = prevClientSession;
            UniversalActionRelay.ScopedReceiptForTest = prevReceipt;
            UniversalActionRelay.ScopedClientSendForTest = prevClientSend;
            UniversalActionRelay.ScopedHostSendForTest = prevHostSend;
            MirrorWorldBootstrap.ClearMirrorGameBinding();
            typeof(RimCoopSession).GetProperty("Role", AllStatic)!.SetValue(null, prevRole);
            typeof(RimCoopSession).GetProperty("ClientConnection", AllStatic)!.SetValue(null, prevClientConn);
            typeof(RimCoopSession).GetProperty("HostServer", AllStatic)!.SetValue(null, prevHostServer);
            typeof(RimCoopSession).GetField("_clientHandshake", AllStatic)!.SetValue(null, prevClientHs);
            typeof(RimCoopSession).GetField("_hostHandshake", AllStatic)!.SetValue(null, prevHostHs);
            Current.Game = prevGame;
            Current.ProgramState = prevState;
            CoopPresenceManager.LocalSpectatorOverrideForTest = prevSpectator;
            asyncTestHarmony.UnpatchAll("rimcoop.tests.async.hostservice");
        }
    }

    private static void CheckSyncOpenPawnHediffBaselines()
    {
        var prevGame = Current.Game;
        var prevEmit = UniversalConfigDialogRelay.TestEmitOverride;
        var emitted = new List<ColonyStateActionKind>();
        try
        {
            var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 77;
            var pawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            pawn.thingIDNumber = 7701;
            typeof(Thing).GetField("mapIndexOrState", AllInstance)!.SetValue(pawn, (sbyte)0);

            var hediff = (FakeModPersonaHediff)RuntimeHelpers.GetUninitializedObject(typeof(FakeModPersonaHediff));
            hediff.loadID = 901;
            hediff.pawn = pawn;
            hediff.def = new HediffDef { defName = "FakeModPersonaDef", hediffClass = typeof(FakeModPersonaHediff) };
            hediff.Personality = "Initial";

            var hediffSet = (HediffSet)RuntimeHelpers.GetUninitializedObject(typeof(HediffSet));
            hediffSet.pawn = pawn;
            hediffSet.hediffs = new List<Hediff> { hediff };
            var health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
            health.hediffSet = hediffSet;
            pawn.health = health;

            var listerThings = new ListerThings(ListerThingsUse.Global);
            listerThings.AllThings.Add(pawn);
            map.listerThings = listerThings;

            var fakeGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", AllInstance)!.SetValue(fakeGame, new List<Map> { map });
            typeof(Game).GetField("currentMapIndex", AllInstance)!.SetValue(fakeGame, (sbyte)0);
            Current.Game = fakeGame;

            UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, _, _, _, _) => emitted.Add(kind);

            var win = (FakePawnPersonaWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakePawnPersonaWindow));
            win.BoundPawn = pawn;
            UniversalConfigDialogRelay.TrackDialogOpenForTest(win);

            // Simulate remote mutation while dialog is open, then sync baseline before next GUI flush.
            hediff.Personality = "RemoteUpdated";
            UniversalConfigDialogRelay.SyncOpenPawnHediffBaselines(pawn);
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: true);
            Require(emitted.Count == 0, $"Baseline sync must prevent remote echo; emitted={emitted.Count}");

            // Subsequent local edit must still emit PawnHediffScribe.
            hediff.Personality = "LocalEdited";
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: true);
            Require(emitted.Count == 1 && emitted[0] == ColonyStateActionKind.PawnHediffScribe,
                "Subsequent local hediff edit must still emit PawnHediffScribe");
        }
        finally
        {
            UniversalConfigDialogRelay.TestEmitOverride = prevEmit;
            Current.Game = prevGame;
        }
    }

    private static void CheckLiveTargetSwitchAndHostPersonaBaseline()
    {
        var prevGame = Current.Game;
        var prevEmit = UniversalConfigDialogRelay.TestEmitOverride;
        var emitted = new List<(int TargetId, ColonyStateActionKind Kind)>();
        try
        {
            var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 78;

            static (Pawn Pawn, FakeModPersonaHediff Hediff) MakePawnWithHediff(int pawnId, int hediffLoadId, string initPersonality)
            {
                var p = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
                p.thingIDNumber = pawnId;
                typeof(Thing).GetField("mapIndexOrState", AllInstance)!.SetValue(p, (sbyte)0);

                var h = (FakeModPersonaHediff)RuntimeHelpers.GetUninitializedObject(typeof(FakeModPersonaHediff));
                h.loadID = hediffLoadId;
                h.pawn = p;
                h.def = new HediffDef { defName = "FakeModPersonaDef", hediffClass = typeof(FakeModPersonaHediff) };
                h.Personality = initPersonality;

                var hs = (HediffSet)RuntimeHelpers.GetUninitializedObject(typeof(HediffSet));
                hs.pawn = p;
                hs.hediffs = new List<Hediff> { h };
                var health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
                health.hediffSet = hs;
                p.health = health;
                return (p, h);
            }

            var (pawnA, hediffA) = MakePawnWithHediff(7801, 911, "InitA");
            var (pawnB, hediffB) = MakePawnWithHediff(7802, 912, "InitB");

            var listerThings = new ListerThings(ListerThingsUse.Global);
            listerThings.AllThings.Add(pawnA);
            listerThings.AllThings.Add(pawnB);
            map.listerThings = listerThings;

            var fakeGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", AllInstance)!.SetValue(fakeGame, new List<Map> { map });
            typeof(Game).GetField("currentMapIndex", AllInstance)!.SetValue(fakeGame, (sbyte)0);
            Current.Game = fakeGame;

            UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, targetId, _, _, _) => emitted.Add((targetId, kind));

            // #199-U1: Open window on Pawn A, mutate A, switch live target to Pawn B, verify both A and B edits emit!
            var win = (FakePawnPersonaWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakePawnPersonaWindow));
            win.BoundPawn = pawnA;
            UniversalConfigDialogRelay.TrackDialogOpenForTest(win);

            hediffA.Personality = "EditedA";
            win.BoundPawn = pawnB;
            UniversalConfigDialogRelay.EnsureTrackedBoundPawnCurrent(win, isClient: true);
            Require(emitted.Count == 1 &&
                    emitted[0].TargetId == pawnA.thingIDNumber &&
                    emitted[0].Kind == ColonyStateActionKind.PawnHediffScribe,
                $"Switching target pawn must flush pending old-pawn diff first; emitted={emitted.Count}");

            hediffB.Personality = "EditedB";
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: true);
            Require(emitted.Count == 2 &&
                    emitted[1].TargetId == pawnB.thingIDNumber &&
                    emitted[1].Kind == ColonyStateActionKind.PawnHediffScribe,
                $"Edits on newly switched target pawn B must be captured; emitted={emitted.Count}");

            // #199-U1 part 2: SyncOpenPawnHediffBaselines rebinds switched window so remote update does not echo.
            emitted.Clear();
            win.BoundPawn = pawnA;
            hediffA.Personality = "RemoteUpdatedA";
            UniversalConfigDialogRelay.SyncOpenPawnHediffBaselines(pawnA);
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: true);
            Require(emitted.Count == 0,
                $"SyncOpenPawnHediffBaselines must rebind switched window to Pawn A and suppress echo; emitted={emitted.Count}");

            // #199-U2: Host OnPersonaMutatedOnHost syncs open dialog hediff baselines to avoid duplicate PawnHediffScribe on close.
            hediffA.Personality = "HostSavedA";
            var onHostMutated = typeof(RimTalkCompatBridge).GetMethod("OnPersonaMutatedOnHost", AllStatic);
            Require(onHostMutated != null, "RimTalkCompatBridge.OnPersonaMutatedOnHost must exist");
            onHostMutated!.Invoke(null, new object?[] { null, new object?[] { pawnA, "HostSavedA" } });
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: false);
            Require(emitted.Count == 0,
                $"OnPersonaMutatedOnHost must refresh open dialog hediff baseline to prevent duplicate close diff; emitted={emitted.Count}");
        }
        finally
        {
            UniversalConfigDialogRelay.TestEmitOverride = prevEmit;
            Current.Game = prevGame;
        }
    }

    private static void CheckPlayLogRecipientGuards()
    {
        var prevGame = Current.Game;
        try
        {
            // Verify cached reflection fields on WorldEventSync are non-null
            Require(typeof(WorldEventSync).GetField("PlayLogInteractionRecipientField", AllStatic)?.GetValue(null) != null,
                "WorldEventSync.PlayLogInteractionRecipientField must resolve");
            Require(typeof(WorldEventSync).GetField("PlayLogInteractionWithManyRecipientsField", AllStatic)?.GetValue(null) != null,
                "WorldEventSync.PlayLogInteractionWithManyRecipientsField must resolve");

            var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 79;

            var pawnA = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            pawnA.thingIDNumber = 7901;
            pawnA.def = new ThingDef { defName = "Human" };
            typeof(Thing).GetField("mapIndexOrState", AllInstance)!.SetValue(pawnA, (sbyte)0);

            var pawnB = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            pawnB.thingIDNumber = 7902;
            pawnB.def = new ThingDef { defName = "Human" };
            typeof(Thing).GetField("mapIndexOrState", AllInstance)!.SetValue(pawnB, (sbyte)0);

            var listerThings = new ListerThings(ListerThingsUse.Global);
            listerThings.AllThings.Add(pawnA);
            listerThings.AllThings.Add(pawnB);
            map.listerThings = listerThings;

            var clientGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            clientGame.playLog = new PlayLog();
            clientGame.tickManager = new TickManager();
            clientGame.uniqueIDsManager = new RimWorld.UniqueIDsManager();
            typeof(Game).GetField("maps", AllInstance)!.SetValue(clientGame, new List<Map> { map });
            typeof(Game).GetField("currentMapIndex", AllInstance)!.SetValue(clientGame, (sbyte)0);
            Current.Game = clientGame;

            var logIdField = typeof(LogEntry).GetField("logID", AllInstance)!;
            var ticksAbsField = typeof(LogEntry).GetField("ticksAbs", AllInstance)!;
            var initiatorField = typeof(PlayLogEntry_Interaction).GetField("initiator", AllInstance)!;
            var recipientField = typeof(PlayLogEntry_Interaction).GetField("recipient", AllInstance)!;
            var recipientsField = typeof(PlayLogEntry_InteractionWithMany).GetField("recipients", AllInstance)!;

            // 1. Exact PlayLogEntry_Interaction with null recipient MUST be rejected
            var badExact = (PlayLogEntry_Interaction)RuntimeHelpers.GetUninitializedObject(typeof(PlayLogEntry_Interaction));
            logIdField.SetValue(badExact, 9501);
            ticksAbsField.SetValue(badExact, 1000);
            initiatorField.SetValue(badExact, pawnA);
            recipientField.SetValue(badExact, null);
            Require(WorldEventSync.TryBuildPlayLogEntryMessage(badExact, 10L, 100, out var badExactMsg),
                "Should serialize PlayLogEntry_Interaction test fixture");
            Require(!WorldEventSync.ApplyPlayLogEntryAddedOnClient(badExactMsg),
                "Exact PlayLogEntry_Interaction with null recipient must be rejected on Client");
            Require(clientGame.playLog.AllEntries.Count == 0, "Rejected exact interaction must not enter PlayLog");

            // 2. Mod subclass of PlayLogEntry_Interaction with null recipient (monologue) MUST be accepted
            var monologue = (FakeMonologueInteractionEntry)RuntimeHelpers.GetUninitializedObject(typeof(FakeMonologueInteractionEntry));
            logIdField.SetValue(monologue, 9502);
            ticksAbsField.SetValue(monologue, 1001);
            initiatorField.SetValue(monologue, pawnA);
            recipientField.SetValue(monologue, null);
            Require(WorldEventSync.TryBuildPlayLogEntryMessage(monologue, 10L, 101, out var monologueMsg),
                "Should serialize monologue subclass fixture");
            Require(WorldEventSync.ApplyPlayLogEntryAddedOnClient(monologueMsg),
                "Subclass of PlayLogEntry_Interaction with null recipient (monologue) must be allowed");
            Require(clientGame.playLog.AllEntries.Count == 1, "Monologue subclass entry must be added to PlayLog");

            // 3. PlayLogEntry_InteractionWithMany with empty recipients MUST be rejected
            var badMany = (PlayLogEntry_InteractionWithMany)RuntimeHelpers.GetUninitializedObject(typeof(PlayLogEntry_InteractionWithMany));
            logIdField.SetValue(badMany, 9503);
            ticksAbsField.SetValue(badMany, 1002);
            initiatorField.SetValue(badMany, pawnA);
            recipientsField.SetValue(badMany, new List<Pawn>());
            Require(WorldEventSync.TryBuildPlayLogEntryMessage(badMany, 10L, 102, out var badManyMsg),
                "Should serialize empty InteractionWithMany fixture");
            Require(!WorldEventSync.ApplyPlayLogEntryAddedOnClient(badManyMsg),
                "PlayLogEntry_InteractionWithMany with empty recipients must be rejected on Client");
            Require(clientGame.playLog.AllEntries.Count == 1, "Empty InteractionWithMany must not enter PlayLog");

            // 4. PlayLogEntry_InteractionWithMany with valid recipient MUST be accepted
            var goodMany = (PlayLogEntry_InteractionWithMany)RuntimeHelpers.GetUninitializedObject(typeof(PlayLogEntry_InteractionWithMany));
            logIdField.SetValue(goodMany, 9504);
            ticksAbsField.SetValue(goodMany, 1003);
            initiatorField.SetValue(goodMany, pawnA);
            recipientsField.SetValue(goodMany, new List<Pawn> { pawnB });
            Require(WorldEventSync.TryBuildPlayLogEntryMessage(goodMany, 10L, 103, out var goodManyMsg),
                "Should serialize valid InteractionWithMany fixture");
            Require(WorldEventSync.ApplyPlayLogEntryAddedOnClient(goodManyMsg),
                "PlayLogEntry_InteractionWithMany with non-empty resolved recipients must be accepted");
            Require(clientGame.playLog.AllEntries.Count == 2, "Valid InteractionWithMany must be added to PlayLog");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void CheckUnifiedPlaySettingsToggle()
    {
        var prevGame = Current.Game;
        var prevEmit = UniversalConfigDialogRelay.TestEmitOverride;
        var emitted = new List<(ColonyStateActionKind Kind, int IntParam)>();
        try
        {
            var fakeGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", AllInstance)!.SetValue(fakeGame, new List<Map>());
            typeof(Game).GetField("currentMapIndex", AllInstance)!.SetValue(fakeGame, (sbyte)-1);
            fakeGame.playSettings = new RimWorld.PlaySettings { autoHomeArea = true, autoRebuild = false, useWorkPriorities = false };
            Current.Game = fakeGame;

            UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, _, intParam, _, _) => emitted.Add((kind, intParam));

            var win = (FakeGlobalPanelWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakeGlobalPanelWindow));
            UniversalConfigDialogRelay.SnapshotGlobalPanelForTest(win);

            fakeGame.playSettings.useWorkPriorities = true;
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: true);
            Require(emitted.Count == 1 &&
                    emitted[0].Kind == ColonyStateActionKind.PlaySettingsToggleSync &&
                    (emitted[0].IntParam & (1 | 4 | 8)) == (1 | 4 | 8),
                "Global panel useWorkPriorities toggle must emit unified PlaySettingsToggleSync");
        }
        finally
        {
            UniversalConfigDialogRelay.TestEmitOverride = prevEmit;
            Current.Game = prevGame;
        }
    }

    private static void CheckFishingZoneRejectsLegacyPipe()
    {
        var prevGame = Current.Game;
        try
        {
            var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 88;
            var zoneMgr = (ZoneManager)RuntimeHelpers.GetUninitializedObject(typeof(ZoneManager));
            var fishingZone = (RimWorld.Zone_Fishing)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Zone_Fishing));
            fishingZone.ID = 14;
            typeof(ZoneManager).GetField("allZones", AllInstance)!.SetValue(zoneMgr, new List<Zone> { fishingZone });
            map.zoneManager = zoneMgr;

            var fakeGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", AllInstance)!.SetValue(fakeGame, new List<Map> { map });
            typeof(Game).GetField("currentMapIndex", AllInstance)!.SetValue(fakeGame, (sbyte)0);
            Current.Game = fakeGame;

            var legacyAct = new ColonyStateActionPayload(
                HostEpoch: 1L,
                MapId: 88,
                Sequence: 1,
                Kind: ColonyStateActionKind.FishingZoneSettings,
                TargetId: 14,
                IntParam: 0,
                DefName: string.Empty,
                XmlPayload: "1|10|50|0.5|1|20");
            Require(!ContainerFishingPortalSync.TryApplyAction(legacyAct, isHost: true),
                "Pipe-delimited FishingZoneSettings payload must be rejected in favor of ZoneScribe");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    public sealed class FakeModPersonaHediff : Hediff
    {
        public string Personality = string.Empty;

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref Personality, "personality", string.Empty);
        }
    }

    public sealed class FakePawnPersonaWindow : Window
    {
        public Pawn? BoundPawn;
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }

    public sealed class FakeGlobalPanelWindow : Window
    {
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }

    public sealed class FakeCustomPlayLogEntry : LogEntry
    {
        public string Note = string.Empty;
        public string RuntimeCompanion = string.Empty;

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref Note, "note", string.Empty);
        }

        public override bool Concerns(Thing t) => false;

        public override IEnumerable<Thing> GetConcerns() => Array.Empty<Thing>();

        protected override string ToGameStringFromPOV_Worker(Thing pov, bool forceLog) => Note;
    }

    public sealed class FakeMonologueInteractionEntry : PlayLogEntry_Interaction
    {
    }

    public sealed record FakeVirtualActor(string Name);

    public static class FakeCustomArgRelayTarget
    {
        public static readonly List<(string Actor, string Text)> Calls = new();

        public static void Dispatch(FakeVirtualActor actor, string text) =>
            Calls.Add((actor.Name, text));
    }

    public sealed record FakeAsyncPersona(string Persona, float Chattiness);

    public static class FakeAsyncPersonaService
    {
        public static int HostInvocations;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Task<FakeAsyncPersona?> GenerateAsync(string tag)
        {
            HostInvocations++;
            if (tag == "fault")
                return Task.FromException<FakeAsyncPersona?>(new InvalidOperationException("simulated host error"));
            return Task.FromResult<FakeAsyncPersona?>(new FakeAsyncPersona("Persona:" + tag, 0.65f));
        }
    }
}
