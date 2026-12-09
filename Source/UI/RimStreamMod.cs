using HarmonyLib;
using RimStream.Render;
using RimStream.Sync;
using UnityEngine;
using Verse;

namespace RimStream.UI;

public sealed class RimStreamSettings : ModSettings
{
    public int Port = 27480;
    public string HostAddress = "127.0.0.1";
    public int TargetStreamFps = 30;
    public int SimLatencyMs = 0;
    public bool ShowOverlay = true;

    public override void ExposeData()
    {
        Scribe_Values.Look(ref Port, "Port", 27480);
        Scribe_Values.Look(ref HostAddress, "HostAddress", "127.0.0.1");
        Scribe_Values.Look(ref TargetStreamFps, "TargetStreamFps", 30);
        Scribe_Values.Look(ref SimLatencyMs, "SimLatencyMs", 0);
        Scribe_Values.Look(ref ShowOverlay, "ShowOverlay", true);
    }
}

public static class RimStreamRuntime
{
    public static readonly HostCapturePipeline Host = new();
    public static readonly ClientReplayPipeline Client = new();

    public static void StopAll()
    {
        Host.Stop();
        Client.Disconnect();
    }

    public static void StartHost(int port)
    {
        Client.Disconnect();
        Host.Start(port, () => RimStreamMod.Settings.SimLatencyMs);
    }

    public static void StartClient(string host, int port)
    {
        Host.Stop();
        Client.Connect(host, port, () => RimStreamMod.Settings.SimLatencyMs);
    }
}

public sealed class RimStreamMod : Mod
{
    public static RimStreamSettings Settings { get; private set; } = new();

    public RimStreamMod(ModContentPack content) : base(content)
    {
        Settings = GetSettings<RimStreamSettings>();
        HostAssetRegistry.EnsureHooked();

        var harmony = new Harmony("sanguodxj.rimstream");
        MapRenderHooks.ApplyAll(harmony);

        TryAutoStartFromCommandLine();
        Log.Message("[RimStream] Initialized (Phase 1 Render Stream Prototype).");
    }

    private static void TryAutoStartFromCommandLine()
    {
        if (GenCommandLine.TryGetCommandLineArg("rimstream-host", out string portStr))
        {
            int port = int.TryParse(portStr, out int p) && p > 0 ? p : Settings.Port;
            RimStreamRuntime.StartHost(port);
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
            RimStreamRuntime.StartClient(host, port);
        }
    }

    public override string SettingsCategory() => "RimStream";

    public override void DoSettingsWindowContents(Rect inRect)
    {
        var list = new Listing_Standard();
        list.Begin(inRect);

        list.CheckboxLabeled("Show in-game HUD overlay", ref Settings.ShowOverlay);
        list.Gap(8f);

        Settings.HostAddress = list.TextEntryLabeled("Host IP / Address:", Settings.HostAddress);
        string portBuf = Settings.Port.ToString();
        list.TextFieldNumericLabeled("TCP Port:", ref Settings.Port, ref portBuf, 1024, 65535);

        list.Label($"Target Stream FPS: {Settings.TargetStreamFps}");
        Settings.TargetStreamFps = (int)list.Slider(Settings.TargetStreamFps, 5, 60);

        list.Label($"Simulated One-Way Latency (NetSim): {Settings.SimLatencyMs} ms");
        Settings.SimLatencyMs = (int)list.Slider(Settings.SimLatencyMs, 0, 250);

        list.Gap(12f);
        if (list.ButtonText("Start Host"))
        {
            RimStreamRuntime.StartHost(Settings.Port);
        }
        if (list.ButtonText("Connect as Client"))
        {
            RimStreamRuntime.StartClient(Settings.HostAddress, Settings.Port);
        }
        if (list.ButtonText("Stop RimStream"))
        {
            RimStreamRuntime.StopAll();
        }

        list.End();
    }
}
