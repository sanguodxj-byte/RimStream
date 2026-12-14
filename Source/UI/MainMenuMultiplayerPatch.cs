using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimStream.UI;

/// <summary>
/// Injects a native "Multiplayer" ("多人联机") button into RimWorld's primary menu listing
/// (MainMenuDrawer.DoMainMenuControls -> OptionListingUtility.DrawOptionListing),
/// available on both the Entry main screen and the in-game pause menu.
/// </summary>
public static class MainMenuMultiplayerPatch
{
    private static bool _patched;
    private static int _menuControlsDepth;
    private static bool _insertedInCurrentDraw;

    public static void Apply(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        var doControls = AccessTools.Method(
            typeof(MainMenuDrawer),
            nameof(MainMenuDrawer.DoMainMenuControls),
            new[] { typeof(Rect), typeof(bool) });
        if (doControls != null)
        {
            harmony.Patch(
                doControls,
                prefix: new HarmonyMethod(typeof(MainMenuMultiplayerPatch), nameof(DoMainMenuControls_Prefix)),
                finalizer: new HarmonyMethod(typeof(MainMenuMultiplayerPatch), nameof(DoMainMenuControls_Finalizer)));
        }

        var drawListing = AccessTools.Method(
            typeof(OptionListingUtility),
            nameof(OptionListingUtility.DrawOptionListing),
            new[] { typeof(Rect), typeof(List<ListableOption>) });
        if (drawListing != null)
        {
            harmony.Patch(
                drawListing,
                prefix: new HarmonyMethod(typeof(MainMenuMultiplayerPatch), nameof(DrawOptionListing_Prefix)));
        }
    }

    private static void DoMainMenuControls_Prefix()
    {
        if (_menuControlsDepth == 0)
        {
            _insertedInCurrentDraw = false;
        }
        _menuControlsDepth++;
    }

    private static Exception? DoMainMenuControls_Finalizer(Exception? __exception)
    {
        if (_menuControlsDepth > 0)
        {
            _menuControlsDepth--;
        }
        if (_menuControlsDepth == 0)
        {
            _insertedInCurrentDraw = false;
        }
        return __exception;
    }

    private static void DrawOptionListing_Prefix(List<ListableOption>? optList)
    {
        if (_menuControlsDepth <= 0 || _insertedInCurrentDraw || optList == null)
            return;

        // Only inject once into the primary menu column (never the secondary web-link column).
        _insertedInCurrentDraw = true;

        string label = "RimStream_Multiplayer".Translate();
        for (int i = 0; i < optList.Count; i++)
        {
            if (optList[i]?.label == label)
                return;
        }

        var option = new ListableOption(label, Dialog_Multiplayer.Open);

        int insertIndex = FindInsertIndex(optList);
        optList.Insert(insertIndex, option);
    }

    private static int FindInsertIndex(List<ListableOption> optList)
    {
        string loadGame = "LoadGame".Translate();
        string newColony = "NewColony".Translate();
        string save = "Save".Translate();

        for (int i = 0; i < optList.Count; i++)
        {
            string? lbl = optList[i]?.label;
            if (lbl == loadGame) return i + 1;
        }
        for (int i = 0; i < optList.Count; i++)
        {
            string? lbl = optList[i]?.label;
            if (lbl == newColony || lbl == save) return i + 1;
        }
        return Math.Min(optList.Count, 2);
    }
}
