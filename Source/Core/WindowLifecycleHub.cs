using HarmonyLib;
using Verse;

namespace RimStream.Core;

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
                    postfix: new HarmonyMethod(typeof(WindowLifecycleHub), nameof(WindowStack_TryRemove_Postfix)));
            }

            _patched = true;
        }
    }

    public static void RegisterAddPrefix(string key, Func<Window, bool> handler)
    {
        RegisterUnique(AddPrefixes, key, handler);
    }

    public static void RegisterAddPostfix(string key, Action<Window> handler)
    {
        RegisterUnique(AddPostfixes, key, handler);
    }

    public static void RegisterRemovePostfix(string key, Action<Window, bool> handler)
    {
        RegisterUnique(RemovePostfixes, key, handler);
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

    private static bool WindowStack_Add_Prefix(Window __0)
    {
        if (__0 == null) return false;
        RegisteredHandler<Func<Window, bool>>[] snapshot;
        lock (Gate) snapshot = AddPrefixes.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (!snapshot[i].Handler(__0))
                return false;
        }
        return true;
    }

    private static void WindowStack_Add_Postfix(Window __0)
    {
        if (__0 == null) return;
        RegisteredHandler<Action<Window>>[] snapshot;
        lock (Gate) snapshot = AddPostfixes.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].Handler(__0);
        }
    }

    private static void WindowStack_TryRemove_Postfix(Window? window, bool __result)
    {
        if (window == null) return;
        RegisteredHandler<Action<Window, bool>>[] snapshot;
        lock (Gate) snapshot = RemovePostfixes.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].Handler(window, __result);
        }
    }
}
