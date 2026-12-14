using HarmonyLib;
using RimStream.Core;
using UnityEngine;
using Verse;

namespace RimStream.UI;

public sealed class RimStreamSettings : ModSettings
{
    public const int DefaultPort = 27480;
    public int Port = DefaultPort;
    public string HostAddress = "127.0.0.1";
    public bool LoopbackOnly = false;
    public bool AutoApproveJoin = true;
    public bool ShowOverlay = false;

    public override void ExposeData()
    {
        Scribe_Values.Look(ref Port, "Port", DefaultPort);
        Scribe_Values.Look(ref HostAddress, "HostAddress", "127.0.0.1");
        Scribe_Values.Look(ref LoopbackOnly, "LoopbackOnly", false);
        Scribe_Values.Look(ref AutoApproveJoin, "AutoApproveJoin", true);
        Scribe_Values.Look(ref ShowOverlay, "ShowOverlay", false);
    }
}

public sealed class RimStreamMod : Mod
{
    public static RimStreamSettings Settings { get; private set; } = new();

    public RimStreamMod(ModContentPack content) : base(content)
    {
        Settings = GetSettings<RimStreamSettings>();

        var harmony = new Harmony("sanguodxj.rimstream");
        MirrorClientPatches.ApplyAll(harmony);
        MainMenuMultiplayerPatch.Apply(harmony);

        // A large profile can take longer to load than the Hello deadline.
        // Open the socket only once Root.Update can also pump the handshake.
        _autoStartPending = GenCommandLine.TryGetCommandLineArg("rimstream-host", out _)
            || GenCommandLine.TryGetCommandLineArg("rimstream-client", out _);
        Log.Message("[RimStream] Initialized.");
    }

    private static bool _autoStartPending;

    internal static void TryAutoStartFromCommandLine()
    {
        if (!_autoStartPending || !PlayDataLoader.Loaded || !UnityData.IsInMainThread || LongEventHandler.AnyEventNowOrWaiting)
            return;
        _autoStartPending = false;
        if (RimStreamSession.Role != RimStreamRole.Off)
            return;
        if (GenCommandLine.TryGetCommandLineArg("rimstream-host", out string portStr))
        {
            int port = int.TryParse(portStr, out int p) && p > 0 ? p : Settings.Port;
            RimStreamSession.StartHost(port, Settings.LoopbackOnly);
            return;
        }

        if (GenCommandLine.TryGetCommandLineArg("rimstream-client", out string endpoint))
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
            RimStreamSession.StartClient(host, port);
        }
    }

    public override string SettingsCategory() => "RimStream";

    public override void DoSettingsWindowContents(Rect inRect)
    {
        var list = new Listing_Standard();
        list.Begin(inRect);
        if (list.ButtonText("RimStream_Multiplayer".Translate()))
            Dialog_Multiplayer.Open();
        if (Prefs.DevMode)
            list.CheckboxLabeled("RimStream_ShowOverlay".Translate(), ref Settings.ShowOverlay);
        list.End();
    }
}
