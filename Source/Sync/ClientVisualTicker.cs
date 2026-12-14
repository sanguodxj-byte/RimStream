using System.Reflection;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimStream.Sync;

/// <summary>
/// Advances pure client-local visual state on an active Mirror Client where authoritative
/// TickManager.TickManagerUpdate is locked down:
/// 1. ShaderPropertyIDs.GameSeconds global shader uniform;
/// 2. Building_Door.ticksSinceOpen smooth sliding open/close animation;
/// 3. WindManager.WindManagerTick() Perlin plant sway shader uniforms;
/// 4. Local FleckManager and non-realTime Mote visual aging/cleanup;
/// 5. PLAY-08 harmless visual-only Projectile flight stepping (vanish on arrival, zero Impact);
/// 6. PLAY-05 client-side MoteProgressBar work progress bar lifecycle.
/// Zero RNG state mutations and zero outbound network side effects.
/// </summary>
public static class ClientVisualTicker
{
    public const int MaxTrackedVisualProjectiles = 256;

    private static readonly FieldInfo? DoorTicksSinceOpenField =
        typeof(Building_Door).GetField("ticksSinceOpen", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ProjectileOriginField =
        typeof(Projectile).GetField("origin", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ProjectileDestinationField =
        typeof(Projectile).GetField("destination", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ProjectileTicksToImpactField =
        typeof(Projectile).GetField("ticksToImpact", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ProjectileLifetimeField =
        typeof(Projectile).GetField("lifetime", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ListerThingsListsByDefField =
        typeof(ListerThings).GetField("listsByDef", BindingFlags.Instance | BindingFlags.NonPublic);

    private static float _visualTickAccumulator;
    private static readonly List<Thing> MoteSnapshotBuffer = new(64);
    private static readonly List<Projectile> TrackedVisualProjectiles = new(64);
    private static readonly HashSet<Projectile> TrackedVisualProjectileSet = new();
    private static readonly Dictionary<int, MoteProgressBar> ClientProgressBars = new(32);
    private static readonly HashSet<Mote> ClientProgressBarSet = new();

    public static int TrackedVisualProjectileCount => TrackedVisualProjectiles.Count;
    public static int ClientProgressBarCount => ClientProgressBars.Count;

    public static void Reset()
    {
        _visualTickAccumulator = 0f;
        for (int i = TrackedVisualProjectiles.Count - 1; i >= 0; i--)
        {
            var proj = TrackedVisualProjectiles[i];
            try
            {
                if (proj != null && !proj.Destroyed && proj.Spawned)
                    proj.Destroy(DestroyMode.Vanish);
            }
            catch
            {
            }
        }
        TrackedVisualProjectiles.Clear();
        TrackedVisualProjectileSet.Clear();

        foreach (var bar in ClientProgressBars.Values)
        {
            try
            {
                if (bar != null && !bar.Destroyed && bar.Spawned)
                    bar.Destroy(DestroyMode.Vanish);
            }
            catch
            {
            }
        }
        ClientProgressBars.Clear();
        ClientProgressBarSet.Clear();
    }

    public static bool TryReadProjectileFlightState(
        Projectile? projectile,
        out Vector3 origin,
        out Vector3 destination,
        out int ticksToImpact)
    {
        origin = Vector3.zero;
        destination = Vector3.zero;
        ticksToImpact = 0;
        if (projectile == null ||
            ProjectileOriginField == null ||
            ProjectileDestinationField == null ||
            ProjectileTicksToImpactField == null)
        {
            return false;
        }

        if (ProjectileOriginField.GetValue(projectile) is Vector3 orig &&
            ProjectileDestinationField.GetValue(projectile) is Vector3 dest &&
            ProjectileTicksToImpactField.GetValue(projectile) is int ticks)
        {
            origin = orig;
            destination = dest;
            ticksToImpact = ticks;
            return true;
        }
        return false;
    }

    public static bool ConfigureVisualProjectile(
        Projectile? projectile,
        Vector3 origin,
        Vector3 destination,
        int ticksToImpact)
    {
        if (projectile == null ||
            ProjectileOriginField == null ||
            ProjectileDestinationField == null ||
            ProjectileTicksToImpactField == null)
        {
            return false;
        }

        int clampedTicks = Math.Max(1, ticksToImpact);
        ProjectileOriginField.SetValue(projectile, origin);
        ProjectileDestinationField.SetValue(projectile, destination);
        ProjectileTicksToImpactField.SetValue(projectile, clampedTicks);
        ProjectileLifetimeField?.SetValue(projectile, clampedTicks);

        var destCell = destination.ToIntVec3();
        var target = new LocalTargetInfo(destCell);
        projectile.usedTarget = target;
        projectile.intendedTarget = target;
        return true;
    }

    /// <summary>
    /// PLAY-41: Verifies that a Projectile can safely evaluate its DrawPos / ExactPosition / ExactRotation
    /// on Mirror Client without throwing NullReferenceException in DynamicDrawManager or minimap mods.
    /// </summary>
    public static bool IsRenderSafeProjectile(Projectile? projectile)
    {
        if (projectile == null || projectile.Destroyed || projectile.def?.projectile == null)
            return false;

        try
        {
            Vector3 drawPos = projectile.DrawPos;
            if (float.IsNaN(drawPos.x) || float.IsNaN(drawPos.y) || float.IsNaN(drawPos.z))
                return false;
            Vector3 exactPos = projectile.ExactPosition;
            if (float.IsNaN(exactPos.x) || float.IsNaN(exactPos.y) || float.IsNaN(exactPos.z))
                return false;
            _ = projectile.ExactRotation;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void TrackVisualProjectile(Projectile? projectile)
    {
        if (projectile == null)
            return;

        if (!TrackedVisualProjectileSet.Add(projectile))
            return;

        while (TrackedVisualProjectiles.Count >= MaxTrackedVisualProjectiles)
        {
            var oldest = TrackedVisualProjectiles[0];
            TrackedVisualProjectiles.RemoveAt(0);
            if (oldest != null)
                TrackedVisualProjectileSet.Remove(oldest);
            try
            {
                if (oldest != null && !oldest.Destroyed && oldest.Spawned)
                    oldest.Destroy(DestroyMode.Vanish);
            }
            catch
            {
            }
        }

        TrackedVisualProjectiles.Add(projectile);
    }

    /// <summary>
    /// PLAY-08: Advances a purely visual projectile by <paramref name="steps"/> ticks and
    /// vanishes it cleanly upon arrival without ever invoking ImpactSomething() or Impact().
    /// Returns true while still in flight, false once arrived/vanished.
    /// </summary>
    public static bool StepVisualProjectile(Projectile? projectile, int steps = 1)
    {
        if (projectile == null || steps <= 0 || ProjectileTicksToImpactField == null)
            return false;

        if (projectile.Destroyed)
            return false;

        int cur = ProjectileTicksToImpactField.GetValue(projectile) is int v ? v : 0;
        int next = cur - steps;
        if (next <= 0)
        {
            ProjectileTicksToImpactField.SetValue(projectile, 0);
            if (projectile.Spawned)
            {
                try { projectile.Destroy(DestroyMode.Vanish); } catch { }
            }
            return false;
        }

        ProjectileTicksToImpactField.SetValue(projectile, next);
        if (ProjectileLifetimeField?.GetValue(projectile) is int curLife && curLife > 0)
        {
            ProjectileLifetimeField.SetValue(projectile, Math.Max(0, curLife - steps));
        }
        if (projectile.Spawned && projectile.Map != null)
        {
            try
            {
                Vector3 exact = projectile.ExactPosition;
                _ = projectile.DrawPos;
                IntVec3 cell = exact.ToIntVec3();
                if (cell.InBounds(projectile.Map) && projectile.Position != cell)
                {
                    projectile.Position = cell;
                }
            }
            catch
            {
                // PLAY-41: Never leave a projectile whose ExactPosition/DrawPos throws alive in DynamicDrawManager.
                try { projectile.Destroy(DestroyMode.Vanish); } catch { }
                return false;
            }
        }

        return true;
    }

    public static void UpsertClientProgressBar(
        Map? map,
        int barKey,
        float x,
        float z,
        float progress,
        float offsetZ,
        bool alwaysShow)
    {
        if (progress < 0f)
        {
            ClearClientProgressBar(barKey);
            return;
        }
        if (map == null)
            return;

        if (!ClientProgressBars.TryGetValue(barKey, out var bar) ||
            bar == null ||
            bar.Destroyed ||
            !bar.Spawned ||
            bar.Map != map)
        {
            ClearClientProgressBar(barKey);
            var def = DefDatabase<ThingDef>.GetNamedSilentFail("Mote_ProgressBar");
            if (def == null)
                return;

            var cell = new IntVec3(Mathf.FloorToInt(x), 0, Mathf.FloorToInt(z));
            if (!cell.InBounds(map))
                return;

            bar = ThingMaker.MakeThing(def) as MoteProgressBar;
            if (bar == null)
                return;

            bar.exactPosition = new Vector3(x, def.Altitude, z);
            bar.linearScale = new Vector3(0.68f, 1f, 0.12f);
            GenSpawn.Spawn(bar, cell, map);
            ClientProgressBars[barKey] = bar;
            ClientProgressBarSet.Add(bar);
        }

        float y = bar.def != null ? bar.def.Altitude : bar.exactPosition.y;
        bar.exactPosition = new Vector3(x, y, z);
        bar.progress = Math.Clamp(progress, 0f, 1f);
        bar.offsetZ = offsetZ;
        bar.alwaysShow = alwaysShow;
        try { bar.Maintain(); } catch { }
    }

    public static void ClearClientProgressBar(int barKey)
    {
        if (!ClientProgressBars.TryGetValue(barKey, out var bar))
            return;

        ClientProgressBars.Remove(barKey);
        if (bar != null)
        {
            ClientProgressBarSet.Remove(bar);
            try
            {
                if (!bar.Destroyed && bar.Spawned)
                    bar.Destroy(DestroyMode.Vanish);
            }
            catch
            {
            }
        }
    }

    public static int GetDoorTicksSinceOpen(Building_Door? door)
    {
        if (door == null || DoorTicksSinceOpenField == null)
            return 0;
        return DoorTicksSinceOpenField.GetValue(door) is int v ? v : 0;
    }

    public static void SetDoorTicksSinceOpen(Building_Door? door, int ticks)
    {
        if (door == null || DoorTicksSinceOpenField == null)
            return;
        DoorTicksSinceOpenField.SetValue(door, Math.Max(0, ticks));
    }

    public static int ResolveDoorTicksToOpen(Building_Door door, int fallbackTicksToOpen = 45)
    {
        int fallback = Math.Max(1, fallbackTicksToOpen);
        if (door == null)
            return fallback;

        if (StatDefOf.DoorOpenSpeed != null && door.def?.building != null)
        {
            try
            {
                int computed = door.TicksToOpenNow;
                if (computed > 0)
                    return computed;
            }
            catch
            {
            }
        }

        return fallback;
    }

    public static bool StepDoorVisualTicks(Building_Door? door, int steps = 1, int fallbackTicksToOpen = 45)
    {
        if (door == null || steps <= 0 || DoorTicksSinceOpenField == null)
            return false;

        int cur = GetDoorTicksSinceOpen(door);
        int targetMax = ResolveDoorTicksToOpen(door, fallbackTicksToOpen);
        int next = door.Open
            ? Math.Min(targetMax, cur + steps)
            : Math.Max(0, cur - steps);

        if (next == cur)
            return false;

        DoorTicksSinceOpenField.SetValue(door, next);
        if (door.Spawned && door.Map != null &&
            door.def != null && door.def.drawerType != DrawerType.RealtimeOnly)
        {
            try { door.Map.mapDrawer?.MapMeshDirty(door.Position, MapMeshFlagDefOf.Things); } catch { }
        }

        return true;
    }

    public static void UpdateOnMainThread(float deltaTime)
    {
        if (!RimStreamSession.IsMirrorClient ||
            !MirrorWorldBootstrap.IsCurrentGameMirror ||
            Current.ProgramState != ProgramState.Playing)
        {
            _visualTickAccumulator = 0f;
            return;
        }

        TickManager? tm = Find.TickManager;
        if (tm == null)
            return;

        try
        {
            Shader.SetGlobalFloat(ShaderPropertyIDs.GameSeconds, tm.TicksGame.TicksToSeconds());
        }
        catch
        {
        }

        // PLAY-41: Even while paused, DynamicDrawManager and minimap overlays render all spawned Projectiles
        // every frame. Sweep and vanish any corrupt/unconfigured projectiles immediately.
        Map? currentMap = Find.CurrentMap;
        if (currentMap?.listerThings?.ThingsInGroup(ThingRequestGroup.Projectile) is { Count: > 0 })
        {
            MirrorSyncRuntime.RunAsRemoteApply(() => SanitizeMapProjectiles(currentMap));
        }

        if (tm.Paused)
        {
            _visualTickAccumulator = 0f;
            return;
        }

        float rate = Mathf.Clamp(tm.TickRateMultiplier, 0f, 6f);
        if (rate <= 0f || deltaTime <= 0f)
            return;

        _visualTickAccumulator += Mathf.Min(deltaTime, 0.1f) * 60f * rate;
        int steps = Mathf.FloorToInt(_visualTickAccumulator);
        if (steps <= 0)
            return;

        _visualTickAccumulator -= steps;
        if (steps > 6)
        {
            steps = 6;
            _visualTickAccumulator = 0f;
        }

        Map? map = Find.CurrentMap;
        if (map == null)
            return;

        StepMapVisuals(map, steps);
    }

    public static void StepMapVisuals(Map? map, int steps = 1)
    {
        if (map == null || steps <= 0)
            return;

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            StepDoorsInList(map.listerBuildings?.allBuildingsColonist, steps);
            StepDoorsInList(map.listerBuildings?.allBuildingsNonColonist, steps);
            SanitizeMapProjectiles(map);
            StepTrackedProjectilesForMap(map, steps);

            MoteSnapshotBuffer.Clear();
            CollectNonRealTimeMotes(map.listerThings, MoteSnapshotBuffer);

            for (int s = 0; s < steps; s++)
            {
                try { map.windManager?.WindManagerTick(); } catch { }
                try { map.flecks?.FleckManagerTick(); } catch { }

                for (int i = 0; i < MoteSnapshotBuffer.Count; i++)
                {
                    if (MoteSnapshotBuffer[i] is Mote { Spawned: true, Destroyed: false } mote)
                    {
                        try { mote.DoTick(); } catch { }
                    }
                }
            }

            MoteSnapshotBuffer.Clear();
        });
    }

    /// <summary>
    /// PLAY-03: Collects spawned non-realTime Motes in O(numDefsOnMap) via ListerThings.listsByDef
    /// instead of linearly scanning all 30k+ map things up to 6 times per frame.
    /// </summary>
    private static void CollectNonRealTimeMotes(ListerThings? listerThings, List<Thing> output)
    {
        if (listerThings == null)
            return;

        if (ListerThingsListsByDefField?.GetValue(listerThings) is Dictionary<ThingDef, List<Thing>> listsByDef)
        {
            foreach (KeyValuePair<ThingDef, List<Thing>> kv in listsByDef)
            {
                if (kv.Key?.mote is not { realTime: false })
                    continue;

                List<Thing>? bucket = kv.Value;
                if (bucket == null || bucket.Count == 0)
                    continue;

                for (int i = 0; i < bucket.Count; i++)
                {
                    if (bucket[i] is Mote { Spawned: true } mote && !ClientProgressBarSet.Contains(mote))
                        output.Add(mote);
                }
            }

            return;
        }

        List<Thing>? allThings = listerThings.AllThings;
        if (allThings is not { Count: > 0 })
            return;

        for (int i = 0; i < allThings.Count; i++)
        {
            if (allThings[i] is Mote { Spawned: true } mote &&
                !ClientProgressBarSet.Contains(mote) &&
                mote.def?.mote is { realTime: false })
            {
                output.Add(mote);
            }
        }
    }

    public static int SanitizeMapProjectiles(Map? map)
    {
        var list = map?.listerThings?.ThingsInGroup(ThingRequestGroup.Projectile);
        if (list is not { Count: > 0 })
            return 0;

        int vanished = 0;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (list[i] is not Projectile proj)
                continue;

            if (!IsRenderSafeProjectile(proj))
            {
                TrackedVisualProjectileSet.Remove(proj);
                TrackedVisualProjectiles.Remove(proj);
                try
                {
                    if (!proj.Destroyed && proj.Spawned)
                        proj.Destroy(DestroyMode.Vanish);
                }
                catch
                {
                }
                vanished++;
                continue;
            }

            if (!TrackedVisualProjectileSet.Contains(proj))
            {
                if (!TryReadProjectileFlightState(proj, out _, out _, out int ticks) || ticks <= 0)
                {
                    try
                    {
                        if (!proj.Destroyed && proj.Spawned)
                            proj.Destroy(DestroyMode.Vanish);
                    }
                    catch
                    {
                    }
                    vanished++;
                }
                else
                {
                    TrackVisualProjectile(proj);
                }
            }
        }
        return vanished;
    }

    private static void StepTrackedProjectilesForMap(Map map, int steps)
    {
        for (int i = TrackedVisualProjectiles.Count - 1; i >= 0; i--)
        {
            var proj = TrackedVisualProjectiles[i];
            if (proj == null || proj.Destroyed || !proj.Spawned)
            {
                TrackedVisualProjectiles.RemoveAt(i);
                if (proj != null)
                    TrackedVisualProjectileSet.Remove(proj);
                continue;
            }
            if (proj.Map != map)
                continue;

            if (!StepVisualProjectile(proj, steps))
            {
                TrackedVisualProjectiles.RemoveAt(i);
                TrackedVisualProjectileSet.Remove(proj);
            }
        }
    }

    private static void StepDoorsInList(List<Building>? buildings, int steps)
    {
        if (buildings == null)
            return;

        for (int i = 0; i < buildings.Count; i++)
        {
            if (buildings[i] is Building_Door door)
            {
                StepDoorVisualTicks(door, steps);
            }
        }
    }
}
