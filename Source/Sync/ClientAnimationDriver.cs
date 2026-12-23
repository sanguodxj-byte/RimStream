using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using Verse;
using Verse.AI;

namespace RimCoop.Sync;

/// <summary>
/// Generic Mirror Client animation driver (PLAY-03 &amp; PLAY-09):
/// 1. Keeps moving Pawn_PathFollower cost/timestamp fields in RimWorld's native ticks-per-cell scale
///    so animation mods (e.g., Yayo Animation) compute smooth walk cycles instead of high-frequency twitching.
/// 2. Replays host visual samples and advances explicitly registered visual clocks.
///
/// Safety invariant (M5): Arbitrary third-party <c>GameComponentTick</c> / <c>MapComponentTick</c> callbacks
/// MUST remain blocked on Mirror Clients because tick-driven animation mods commonly intertwine simulation
/// mutations (damage, verbs, jobs, flecks, spawning) with visual timers. Only explicitly observational
/// draw-replay channels (<see cref="MapDrawRelay"/>, including <c>MapComponentUpdate</c>, <c>MapComponentDraw</c>,
/// and <c>GameComponentUpdate</c>) and registered visual adapters run on Client.
/// </summary>
public static class ClientAnimationDriver
{
    internal const int MaxConsecutiveVisualCompFaults = 3;
    internal const float MinEffectiveMoveCostTicks = 4f;
    internal const float MaxEffectiveMoveCostTicks = 450f;
    internal const float FallbackCardinalMoveCostTicks = 13f;
    internal const float FallbackDiagonalMoveCostTicks = 18.384776f;

