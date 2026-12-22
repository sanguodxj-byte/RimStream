using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

internal static class FactionIsolationChecks
{
    private static int _allowed;

    // A last-priority prefix observes whether the production guard allowed the call,
    // then stops before the real game generates an ideology, leader or settlement.
    private static bool StopBeforeGeneration()
    {
        _allowed++;
        return false;
    }

    internal static void Run()
    {
        var harmony = new Harmony("rimcoop.test.faction-isolation");
        var target = AccessTools.DeclaredMethod(typeof(FactionGenerator),
            nameof(FactionGenerator.CreateFactionAndAddToManager), [typeof(PlanetLayer), typeof(FactionDef)]);
        var loading = AccessTools.Field(typeof(MirrorWorldBootstrap), "_isLoadingMirror");
        var bound = AccessTools.Field(typeof(MirrorWorldBootstrap), "_activeMirrorGame");
        var oldLoading = loading.GetValue(null);
        var oldBinding = bound.GetValue(null);
        var oldGame = Current.Game;
        var testGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        void Verify(bool allowed)
        {
            _allowed = 0;
            target.Invoke(null, [null, null]);
            if (_allowed != (allowed ? 1 : 0))
                throw new Exception($"Unexpected faction generation pass count {_allowed}, allowed={allowed}");
        }
        try
        {
            MirrorClientPatches.PatchFactionGeneration(harmony);
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(FactionIsolationChecks),
                nameof(StopBeforeGeneration)) { priority = Priority.Last });
            Current.Game = testGame;
            bound.SetValue(null, null);
            loading.SetValue(null, false);
            Verify(true);
            loading.SetValue(null, true);
            Verify(false);
            loading.SetValue(null, false);
            bound.SetValue(null, new System.WeakReference<Game>(testGame));
            Verify(false);
            MirrorSyncRuntime.RunAsRemoteApply(() => Verify(true));
            Verify(false);
            Current.Game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            Verify(true);
        }
        finally
        {
            Current.Game = oldGame;
            loading.SetValue(null, oldLoading);
            bound.SetValue(null, oldBinding);
            harmony.UnpatchAll(harmony.Id);
        }
    }
}
