using RimBridgeServer.Sdk;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimUiAutomation.BridgeTools;

/// <summary>
/// General-purpose RimWorld 1.7 real-player UI automation bridge tools (rimui/*)
/// for GABS / RimBridgeServer. Covers WindowStack management, Dialog_Slider,
/// Dialog_Rename/NamePawn, Gizmo_Slider, right-click gizmo menus, Targeter/WorldTargeter,
/// ThingFilterUI, BillStack, ITab ThingComps, MainTabs (Work/Schedule/Policy/Animals/Research),
/// Transferable/Ritual dialogs, high-frequency anti-flicker time-series sampling, and Verse.Log errors.
/// </summary>
public sealed partial class RimUiTools
{
    private sealed class GuiActionDriverWindow : Window
    {
        private readonly Func<object> _action;
        private readonly TaskCompletionSource<object> _tcs;
        private bool _ran;

        public GuiActionDriverWindow(Func<object> action, TaskCompletionSource<object> tcs)
        {
            _action = action;
            _tcs = tcs;
            layer = WindowLayer.Super;
            doWindowBackground = false;
            drawShadow = false;
            focusWhenOpened = false;
            preventCameraMotion = false;
            closeOnAccept = false;
            closeOnCancel = false;
            absorbInputAroundWindow = false;
            silenceAmbientSound = true;
        }

        public override Vector2 InitialSize => new(360f, 420f);
        protected override float Margin => 0f;

        protected override void SetInitialSizeAndPosition()
        {
            // Keep inside (0,0,Screen.width,Screen.height) so GUI culling mods (GUIPerformancePatch) never skip DoWindowContents.
            windowRect = new Rect(1f, 1f, 2f, 2f);
        }

        public override void DoWindowContents(Rect inRect)
        {
            if (_ran) return;
            _ran = true;

            var ev = Event.current;
            var prevType = ev?.type ?? EventType.Repaint;
            try
            {
                if (ev != null) ev.type = EventType.MouseUp;
                object result = _action();
                _tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
            finally
            {
                if (ev != null) ev.type = prevType;
                Find.WindowStack?.TryRemove(this, doCloseSound: false);
            }
        }
    }

    private static async Task<object> RunOnGuiFrameAsync(
        IRimBridgeContext ctx,
        Func<object> guiAction,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        await ctx.MainThread.InvokeAsync<object>(() =>
        {
            var ws = Find.WindowStack;
            if (ws == null)
            {
                tcs.TrySetResult(new { ok = false, error = "Find.WindowStack is null." });
                return true;
            }
            ws.Add(new GuiActionDriverWindow(guiAction, tcs));
            return true;
        }, cancellationToken).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
        using var reg = timeoutCts.Token.Register(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                tcs.TrySetCanceled(cancellationToken);
            else
                tcs.TrySetResult(new { ok = false, error = "Timed out waiting 6s for OnGUI frame in GuiActionDriverWindow." });
        });
        return await tcs.Task.ConfigureAwait(false);
    }

    private static Map? ResolveMap(int mapId = -1)
    {
        if (mapId < 0) return Find.CurrentMap;
        var maps = Find.Maps;
        if (maps == null) return null;
        for (int i = 0; i < maps.Count; i++)
        {
            if (maps[i].uniqueID == mapId) return maps[i];
        }
        return null;
    }

    private static Thing? FindThingOnMap(Map? map, int thingId)
    {
        if (map == null || thingId < 0) return null;
        var all = map.listerThings?.AllThings;
        if (all != null)
        {
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] != null && all[i].thingIDNumber == thingId)
                    return all[i];
            }
        }
        var pawns = map.mapPawns?.AllPawnsSpawned;
        if (pawns != null)
        {
            for (int i = 0; i < pawns.Count; i++)
            {
                if (pawns[i] != null && pawns[i].thingIDNumber == thingId)
                    return pawns[i];
            }
        }
        return null;
    }

    private static Pawn? ResolveColonistOrPawn(int pawnId)
    {
        var map = Find.CurrentMap;
        if (map != null && pawnId > 0)
        {
            var found = FindThingOnMap(map, pawnId) as Pawn;
            if (found != null) return found;
        }
        if (pawnId > 0 && Find.World?.worldPawns?.AllPawnsAliveOrDead is { } wPawns)
        {
            for (int i = 0; i < wPawns.Count; i++)
            {
                if (wPawns[i] != null && wPawns[i].thingIDNumber == pawnId)
                    return wPawns[i];
            }
        }
        return Find.Selector?.SingleSelectedThing as Pawn;
    }

    private static TWindow? FindOpenWindow<TWindow>() where TWindow : Window
    {
        var windows = Find.WindowStack?.Windows;
        if (windows == null) return null;
        for (int i = windows.Count - 1; i >= 0; i--)
        {
            if (windows[i] is TWindow match)
                return match;
        }
        return null;
    }

    private static MainTabWindow? OpenMainTab(string defName, Type fallbackType)
    {
        var mainTabs = Find.UIRoot is UIRoot_Play play ? play.mainButtonsRoot?.tabs : null;
        if (mainTabs == null) return null;

        var def = DefDatabase<MainButtonDef>.GetNamedSilentFail(defName);
        if (def != null)
        {
            if (mainTabs.OpenTab != def)
                mainTabs.SetCurrentTab(def, playSound: false);
            return def.TabWindow;
        }
        return FindOpenWindow<MainTabWindow>() is { } win && fallbackType.IsInstanceOfType(win) ? win : null;
    }

    private static bool IsInternalDriverWindow(Window w) => w is GuiActionDriverWindow;
}
