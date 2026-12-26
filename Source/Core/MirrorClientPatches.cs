using System.Collections.Concurrent;
using System.Diagnostics;
using HarmonyLib;
using LudeonTK;
using RimCoop.Commands;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimCoop.UI;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimCoop.Core;

/// <summary>
/// Applies Harmony patches that lock down local simulation side effects ONLY on a genuinely loaded
/// Mirror Client Game instance (never affecting single-player or dialing-in games), while preserving
/// native RimWorld 1.7 rendering, camera, and UIRoot_Play.
/// </summary>
public static class MirrorClientPatches
{
    internal const int MaxConsecutiveMirrorUpdateFaults = 3;
    internal const double SlowMirrorComponentThresholdMs = 50.0;
    private const long SlowMirrorComponentLogThrottleMs = 5000;
    private const long TooltipReconcileFallbackIntervalMs = 2000;
    private const long PassiveCurDriverIntervalMs = 300;

    private static readonly Dictionary<Type, int> MirrorUpdateFaultCounts = new();
    private static readonly HashSet<Type> FaultedMirrorUpdateTypes = new();
    private static readonly Dictionary<Type, int> MirrorOnGuiFaultCounts = new();
    private static readonly HashSet<Type> FaultedMirrorOnGuiTypes = new();
    private static readonly Dictionary<Type, long> LastSlowMirrorUpdateLogTicks = new();
    private static readonly Dictionary<Type, long> LastSlowMirrorOnGuiLogTicks = new();
    private static readonly ConcurrentDictionary<(Type, string), FeatureFaultKey> ComponentFaultKeyCache = new();
    private static long _cachedFaultKeyEpoch = long.MinValue;
    private static int _cachedFaultKeyRole;
    private static string _cachedFaultKeySessionId = string.Empty;
    private static long _lastTooltipReconcileMs;
    private static long _lastPassiveCurDriverMs;
    private static int _mirrorModComponentUpdateDepth;
    private static int _suppressMirrorSignalDepth;
    [ThreadStatic]
    private static bool _finalizeInitSuppressedSignals;

    /// <summary>
    /// True while a non-core Mod's GameComponent/MapComponent/WorldComponent Update() is executing
    /// on a Mirror Client (PLAY-06). Used by side-effect guards to locally suppress accidental
    /// world mutations without forwarding duplicates to the authoritative Host.
    /// </summary>
    public static bool IsRunningMirrorModComponentUpdate => _mirrorModComponentUpdateDepth > 0;

    internal static void BeginSuppressMirrorSignals() => _suppressMirrorSignalDepth++;

    internal static void EndSuppressMirrorSignals()
    {
        if (_suppressMirrorSignalDepth > 0)
            _suppressMirrorSignalDepth--;
    }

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

