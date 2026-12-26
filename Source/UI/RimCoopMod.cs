using System.Text.Json.Nodes;
using HarmonyLib;
using RimCoop.Core;
using UnityEngine;
using Verse;

namespace RimCoop.UI;

public sealed class RimCoopSettings : ModSettings
{
    public const int DefaultPort = 27480;
    public int Port = DefaultPort;
    public string HostAddress = "127.0.0.1";
    public string PlayerName = string.Empty;
    public string SteamRoomTitle = string.Empty;
    public int SteamLobbyVisibility = 0; // 0=FriendsOnly, 1=Public, 2=InviteOnly
    public int MaxPlayers = 8;
    public bool LoopbackOnly = false;
    public bool AutoApproveJoin = true;
    public bool AutoPauseHostDuringSync = true;
    public bool ShowOverlay = false;

    // In-game UI & HUD panel toggles (all configurable in Mod Settings & quick room panel)
    public bool ShowStatusHud = true;
    public float StatusHudOffsetX = -1f;
    public float StatusHudOffsetY = -1f;
    public bool ShowAlertBanners = true;
    public bool ShowPlayerListPanel = true;
    public bool RoomPanelMiniMode = false;
    public bool EnableChatOverlay = true;
    public bool AutoPopChatOnMessage = true;
    public bool EnableMapPing = true;
    public bool ShowRemoteCursors = true;
    public bool ShowRemoteSelections = true;
    public bool ShowVirtualCursor = true;
    public bool ShowPlaySettingsToggle = true;
    public bool ShowConflictToast = true;
    public bool ShowCompanionConsoleButton = true;
    public bool EnableActionPrediction = true;
    public bool EnableFeatureFaultIsolation = true;

    // Local AI Companion service & granular policy toggles
    public bool EnableAgentApi = false;
    public int AgentPort = Agent.RimCoopAgentServer.DefaultPort;
    public string AgentAuthToken = string.Empty;
    public string AgentCompanionMode = "coop_player";
    public bool AgentAllowBuild = true;
    public bool AgentAllowDeconstruct = true;
    public bool AgentAllowWorkAndPolicy = true;
    public bool AgentAllowBills = true;
    public bool AgentAllowGizmos = true;
    public bool AgentAllowResearch = true;
    public bool AgentAllowMedicalAndCare = true;
    public bool AgentAllowQuests = true;
    public bool AgentAllowTrade = true;
    public bool AgentAllowCaravan = true;
    public bool AgentAllowTimeControl = false;
    public bool AgentAllowSessionControl = true;

    public void ResetUiTogglesToDefault()
    {
        ShowStatusHud = true;
        StatusHudOffsetX = -1f;
        StatusHudOffsetY = -1f;
        ShowAlertBanners = true;
        ShowPlayerListPanel = true;
        RoomPanelMiniMode = false;
        EnableChatOverlay = true;
        AutoPopChatOnMessage = true;
        EnableMapPing = true;
        ShowRemoteCursors = true;
        ShowRemoteSelections = true;
        ShowVirtualCursor = true;
        ShowPlaySettingsToggle = true;
        ShowConflictToast = true;
        ShowCompanionConsoleButton = true;
        EnableActionPrediction = true;
        EnableFeatureFaultIsolation = true;
    }

    public JsonObject BuildAgentPolicyPatch() => new()
    {
        ["mode"] = string.IsNullOrWhiteSpace(AgentCompanionMode) ? "coop_player" : AgentCompanionMode,
        ["allowBuild"] = AgentAllowBuild,
        ["allowDeconstruct"] = AgentAllowDeconstruct,
        ["allowWorkAndPolicy"] = AgentAllowWorkAndPolicy,
        ["allowBills"] = AgentAllowBills,
        ["allowGizmos"] = AgentAllowGizmos,
        ["allowResearch"] = AgentAllowResearch,
        ["allowMedicalAndCare"] = AgentAllowMedicalAndCare,
        ["allowQuests"] = AgentAllowQuests,
        ["allowTrade"] = AgentAllowTrade,
        ["allowCaravan"] = AgentAllowCaravan,
        ["allowTimeControl"] = AgentAllowTimeControl,
        ["allowSessionControl"] = AgentAllowSessionControl
    };

