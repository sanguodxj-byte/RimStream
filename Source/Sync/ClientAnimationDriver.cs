using System.Reflection;
using RimStream.Core;
using RimStream.Mirror;
using Verse;
using Verse.AI;

namespace RimStream.Sync;

/// <summary>
/// Generic Mirror Client animation driver (PLAY-03 &amp; PLAY-09):
/// 1. Keeps moving Pawn_PathFollower cost/timestamp fields in RimWorld's native ticks-per-cell scale
///    so animation mods (e.g., Yayo Animation) compute smooth walk cycles instead of high-frequency twitching.
/// 2. Generically drives non-core Mod ThingComps that declare custom PawnRenderNodes and override CompTick()
///    (e.g., skeletal/rigged creature frameworks) on ready Mirror Clients while isolating world side effects.
/// </summary>
public static class ClientAnimationDriver
{
    internal const int MaxConsecutiveVisualCompFaults = 3;
    internal const float MinEffectiveMoveCostTicks = 4f;
    internal const float MaxEffectiveMoveCostTicks = 450f;
    internal const float FallbackCardinalMoveCostTicks = 13f;
    internal const float FallbackDiagonalMoveCostTicks = 18.384776f;

    private static readonly FieldInfo? LastMovedTickField =
        typeof(Pawn_PathFollower).GetField("lastMovedTick", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly object[] BoxedFalseArg = [false];
    private static readonly Dictionary<Type, bool> VisualRenderNodeCompTypeCache = new();
    private static readonly Dictionary<Type, Action<ThingComp>?> VisualCompMainThreadFlushCache = new();
    private static readonly Dictionary<Type, int> VisualCompFaultCounts = new();
    private static readonly HashSet<Type> FaultedVisualCompTypes = new();
    private static readonly object CacheLock = new();
    private static int _mirrorVisualCompTickDepth;
    private static float _visualCompTickAccumulator;

    /// <summary>
    /// True while a non-core Mod visual render-node ThingComp.CompTick() is executing on a Mirror Client.
    /// Used by MirrorClientPatches side-effect guards to locally suppress damage, destruction, filth,
    /// and job mutations without forwarding duplicates to the authoritative Host.
    /// </summary>
    public static bool IsRunningMirrorVisualCompTick => _mirrorVisualCompTickDepth > 0;

    internal static void Reset()
    {
        lock (CacheLock)
        {
            VisualCompFaultCounts.Clear();
            FaultedVisualCompTypes.Clear();
        }
        _visualCompTickAccumulator = 0f;
    }

    internal static bool IsVisualCompFaulted(Type compType)
    {
        lock (CacheLock)
        {
            return FaultedVisualCompTypes.Contains(compType);
        }
    }

    /// <summary>
    /// Computes the native RimWorld move-cost scale (ticks per cell) for a moving pawn when its
    /// Pawn_PathFollower currently holds a normalized 0..1 placeholder cost (nextCellCostTotal &lt;= 1.01f).
    /// </summary>
    internal static float ComputeEffectiveMoveCostTicks(
        Pawn? pawn,
        IntVec3 currentCell,
        IntVec3 nextCell,
        float currentCostTotal)
    {
        if (currentCostTotal > 1.01f && !float.IsNaN(currentCostTotal) && !float.IsInfinity(currentCostTotal))
            return currentCostTotal;

        bool diagonal = currentCell.x != nextCell.x && currentCell.z != nextCell.z;
        float fallback = diagonal ? FallbackDiagonalMoveCostTicks : FallbackCardinalMoveCostTicks;

        if (pawn != null)
        {
            try
            {
                float ticksPerMove = diagonal ? pawn.TicksPerMoveDiagonal : pawn.TicksPerMoveCardinal;
                if (!float.IsNaN(ticksPerMove) && !float.IsInfinity(ticksPerMove) && ticksPerMove > 0f)
                    return Math.Clamp(ticksPerMove, MinEffectiveMoveCostTicks, MaxEffectiveMoveCostTicks);
            }
            catch
            {
                // Partial/uninitialized Pawn in offline tests or edge states: use safe fallback.
            }
        }

        return fallback;
    }

    /// <summary>
    /// PLAY-03: Rescales normalized (nextCellCostTotal &lt;= 1.01f) pather costs to native ticks-per-cell
    /// while preserving MovedPercent identically, and keeps lastMovedTick synchronized with TicksGame
    /// while unpaused so animation mods do not oscillate between walking and standing poses between 30 Hz pose packets.
    /// </summary>
    internal static bool NormalizeMovingPawnPatherForAnimation(Pawn? pawn, int currentTick, bool isPaused)
    {
        if (pawn == null || pawn.health?.Dead == true || pawn.pather == null || !pawn.pather.MovingNow)
            return false;

        Pawn_PathFollower pather = pawn.pather;
        bool changed = false;

        float total = pather.nextCellCostTotal;
        if (total <= 1.01f || float.IsNaN(total) || float.IsInfinity(total))
        {
            float remainingRatio = total > 0f && !float.IsNaN(total) && !float.IsInfinity(total)
                ? Math.Clamp(pather.nextCellCostLeft / total, 0f, 1f)
                : 0f;
            float effectiveCost = ComputeEffectiveMoveCostTicks(pawn, pawn.Position, pather.nextCell, total);
            pather.nextCellCostTotal = effectiveCost;
            pather.nextCellCostLeft = remainingRatio * effectiveCost;
            changed = true;
        }

        if (!isPaused && LastMovedTickField != null)
        {
            int lastMoved = LastMovedTickField.GetValue(pather) is int v ? v : 0;
            if (lastMoved < currentTick)
            {
                LastMovedTickField.SetValue(pather, currentTick);
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// PLAY-09: Generically classifies non-core Mod ThingComps that declare custom PawnRenderNodes
    /// and override CompTick() to drive their visual animation clocks/rig snapshots.
    /// </summary>
    internal static bool IsVisualRenderNodeTickCompType(Type? compType)
    {
        if (compType == null || compType.IsAbstract || !typeof(ThingComp).IsAssignableFrom(compType))
            return false;

        lock (CacheLock)
        {
            if (VisualRenderNodeCompTypeCache.TryGetValue(compType, out bool cached))
                return cached;
        }

        bool match = false;
        if (ThingScribeSerializer.IsNonCoreModType(compType))
        {
            MethodInfo? renderNodesMethod = compType.GetMethod(
                nameof(ThingComp.CompRenderNodes),
                BindingFlags.Instance | BindingFlags.Public,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            MethodInfo? compTickMethod = compType.GetMethod(
                nameof(ThingComp.CompTick),
                BindingFlags.Instance | BindingFlags.Public,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);

            match = renderNodesMethod != null && renderNodesMethod.DeclaringType != typeof(ThingComp) &&
                    compTickMethod != null && compTickMethod.DeclaringType != typeof(ThingComp);
        }

        lock (CacheLock)
        {
            VisualRenderNodeCompTypeCache[compType] = match;
        }

        return match;
    }

    /// <summary>
    /// PLAY-20 / PLAY-09: Resolves an optional main-thread dynamic mesh upload hook on a non-core Mod
    /// visual render-node ThingComp (e.g., CompGiantRig.FlushPendingDynamicMeshesOnMainThread(bool = false)),
    /// whose TickManagerUpdate Postfix is skipped on Mirror Clients because TickManagerUpdate is blocked.
    /// </summary>
    internal static Action<ThingComp>? TryGetVisualCompMainThreadFlushInvoker(Type? compType)
    {
        if (compType == null || compType.IsAbstract || !typeof(ThingComp).IsAssignableFrom(compType))
            return null;

        lock (CacheLock)
        {
            if (VisualCompMainThreadFlushCache.TryGetValue(compType, out Action<ThingComp>? cached))
                return cached;
        }

        Action<ThingComp>? invoker = null;
        if (ThingScribeSerializer.IsNonCoreModType(compType))
        {
            MethodInfo[] methods = compType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? bestZeroArg = null;
            MethodInfo? bestBoolArg = null;
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.ReturnType != typeof(void) || m.IsGenericMethodDefinition)
                    continue;
                if (!m.Name.StartsWith("FlushPending", StringComparison.Ordinal) ||
                    !m.Name.EndsWith("OnMainThread", StringComparison.Ordinal))
                {
                    continue;
                }

                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 0)
                {
                    bestZeroArg = m;
                    break;
                }
                if (ps.Length == 1 && ps[0].ParameterType == typeof(bool))
                {
                    bestBoolArg ??= m;
                }
            }

            if (bestZeroArg != null)
            {
                MethodInfo target = bestZeroArg;
                invoker = comp => target.Invoke(comp, null);
            }
            else if (bestBoolArg != null)
            {
                MethodInfo target = bestBoolArg;
                invoker = comp => target.Invoke(comp, BoxedFalseArg);
            }
        }

        lock (CacheLock)
        {
            VisualCompMainThreadFlushCache[compType] = invoker;
        }

        return invoker;
    }

    internal static bool FlushVisualRenderNodeCompOnMainThread(ThingComp? comp)
    {
        if (comp == null)
            return false;

        Type compType = comp.GetType();
        Action<ThingComp>? invoker = TryGetVisualCompMainThreadFlushInvoker(compType);
        if (invoker == null)
            return false;

        return RunVisualRenderNodeCompTickSafely(compType, () => invoker(comp));
    }

    internal static void FlushPawnVisualCompsOnMainThread(Pawn? pawn)
    {
        List<ThingComp>? comps = pawn?.AllComps;
        if (comps == null || comps.Count == 0)
            return;

        for (int i = 0; i < comps.Count; i++)
        {
            ThingComp? comp = comps[i];
            if (comp == null)
                continue;
            if (!IsVisualRenderNodeTickCompType(comp.GetType()))
                continue;
            FlushVisualRenderNodeCompOnMainThread(comp);
        }
    }

    /// <summary>
    /// Runs a single visual render-node ThingComp tick inside both MirrorClientPatches' Mod component scope
    /// and IsRunningMirrorVisualCompTick side-effect guard, with a per-Type 3-fault circuit breaker.
    /// </summary>
    internal static bool RunVisualRenderNodeCompTickSafely(Type? compType, Action? tickAction)
    {
        if (compType == null || tickAction == null)
            return false;

        lock (CacheLock)
        {
            if (FaultedVisualCompTypes.Contains(compType))
                return false;
        }

        _mirrorVisualCompTickDepth++;
        try
        {
            MirrorClientPatches.RunWithinMirrorModComponentScope(tickAction);
            lock (CacheLock)
            {
                VisualCompFaultCounts.Remove(compType);
            }
            return true;
        }
        catch (Exception ex)
        {
            int count;
            bool tripped = false;
            lock (CacheLock)
            {
                VisualCompFaultCounts.TryGetValue(compType, out count);
                count++;
                VisualCompFaultCounts[compType] = count;
                if (count >= MaxConsecutiveVisualCompFaults)
                {
                    FaultedVisualCompTypes.Add(compType);
                    tripped = true;
                }
            }
            if (tripped)
            {
                Log.Warning($"[RimStream.Mirror] Disabled Mirror Client visual render-node CompTick for '{compType.FullName}' after {count} consecutive faults: {ex.GetType().Name}: {ex.Message}");
            }
            return false;
        }
        finally
        {
            _mirrorVisualCompTickDepth--;
        }
    }

    /// <summary>
    /// Per-frame main-thread hook called from MirrorClientPatches.Root_Update_Prefix.
    /// </summary>
    public static void UpdateOnMainThread(float deltaTime)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror ||
            !MirrorWorldBootstrap.IsMirrorWorldReady ||
            Current.ProgramState != ProgramState.Playing)
        {
            return;
        }

        Map? map = Find.CurrentMap;
        TickManager? tm = Find.TickManager;
        if (map == null || tm == null)
            return;

        IReadOnlyList<Pawn>? pawns = map.mapPawns?.AllPawnsSpawned;
        if (pawns == null || pawns.Count == 0)
            return;

        int currentTick = tm.TicksGame;
        bool isPaused = tm.Paused;

        // 1. PLAY-03: Normalize moving pawn pather costs & lastMovedTick every frame.
        for (int i = 0; i < pawns.Count; i++)
        {
            NormalizeMovingPawnPatherForAnimation(pawns[i], currentTick, isPaused);
        }

        // 2. PLAY-09: Pace visual render-node ThingComp.CompTick() to game tick rate when unpaused.
        if (isPaused)
        {
            _visualCompTickAccumulator = 0f;
            return;
        }

        float mult = Math.Clamp(tm.TickRateMultiplier, 0f, 4f);
        if (mult <= 0f)
        {
            _visualCompTickAccumulator = 0f;
            return;
        }

        float clampedDt = Math.Clamp(deltaTime, 0f, 0.1f);
        _visualCompTickAccumulator += clampedDt * 60f * mult;
        int steps = Math.Min((int)_visualCompTickAccumulator, 4);
        if (steps > 0)
        {
            _visualCompTickAccumulator -= steps;
            if (_visualCompTickAccumulator > 4f)
                _visualCompTickAccumulator = 0f;
        }

        for (int i = 0; i < pawns.Count; i++)
        {
            Pawn? pawn = pawns[i];
            if (pawn == null || pawn.Destroyed || !pawn.Spawned || pawn.health?.Dead == true)
                continue;

            List<ThingComp>? comps = pawn.AllComps;
            if (comps == null || comps.Count == 0)
                continue;

            for (int c = 0; c < comps.Count; c++)
            {
                ThingComp? comp = comps[c];
                if (comp == null)
                    continue;

                Type compType = comp.GetType();
                if (!IsVisualRenderNodeTickCompType(compType))
                    continue;

                bool faulted = false;
                for (int s = 0; s < steps; s++)
                {
                    if (!RunVisualRenderNodeCompTickSafely(compType, comp.CompTick))
                    {
                        faulted = true;
                        break;
                    }
                }

                if (!faulted)
                {
                    FlushVisualRenderNodeCompOnMainThread(comp);
                }
            }
        }
    }
}