        // R621: Block unilateral Mirror Client QuestGen.Generate / QuestManager.Add / SendLetterQuestAvailable
        // so non-authoritative client mod UI buttons (e.g. SimpleWarrants.Warrant_Pawn.DoAcceptAction) never
        // move deep-saved pawns into Client WorldPawns or allocate client-only Quest_XX ghosts.
        var questAdd = AccessTools.DeclaredMethod(typeof(QuestManager), nameof(QuestManager.Add), new[] { typeof(Quest) });
        if (questAdd != null)
        {
            harmony.Patch(
                questAdd,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockOnMirrorUnlessRemote_Prefix)) { priority = Priority.First });
        }

        var questSendLetter = AccessTools.DeclaredMethod(
            typeof(QuestUtility),
            nameof(QuestUtility.SendLetterQuestAvailable),
            new[] { typeof(Quest), typeof(string) });
        if (questSendLetter != null)
        {
            harmony.Patch(
                questSendLetter,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockOnMirrorUnlessRemote_Prefix)) { priority = Priority.First });
        }

        var questGenGenerate = AccessTools.DeclaredMethod(
            typeof(RimWorld.QuestGen.QuestGen),
            nameof(RimWorld.QuestGen.QuestGen.Generate),
            new[] { typeof(QuestScriptDef), typeof(RimWorld.QuestGen.Slate) });
        if (questGenGenerate != null)
        {
            harmony.Patch(
                questGenGenerate,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockQuestGenerationOnMirror_Prefix)) { priority = Priority.First });
        }

        // Mirror Clients receive authoritative BattleLog entries via WorldReferenceBatch / snapshots;
        // block unilateral local BattleLog.Add calls (e.g. client melee animation mods) so Client's stale
        // UniqueIDsManager.nextBattleID never allocates a duplicate Battle_<id> that collides with Host.
        var battleLogAdd = AccessTools.DeclaredMethod(typeof(BattleLog), nameof(BattleLog.Add), new[] { typeof(LogEntry) });
        if (battleLogAdd != null)
        {
            harmony.Patch(
                battleLogAdd,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockOnMirrorUnlessRemote_Prefix)) { priority = Priority.First });
        }

        // R623: Block unilateral WorldObjectsHolder.Add / Remove / WorldObject.Destroy (preserving local RoutePlannerWaypoint)
        // and LordManager.AddLord / RemoveLord on active Mirror Clients outside remote apply & Scribe load, so local client
        // ModSettings / UI actions (e.g. BetterInfestations "Uninstall") cannot destroy mirrored world sites or map Lords locally.
        var worldObjectsAdd = AccessTools.DeclaredMethod(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.Add), new[] { typeof(WorldObject) });
        if (worldObjectsAdd != null)
        {
            harmony.Patch(
                worldObjectsAdd,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockMirrorWorldObjectMutation_Prefix)) { priority = Priority.First });
        }

        var worldObjectsRemove = AccessTools.DeclaredMethod(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.Remove), new[] { typeof(WorldObject) });
        if (worldObjectsRemove != null)
        {
            harmony.Patch(
                worldObjectsRemove,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockMirrorWorldObjectMutation_Prefix)) { priority = Priority.First });
        }

        var worldObjectDestroy = AccessTools.DeclaredMethod(typeof(WorldObject), nameof(WorldObject.Destroy), Type.EmptyTypes);
        if (worldObjectDestroy != null)
        {
            harmony.Patch(
                worldObjectDestroy,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockMirrorWorldObjectDestroy_Prefix)) { priority = Priority.First });
        }

        var lordManagerAdd = AccessTools.DeclaredMethod(typeof(LordManager), nameof(LordManager.AddLord), new[] { typeof(Lord) });
        if (lordManagerAdd != null)
        {
            harmony.Patch(
                lordManagerAdd,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockActiveMirrorManagerMutation_Prefix)) { priority = Priority.First });
        }

        var lordManagerRemove = AccessTools.DeclaredMethod(typeof(LordManager), nameof(LordManager.RemoveLord), new[] { typeof(Lord) });
        if (lordManagerRemove != null)
        {
            harmony.Patch(
                lordManagerRemove,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockActiveMirrorManagerMutation_Prefix)) { priority = Priority.First });
        }

        // Suppress third-party mod terrain-change hooks (e.g. FishTraps.HarmonyPatches.TerrainChangePatch)
        // from dispatching local SignalManager.SendSignal into uninitialized mirror Lords during grid apply.
        var sendSignal = AccessTools.DeclaredMethod(typeof(SignalManager), nameof(SignalManager.SendSignal), new[] { typeof(Signal) });
        if (sendSignal != null)
        {
            harmony.Patch(
                sendSignal,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(SuppressMirrorSignals_Prefix)) { priority = Priority.First });
        }

        // LoadedGame and BackCompatibility can independently populate missing factions.
        // Both overloads converge here, before any IDs, leaders or settlements are allocated.
        PatchFactionGeneration(harmony);
        MirrorDesignatorGuard.Install(harmony);

        // 4. Selectively run non-core Mod GameComponent/MapComponent/WorldComponent Update()
        // on ready Mirror Clients (PLAY-06) so Mod HUDs, hotkeys, and visual overlays remain active
        // while keeping vanilla core simulation updates blocked and isolating faulted Mod components.
        PatchPrefix(harmony, typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentUpdate),
            nameof(GameComponentUtility_GameComponentUpdate_Prefix));
        PatchPrefix(harmony, typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentUpdate),
            nameof(MapComponentUtility_MapComponentUpdate_Prefix));
        PatchPrefix(harmony, typeof(WorldComponentUtility), nameof(WorldComponentUtility.WorldComponentUpdate),
            nameof(WorldComponentUtility_WorldComponentUpdate_Prefix));

        // 4b. M5: Wrap GameComponentOnGUI / MapComponentOnGUI / WorldComponentOnGUI with the same
        // 3-fault consecutive circuit breaker on Mirror Clients so no third-party OnGUI can crash or spam Client.
        PatchPrefix(harmony, typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentOnGUI),
            nameof(GameComponentUtility_GameComponentOnGUI_Prefix));
        PatchPrefix(harmony, typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentOnGUI),
            nameof(MapComponentUtility_MapComponentOnGUI_Prefix));
        PatchPrefix(harmony, typeof(WorldComponentUtility), nameof(WorldComponentUtility.WorldComponentOnGUI),
            nameof(WorldComponentUtility_WorldComponentOnGUI_Prefix));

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

        // Also cover the vanilla permadeath Save and Quit path, manual save menu, and direct SaveGame() calls (M1).
        harmony.Patch(AccessTools.PropertyGetter(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SavingIsTemporarilyDisabled)),
            prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(SavingDisabled_Prefix)));
        var saveGame = AccessTools.DeclaredMethod(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SaveGame), new[] { typeof(string) });
        if (saveGame != null)
        {
            harmony.Patch(saveGame,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockSaveGameOnMirror_Prefix)) { priority = Priority.First });
        }

        // M1: Clear world-mutating LudeonTK.DebugTools.curTool on Mirror Clients (leaving read-only curMeasureTool intact).
        var debugToolsOnGui = AccessTools.DeclaredMethod(typeof(DebugTools), nameof(DebugTools.DebugToolsOnGUI), Type.EmptyTypes);
        if (debugToolsOnGui != null)
        {
            harmony.Patch(debugToolsOnGui,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(DebugTools_DebugToolsOnGUI_Prefix)) { priority = Priority.First });
        }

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

        var windowStackOnGui = AccessTools.DeclaredMethod(typeof(WindowStack), nameof(WindowStack.WindowStackOnGUI));
        if (windowStackOnGui != null)
        {
            harmony.Patch(
                windowStackOnGui,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(WindowStack_WindowStackOnGUI_Prefix)));
        }
        // 9. Keep mirror visual callbacks isolated from damage, destruction, filth and jobs.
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
        return ShouldRunMirrorComponentUpdate(compType, out _, out _);
    }

    private static bool ShouldRunMirrorComponentUpdate(Type? compType, out FeatureFaultKey faultKey, out bool wasProbe)
    {
        faultKey = default;
        wasProbe = false;
        if (compType == null || !ThingScribeSerializer.IsNonCoreModType(compType)) return false;
        if (!(UI.RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true))
            return !FaultedMirrorUpdateTypes.Contains(compType);
        if (FeatureFaultRegistry.Shared.Count == 0)
            return !FaultedMirrorUpdateTypes.Contains(compType);
        faultKey = ComponentFaultKey(compType, "ComponentUpdate");
        var decision = FeatureFaultRegistry.Shared.Evaluate(faultKey,
            Environment.TickCount64, FeatureFaultOperation.ReadOnlyOrLocal, out _);
        if (decision == FeatureIsolationAction.Paused) return false;
        if (decision == FeatureIsolationAction.ProbeAllowed)
        {
            wasProbe = true;
            FaultedMirrorUpdateTypes.Remove(compType);
            MirrorUpdateFaultCounts.Remove(compType);
        }
        return !FaultedMirrorUpdateTypes.Contains(compType) || wasProbe;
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
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockTakeDamageDuringVisualCompTick_Prefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(PublishHostDamageHitPointsIfChanged_Postfix)));
        }

        var destroy = AccessTools.Method(typeof(Thing), nameof(Thing.Destroy), new[] { typeof(DestroyMode) });
        if (destroy != null)
        {
            harmony.Patch(
                destroy,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockDestroyDuringMirrorVisualOrModUpdate_Prefix)) { priority = Priority.First });
        }

        var kill = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.Kill), new[] { typeof(DamageInfo?), typeof(Hediff) });
        if (kill != null)
        {
            harmony.Patch(
                kill,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockKillOnMirror_Prefix)) { priority = Priority.First });
        }

        // Pawn overrides Thing.Kill without delegating to Thing.Kill before running 20+ mod prefixes and spawning a corpse;
        // patch Pawn.Kill directly at Priority.First so Mirror Clients never execute local deaths or phantom corpses.
        var pawnKill = AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.Kill), new[] { typeof(DamageInfo?), typeof(Hediff) });
        if (pawnKill != null)
        {
            harmony.Patch(
                pawnKill,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockKillOnMirror_Prefix)) { priority = Priority.First });
        }

        // Block local Hediff/downed mutations during Mirror Client visual/mod component ticks
        // (e.g., animation event workers adding shock/downed hediffs that call MakeDowned -> ClearMind -> VerifyReservations).
        var addHediff = AccessTools.DeclaredMethod(
            typeof(Pawn_HealthTracker),
            nameof(Pawn_HealthTracker.AddHediff),
            new[] { typeof(Hediff), typeof(BodyPartRecord), typeof(DamageInfo?), typeof(DamageWorker.DamageResult) });
        if (addHediff != null)
        {
            harmony.Patch(
                addHediff,
                prefix: new HarmonyMethod(typeof(MirrorClientPatches), nameof(BlockDestroyDuringMirrorVisualOrModUpdate_Prefix)) { priority = Priority.First });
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

    internal static bool ShouldBlockMirrorDamageOrKill(
        bool isRunningVisualCompTick,
        bool isRunningModComponentUpdate,
        bool isMirrorLoading,
        bool isCurrentGameMirror,
        bool isApplyingRemote)
    {
        return (isRunningVisualCompTick || isRunningModComponentUpdate || isMirrorLoading || isCurrentGameMirror) && !isApplyingRemote;
    }

    internal static bool ShouldBlockMirrorDestroy(
        bool isRunningVisualCompTick,
        bool isRunningModComponentUpdate,
        bool isApplyingRemote)
    {
        return (isRunningVisualCompTick || isRunningModComponentUpdate) && !isApplyingRemote;
    }

    private static bool BlockDestroyDuringMirrorVisualOrModUpdate_Prefix()
    {
        return !ShouldBlockMirrorDestroy(
            ClientAnimationDriver.IsRunningMirrorVisualCompTick,
            IsRunningMirrorModComponentUpdate,
            MirrorSyncRuntime.IsApplyingRemote);
    }

    private static bool BlockKillOnMirror_Prefix()
    {
        return !ShouldBlockMirrorDamageOrKill(
            ClientAnimationDriver.IsRunningMirrorVisualCompTick,
            IsRunningMirrorModComponentUpdate,
            MirrorWorldBootstrap.IsMirrorWorldLoading,
            MirrorWorldBootstrap.IsCurrentGameMirror,
            MirrorSyncRuntime.IsApplyingRemote);
    }

    private static bool BlockTakeDamageDuringVisualCompTick_Prefix(Thing __instance, ref DamageWorker.DamageResult __result, out int __state)
    {
        __state = __instance?.HitPoints ?? -1;
        if (!ShouldBlockMirrorDamageOrKill(
                ClientAnimationDriver.IsRunningMirrorVisualCompTick,
                IsRunningMirrorModComponentUpdate,
                MirrorWorldBootstrap.IsMirrorWorldLoading,
                MirrorWorldBootstrap.IsCurrentGameMirror,
                MirrorSyncRuntime.IsApplyingRemote))
            return true;

        __result = new DamageWorker.DamageResult();
        return false;
    }

    private static void PublishHostDamageHitPointsIfChanged_Postfix(Thing __instance, int __state)
    {
        if (__instance == null || __instance is Pawn || __instance.Destroyed || !__instance.Spawned || __instance.Map == null)
            return;
        if (__instance.HitPoints == __state || !RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote)
            return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(__instance, __instance.Map);
    }

    private static bool BlockFilthWithOutDuringVisualCompTick_Prefix(ref bool __result, out Filth? outFilth)
    {
        outFilth = null;
        if (!ShouldBlockMirrorDamageOrKill(
                ClientAnimationDriver.IsRunningMirrorVisualCompTick,
                IsRunningMirrorModComponentUpdate,
                MirrorWorldBootstrap.IsMirrorWorldLoading,
                MirrorWorldBootstrap.IsCurrentGameMirror,
                MirrorSyncRuntime.IsApplyingRemote))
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

    internal static bool ShouldBlockMirrorLeaderGeneration(bool isMirrorLoading, bool isCurrentGameMirror)
    {
        return isMirrorLoading || isCurrentGameMirror;
    }

    internal static void PatchFactionGeneration(Harmony harmony)
    {
        var generate = AccessTools.DeclaredMethod(typeof(FactionGenerator),
            nameof(FactionGenerator.CreateFactionAndAddToManager), new[] { typeof(PlanetLayer), typeof(FactionDef) });
        if (generate != null)
            harmony.Patch(generate, prefix: new HarmonyMethod(typeof(MirrorClientPatches),
                nameof(BlockOnMirrorUnlessRemote_Prefix)) { priority = Priority.First });

        var generateLeader = AccessTools.DeclaredMethod(typeof(Faction),
            nameof(Faction.TryGenerateNewLeader), Type.EmptyTypes);
        if (generateLeader != null)
            harmony.Patch(generateLeader, prefix: new HarmonyMethod(typeof(MirrorClientPatches),
                nameof(BlockFactionLeaderGenerationOnMirror_Prefix)) { priority = Priority.First });
    }

    private static bool BlockFactionLeaderGenerationOnMirror_Prefix(ref bool __result)
    {
        if (!ShouldBlockMirrorLeaderGeneration(
                MirrorWorldBootstrap.IsMirrorWorldLoading,
                MirrorWorldBootstrap.IsCurrentGameMirror))
        {
            return true;
        }

        __result = false;
        return false;
    }

    private static bool BlockOnMirrorUnlessRemote_Prefix()
    {
        return !ShouldBlockMirrorMutationUnlessRemote(
            MirrorWorldBootstrap.IsMirrorWorldLoading,
            MirrorWorldBootstrap.IsCurrentGameMirror,
            MirrorSyncRuntime.IsApplyingRemote);
    }

    internal static bool ShouldBlockActiveMirrorWorldObjectMutation(
        WorldObject? worldObject,
        bool isMirrorLoading,
        bool isCurrentGameMirror,
        bool isApplyingRemote,
        LoadSaveMode scribeMode)
    {
        if (worldObject is RoutePlannerWaypoint)
            return false;
        return isCurrentGameMirror && !isMirrorLoading && !isApplyingRemote && scribeMode == LoadSaveMode.Inactive;
    }

    internal static bool ShouldBlockActiveMirrorManagerMutation(
        bool isMirrorLoading,
        bool isCurrentGameMirror,
        bool isApplyingRemote,
        LoadSaveMode scribeMode)
    {
        return isCurrentGameMirror && !isMirrorLoading && !isApplyingRemote && scribeMode == LoadSaveMode.Inactive;
    }

    private static bool BlockMirrorWorldObjectMutation_Prefix(WorldObject? o)
    {
        return !ShouldBlockActiveMirrorWorldObjectMutation(
            o,
            MirrorWorldBootstrap.IsMirrorWorldLoading,
            MirrorWorldBootstrap.IsCurrentGameMirror,
            MirrorSyncRuntime.IsApplyingRemote,
            Scribe.mode);
    }

    private static bool BlockMirrorWorldObjectDestroy_Prefix(WorldObject? __instance)
    {
        return !ShouldBlockActiveMirrorWorldObjectMutation(
            __instance,
            MirrorWorldBootstrap.IsMirrorWorldLoading,
            MirrorWorldBootstrap.IsCurrentGameMirror,
            MirrorSyncRuntime.IsApplyingRemote,
            Scribe.mode);
    }

    private static bool BlockActiveMirrorManagerMutation_Prefix()
    {
        return !ShouldBlockActiveMirrorManagerMutation(
            MirrorWorldBootstrap.IsMirrorWorldLoading,
            MirrorWorldBootstrap.IsCurrentGameMirror,
            MirrorSyncRuntime.IsApplyingRemote,
            Scribe.mode);
    }

    internal static bool BlockQuestGenerationOnMirror_Prefix(QuestScriptDef? root, ref Quest __result)
    {
        if (!ShouldBlockMirrorMutationUnlessRemote(
                MirrorWorldBootstrap.IsMirrorWorldLoading,
                MirrorWorldBootstrap.IsCurrentGameMirror,
                MirrorSyncRuntime.IsApplyingRemote))
        {
            return true;
        }

        UniversalWindowSideEffectRelay.NotifyBlockedMirrorAuthoritativeQuestGen();
        __result = new Quest
        {
            id = -999999,
            root = root!,
            name = root?.label ?? root?.defName ?? "Quest"
        };
        return false;
    }

    internal static void ResetMirrorModUpdateFaults()
    {
        if (RimCoopSession.IsHost)
        {
            FeatureFaultRegistry.Shared.Reset();
        }
        else if (MirrorWorldBootstrap.IsMirrorWorldLoading)
        {
            Commands.Task3Session.SuspendClientForResume();
            FeatureFaultRegistry.Shared.Reset();
            UI.FeatureFaultOverlay.Clear();
        }
        else
        {
            Commands.Task3Session.ResetClient();
        }
        MirrorUpdateFaultCounts.Clear();
        FaultedMirrorUpdateTypes.Clear();
        MirrorOnGuiFaultCounts.Clear();
        FaultedMirrorOnGuiTypes.Clear();
        LastSlowMirrorUpdateLogTicks.Clear();
        LastSlowMirrorOnGuiLogTicks.Clear();
        ComponentFaultKeyCache.Clear();
        Volatile.Write(ref _cachedFaultKeyEpoch, long.MinValue);
        Volatile.Write(ref _cachedFaultKeyRole, 0);
        Volatile.Write(ref _cachedFaultKeySessionId, string.Empty);
        _lastTooltipReconcileMs = 0;
        _lastPassiveCurDriverMs = 0;
    }

    private static void LogIfSlowMirrorComponent(Type compType, string phase, long startTs, Dictionary<Type, long> lastLogTicks)
    {
        double elapsedMs = (Stopwatch.GetTimestamp() - startTs) * 1000.0 / Stopwatch.Frequency;
        if (elapsedMs <= SlowMirrorComponentThresholdMs)
            return;

        long nowMs = Environment.TickCount64;
        if (!lastLogTicks.TryGetValue(compType, out long lastMs) || nowMs - lastMs >= SlowMirrorComponentLogThrottleMs)
        {
            lastLogTicks[compType] = nowMs;
            Log.Message($"[RimCoop.Perf] Slow Mirror {phase} comp={compType.FullName} elapsed={elapsedMs:F2}ms");
        }
    }

    internal static Action<Type, string>? TestModeComponentFaultHook;

    internal static bool ShouldRunMirrorComponentOnGui(Type? compType)
    {
        return ShouldRunMirrorComponentOnGui(compType, out _, out _);
    }

    private static bool ShouldRunMirrorComponentOnGui(Type? compType, out FeatureFaultKey faultKey, out bool wasProbe)
    {
        faultKey = default;
        wasProbe = false;
        if (compType == null) return false;
        if (!(UI.RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true))
            return !FaultedMirrorOnGuiTypes.Contains(compType);
        if (FeatureFaultRegistry.Shared.Count == 0)
            return !FaultedMirrorOnGuiTypes.Contains(compType);
        faultKey = ComponentFaultKey(compType, "ComponentOnGUI");
        var decision = FeatureFaultRegistry.Shared.Evaluate(faultKey,
            Environment.TickCount64, FeatureFaultOperation.ReadOnlyOrLocal, out _);
        if (decision == FeatureIsolationAction.Paused) return false;
        if (decision == FeatureIsolationAction.ProbeAllowed)
        {
            wasProbe = true;
            FaultedMirrorOnGuiTypes.Remove(compType);
            MirrorOnGuiFaultCounts.Remove(compType);
        }
        return !FaultedMirrorOnGuiTypes.Contains(compType);
    }

    internal static bool IsMirrorComponentOnGuiFaulted(Type compType)
    {
        return FaultedMirrorOnGuiTypes.Contains(compType);
    }

    internal static bool RunMirrorComponentOnGuiSafely(Type compType, Action onGuiAction)
    {
        return RunMirrorComponentOnGuiSafely(compType, onGuiAction, static a => a());
    }

    internal static bool RunMirrorComponentOnGuiSafely<TTarget>(
        Type compType,
        TTarget target,
        Action<TTarget> staticInvoker)
    {
        if (!MirrorUpdatePolicy.ShouldExecute(compType, ComponentEntryKind.OnGui) ||
            !ShouldRunMirrorComponentOnGui(compType, out var faultKey, out bool wasProbe))
            return false;

        long startTs = Stopwatch.GetTimestamp();
        try
        {
            TestModeComponentFaultHook?.Invoke(compType, "ComponentOnGUI");
            staticInvoker(target);
            bool hadLocalFaults = MirrorOnGuiFaultCounts.Remove(compType);
            if (wasProbe || hadLocalFaults)
            {
                if (faultKey.SessionId == null)
                    faultKey = ComponentFaultKey(compType, "ComponentOnGUI");
                FeatureFaultRegistry.Shared.ReportProbeResult(faultKey, true, Environment.TickCount64);
            }
            return true;
        }
        catch (Exception ex)
        {
            long nowMs = Environment.TickCount64;
            if (faultKey.SessionId == null)
                faultKey = ComponentFaultKey(compType, "ComponentOnGUI");
            if (wasProbe)
            {
                FeatureFaultRegistry.Shared.ReportProbeResult(faultKey, false, nowMs, ex.GetType().Name + ": " + ex.Message);
                MirrorOnGuiFaultCounts[compType] = MaxConsecutiveMirrorUpdateFaults;
                FaultedMirrorOnGuiTypes.Add(compType);
            }
            else
            {
                FeatureFaultRegistry.Shared.ReportFailure(faultKey, ex.GetType().Name + ": " + ex.Message, nowMs, FeatureFaultOperation.ReadOnlyOrLocal);
                MirrorOnGuiFaultCounts.TryGetValue(compType, out int count);
                count++;
                MirrorOnGuiFaultCounts[compType] = count;
                if (count >= MaxConsecutiveMirrorUpdateFaults)
                {
                    FaultedMirrorOnGuiTypes.Add(compType);
                    Log.Warning($"[RimCoop.Mirror] Disabled Mirror Client component OnGUI for '{compType.FullName}' after {count} consecutive faults: {ex.GetType().Name}: {ex.Message}");
                }
            }
            return false;
        }
        finally
        {
            LogIfSlowMirrorComponent(compType, "OnGUI", startTs, LastSlowMirrorOnGuiLogTicks);
        }
    }

    private static FeatureFaultKey ComponentFaultKey(Type compType, string capability)
    {
        long epoch = RimCoopSession.HostEpoch;
        var role = RimCoopSession.IsHost ? FeatureFaultRole.Host : FeatureFaultRole.Client;
        int roleVal = (int)role;
        string sessionId;
        if (Volatile.Read(ref _cachedFaultKeyEpoch) != epoch || Volatile.Read(ref _cachedFaultKeyRole) != roleVal)
        {
            ComponentFaultKeyCache.Clear();
            sessionId = epoch.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Volatile.Write(ref _cachedFaultKeySessionId, sessionId);
            Volatile.Write(ref _cachedFaultKeyRole, roleVal);
            Volatile.Write(ref _cachedFaultKeyEpoch, epoch);
        }
        else
        {
            sessionId = Volatile.Read(ref _cachedFaultKeySessionId);
        }

        var cacheKey = (compType, capability);
        if (ComponentFaultKeyCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var created = new FeatureFaultKey(
            sessionId,
            role,
            compType.Assembly.GetName().Name ?? "unknown",
            compType.FullName ?? compType.Name,
            capability,
            "mirror-ui");
        ComponentFaultKeyCache[cacheKey] = created;
        return created;
    }

    private static bool EvaluateComponentProbe(Type compType, string capability) =>
        FeatureFaultRegistry.Shared.Evaluate(ComponentFaultKey(compType, capability), Environment.TickCount64,
            FeatureFaultOperation.ReadOnlyOrLocal, out _) == FeatureIsolationAction.ProbeAllowed;

    private static void ReportComponentProbeSuccess(Type compType, string capability) =>
        FeatureFaultRegistry.Shared.ReportProbeResult(ComponentFaultKey(compType, capability), true, Environment.TickCount64);

    private static void ReportComponentFailure(Type compType, string capability, Exception ex)
    {
        var key = ComponentFaultKey(compType, capability);
        long nowMs = Environment.TickCount64;
        FeatureFaultRegistry.Shared.ReportFailure(key, ex.GetType().Name + ": " + ex.Message, nowMs, FeatureFaultOperation.ReadOnlyOrLocal);
        if (FaultedMirrorUpdateTypes.Contains(compType) || FaultedMirrorOnGuiTypes.Contains(compType))
            FeatureFaultRegistry.Shared.ReportProbeResult(key, false, nowMs, ex.GetType().Name);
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
        if (!MirrorUpdatePolicy.ShouldExecute(compType, ComponentEntryKind.Update) ||
            !ShouldRunMirrorComponentUpdate(compType, out var faultKey, out bool wasProbe))
            return false;

        _mirrorModComponentUpdateDepth++;
        long startTs = Stopwatch.GetTimestamp();
        try
        {
            TestModeComponentFaultHook?.Invoke(compType, "ComponentUpdate");
            staticInvoker(target);
            bool hadLocalFaults = MirrorUpdateFaultCounts.Remove(compType);
            if (wasProbe || hadLocalFaults)
            {
                if (faultKey.SessionId == null)
                    faultKey = ComponentFaultKey(compType, "ComponentUpdate");
                FeatureFaultRegistry.Shared.ReportProbeResult(faultKey, true, Environment.TickCount64);
            }
            return true;
        }
        catch (Exception ex)
        {
            long nowMs = Environment.TickCount64;
            if (faultKey.SessionId == null)
                faultKey = ComponentFaultKey(compType, "ComponentUpdate");
            if (wasProbe)
            {
                FeatureFaultRegistry.Shared.ReportProbeResult(faultKey, false, nowMs, ex.GetType().Name + ": " + ex.Message);
                MirrorUpdateFaultCounts[compType] = MaxConsecutiveMirrorUpdateFaults;
                FaultedMirrorUpdateTypes.Add(compType);
            }
            else
            {
                FeatureFaultRegistry.Shared.ReportFailure(faultKey, ex.GetType().Name + ": " + ex.Message, nowMs, FeatureFaultOperation.ReadOnlyOrLocal);
                MirrorUpdateFaultCounts.TryGetValue(compType, out int count);
                count++;
                MirrorUpdateFaultCounts[compType] = count;
                if (count >= MaxConsecutiveMirrorUpdateFaults)
                {
                    FaultedMirrorUpdateTypes.Add(compType);
                    Log.Warning($"[RimCoop.Mirror] Disabled Mirror Client component update for '{compType.FullName}' after {count} consecutive faults: {ex.GetType().Name}: {ex.Message}");
                }
            }
            return false;
        }
        finally
        {
            LogIfSlowMirrorComponent(compType, "Update", startTs, LastSlowMirrorUpdateLogTicks);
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
                RunMirrorModComponentUpdateSafely(compType, comp, static c => MapDrawRelay.GameUpdate(c));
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
                RunMirrorModComponentUpdateSafely(compType, comp, static c => MapDrawRelay.Update(c));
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
                RunMirrorModComponentUpdateSafely(compType, comp, static c => c.WorldComponentUpdate());
            }
        }
        return false;
    }

    private static bool GameComponentUtility_GameComponentOnGUI_Prefix()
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
                RunMirrorComponentOnGuiSafely(comp.GetType(), comp, static c => c.GameComponentOnGUI());
            }
        }
        return false;
    }

    private static bool MapComponentUtility_MapComponentOnGUI_Prefix(Map map)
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
                RunMirrorComponentOnGuiSafely(comp.GetType(), comp, static c => c.MapComponentOnGUI());
            }
        }
        return false;
    }

    private static bool WorldComponentUtility_WorldComponentOnGUI_Prefix(World? world)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady)
            return false;

        var components = (world ?? Find.World)?.components;
        if (components != null)
        {
            for (int i = 0; i < components.Count; i++)
            {
                var comp = components[i];
                if (comp == null) continue;
                RunMirrorComponentOnGuiSafely(comp.GetType(), comp, static c => c.WorldComponentOnGUI());
            }
        }
        return false;
    }

    internal static bool ShouldBlockSaveGameOnMirror(bool isMirrorLoading, bool isCurrentGameMirror) =>
        isMirrorLoading || isCurrentGameMirror;

    private static bool BlockSaveGameOnMirror_Prefix()
    {
        if (!ShouldBlockSaveGameOnMirror(MirrorWorldBootstrap.IsMirrorWorldLoading, MirrorWorldBootstrap.IsCurrentGameMirror))
            return true;

        if (UnityData.IsInMainThread && PlayDataLoader.Loaded && UI.RimCoopMod.Settings.ShowAlertBanners)
        {
            Verse.Messages.Message("RimCoop_ClientSaveBlockedMsg".Translate(), RimWorld.MessageTypeDefOf.RejectInput, historical: false);
        }
        Log.WarningOnce("[RimCoop.Mirror] Blocked client-side GameDataSaveLoader.SaveGame while connected to a Mirror session.", 7841311);
        return false;
    }

    internal static bool TryClearMirrorDebugTool(bool isCurrentGameMirror, bool isApplyingRemote)
    {
        if (!isCurrentGameMirror || isApplyingRemote || DebugTools.curTool == null)
            return false;
        DebugTools.curTool = null;
        return true;
    }

    internal static bool TryClearMirrorGodMode(bool isCurrentGameMirror, bool isApplyingRemote)
    {
        if (!isCurrentGameMirror || isApplyingRemote || !DebugSettings.godMode)
            return false;
        DebugSettings.godMode = false;
        return true;
    }

    internal static bool TryClearMirrorDevPalette(bool isCurrentGameMirror, bool isApplyingRemote)
    {
        if (!isCurrentGameMirror || isApplyingRemote || !DebugSettings.devPalette)
            return false;
        DebugSettings.devPalette = false;
        return true;
    }

    private static void DebugTools_DebugToolsOnGUI_Prefix()
    {
        if (TryClearMirrorDebugTool(MirrorWorldBootstrap.IsCurrentGameMirror, MirrorSyncRuntime.IsApplyingRemote))
        {
            Log.WarningOnce("[RimCoop.Mirror] Cleared host-only DebugTools.curTool on Mirror Client.", 7841312);
        }
        if (TryClearMirrorGodMode(MirrorWorldBootstrap.IsCurrentGameMirror, MirrorSyncRuntime.IsApplyingRemote))
        {
            Log.WarningOnce("[RimCoop.Mirror] Disabled host-only DebugSettings.godMode on Mirror Client.", 7841313);
        }
        if (TryClearMirrorDevPalette(MirrorWorldBootstrap.IsCurrentGameMirror, MirrorSyncRuntime.IsApplyingRemote))
        {
            Log.WarningOnce("[RimCoop.Mirror] Disabled host-only DebugSettings.devPalette on Mirror Client.", 7841314);
        }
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
        _finalizeInitSuppressedSignals = false;
        if (MirrorWorldBootstrap.NotifyMirrorLoadStartingFinalizeInit(__instance))
        {
            BeginSuppressMirrorSignals();
            _finalizeInitSuppressedSignals = true;
        }
        TolerantMirrorScribePatches.OnBeforeGameFinalizeInit(__instance);
    }

    private static void Game_FinalizeInit_Postfix(Game __instance)
    {
        if (_finalizeInitSuppressedSignals)
        {
            _finalizeInitSuppressedSignals = false;
            EndSuppressMirrorSignals();
        }
        ResetMirrorModUpdateFaults();
        UniversalWindowSideEffectRelay.ResetSessionTracking();
        UniversalGizmoInteractionObserver.ResetSessionTracking();
        UniversalConfigDialogRelay.ResetSessionTracking();
        UniversalFilterRelay.ResetSessionTracking();
        GlobalAndDlcDialogSync.ResetSessionTracking();
        UniversalDirectMotionRelay.ResetSessionState();
        UniversalDirectCombatAndJobRelay.ResetSessionState();
        UniversalContainerMutationRelay.ResetSessionState();
        ClientAnimationDriver.Reset();
        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        MirrorWorldBootstrap.ResetGravshipCutsceneState();
        if (MirrorWorldBootstrap.IsMirrorWorldLoading)
        {
            MirrorWorldBootstrap.NotifyMirrorLoadFinished(__instance);
            PeerPossessionRegistry.Shared.OnClientMirrorWorldLoaded();
        }
        else if (!MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            // A normal single-player load finished: clear stale mirror binding and tear down any lingering client session.
            MirrorWorldBootstrap.ClearMirrorGameBinding();
            if (RimCoopSession.IsMirrorClient)
                RimCoopSession.StopAll();
        }
        MirrorUpdatePolicy.BindLoadedMirrorGame(__instance);
    }

    private static int _updatesSinceLastOnGui;
    private const int MinimizedOnGuiStarvationFrameThreshold = 4;
    private static readonly System.Reflection.FieldInfo? LongEventCurrentField =
        AccessTools.Field(typeof(LongEventHandler), "currentEvent");
    private static readonly System.Reflection.FieldInfo? QueuedEventDoAsyncField =
        LongEventCurrentField?.FieldType is { } qType1 ? AccessTools.Field(qType1, "doAsynchronously") : null;
    private static readonly System.Reflection.FieldInfo? QueuedEventAlreadyDisplayedField =
        LongEventCurrentField?.FieldType is { } qType2 ? AccessTools.Field(qType2, "alreadyDisplayed") : null;

    internal static bool TryReleaseMinimizedSynchronousLongEventLatch(int consecutiveUpdatesWithoutOnGui)
    {
        if (consecutiveUpdatesWithoutOnGui < MinimizedOnGuiStarvationFrameThreshold)
            return false;
        object? current = LongEventCurrentField?.GetValue(null);
        if (current == null || QueuedEventDoAsyncField == null || QueuedEventAlreadyDisplayedField == null)
            return false;
        if (QueuedEventDoAsyncField.GetValue(current) is not false)
            return false;
        if (QueuedEventAlreadyDisplayedField.GetValue(current) is not false)
            return false;

        QueuedEventAlreadyDisplayedField.SetValue(current, true);
        return true;
    }

    private static void Root_Update_Prefix()
    {
        FrameHitchMonitor.OnFrameBegin();
        if (_updatesSinceLastOnGui < int.MaxValue)
            _updatesSinceLastOnGui++;
        TryReleaseMinimizedSynchronousLongEventLatch(_updatesSinceLastOnGui);
        RimCoopMod.TryAutoStartFromCommandLine();
        RimCoopSession.TickNetwork();
        Agent.AgentTestHarness.OnMainThreadAfterNetworkPump();
        long agentPumpStarted = Stopwatch.GetTimestamp();
        Agent.RimCoopAgentServer.PumpOnMainThread();
        double agentPumpMs = Stopwatch.GetElapsedTime(agentPumpStarted).TotalMilliseconds;
        if (agentPumpMs >= 0.25)
            FrameHitchMonitor.RecordAgentRpc(agentPumpMs);
        RitualAndLaunchSync.ClampMirrorShipCountdown(MirrorWorldBootstrap.IsCurrentGameMirror, Screen_Credits.creditsShowing);
        ClientAnimationDriver.UpdateOnMainThread(UnityEngine.Time.unscaledDeltaTime);
        MirrorWorldBootstrap.Tick();
    }

    private static void Root_OnGUI_Prefix(Root __instance)
    {
        _updatesSinceLastOnGui = 0;
        if (__instance == null || __instance.uiRoot == null || LongEventHandler.ShouldWaitForEvent)
            return;
        TolerantMirrorScribePatches.NormalizeFactionRandomKeys();
        if (MirrorWorldBootstrap.IsCurrentGameMirror && Current.ProgramState == ProgramState.Playing)
        {
            if (TryClearMirrorGodMode(true, MirrorSyncRuntime.IsApplyingRemote))
            {
                Log.WarningOnce("[RimCoop.Mirror] Disabled host-only DebugSettings.godMode on Mirror Client.", 7841313);
            }
            var maps = Current.Game?.Maps;
            if (maps != null && UnityEngine.Event.current?.type == UnityEngine.EventType.Repaint)
            {
                long nowMs = Environment.TickCount64;
                bool runTooltipFallback = nowMs - _lastTooltipReconcileMs >= TooltipReconcileFallbackIntervalMs;
                bool runPassiveDriver = nowMs - _lastPassiveCurDriverMs >= PassiveCurDriverIntervalMs;
                if (runTooltipFallback || runPassiveDriver)
                {
                    if (runTooltipFallback)
                        _lastTooltipReconcileMs = nowMs;
                    if (runPassiveDriver)
                        _lastPassiveCurDriverMs = nowMs;
                    for (int m = 0; m < maps.Count; m++)
                    {
                        if (runTooltipFallback)
                            RimCoop.Sync.ClientSyncApplier.ReconcileMapTooltipGiverList(maps[m]);
                        if (runPassiveDriver)
                        {
                            var pawns = maps[m]?.mapPawns?.AllPawnsSpawned;
                            if (pawns == null) continue;
                            for (int i = 0; i < pawns.Count; i++)
                            {
                                RimCoop.Sync.WorkReservationSync.EnsurePassiveCurDriver(pawns[i]);
                            }
                        }
                    }
                }
            }
        }
        Verse.UI.ApplyUIScale();
        UI.RimCoopTabOverlay.ConsumeTabKeyIfActive();
        UI.RimCoopChatOverlay.HandleHotkeyInPrefix();
        UI.RimCoopPingOverlay.HandleInputInPrefix();
    }

    private static void WindowStack_WindowStackOnGUI_Prefix(WindowStack __instance)
    {
        if (LongEventHandler.ShouldWaitForEvent)
            return;
        UI.RimCoopStatusHud.RegisterImmediateWindows(__instance);
    }

    private static void Root_OnGUI_Postfix(Root __instance)
    {
        if (__instance == null || __instance.uiRoot == null || LongEventHandler.ShouldWaitForEvent)
            return;
        UI.RimCoopOverlay.OnGUI();
        UI.RimCoopStatusHud.OnGUI();
        UI.RimCoopTabOverlay.OnGUI();
        UI.RimCoopChatOverlay.OnGUI();
        UI.RimCoopPingOverlay.DrawCompassOverlayOnGUI();
        RimCoop.Sync.CoopPresenceManager.DrawVirtualCursorOverlayOnGUI();
        UniversalIntentPatches.FlushPendingDirectDesignations();
    }
    private static bool SuppressMirrorSignals_Prefix() =>
        !MirrorWorldBootstrap.IsMirrorWorldLoading &&
        !(_suppressMirrorSignalDepth > 0 && MirrorWorldBootstrap.IsCurrentGameMirror);
}