    public override void ExposeData()
    {
        Scribe_Values.Look(ref Port, "Port", DefaultPort);
        Scribe_Values.Look(ref HostAddress, "HostAddress", "127.0.0.1");
        Scribe_Values.Look(ref PlayerName, "PlayerName", string.Empty);
        Scribe_Values.Look(ref SteamRoomTitle, "SteamRoomTitle", string.Empty);
        Scribe_Values.Look(ref SteamLobbyVisibility, "SteamLobbyVisibility", 0);
        Scribe_Values.Look(ref MaxPlayers, "MaxPlayers", 8);
        Scribe_Values.Look(ref LoopbackOnly, "LoopbackOnly", false);
        Scribe_Values.Look(ref AutoApproveJoin, "AutoApproveJoin", true);
        Scribe_Values.Look(ref AutoPauseHostDuringSync, "AutoPauseHostDuringSync", true);
        Scribe_Values.Look(ref ShowOverlay, "ShowOverlay", false);

        Scribe_Values.Look(ref ShowStatusHud, "ShowStatusHud", true);
        Scribe_Values.Look(ref StatusHudOffsetX, "StatusHudOffsetX", -1f);
        Scribe_Values.Look(ref StatusHudOffsetY, "StatusHudOffsetY", -1f);
        Scribe_Values.Look(ref ShowAlertBanners, "ShowAlertBanners", true);
        Scribe_Values.Look(ref ShowPlayerListPanel, "ShowPlayerListPanel", true);
        Scribe_Values.Look(ref RoomPanelMiniMode, "RoomPanelMiniMode", false);
        Scribe_Values.Look(ref EnableChatOverlay, "EnableChatOverlay", true);
        Scribe_Values.Look(ref AutoPopChatOnMessage, "AutoPopChatOnMessage", true);
        Scribe_Values.Look(ref EnableMapPing, "EnableMapPing", true);
        Scribe_Values.Look(ref ShowRemoteCursors, "ShowRemoteCursors", true);
        Scribe_Values.Look(ref ShowRemoteSelections, "ShowRemoteSelections", true);
        Scribe_Values.Look(ref ShowVirtualCursor, "ShowVirtualCursor", true);
        Scribe_Values.Look(ref ShowPlaySettingsToggle, "ShowPlaySettingsToggle", true);
        Scribe_Values.Look(ref ShowConflictToast, "ShowConflictToast", true);
        Scribe_Values.Look(ref ShowCompanionConsoleButton, "ShowCompanionConsoleButton", true);
        Scribe_Values.Look(ref EnableActionPrediction, "EnableActionPrediction", true);
        Scribe_Values.Look(ref EnableFeatureFaultIsolation, "EnableFeatureFaultIsolation", true);

        Scribe_Values.Look(ref EnableAgentApi, "EnableAgentApi", false);
        Scribe_Values.Look(ref AgentPort, "AgentPort", Agent.RimCoopAgentServer.DefaultPort);
        Scribe_Values.Look(ref AgentAuthToken, "AgentAuthToken", string.Empty);
        Scribe_Values.Look(ref AgentCompanionMode, "AgentCompanionMode", "coop_player");
        Scribe_Values.Look(ref AgentAllowBuild, "AgentAllowBuild", true);
        Scribe_Values.Look(ref AgentAllowDeconstruct, "AgentAllowDeconstruct", true);
        Scribe_Values.Look(ref AgentAllowWorkAndPolicy, "AgentAllowWorkAndPolicy", true);
        Scribe_Values.Look(ref AgentAllowBills, "AgentAllowBills", true);
        Scribe_Values.Look(ref AgentAllowGizmos, "AgentAllowGizmos", true);
        Scribe_Values.Look(ref AgentAllowResearch, "AgentAllowResearch", true);
        Scribe_Values.Look(ref AgentAllowMedicalAndCare, "AgentAllowMedicalAndCare", true);
        Scribe_Values.Look(ref AgentAllowQuests, "AgentAllowQuests", true);
        Scribe_Values.Look(ref AgentAllowTrade, "AgentAllowTrade", true);
        Scribe_Values.Look(ref AgentAllowCaravan, "AgentAllowCaravan", true);
        Scribe_Values.Look(ref AgentAllowTimeControl, "AgentAllowTimeControl", false);
        Scribe_Values.Look(ref AgentAllowSessionControl, "AgentAllowSessionControl", true);
    }
}

public sealed class RimCoopMod : Mod
{
    public static RimCoopSettings Settings { get; private set; } = new();
    private string? _playerNameBuffer;
    private string? _agentPortBuffer;
    private int _lastAgentPortValue = -1;
    private Vector2 _settingsScrollPos;
    private float _lastSettingsContentHeight = 760f;

