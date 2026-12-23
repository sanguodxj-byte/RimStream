using HarmonyLib;
using RimCoop.Commands;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Core;

/// <summary>
/// Single unified Harmony dispatcher for <see cref="WindowStack.Add"/> and <see cref="WindowStack.TryRemove"/>,
/// replacing duplicate per-feature and per-mod WindowStack / Window.PostClose patches.
/// </summary>
public static class WindowLifecycleHub
{
    private readonly record struct RegisteredHandler<TDelegate>(string Key, TDelegate Handler) where TDelegate : Delegate;

    private static readonly object Gate = new();
    private static readonly List<RegisteredHandler<Func<Window, bool>>> AddPrefixes = new();
    private static readonly List<RegisteredHandler<Action<Window>>> AddPostfixes = new();
    private static readonly List<RegisteredHandler<Action<Window, bool>>> RemovePostfixes = new();
    private static readonly List<RegisteredHandler<Func<Window, bool>>> RemovePrefixes = new();
    private static bool _patched;

    public static void EnsurePatched(Harmony harmony)
    {
        ArgumentNullException.ThrowIfNull(harmony);
        lock (Gate)
        {
            if (_patched && IsStillPatched())
                return;

            var winAdd = AccessTools.DeclaredMethod(typeof(WindowStack), nameof(WindowStack.Add), new[] { typeof(Window) });
            if (winAdd != null && !IsPatchedByHub(winAdd))
            {
                harmony.Patch(
                    winAdd,
                    prefix: new HarmonyMethod(typeof(WindowLifecycleHub), nameof(WindowStack_Add_Prefix)),
                    postfix: new HarmonyMethod(typeof(WindowLifecycleHub), nameof(WindowStack_Add_Postfix)));
            }

            var winRemove = AccessTools.DeclaredMethod(typeof(WindowStack), nameof(WindowStack.TryRemove), new[] { typeof(Window), typeof(bool) });
            if (winRemove != null && !IsPatchedByHub(winRemove))
            {
                harmony.Patch(
                    winRemove,
                    prefix: new HarmonyMethod(typeof(WindowLifecycleHub), nameof(WindowStack_TryRemove_Prefix)),
                    postfix: new HarmonyMethod(typeof(WindowLifecycleHub), nameof(WindowStack_TryRemove_Postfix)));
            }

            _patched = true;
        }
        MirrorInteractionGuard.EnsureWindowHookRegistered();
    }

    internal static void RegisterAddPrefix(string key, Func<Window, bool> handler)
    {
        RegisterUnique(AddPrefixes, key, handler);
    }

    internal static void RegisterAddPostfix(string key, Action<Window> handler)
    {
        RegisterUnique(AddPostfixes, key, handler);
    }

    internal static void RegisterRemovePostfix(string key, Action<Window, bool> handler)
    {
        RegisterUnique(RemovePostfixes, key, handler);
    }

    internal static void RegisterBeforeRemove(string key, Func<Window, bool> handler)
    {
        RegisterUnique(RemovePrefixes, key, handler);
    }

