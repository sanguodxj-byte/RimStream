using System.Reflection;
using HarmonyLib;
using RimStream.Sync;
using RimStream.UI;
using RimWorldWaylith.Rendering;
using Verse;
using Waylith.Graphics;
using Waylith.Rendering;

namespace RimStream.Render;

public static class MapRenderHooks
{
    private static readonly FieldInfo? MapFeatureIsActiveField =
        AccessTools.Field(typeof(MapRenderFeature), "isActive");

    private static readonly FieldInfo? MapFeatureDeviceField =
        AccessTools.Field(typeof(MapRenderFeature), "graphicsDevice");

    public static void ApplyAll(Harmony harmony)
    {
        // 1. Track every Material bound by MaterialBindingCache so Host can resolve PersistentDrawCallSource items
        var cacheType = AccessTools.TypeByName("Waylith.Rendering.MaterialBindingCache");
        var tryGetOrCreate = cacheType != null ? AccessTools.Method(cacheType, "TryGetOrCreate") : null;
        if (tryGetOrCreate != null)
        {
            harmony.Patch(
                tryGetOrCreate,
                postfix: new HarmonyMethod(typeof(MapRenderHooks), nameof(MaterialBindingCache_TryGetOrCreate_Postfix)));
        }
        else
        {
            Log.Warning("[RimStream] Could not locate MaterialBindingCache.TryGetOrCreate.");
        }

        // 2. Capture raw MeshDrawSubmissionSnapshot on Host
        var captureFlushed = AccessTools.Method(typeof(MeshDrawSubmission), nameof(MeshDrawSubmission.CaptureFlushedSnapshot));
        if (captureFlushed != null)
        {
            harmony.Patch(
                captureFlushed,
                postfix: new HarmonyMethod(typeof(MapRenderHooks), nameof(MeshDrawSubmission_CaptureFlushedSnapshot_Postfix)));
        }

        // 3. Intercept MapRenderFeature.CaptureFrame for both Client Replay (Prefix) and Host Capture (Postfix)
        var mapCaptureFrame = AccessTools.Method(typeof(MapRenderFeature), nameof(MapRenderFeature.CaptureFrame));
        if (mapCaptureFrame != null)
        {
            harmony.Patch(
                mapCaptureFrame,
                prefix: new HarmonyMethod(typeof(MapRenderHooks), nameof(MapRenderFeature_CaptureFrame_Prefix)),
                postfix: new HarmonyMethod(typeof(MapRenderHooks), nameof(MapRenderFeature_CaptureFrame_Postfix)));
        }

        // 4. Hide Main Menu wallpaper when Client Replay has a live streamed frame
        var bgOnGui = AccessTools.Method(typeof(RimWorld.UI_BackgroundMain), nameof(RimWorld.UI_BackgroundMain.BackgroundOnGUI));
        if (bgOnGui != null)
        {
            harmony.Patch(
                bgOnGui,
                prefix: new HarmonyMethod(typeof(MapRenderHooks), nameof(UI_BackgroundMain_BackgroundOnGUI_Prefix)));
        }

        // 5. Render compact RimStream HUD & local camera controls in both Entry and Play scenes
        var uiRootOnGui = AccessTools.Method(typeof(UIRoot), nameof(UIRoot.UIRootOnGUI));
        if (uiRootOnGui != null)
        {
            harmony.Patch(
                uiRootOnGui,
                postfix: new HarmonyMethod(typeof(MapRenderHooks), nameof(UIRoot_UIRootOnGUI_Postfix)));
        }
    }

    private static void MaterialBindingCache_TryGetOrCreate_Postfix(Material material)
    {
        HostAssetRegistry.TrackMaterial(material);
    }

    private static void MeshDrawSubmission_CaptureFlushedSnapshot_Postfix(MeshDrawSubmissionSnapshot __result)
    {
        RimStreamRuntime.Host.OnSubmissionSnapshotCaptured(__result);
    }

    private static bool MapRenderFeature_CaptureFrame_Prefix(
        MapRenderFeature __instance,
        in FrameTiming timing,
        ref object? __result)
    {
        var client = RimStreamRuntime.Client;
        if (!client.IsRunning) return true;

        var device = MapFeatureDeviceField?.GetValue(__instance) as GraphicsDevice;
        if (device == null) return true;

        var replayed = client.BuildReplayFrame(timing.FrameNumber, device);
        if (replayed == null)
        {
            MapFeatureIsActiveField?.SetValue(__instance, false);
            return true;
        }

        MapFeatureIsActiveField?.SetValue(__instance, true);
        __result = replayed;
        return false;
    }

    private static void MapRenderFeature_CaptureFrame_Postfix(object? __result)
    {
        if (__result is MeshDrawFrame meshFrame && RimStreamRuntime.Host.IsRunning)
        {
            RimStreamRuntime.Host.OnMapFrameCaptured(meshFrame, RimStreamMod.Settings.TargetStreamFps);
        }
    }

    private static bool UI_BackgroundMain_BackgroundOnGUI_Prefix()
    {
        var client = RimStreamRuntime.Client;
        if (client.IsRunning && client.HasFrame && client.HideMenuBackground)
        {
            return false;
        }
        return true;
    }

    private static void UIRoot_UIRootOnGUI_Postfix()
    {
        RimStreamOverlay.OnGUI();
    }
}