    public RimCoopMod(ModContentPack content) : base(content)
    {
        Settings = GetSettings<RimCoopSettings>();
        ApplyUiSettings(Settings);
        RimCoopChatOverlay.EnsureSubscribed();

        var harmony = new Harmony("sanguodxj.rimcoop");
        MirrorClientPatches.ApplyAll(harmony);
        MainMenuMultiplayerPatch.Apply(harmony);

        if (GenCommandLine.TryGetCommandLineArg("rimcoop-name", out string cliName) && !string.IsNullOrWhiteSpace(cliName))
        {
            RimCoopSession.SetLocalPlayerNameOverride(cliName);
        }
        if (GenCommandLine.TryGetCommandLineArg("rimcoop-sim-rtt", out string simRttStr) &&
            int.TryParse(simRttStr, out int simRttMs))
        {
            int simJitterMs = GenCommandLine.TryGetCommandLineArg("rimcoop-sim-jitter", out string simJitterStr) &&
                              int.TryParse(simJitterStr, out int parsedJitter)
                ? parsedJitter
                : 0;
            Net.StreamClientConnection.SetSimulatedWireLatency(simRttMs, simJitterMs);
        }

        // A large profile can take longer to load than the Hello deadline.
        // Open the socket only once Root.Update can also pump the handshake.
        _autoStartPending = GenCommandLine.TryGetCommandLineArg("rimcoop-host", out _)
            || GenCommandLine.TryGetCommandLineArg("rimcoop-client", out _);
        Agent.RimCoopAgentServer.ConfigureFromStartup();
        Log.Message("[RimCoop] Initialized.");
    }

    private static bool _autoStartPending;

    internal static void ApplyHostDisclosureFromSettings(RimCoopSettings? settings = null)
    {
        Mirror.MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure = (settings ?? Settings).AutoApproveJoin;
    }

    public static void ApplyUiSettings(RimCoopSettings? settings = null)
    {
        var s = settings ?? Settings;
        Sync.CoopPresenceManager.ShowRemoteCursors = s.ShowRemoteCursors;
        Sync.CoopPresenceManager.ShowRemotePresenceHighlights = s.ShowRemoteSelections;
        Sync.CoopPresenceManager.ShowLocalVirtualCursor = s.ShowVirtualCursor;
        if (!s.EnableChatOverlay && PlayDataLoader.Loaded && UnityData.IsInMainThread)
            RimCoopChatOverlay.CloseChatWindow();
        if (!s.ShowPlayerListPanel && PlayDataLoader.Loaded && UnityData.IsInMainThread)
            RimCoopTabOverlay.CloseRoomPanel();
    }

    public static void SyncPolicyFromSettings(RimCoopSettings? settings = null)
    {
        var s = settings ?? Settings;
        Agent.RimCoopAgentServer.Policy.TryUpdate(s.BuildAgentPolicyPatch(), out _);
    }
    internal static void TryAutoStartFromCommandLine()
    {
        if (!_autoStartPending || !PlayDataLoader.Loaded || !UnityData.IsInMainThread || LongEventHandler.AnyEventNowOrWaiting)
            return;
        _autoStartPending = false;
        if (RimCoopSession.Role != RimCoopRole.Off)
            return;
        if (GenCommandLine.TryGetCommandLineArg("rimcoop-host", out string portStr))
        {
            int port = int.TryParse(portStr, out int p) && p > 0 ? p : Settings.Port;
            ApplyHostDisclosureFromSettings();
            RimCoopSession.StartHost(port, Settings.LoopbackOnly);
            return;
        }

        if (GenCommandLine.TryGetCommandLineArg("rimcoop-client", out string endpoint))
        {
            string host = Settings.HostAddress;
            int port = Settings.Port;
            if (!string.IsNullOrWhiteSpace(endpoint))
            {
                int colon = endpoint.LastIndexOf(':');
                if (colon > 0 && int.TryParse(endpoint[(colon + 1)..], out int p))
                {
                    host = endpoint[..colon];
                    port = p;
                }
                else
                {
                    host = endpoint;
                }
            }
            RimCoopSession.StartClient(host, port);
        }
    }

    public override string SettingsCategory() =>
        LanguageDatabase.activeLanguage != null && "RimCoop_SettingsCategory".CanTranslate()
            ? "RimCoop_SettingsCategory".Translate().ToString()
            : "RimCoop";

    public override void WriteSettings()
    {
        Settings.PlayerName = (Settings.PlayerName ?? string.Empty).Trim();
        Settings.AgentAuthToken = (Settings.AgentAuthToken ?? string.Empty).Trim();
        _playerNameBuffer = null;
        _agentPortBuffer = null;
        _lastAgentPortValue = -1;
        ApplyUiSettings(Settings);
        SyncPolicyFromSettings(Settings);
        base.WriteSettings();
    }