    private static void RegisterUnique<TDelegate>(List<RegisteredHandler<TDelegate>> list, string key, TDelegate handler)
        where TDelegate : Delegate
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(handler);
        lock (Gate)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].Key, key, StringComparison.Ordinal))
                    return;
            }
            list.Add(new RegisteredHandler<TDelegate>(key, handler));
        }
    }

    private static bool IsStillPatched()
    {
        var winAdd = AccessTools.DeclaredMethod(typeof(WindowStack), nameof(WindowStack.Add), new[] { typeof(Window) });
        return winAdd != null && IsPatchedByHub(winAdd);
    }

    private static bool IsPatchedByHub(System.Reflection.MethodBase method)
    {
        var info = Harmony.GetPatchInfo(method);
        if (info == null) return false;
        for (int i = 0; i < info.Postfixes.Count; i++)
        {
            if (info.Postfixes[i].PatchMethod.DeclaringType == typeof(WindowLifecycleHub))
                return true;
        }
        return false;
    }

    internal static bool IsActiveMultiplayerSession() =>
        Current.ProgramState == ProgramState.Playing &&
        ((RimCoopSession.IsHost && RimCoopSession.AuthenticatedPeerCount > 0) ||
         MirrorWorldBootstrap.IsCurrentGameMirror);

    internal static bool IsPreservedForcePauseWindow(Window? win, IList<Window>? openWindows = null)
    {
        if (win == null) return false;

        // 1. System / Esc / Save-Load / Settings / Dev / MainMenu / Credits / Page / Error dialogs
        if (win is MainTabWindow_Menu or Dialog_Options or Dialog_FileList or Dialog_ModSettings
                or Dialog_KeyBindings or Dialog_ResolutionConfirm or Page or Screen_Credits
                or LudeonTK.EditWindow or LudeonTK.Window_Dev or LudeonTK.Dialog_DebugOptionLister)
        {
            return true;
        }

        string typeName = win.GetType().Name;
        if (typeName.StartsWith("Dialog_Debug", StringComparison.Ordinal) ||
            typeName.Contains("MainMenu", StringComparison.Ordinal))
        {
            return true;
        }

        // System Quit / Load / Overwrite confirmation opened from Esc menu / Options / FileList
        if (win is Dialog_MessageBox && WorldEventSync.IsHostSystemMenuOpen(openWindows))
            return true;

        // 2. Strong-snapshot Trade & Transferable Loading windows
        if (win is Dialog_Trade or Dialog_FormCaravan or Dialog_SplitCaravan
                or Dialog_LoadTransporters or Dialog_EnterPortal ||
            ColonyStateSync.IsTradeSessionWindow(win))
        {
            return true;
        }

        return false;
    }

    internal static bool ShouldSuppressForcePauseInMultiplayer(
        Window? win,
        bool? activeMultiplayerOverride = null,
        IList<Window>? openWindows = null)
    {
        if (win == null) return false;
        bool inMp = activeMultiplayerOverride ?? IsActiveMultiplayerSession();
        if (!inMp) return false;
        return !IsPreservedForcePauseWindow(win, openWindows);
    }

    internal static bool ShouldBlockMirrorMainTabWhileWorldUnready(
        Window? win,
        bool? isMirrorGameOverride = null,
        bool? isMirrorLoadingOverride = null,
        bool? isMirrorReadyOverride = null,
        bool? hasCurrentMapOverride = null)
    {
        if (win is not MainTabWindow || win is MainTabWindow_Menu)
            return false;
        bool isMirror = isMirrorGameOverride ?? MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isLoading = isMirrorLoadingOverride ?? MirrorWorldBootstrap.IsMirrorWorldLoading;
        if (!isMirror && !isLoading)
            return false;
        bool isReady = isMirrorReadyOverride ?? MirrorWorldBootstrap.IsMirrorWorldReady;
        bool hasMap = hasCurrentMapOverride ?? (Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null);
        return isLoading || !isReady || !hasMap;
    }

    private static bool WindowStack_Add_Prefix(Window __0)
    {
        if (__0 == null) return false;
        if (ShouldBlockMirrorMainTabWhileWorldUnready(__0))
            return false;
        if (ShouldSuppressForcePauseInMultiplayer(__0))
            __0.forcePause = false;

        RegisteredHandler<Func<Window, bool>>[] snapshot;
        lock (Gate) snapshot = AddPrefixes.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            try
            {
                if (!snapshot[i].Handler(__0))
                    return false;
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "WindowLifecycleHub.AddPrefix." + snapshot[i].Key, ex);
            }
        }
        return true;
    }

    private static void WindowStack_Add_Postfix(Window __0, bool __runOriginal)
    {
        if (!__runOriginal || __0 == null) return;
        if (ShouldSuppressForcePauseInMultiplayer(__0))
            __0.forcePause = false;

        RegisteredHandler<Action<Window>>[] snapshot;
        lock (Gate) snapshot = AddPostfixes.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            try
            {
                snapshot[i].Handler(__0);
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "WindowLifecycleHub.AddPostfix." + snapshot[i].Key, ex);
            }
        }
    }

    private static bool WindowStack_TryRemove_Prefix(Window? window)
    {
        if (window == null) return true;
        RegisteredHandler<Func<Window, bool>>[] snapshot;
        lock (Gate) snapshot = RemovePrefixes.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            try
            {
                if (!snapshot[i].Handler(window)) return false;
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "WindowLifecycleHub.RemovePrefix." + snapshot[i].Key, ex);
            }
        }
        return true;
    }

    private static void WindowStack_TryRemove_Postfix(Window? window, bool __result)
    {
        if (window == null) return;
        RegisteredHandler<Action<Window, bool>>[] snapshot;
        lock (Gate) snapshot = RemovePostfixes.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            try
            {
                snapshot[i].Handler(window, __result);
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "WindowLifecycleHub.RemovePostfix." + snapshot[i].Key, ex);
            }
        }
    }
}
