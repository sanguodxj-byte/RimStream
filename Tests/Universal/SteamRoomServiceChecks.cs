using RimCoop.Core;
using RimCoop.Net;

namespace RimCoop.UniversalTests;

internal static class SteamRoomServiceChecks
{
    internal static void Run(Action<string, Action> run)
    {
        run("SteamRoomService_JoinArgAndIdClassification", JoinArgAndIdClassification);
        run("SteamRoomService_OfflineFailClosedWithoutSilentDowngrade", OfflineFailClosedWithoutSilentDowngrade);
        run("SteamRoomService_RoomEntryProtocolCompatibility", RoomEntryProtocolCompatibility);
    }

    private static void Require(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }

    private static void JoinArgAndIdClassification()
    {
        const ulong lobbyId = 109775241234567890UL;
        const ulong userSteamId = 76561198012345678UL;

        Require(SteamRoomService.TryParseSteamJoinArg(lobbyId.ToString(), out ulong parsedDirect) && parsedDirect == lobbyId,
            "Direct numeric lobby ID must parse.");
        Require(SteamRoomService.TryParseSteamJoinArg($"+rimcoop_join {lobbyId}", out ulong parsedRich) && parsedRich == lobbyId,
            "+rimcoop_join rich presence arg must parse.");
        Require(SteamRoomService.TryParseSteamJoinArg($"+connect_lobby {lobbyId}", out ulong parsedSteam) && parsedSteam == lobbyId,
            "+connect_lobby launch arg must parse.");
        Require(!SteamRoomService.TryParseSteamJoinArg("", out _), "Empty string must fail.");
        Require(!SteamRoomService.TryParseSteamJoinArg("127.0.0.1:27480", out _), "IP:Port must not parse as Steam Lobby ID.");

        Require(SteamRoomService.IsIndividualSteamId(userSteamId), "Individual SteamID64 must classify as individual.");
        Require(!SteamRoomService.IsLobbySteamId(userSteamId), "Individual SteamID64 must not classify as lobby.");
        Require(SteamRoomService.IsLobbySteamId(lobbyId), "Chat/Lobby SteamID64 must classify as lobby.");
        Require(!SteamRoomService.IsIndividualSteamId(lobbyId), "Chat/Lobby SteamID64 must not classify as individual.");
    }

    private static void OfflineFailClosedWithoutSilentDowngrade()
    {
        try
        {
            SteamRoomService.SetTestUnavailable(true);
            Require(!SteamRoomService.IsSteamAvailable, "IsSteamAvailable must be false when Steam is unavailable.");
            Require(SteamRoomService.LocalSteamId == 0, "LocalSteamId must be 0 when offline.");

            bool ok = SteamRoomService.TryStartHost(
                Guid.NewGuid(),
                "TestRoom",
                "1.7",
                "ABCDEF123456",
                10,
                8,
                SteamLobbyVisibility.FriendsOnly,
                (_, _) => { },
                out string failure);
            Require(!ok && !string.IsNullOrWhiteSpace(failure),
                "TryStartHost must fail cleanly without crashing when Steam is unavailable.");

            bool hostThrew = false;
            try { RimCoopSession.StartSteamHost("TestRoom"); }
            catch (InvalidOperationException) { hostThrew = true; }
            Require(hostThrew && RimCoopSession.Role == RimCoopRole.Off,
                "StartSteamHost must fail closed and never silently downgrade to TCP.");

            bool clientThrew = false;
            try { RimCoopSession.StartSteamClientByLobby(109775241234567890UL); }
            catch (InvalidOperationException) { clientThrew = true; }
            Require(clientThrew && RimCoopSession.Role == RimCoopRole.Off,
                "StartSteamClientByLobby must fail closed and never silently downgrade to TCP.");
        }
        finally
        {
            SteamRoomService.SetTestUnavailable(false);
        }
    }

    private static void RoomEntryProtocolCompatibility()
    {
        var same = new SteamRoomEntry(1, 2, "A", "HostA", HandshakeCodec.CurrentProtocolVersion, "1.7", 12, "AABBCC", 1, 8);
        var locked = new SteamRoomEntry(5, 6, "LockedRoom", "HostC", HandshakeCodec.CurrentProtocolVersion, "1.7", 12, "AABBCC", 1, 8, HasPassword: true);
        var diff = new SteamRoomEntry(3, 4, "B", "HostB", (ushort)(HandshakeCodec.CurrentProtocolVersion + 1), "1.7", 12, "AABBCC", 2, 8);
        Require(same.IsCompatibleProtocol && !same.HasPassword, "Matching protocol version must be marked compatible and unlocked by default.");
        Require(locked.IsCompatibleProtocol && locked.HasPassword, "Locked SteamRoomEntry must preserve HasPassword == true.");
        Require(!diff.IsCompatibleProtocol, "Mismatched protocol version must be marked incompatible.");
    }
}