    public override void DoSettingsWindowContents(Rect inRect)
    {
        var viewRect = new Rect(0f, 0f, inRect.width - 20f, Mathf.Max(inRect.height - 4f, _lastSettingsContentHeight));

        Widgets.BeginScrollView(inRect, ref _settingsScrollPos, viewRect);
        var list = new Listing_Standard();
        list.Begin(viewRect);

        // 1. Player & Multiplayer Session Controls
        Text.Font = GameFont.Medium;
        list.Label("RimCoop_SettingsSectionGeneral".Translate());
        Text.Font = GameFont.Small;
        list.GapLine(6f);

        _playerNameBuffer ??= string.IsNullOrWhiteSpace(Settings.PlayerName)
            ? RimCoopSession.LocalPlayerName
            : Settings.PlayerName;
        string editedName = list.TextEntryLabeled("RimCoop_PlayerName".Translate(), _playerNameBuffer);
        if (!string.Equals(editedName, _playerNameBuffer, StringComparison.Ordinal))
        {
            _playerNameBuffer = editedName;
            Settings.PlayerName = editedName;
            RimCoopSession.ClearLocalPlayerNameOverride();
            Sync.CoopPresenceManager.NotifyLocalPlayerNameChanged();
        }
        list.Gap(4f);
        var btnRow = list.GetRect(30f);
        float halfW = (btnRow.width - 8f) * 0.5f;
        if (Widgets.ButtonText(new Rect(btnRow.x, btnRow.y, halfW, 30f), "RimCoop_Multiplayer".Translate()))
            Dialog_Multiplayer.Open();
        if (Widgets.ButtonText(new Rect(btnRow.x + halfW + 8f, btnRow.y, halfW, 30f), "RimCoop_OpenRoomPanelBtn".Translate()))
            RimCoopTabOverlay.OpenRoomPanel(forceEvenIfInactive: true);
        list.Gap(4f);
        list.CheckboxLabeled("RimCoop_AutoPauseDuringSync".Translate(), ref Settings.AutoPauseHostDuringSync, "RimCoop_AutoPauseDuringSyncTip".Translate());

        list.Gap(10f);

        // 2. Configurable In-Game Panels & HUD Toggles
        Text.Font = GameFont.Medium;
        list.Label("RimCoop_SettingsSectionInGameUi".Translate());
        Text.Font = GameFont.Small;
        list.GapLine(6f);

        list.CheckboxLabeled("RimCoop_ToggleStatusHud".Translate(), ref Settings.ShowStatusHud, "RimCoop_ToggleStatusHudTip".Translate());
        list.CheckboxLabeled("RimCoop_ToggleAlertBanners".Translate(), ref Settings.ShowAlertBanners, "RimCoop_ToggleAlertBannersTip".Translate());
        list.CheckboxLabeled("RimCoop_TogglePlayerListPanel".Translate(), ref Settings.ShowPlayerListPanel, "RimCoop_TogglePlayerListPanelTip".Translate());
        if (Settings.ShowPlayerListPanel)
        {
            list.CheckboxLabeled("RimCoop_ToggleRoomPanelMini".Translate(), ref Settings.RoomPanelMiniMode, "RimCoop_ToggleRoomPanelMiniTip".Translate());
        }
        list.CheckboxLabeled("RimCoop_ToggleChatOverlay".Translate(), ref Settings.EnableChatOverlay, "RimCoop_ToggleChatOverlayTip".Translate());
        if (Settings.EnableChatOverlay)
        {
            list.CheckboxLabeled("RimCoop_ToggleChatAutoPop".Translate(), ref Settings.AutoPopChatOnMessage, "RimCoop_ToggleChatAutoPopTip".Translate());
        }
        list.CheckboxLabeled("RimCoop_ToggleMapPing".Translate(), ref Settings.EnableMapPing, "RimCoop_ToggleMapPingTip".Translate());
        list.CheckboxLabeled("RimCoop_ToggleRemoteCursors".Translate(), ref Settings.ShowRemoteCursors, "RimCoop_ToggleRemoteCursorsTip".Translate());
        list.CheckboxLabeled("RimCoop_ToggleRemoteSelections".Translate(), ref Settings.ShowRemoteSelections, "RimCoop_ToggleRemoteSelectionsTip".Translate());
        list.CheckboxLabeled("RimCoop_ToggleVirtualCursor".Translate(), ref Settings.ShowVirtualCursor, "RimCoop_ToggleVirtualCursorTip".Translate());
        list.CheckboxLabeled("RimCoop_TogglePlaySettingsIcon".Translate(), ref Settings.ShowPlaySettingsToggle, "RimCoop_TogglePlaySettingsIconTip".Translate());
        list.CheckboxLabeled("RimCoop_ToggleConflictToast".Translate(), ref Settings.ShowConflictToast, "RimCoop_ToggleConflictToastTip".Translate());
        list.CheckboxLabeled("RimCoop_ToggleCompanionEntry".Translate(), ref Settings.ShowCompanionConsoleButton, "RimCoop_ToggleCompanionEntryTip".Translate());
        list.CheckboxLabeled("RimCoop_ToggleActionPrediction".Translate(), ref Settings.EnableActionPrediction, "RimCoop_ToggleActionPredictionTip".Translate());
        list.CheckboxLabeled("RimCoop_ToggleFaultIsolation".Translate(), ref Settings.EnableFeatureFaultIsolation, "RimCoop_ToggleFaultIsolationTip".Translate());
        if (Prefs.DevMode)
        {
            list.CheckboxLabeled("RimCoop_ShowOverlay".Translate(), ref Settings.ShowOverlay);
        }

        ApplyUiSettings(Settings);

        list.Gap(4f);
        var resetRow = list.GetRect(28f);
        if (Widgets.ButtonText(new Rect(resetRow.x, resetRow.y, halfW, 28f), "RimCoop_ResetHudPosBtn".Translate()))
        {
            Settings.StatusHudOffsetX = -1f;
            Settings.StatusHudOffsetY = -1f;
        }
        if (Widgets.ButtonText(new Rect(resetRow.x + halfW + 8f, resetRow.y, halfW, 28f), "RimCoop_ResetUiTogglesBtn".Translate()))
        {
            Settings.ResetUiTogglesToDefault();
            ApplyUiSettings(Settings);
        }

        list.Gap(10f);

        // 3. Local AI Companion Service & Policy Console
        Text.Font = GameFont.Medium;
        list.Label("RimCoop_SettingsSectionCompanion".Translate());
        Text.Font = GameFont.Small;
        list.GapLine(6f);

        bool prevAgentEnabled = Settings.EnableAgentApi;
        int prevAgentPort = Settings.AgentPort;
        string prevMode = Settings.AgentCompanionMode;
        list.CheckboxLabeled("RimCoop_EnableCompanionApi".Translate(), ref Settings.EnableAgentApi);
        if (Settings.EnableAgentApi)
        {
            if (_agentPortBuffer == null || _lastAgentPortValue != Settings.AgentPort)
            {
                _agentPortBuffer = Settings.AgentPort.ToString();
                _lastAgentPortValue = Settings.AgentPort;
            }
            string editedPort = list.TextEntryLabeled("RimCoop_CompanionPort".Translate(), _agentPortBuffer);
            if (!string.Equals(editedPort, _agentPortBuffer, StringComparison.Ordinal))
            {
                _agentPortBuffer = editedPort;
                if (int.TryParse(editedPort.Trim(), out int parsedPort) && parsedPort >= 1024 && parsedPort <= 65535)
                {
                    Settings.AgentPort = parsedPort;
                    _lastAgentPortValue = parsedPort;
                }
            }
            bool advisorMode = string.Equals(Settings.AgentCompanionMode, "spectator_advisor", StringComparison.OrdinalIgnoreCase);
            string modeLabel = advisorMode
                ? "RimCoop_CompanionModeAdvisor".Translate()
                : "RimCoop_CompanionModeCoop".Translate();
            if (list.ButtonTextLabeled("RimCoop_CompanionMode".Translate(), modeLabel))
                Settings.AgentCompanionMode = advisorMode ? "coop_player" : "spectator_advisor";
        }
        if (prevAgentEnabled != Settings.EnableAgentApi ||
            prevAgentPort != Settings.AgentPort ||
            !string.Equals(prevMode, Settings.AgentCompanionMode, StringComparison.Ordinal))
        {
            SyncPolicyFromSettings(Settings);
            Agent.RimCoopAgentServer.ApplySettings();
        }
        list.Gap(4f);
        if (list.ButtonText("RimCoop_OpenCompanionConsoleBtn".Translate()))
            Window_RimCoopCompanion.Open();

        float measured = list.CurHeight + 16f;
        if (measured > 64f && (Event.current == null || Event.current.type == EventType.Layout))
            _lastSettingsContentHeight = measured;

        list.End();
        Widgets.EndScrollView();
    }
}