    private static readonly FieldInfo? ExistingDrawer = typeof(Pawn).GetField("drawer", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly AccessTools.FieldRef<Pawn_PathFollower, int>? LastMovedTickRef = CreateLastMovedTickRef();

    private static AccessTools.FieldRef<Pawn_PathFollower, int>? CreateLastMovedTickRef()
    {
        try
        {
            return typeof(Pawn_PathFollower).GetField("lastMovedTick", BindingFlags.Instance | BindingFlags.NonPublic) != null
                ? AccessTools.FieldRefAccess<Pawn_PathFollower, int>("lastMovedTick")
                : null;
        }
        catch
        {
            return null;
        }
    }
    private static readonly ConditionalWeakTable<Pawn_PathFollower, object> ShortHostMoves = new();
    private static readonly object[] BoxedFalseArg = [false];
    private static readonly Dictionary<Type, bool> VisualRenderNodeCompTypeCache = new();
    private static readonly Dictionary<Type, Action<ThingComp>?> VisualCompMainThreadFlushCache = new();
    private static readonly Dictionary<Type, int> VisualCompFaultCounts = new();
    private static readonly HashSet<Type> FaultedVisualCompTypes = new();
    private static readonly Dictionary<Type, FeatureFaultKey> VisualCompFaultKeyCache = new();
    private static long _cachedVisualFaultEpoch = long.MinValue;
    private static FeatureFaultRole _cachedVisualFaultRole;
    private static string _cachedVisualFaultSessionId = string.Empty;
    private static readonly object CacheLock = new();
    private static int _mirrorVisualCompTickDepth;

    /// <summary>
    /// True while a registered visual callback or mesh upload is executing on a Mirror Client.
    /// Used by MirrorClientPatches side-effect guards to locally suppress damage, destruction, filth,
    /// and job mutations without forwarding duplicates to the authoritative Host.
    /// </summary>
    public static bool IsRunningMirrorVisualCompTick => _mirrorVisualCompTickDepth > 0;

    internal static PawnRenderInputs CaptureRenderInputs(Pawn pawn, bool moving)
    {
        var path = moving ? pawn.pather : null;
        float cost = path?.nextCellCostTotal ?? 0f;
        // Pawn.Drawer lazily constructs an entire renderer. Never create one
        // merely to sample a custom Pawn with its own DrawPos implementation.
        var drawer = ExistingDrawer?.GetValue(pawn) as Pawn_DrawTracker;
        var tree = drawer?.renderer?.renderTree;
        float? downed = !moving && pawn.health?.Downed == true && drawer?.renderer?.wiggler is { } w &&
            float.IsFinite(w.downedAngle) ? w.downedAngle : null;
        string? animation = tree?.currentAnimation?.defName;
        if (string.IsNullOrEmpty(animation) || Encoding.UTF8.GetByteCount(animation) > SyncWireCodec.MaxDefNameBytes)
            animation = null;
        return new(float.IsFinite(cost) && cost > 0 ? cost : 0, path?.WillCollideNextCell == true,
            animation, animation == null ? 0 : tree!.animationStartTick, PawnVisualRegistry.Capture(pawn),
            PawnOrientation.Read(pawn), downed);
    }

    internal static void ApplyRenderInputs(Pawn pawn, PawnRenderInputs visual, int hostTick)
    {
        // A start tick is already seeded by the host. Calling SetAnimation here
        // would reseed random starts and restart the clip on every movement packet.
        var drawer = ExistingDrawer?.GetValue(pawn) as Pawn_DrawTracker;
        if (drawer == null && visual.Animation != null) drawer = pawn.Drawer;
        if (drawer?.renderer?.renderTree is { } tree &&
            (tree.currentAnimation?.defName != visual.Animation ||
             (visual.Animation != null && tree.animationStartTick != visual.StartTick)))
        {
            AnimationDef? clip = visual.Animation == null ? null :
                DefDatabase<AnimationDef>.GetNamedSilentFail(visual.Animation);
            if (clip != null || visual.Animation == null)
            {
                tree.currentAnimation = clip;
                tree.animationStartTick = clip == null ? -99999 : visual.StartTick;
                tree.SetDirty();
            }
        }
        PawnVisualRegistry.Apply(pawn, visual.Channels, hostTick);
    }

    internal static void Reset()
    {
        lock (CacheLock)
        {
            VisualCompFaultCounts.Clear();
            FaultedVisualCompTypes.Clear();
            VisualCompFaultKeyCache.Clear();
            _cachedVisualFaultEpoch = long.MinValue;
            _cachedVisualFaultSessionId = string.Empty;
        }
        ShortHostMoves.Clear();
        PawnVisualRegistry.Reset();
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

    // A genuine one-tick move is numerically indistinguishable from the fallback
    // placeholder. Track only the rare short moves, without retaining despawned pawns.
    internal static void ApplyMoveCost(Pawn_PathFollower path, float cost, float progress)
    {
        if (cost is > 0f and <= 1.01f)
            ShortHostMoves.GetOrCreateValue(path);
        else if (path.nextCellCostTotal <= 1.01f)
            ShortHostMoves.Remove(path);
        path.nextCellCostTotal = cost > 0 ? cost : 1f;
        path.nextCellCostLeft = (1f - progress) * path.nextCellCostTotal;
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
        if (!float.IsFinite(total) || (total <= 1.01f && !ShortHostMoves.TryGetValue(pather, out _)))
        {
            float remainingRatio = total > 0f && !float.IsNaN(total) && !float.IsInfinity(total)
                ? Math.Clamp(pather.nextCellCostLeft / total, 0f, 1f)
                : 0f;
            float effectiveCost = ComputeEffectiveMoveCostTicks(pawn, pawn.Position, pather.nextCell, total);
            pather.nextCellCostTotal = effectiveCost;
            pather.nextCellCostLeft = remainingRatio * effectiveCost;
            changed = true;
        }

        if (!isPaused && LastMovedTickRef != null)
        {
            ref int lastMoved = ref LastMovedTickRef(pather);
            if (lastMoved < currentTick)
            {
                lastMoved = currentTick;
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// Legacy mesh-upload discovery only. These overrides never authorize simulation.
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
            MethodInfo? bestZeroArg = null;
            MethodInfo? bestBoolArg = null;
            for (Type? cur = compType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
            {
                if (!ThingScribeSerializer.IsNonCoreModType(cur))
                    continue;
                MethodInfo[] methods = cur.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo m = methods[i];
                    if (m.ReturnType != typeof(void) || m.IsGenericMethodDefinition)
                        continue;
                    if (m.Name != "FlushPendingDynamicMeshesOnMainThread")
                        continue;

                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 0)
                    {
                        bestZeroArg ??= m;
                        break;
                    }
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(bool))
                    {
                        bestBoolArg ??= m;
                    }
                }
                if (bestZeroArg != null) break;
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

    private static FeatureFaultKey VisualCompFaultKey(Type compType)
    {
        long epoch = RimCoopSession.HostEpoch;
        var role = RimCoopSession.IsHost ? FeatureFaultRole.Host : FeatureFaultRole.Client;
        lock (CacheLock)
        {
            if (_cachedVisualFaultEpoch != epoch || _cachedVisualFaultRole != role)
            {
                VisualCompFaultKeyCache.Clear();
                _cachedVisualFaultEpoch = epoch;
                _cachedVisualFaultRole = role;
                _cachedVisualFaultSessionId = epoch.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            if (VisualCompFaultKeyCache.TryGetValue(compType, out var cached))
                return cached;

            var created = new FeatureFaultKey(
                _cachedVisualFaultSessionId,
                role,
                compType.Assembly.GetName().Name ?? "unknown",
                compType.FullName ?? compType.Name,
                "VisualRenderNodeTick",
                "mirror-visual");
            VisualCompFaultKeyCache[compType] = created;
            return created;
        }
    }

    /// <summary>
    /// Runs a visual callback inside both MirrorClientPatches' Mod component scope
    /// and IsRunningMirrorVisualCompTick side-effect guard, with a per-Type 3-fault circuit breaker
    /// and FeatureFaultRegistry cooldown probe recovery.
    /// </summary>
    internal static bool RunVisualRenderNodeCompTickSafely(Type? compType, Action? tickAction)
    {
        if (compType == null || tickAction == null)
            return false;

        bool isolationEnabled = UI.RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true;
        var faultKey = VisualCompFaultKey(compType);
        bool wasProbe = false;
        if (isolationEnabled)
        {
            var decision = FeatureFaultRegistry.Shared.Evaluate(
                faultKey, Environment.TickCount64, FeatureFaultOperation.ReadOnlyOrLocal, out _);
            if (decision == FeatureIsolationAction.Paused)
                return false;
            if (decision == FeatureIsolationAction.ProbeAllowed)
            {
                wasProbe = true;
                lock (CacheLock)
                {
                    FaultedVisualCompTypes.Remove(compType);
                    VisualCompFaultCounts.Remove(compType);
                }
            }
        }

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
            if (wasProbe)
                FeatureFaultRegistry.Shared.ReportProbeResult(faultKey, true, Environment.TickCount64);
            return true;
        }
        catch (Exception ex)
        {
            long nowMs = Environment.TickCount64;
            int count;
            bool tripped = false;
            if (wasProbe)
            {
                FeatureFaultRegistry.Shared.ReportProbeResult(faultKey, false, nowMs, ex.GetType().Name + ": " + ex.Message);
                lock (CacheLock)
                {
                    VisualCompFaultCounts[compType] = MaxConsecutiveVisualCompFaults;
                    FaultedVisualCompTypes.Add(compType);
                }
                return false;
            }

            if (isolationEnabled)
                FeatureFaultRegistry.Shared.ReportFailure(faultKey, ex.GetType().Name + ": " + ex.Message, nowMs, FeatureFaultOperation.ReadOnlyOrLocal);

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
                Log.Warning($"[RimCoop.Mirror] Disabled mirror visual callbacks for '{compType.FullName}' after {count} consecutive faults: {ex.GetType().Name}: {ex.Message}");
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

        bool updates = PawnVisualRegistry.HasUpdates;
        for (int i = 0; i < pawns.Count; i++)
        {
            var pawn = pawns[i];
            NormalizeMovingPawnPatherForAnimation(pawn, currentTick, isPaused);
            if (!updates || pawn == null) continue;
            foreach (var comp in pawn.AllComps)
                if (comp != null) PawnVisualRegistry.StepLocal(comp, currentTick, isPaused);
        }
    }
}
