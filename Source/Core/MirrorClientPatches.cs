using HarmonyLib;
using RimStream.Commands;
using RimStream.Mirror;
using RimStream.Sync;
using RimStream.UI;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimStream.Core;

/// <summary>
/// Applies Harmony patches that lock down local simulation side effects ONLY on a genuinely loaded
/// Mirror Client Game instance (never affecting single-player or dialing-in games), while preserving
/// native RimWorld 1.7 rendering, camera, and UIRoot_Play.
/// </summary>
public static class MirrorClientPatches
{
    internal const int MaxConsecutiveMirrorUpdateFaults = 3;

    private static readonly Dictionary<Type, int> MirrorUpdateFaultCounts = new();
    private static readonly HashSet<Type> FaultedMirrorUpdateTypes = new();
    private static int _mirrorModComponentUpdateDepth;

    /// <summary>
    /// True while a non-core Mod's GameComponent/MapComponent/WorldComponent Update() is executing
    /// on a Mirror Client (PLAY-06). Used by side-effect guards to locally suppress accidental
    /// world mutations without forwarding duplicates to the authoritative Host.
    /// </summary>
    public static bool IsRunningMirrorModComponentUpdate => _mirrorModComponentUpdateDepth > 0;

    public static void ApplyAll(Harmony harmony)
    {
        // 1. Block client-side game tick advancement (only when Current.Game is the bound mirror Game)
        PatchPrefix(harmony, typeof(TickManager), nameof(TickManager.TickManagerUpdate),
            nameof(BlockOnActiveMirrorGame_Prefix), Priority.First);
        PatchPrefix(harmony, typeof(TickManager), nameof(TickManager.DoSingleTick),
            nameof(BlockOnActiveMirrorGame_Prefix), Priority.First);

        // 2. Block client-side autosave side effects (AutosaverTick & StorytellerTick only run inside DoSingleTick, already blocked above)
        PatchPrefix(harmony, typeof(Autosaver), nameof(Autosaver.DoAutosave),
            nameof(BlockOnActiveMirrorGame_Prefix));

        // 3. PLAY-17: Block unilateral third-party GC / save-load hooks (e.g. Better GC LoadGameFromSaveFileNow Postfix)
        // from discarding Host-authoritative WorldPawns or Quests on Mirror Clients outside remote apply.
        var discardViaGc = AccessTools.DeclaredMethod(typeof(WorldPawns), nameof(WorldPawns.RemoveAndDiscardPawnViaGC), new[] { typeof(Pawn) });
        if (discardViaGc != null)
        {
            harmony.Patch(
                discardViaGc,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockOnMirrorUnlessRemote_Prefix)) { priority = Priority.First });
        }

        var questRemove = AccessTools.DeclaredMethod(typeof(QuestManager), nameof(QuestManager.Remove), new[] { typeof(Quest) });
        if (questRemove != null)
        {
            harmony.Patch(
                questRemove,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockOnMirrorUnlessRemote_Prefix)) { priority = Priority.First });
        }

        // 4. Selectively run non-core Mod GameComponent/MapComponent/WorldComponent Update()
        // on ready Mirror Clients (PLAY-06) so Mod HUDs, hotkeys, and visual overlays remain active
        // while keeping vanilla core simulation updates blocked and isolating faulted Mod components.
        PatchPrefix(harmony, typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentUpdate),
            nameof(GameComponentUtility_GameComponentUpdate_Prefix));
        PatchPrefix(harmony, typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentUpdate),
            nameof(MapComponentUtility_MapComponentUpdate_Prefix));
        PatchPrefix(harmony, typeof(WorldComponentUtility), nameof(WorldComponentUtility.WorldComponentUpdate),
            nameof(WorldComponentUtility_WorldComponentUpdate_Prefix));

        // 5. Redirect GenFilePaths.FilePathForSavedGame for isolated mirror snapshot temp loading
        var filePathForSavedGame = AccessTools.Method(typeof(GenFilePaths), nameof(GenFilePaths.FilePathForSavedGame), new[] { typeof(string) });
        if (filePathForSavedGame != null)
        {
            harmony.Patch(
                filePathForSavedGame,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(GenFilePaths_FilePathForSavedGame_Prefix)));
        }

        // 6. Prevent permadeath save-name mutation on mirror snapshot load
        PatchPrefix(harmony, typeof(PermadeathModeUtility), nameof(PermadeathModeUtility.CheckUpdatePermadeathModeUniqueNameOnGameLoad),
            nameof(BlockDuringMirrorLoad_Prefix));

        // Also cover the vanilla permadeath Save and Quit path and manual save menu.
        harmony.Patch(AccessTools.PropertyGetter(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SavingIsTemporarilyDisabled)),
            prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(SavingDisabled_Prefix)));

        // 7. Bind mirror identity to the loaded Game, prune degraded nulls, and clean up temp file in 1 unified Game.FinalizeInit patch
        var finalizeInit = AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit));
        if (finalizeInit != null)
        {
            harmony.Patch(
                finalizeInit,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(Game_FinalizeInit_Prefix)),
                postfix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(Game_FinalizeInit_Postfix)));
        }

        // 8. Pump network & snapshot transfer once per frame at the top of Root.Update,
        // and hook Root.OnGUI once (replacing separate UIRoot_Entry + UIRoot_Play patches).
        var rootUpdate = AccessTools.Method(typeof(Root), nameof(Root.Update));
        if (rootUpdate != null)
        {
            harmony.Patch(
                rootUpdate,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(Root_Update_Prefix)));
        }

        var rootOnGui = AccessTools.DeclaredMethod(typeof(Root), nameof(Root.OnGUI));
        if (rootOnGui != null)
        {
            harmony.Patch(
                rootOnGui,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(Root_OnGUI_Prefix)),
                postfix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(Root_OnGUI_Postfix)));
        }

        // 9. PLAY-09: Suppress local gameplay side effects while driving non-core Mod visual
        // render-node ThingComp.CompTick() on Mirror Clients (damage, destruction, filth, jobs).
        ApplyVisualCompTickSideEffectGuards(harmony);

        // 10. Wire M2 mirror bootstrap, tolerant asymmetric Scribe guards, M3 sync, & M4 UI/command bridge
        MirrorWorldBootstrap.Initialize();
        TolerantMirrorScribePatches.ApplyAll(harmony);
        MirrorSyncPatches.ApplyAll(harmony);
        CommandSessionBridge.Initialize();
        MirrorCommandPatches.ApplyAll(harmony);
    }

    private static void PatchPrefix(Harmony harmony, Type targetType, string methodName, string prefixName, int priority = Priority.Normal)
    {
        var method = AccessTools.Method(targetType, methodName);
        if (method != null)
        {
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(MirrorClientPatches), prefixName) { priority = priority });
        }
    }

    internal static bool ShouldRunMirrorComponentUpdate(Type? compType)
    {
        if (compType == null) return false;
        if (FaultedMirrorUpdateTypes.Contains(compType)) return false;
        return ThingScribeSerializer.IsNonCoreModType(compType);
    }

    internal static bool IsMirrorComponentUpdateFaulted(Type compType)
    {
        return FaultedMirrorUpdateTypes.Contains(compType);
    }

    internal static void RunWithinMirrorModComponentScope(Action action)
    {
        _mirrorModComponentUpdateDepth++;
        try
        {
            action();
        }
        finally
        {
            _mirrorModComponentUpdateDepth--;
        }
    }

    private static void ApplyVisualCompTickSideEffectGuards(Harmony harmony)
    {
        var takeDamage = AccessTools.Method(typeof(Thing), nameof(Thing.TakeDamage), new[] { typeof(DamageInfo) });
        if (takeDamage != null)
        {
            harmony.Patch(
                takeDamage,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockTakeDamageDuringVisualCompTick_Prefix)) { priority = Priority.First });
        }

        var destroy = AccessTools.Method(typeof(Thing), nameof(Thing.Destroy), new[] { typeof(DestroyMode) });
        if (destroy != null)
        {
            harmony.Patch(
                destroy,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockSideEffectDuringVisualCompTick_Prefix)) { priority = Priority.First });
        }

        var kill = AccessTools.Method(typeof(Thing), nameof(Thing.Kill), new[] { typeof(DamageInfo?), typeof(Hediff) });
        if (kill != null)
        {
            harmony.Patch(
                kill,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockSideEffectDuringVisualCompTick_Prefix)) { priority = Priority.First });
        }

        // Single private core FilthMaker.TryMakeFilth sink (all 5 public overloads route here: 5 -> 1 patch)
        var coreTryMakeFilth = AccessTools.DeclaredMethod(
            typeof(FilthMaker),
            nameof(FilthMaker.TryMakeFilth),
            new[]
            {
                typeof(IntVec3),
                typeof(Map),
                typeof(ThingDef),
                typeof(IEnumerable<string>),
                typeof(bool),
                typeof(Filth).MakeByRefType(),
                typeof(FilthSourceFlags)
            });
        if (coreTryMakeFilth != null)
        {
            harmony.Patch(
                coreTryMakeFilth,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockFilthWithOutDuringVisualCompTick_Prefix)) { priority = Priority.First });
        }

        foreach (var method in typeof(Pawn_JobTracker).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (method.Name != nameof(Pawn_JobTracker.StartJob) && method.Name != nameof(Pawn_JobTracker.EndCurrentJob))
                continue;

            harmony.Patch(
                method,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockJobMutationOnMirror_Prefix)) { priority = Priority.First });
        }
    }

    internal static bool ShouldBlockMirrorJobMutation(
        bool isRunningVisualCompTick,
        bool isMirrorLoading,
        bool isCurrentGameMirror,
        bool isApplyingRemote)
    {
        _ = isApplyingRemote;
        return isRunningVisualCompTick || isMirrorLoading || isCurrentGameMirror;
    }

    private static bool BlockJobMutationOnMirror_Prefix()
    {
        return !ShouldBlockMirrorJobMutation(
            ClientAnimationDriver.IsRunningMirrorVisualCompTick,
            MirrorWorldBootstrap.IsMirrorWorldLoading,
            MirrorWorldBootstrap.IsCurrentGameMirror,
            MirrorSyncRuntime.IsApplyingRemote);
    }

    private static bool BlockSideEffectDuringVisualCompTick_Prefix()
    {
        return !ClientAnimationDriver.IsRunningMirrorVisualCompTick;
    }

    private static bool BlockTakeDamageDuringVisualCompTick_Prefix(ref DamageWorker.DamageResult __result)
    {
        if (!ClientAnimationDriver.IsRunningMirrorVisualCompTick)
            return true;

        __result = new DamageWorker.DamageResult();
        return false;
    }

    private static bool BlockFilthWithOutDuringVisualCompTick_Prefix(ref bool __result, out Filth? outFilth)
    {
        outFilth = null;
        if (!ClientAnimationDriver.IsRunningMirrorVisualCompTick)
            return true;

        __result = false;
        return false;
    }

    internal static bool ShouldBlockMirrorMutationUnlessRemote(
        bool isMirrorLoading,
        bool isCurrentGameMirror,
        bool isApplyingRemote)
    {
        return (isMirrorLoading || isCurrentGameMirror) && !isApplyingRemote;
    }

    private static bool BlockOnMirrorUnlessRemote_Prefix()
    {
        return !ShouldBlockMirrorMutationUnlessRemote(
            MirrorWorldBootstrap.IsMirrorWorldLoading,
            MirrorWorldBootstrap.IsCurrentGameMirror,
            MirrorSyncRuntime.IsApplyingRemote);
    }

    internal static void ResetMirrorModUpdateFaults()
    {
        MirrorUpdateFaultCounts.Clear();
        FaultedMirrorUpdateTypes.Clear();
    }

    internal static bool RunMirrorModComponentUpdateSafely(Type compType, Action updateAction)
    {
        return RunMirrorModComponentUpdateSafely(compType, updateAction, static a => a());
    }

    internal static bool RunMirrorModComponentUpdateSafely<TTarget>(
        Type compType,
        TTarget target,
        Action<TTarget> staticInvoker)
    {
        if (!ShouldRunMirrorComponentUpdate(compType))
            return false;

        _mirrorModComponentUpdateDepth++;
        try
        {
            staticInvoker(target);
            MirrorUpdateFaultCounts.Remove(compType);
            return true;
        }
        catch (Exception ex)
        {
            MirrorUpdateFaultCounts.TryGetValue(compType, out int count);
            count++;
            MirrorUpdateFaultCounts[compType] = count;
            if (count >= MaxConsecutiveMirrorUpdateFaults)
            {
                FaultedMirrorUpdateTypes.Add(compType);
                Log.Warning($"[RimStream.Mirror] Disabled Mirror Client component update for '{compType.FullName}' after {count} consecutive faults: {ex.GetType().Name}: {ex.Message}");
            }
            return false;
        }
        finally
        {
            _mirrorModComponentUpdateDepth--;
        }
    }

    private static bool GameComponentUtility_GameComponentUpdate_Prefix()
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady)
            return false;

        var components = Current.Game?.components;
        if (components != null)
        {
            for (int i = 0; i < components.Count; i++)
            {
                var comp = components[i];
                if (comp == null) continue;
                var compType = comp.GetType();
                if (!ShouldRunMirrorComponentUpdate(compType)) continue;
                RunMirrorModComponentUpdateSafely(compType, comp, static c => c.GameComponentUpdate());
            }
        }
        return false;
    }

    private static bool MapComponentUtility_MapComponentUpdate_Prefix(Map map)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || map == null)
            return false;

        var components = map.components;
        if (components != null)
        {
            for (int i = 0; i < components.Count; i++)
            {
                var comp = components[i];
                if (comp == null) continue;
                var compType = comp.GetType();
                if (!ShouldRunMirrorComponentUpdate(compType)) continue;
                RunMirrorModComponentUpdateSafely(compType, comp, static c => c.MapComponentUpdate());
            }
        }
        return false;
    }

    private static bool WorldComponentUtility_WorldComponentUpdate_Prefix()
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady)
            return false;

        var components = Find.World?.components;
        if (components != null)
        {
            for (int i = 0; i < components.Count; i++)
            {
                var comp = components[i];
                if (comp == null) continue;
                var compType = comp.GetType();
                if (!ShouldRunMirrorComponentUpdate(compType)) continue;
                RunMirrorModComponentUpdateSafely(compType, comp, static c => c.WorldComponentUpdate());
            }
        }
        return false;
    }

    private static bool BlockOnActiveMirrorGame_Prefix()
    {
        return !MirrorWorldBootstrap.IsCurrentGameMirror;
    }

    private static bool BlockDuringMirrorLoad_Prefix()
    {
        return !MirrorWorldBootstrap.IsMirrorWorldLoading && !MirrorWorldBootstrap.IsCurrentGameMirror;
    }

    private static bool SavingDisabled_Prefix(ref bool __result)
    {
        if (BlockDuringMirrorLoad_Prefix()) return true;
        __result = true;
        return false;
    }

    private static bool GenFilePaths_FilePathForSavedGame_Prefix(string gameName, ref string __result)
    {
        if (MirrorWorldBootstrap.TryResolvePendingSnapshotPath(gameName, out string resolvedPath))
        {
            __result = resolvedPath;
            return false;
        }
        return true;
    }

    private static void Game_FinalizeInit_Prefix(Game __instance)
    {
        TolerantMirrorScribePatches.OnBeforeGameFinalizeInit(__instance);
    }

    private static void Game_FinalizeInit_Postfix(Game __instance)
    {
        ResetMirrorModUpdateFaults();
        ClientAnimationDriver.Reset();
        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        if (MirrorWorldBootstrap.IsMirrorWorldLoading)
        {
            MirrorWorldBootstrap.NotifyMirrorLoadFinished(__instance);
        }
        else if (!MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            // A normal single-player load finished: ensure no stale mirror binding remains.
            MirrorWorldBootstrap.ClearMirrorGameBinding();
        }
    }

    private static void Root_Update_Prefix()
    {
        RimStreamMod.TryAutoStartFromCommandLine();
        RimStreamSession.TickNetwork();
        RitualAndLaunchSync.ClampMirrorShipCountdown(MirrorWorldBootstrap.IsCurrentGameMirror, Screen_Credits.creditsShowing);
        ClientAnimationDriver.UpdateOnMainThread(UnityEngine.Time.unscaledDeltaTime);
        MirrorWorldBootstrap.Tick();
    }

    private static void Root_OnGUI_Prefix(Root __instance)
    {
        if (__instance == null || __instance.uiRoot == null || LongEventHandler.ShouldWaitForEvent)
            return;
        TolerantMirrorScribePatches.NormalizeFactionRandomKeys();
        Verse.UI.ApplyUIScale();
        RimStreamTabOverlay.ConsumeTabKeyIfActive();
    }

    private static void Root_OnGUI_Postfix(Root __instance)
    {
        if (__instance == null || __instance.uiRoot == null || LongEventHandler.ShouldWaitForEvent)
            return;
        RimStreamOverlay.OnGUI();
        RimStreamTabOverlay.OnGUI();
    }
}
