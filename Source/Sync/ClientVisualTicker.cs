using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI.Group;
using Verse.Sound;

namespace RimCoop.Sync;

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
    public const int MaxVisualStepsPerFrame = 2;
    private const long BuildingCacheRefreshIntervalMs = 1_000;
    internal const int ClientVisualThingIdFloor = 2_000_000_000;
    private static int _nextClientVisualThingId = int.MaxValue;

    /// <summary>
    /// Allocates a strictly positive ThingID in the high ephemeral client-visual band
    /// ([2_000_000_000, int.MaxValue - 1]) so local client-only visual proxies (Projectiles,
    /// MoteProgressBars) never collide with authoritative Host ThingIDs in map.listerThings.
    /// </summary>
    internal static int AllocateClientVisualThingId()
    {
        int next = Interlocked.Decrement(ref _nextClientVisualThingId);
        if (next < ClientVisualThingIdFloor)
        {
            Volatile.Write(ref _nextClientVisualThingId, int.MaxValue);
            next = Interlocked.Decrement(ref _nextClientVisualThingId);
        }
        return next;
    }

    internal static void AssignClientVisualThingId(Thing? thing)
    {
        if (thing == null || thing.Spawned || thing.def?.HasThingIDNumber != true)
            return;
        thing.thingIDNumber = AllocateClientVisualThingId();
    }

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
    private static readonly FieldInfo? PawnFlyerTicksFlyingField =
        typeof(PawnFlyer).GetField("ticksFlying", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnFlyerTicksFlightTimeField =
        typeof(PawnFlyer).GetField("ticksFlightTime", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? StanceWarmupDrawAimPieField =
        typeof(Stance_Warmup).GetField("drawAimPie", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? StanceBusyPieSizeFactorField =
        typeof(Stance_Busy).GetField("pieSizeFactor", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? WeatherManagerAmbientSoundsTickMethod =
        typeof(WeatherManager).GetMethod("AmbientSoundsTick", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
    internal static readonly FieldInfo? MultiTileDoorTmpStuckOpenField =
        typeof(Building_MultiTileDoor).GetField("tmpStuckOpen", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly PropertyInfo? BuildingDoorStuckOpenProp =
        typeof(Building_Door).GetProperty("StuckOpen", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    internal static readonly FieldInfo? WindPlantSpinPositionField =
        typeof(CompPowerPlantWind).GetField("spinPosition", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly FieldInfo? WaterPlantSpinPositionField =
        typeof(CompPowerPlantWater).GetField("spinPosition", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly FieldInfo? WaterPlantSpinRateField =
        typeof(CompPowerPlantWater).GetField("spinRate", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly FieldInfo? PawnFlightStateField =
        typeof(Pawn_FlightTracker).GetField("flightState", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly FieldInfo? PawnFlightLerpTickField =
        typeof(Pawn_FlightTracker).GetField("lerpTick", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? PawnFlightCheckFlyAnimationMethod =
        typeof(Pawn_FlightTracker).GetMethod("CheckFlyAnimation", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);

    private static readonly AccessTools.FieldRef<CompPowerPlantWind, float>? WindPlantSpinPositionRef =
        TryCreateFieldRef<CompPowerPlantWind, float>(WindPlantSpinPositionField, "spinPosition");
    private static readonly AccessTools.FieldRef<CompPowerPlantWater, float>? WaterPlantSpinPositionRef =
        TryCreateFieldRef<CompPowerPlantWater, float>(WaterPlantSpinPositionField, "spinPosition");
    private static readonly AccessTools.FieldRef<CompPowerPlantWater, float>? WaterPlantSpinRateRef =
        TryCreateFieldRef<CompPowerPlantWater, float>(WaterPlantSpinRateField, "spinRate");
    private static readonly AccessTools.FieldRef<Pawn_FlightTracker, int>? PawnFlightLerpTickRef =
        TryCreateFieldRef<Pawn_FlightTracker, int>(PawnFlightLerpTickField, "lerpTick");
    private static readonly Func<Pawn_FlightTracker, int>? PawnFlightStateGetter =
        TryCreateEnumAsIntGetter<Pawn_FlightTracker>(PawnFlightStateField);
    private static readonly Action<Pawn_FlightTracker>? PawnFlightCheckFlyAnimationDelegate =
        TryCreateMethodDelegate<Pawn_FlightTracker>(PawnFlightCheckFlyAnimationMethod);

    private static AccessTools.FieldRef<TOwner, TField>? TryCreateFieldRef<TOwner, TField>(FieldInfo? fi, string fieldName)
        where TOwner : class
    {
        if (fi == null)
            return null;
        try
        {
            return AccessTools.FieldRefAccess<TOwner, TField>(fieldName);
        }
        catch
        {
            return null;
        }
    }

    private static Func<TOwner, int>? TryCreateEnumAsIntGetter<TOwner>(FieldInfo? fi)
        where TOwner : class
    {
        if (fi == null || !fi.FieldType.IsEnum)
            return null;
        try
        {
            var dm = new DynamicMethod(
                $"RimCoop_Get_{typeof(TOwner).Name}_{fi.Name}",
                typeof(int),
                [typeof(TOwner)],
                typeof(ClientVisualTicker),
                skipVisibility: true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fi);
            Type underlying = Enum.GetUnderlyingType(fi.FieldType);
            if (underlying != typeof(int) && underlying != typeof(uint))
                il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ret);
            return (Func<TOwner, int>)dm.CreateDelegate(typeof(Func<TOwner, int>));
        }
        catch
        {
            return null;
        }
    }

    private static Action<TOwner>? TryCreateMethodDelegate<TOwner>(MethodInfo? mi)
        where TOwner : class
    {
        if (mi == null)
            return null;
        try
        {
            return AccessTools.MethodDelegate<Action<TOwner>>(mi);
        }
        catch
        {
            return null;
        }
    }
    private static readonly FieldInfo? MusicalInstrumentSoundPlayingField =
        typeof(Building_MusicalInstrument).GetField("soundPlaying", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CompLightballRotationMoteField =
        typeof(CompLightball).GetField("rotationMote", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CompLightballLightsMoteField =
        typeof(CompLightball).GetField("lightsMote", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CompLightballInRitualField =
        typeof(CompLightball).GetField("inRitual", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CompLightballNumSpeakersField =
        typeof(CompLightball).GetField("numActiveSpeakers", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CompLightballSoundToPlayField =
        typeof(CompLightball).GetField("soundToPlay", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CompLoudspeakerLightsMoteField =
        typeof(CompLoudspeaker).GetField("lightsMote", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CompLoudspeakerInRitualField =
        typeof(CompLoudspeaker).GetField("inRitual", BindingFlags.Instance | BindingFlags.NonPublic);
    private const float WindTurbineSpinRateFactor = 0.035f;
    private const float WatermillSpinRateFactor = 1f / 150f;

    private static float _visualTickAccumulator;
    private static int _recentMemoryTickCounter;
    private static readonly List<Thing> MoteSnapshotBuffer = new(64);
    private static readonly HashSet<SkyOverlay> TickedSkyOverlaysScratch = new();
    private static readonly List<Projectile> TrackedVisualProjectiles = new(64);
    private static readonly HashSet<Projectile> TrackedVisualProjectileSet = new();
    private static readonly Dictionary<int, MoteProgressBar> ClientProgressBars = new(32);
    private static readonly HashSet<Mote> ClientProgressBarSet = new();
    private static readonly Dictionary<int, MapVisualBuildingCache> MapBuildingCaches = new();

    private sealed class MapVisualBuildingCache
    {
        public int LastColonistCount = -1;
        public int LastNonColonistCount = -1;
        public long LastRefreshMs;
        public readonly List<Building_Door> Doors = new();
        public readonly List<Building_TurretGun> Turrets = new();
        public readonly List<Building_MusicalInstrument> Instruments = new();
        public readonly List<CompPowerPlantWind> WindPlants = new();
        public readonly List<CompPowerPlantWater> WaterPlants = new();
        public readonly List<CompLightball> Lightballs = new();
        public readonly List<CompLoudspeaker> Loudspeakers = new();
        public readonly List<CompPowerPlantSolar> SolarPlants = new();
        public readonly List<CompPowerPlantElectroharvester> Electroharvesters = new();
        public readonly List<CompSchedule> Schedules = new();

        public void Clear()
        {
            Doors.Clear();
            Turrets.Clear();
            Instruments.Clear();
            WindPlants.Clear();
            WaterPlants.Clear();
            Lightballs.Clear();
            Loudspeakers.Clear();
            SolarPlants.Clear();
            Electroharvesters.Clear();
            Schedules.Clear();
        }
    }

    public static int TrackedVisualProjectileCount => TrackedVisualProjectiles.Count;
    public static int ClientProgressBarCount => ClientProgressBars.Count;

    /// <summary>
    /// ARCH-U23: Shared visual render clock primitives consumed by MapVisualAdapter and PawnVisualRegistry
    /// so third-party visual adapters share a single deterministic playback clock with ClientVisualTicker.
    /// </summary>
    internal static float? VisualRealtimeSecondsOverrideForTest;
    internal static float CurrentRealtimeSeconds => VisualRealtimeSecondsOverrideForTest ?? Time.time;

    internal static int ResolvePlaybackTick(int sampleTick) =>
        Math.Max(sampleTick, Current.Game?.tickManager?.TicksGame ?? sampleTick);

    internal static int ClampVisualTickDelta(long previousTick, long targetTick, int maxSteps = 6) =>
        (int)Math.Clamp(targetTick - previousTick, 0, maxSteps);

    public static void Reset()
    {
        VisualRealtimeSecondsOverrideForTest = null;
        _visualTickAccumulator = 0f;
        _recentMemoryTickCounter = 0;
        for (int i = TrackedVisualProjectiles.Count - 1; i >= 0; i--)
        {
            var proj = TrackedVisualProjectiles[i];
            try
            {
                if (proj != null && !proj.Destroyed && proj.Spawned)
                    proj.Destroy(DestroyMode.Vanish);
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch13", ex);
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
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch14", ex);
            }
        }
        ClientProgressBars.Clear();
        ClientProgressBarSet.Clear();
        MapBuildingCaches.Clear();
        MoteSnapshotBuffer.Clear();
        TickedSkyOverlaysScratch.Clear();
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

    private static readonly ConcurrentDictionary<Type, bool> SerializedLaunchStateCache = new();

    /// <summary>
    /// Returns true when a Projectile concrete type declares custom visual rendering overrides
    /// (Graphic / DrawMat / DrawAt / DrawPos / ExactPosition / ExactRotation) outside Verse/RimWorld,
    /// OR declares its own ExposeData() AND defines instance fields of its own (beyond vanilla
    /// Projectile/Bullet fields). Projectiles that only override ExposeData() to scribe inherited
    /// vanilla fields for impact/damage calculations (with no custom rendering override and no
    /// subclass instance fields) are purely visual on Mirror Client and should be instantiated via
    /// ThingMaker.MakeThing(def) instead of Scribe XML roundtripping.
    /// </summary>
    public static bool NeedsSerializedLaunchState(Type? projectileType)
    {
        if (projectileType == null || !typeof(Projectile).IsAssignableFrom(projectileType))
            return false;

        return SerializedLaunchStateCache.GetOrAdd(projectileType, static t =>
        {
            var graphicDecl = t.GetProperty(nameof(Thing.Graphic), BindingFlags.Instance | BindingFlags.Public)?.GetMethod?.DeclaringType;
            if (IsCustomNonVanillaDeclaringType(graphicDecl))
                return true;

            var drawMatDecl = t.GetProperty(nameof(Projectile.DrawMat), BindingFlags.Instance | BindingFlags.Public)?.GetMethod?.DeclaringType;
            if (IsCustomNonVanillaDeclaringType(drawMatDecl))
                return true;

            var drawAtDecl = t.GetMethod("DrawAt", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.DeclaringType;
            if (IsCustomNonVanillaDeclaringType(drawAtDecl))
                return true;

            var drawPosDecl = t.GetProperty(nameof(Thing.DrawPos), BindingFlags.Instance | BindingFlags.Public)?.GetMethod?.DeclaringType;
            if (IsCustomNonVanillaDeclaringType(drawPosDecl))
                return true;

            var exactPosDecl = t.GetProperty(nameof(Projectile.ExactPosition), BindingFlags.Instance | BindingFlags.Public)?.GetMethod?.DeclaringType;
            if (IsCustomNonVanillaDeclaringType(exactPosDecl))
                return true;

            var exactRotDecl = t.GetProperty(nameof(Projectile.ExactRotation), BindingFlags.Instance | BindingFlags.Public)?.GetMethod?.DeclaringType;
            if (IsCustomNonVanillaDeclaringType(exactRotDecl))
                return true;

            var exposeDecl = t.GetMethod(nameof(Thing.ExposeData), BindingFlags.Instance | BindingFlags.Public)?.DeclaringType;
            if (exposeDecl != null &&
                exposeDecl != typeof(Thing) &&
                exposeDecl != typeof(ThingWithComps) &&
                exposeDecl != typeof(Projectile) &&
                exposeDecl != typeof(Projectile_Explosive) &&
                exposeDecl != typeof(Projectile_SpawnsThing) &&
                HasCustomNonVanillaInstanceFields(t))
            {
                return true;
            }

            return false;
        });
    }

    private static bool HasCustomNonVanillaInstanceFields(Type type)
    {
        for (Type? cur = type; cur != null && cur != typeof(Projectile) && cur != typeof(ThingWithComps) && cur != typeof(Thing); cur = cur.BaseType)
        {
            if (!IsCustomNonVanillaDeclaringType(cur))
                continue;

            var fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (fields.Length > 0)
                return true;
        }

        return false;
    }

    private static bool IsCustomNonVanillaDeclaringType(Type? decl)
    {
        if (decl == null) return false;
        string? ns = decl.Namespace;
        if (string.IsNullOrEmpty(ns)) return true;
        return !ns.Equals("Verse", StringComparison.Ordinal) &&
               !ns.StartsWith("Verse.", StringComparison.Ordinal) &&
               !ns.Equals("RimWorld", StringComparison.Ordinal) &&
               !ns.StartsWith("RimWorld.", StringComparison.Ordinal);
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
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch15", ex);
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
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch16", ex);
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
                try { projectile.Destroy(DestroyMode.Vanish); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch1", ex); }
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
            catch (Exception drawEx)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.StepVisualProjectile.DrawPos", drawEx);
                // PLAY-41: Never leave a projectile whose ExactPosition/DrawPos throws alive in DynamicDrawManager.
                try { projectile.Destroy(DestroyMode.Vanish); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch2", ex); }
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
            AssignClientVisualThingId(bar);
            GenSpawn.Spawn(bar, cell, map);
            ClientProgressBars[barKey] = bar;
            ClientProgressBarSet.Add(bar);
        }

        float y = bar.def != null ? bar.def.Altitude : bar.exactPosition.y;
        bar.exactPosition = new Vector3(x, y, z);
        bar.progress = Math.Clamp(progress, 0f, 1f);
        bar.offsetZ = offsetZ;
        bar.alwaysShow = alwaysShow;
        try { bar.Maintain(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch3", ex); }
    }

    public static void PruneRemovedMapId(int mapId)
    {
        if (mapId >= 0)
            MapBuildingCaches.Remove(mapId);

        for (int i = TrackedVisualProjectiles.Count - 1; i >= 0; i--)
        {
            var proj = TrackedVisualProjectiles[i];
            if (proj == null || proj.Destroyed || !proj.Spawned || (mapId >= 0 && proj.Map?.uniqueID == mapId))
            {
                TrackedVisualProjectiles.RemoveAt(i);
                if (proj != null)
                    TrackedVisualProjectileSet.Remove(proj);
            }
        }

        if (ClientProgressBars.Count > 0)
        {
            List<int>? staleKeys = null;
            foreach (var kv in ClientProgressBars)
            {
                var bar = kv.Value;
                if (bar == null || bar.Destroyed || !bar.Spawned || (mapId >= 0 && bar.Map?.uniqueID == mapId))
                    (staleKeys ??= new List<int>()).Add(kv.Key);
            }
            if (staleKeys != null)
            {
                for (int i = 0; i < staleKeys.Count; i++)
                {
                    if (ClientProgressBars.TryGetValue(staleKeys[i], out var bar))
                    {
                        ClientProgressBars.Remove(staleKeys[i]);
                        if (bar != null)
                            ClientProgressBarSet.Remove(bar);
                    }
                }
            }
        }
    }

    public static void PruneRemovedMapVisuals(Map? removedMap)
    {
        if (removedMap != null)
            MapBuildingCaches.Remove(removedMap.uniqueID);
        for (int i = TrackedVisualProjectiles.Count - 1; i >= 0; i--)
        {
            var proj = TrackedVisualProjectiles[i];
            if (proj == null || proj.Destroyed || !proj.Spawned || (removedMap != null && ReferenceEquals(proj.Map, removedMap)))
            {
                TrackedVisualProjectiles.RemoveAt(i);
                if (proj != null)
                    TrackedVisualProjectileSet.Remove(proj);
            }
        }

        if (ClientProgressBars.Count > 0)
        {
            List<int>? staleKeys = null;
            foreach (var kv in ClientProgressBars)
            {
                var bar = kv.Value;
                if (bar == null || bar.Destroyed || !bar.Spawned || (removedMap != null && ReferenceEquals(bar.Map, removedMap)))
                    (staleKeys ??= new List<int>()).Add(kv.Key);
            }
            if (staleKeys != null)
            {
                for (int i = 0; i < staleKeys.Count; i++)
                {
                    if (ClientProgressBars.TryGetValue(staleKeys[i], out var bar))
                    {
                        ClientProgressBars.Remove(staleKeys[i]);
                        if (bar != null)
                            ClientProgressBarSet.Remove(bar);
                    }
                }
            }
        }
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
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch17", ex);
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
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch18", ex);
            }
        }

        return fallback;
    }

    public static bool StepDoorVisualTicks(Building_Door? door, int steps = 1, int fallbackTicksToOpen = 45)
    {
        if (door == null || steps <= 0 || DoorTicksSinceOpenField == null)
            return false;

        bool changed = false;
        if (door is Building_MultiTileDoor multiDoor &&
            MultiTileDoorTmpStuckOpenField != null &&
            BuildingDoorStuckOpenProp != null &&
            multiDoor.Spawned && multiDoor.Map?.thingGrid != null && multiDoor.def != null)
        {
            bool stuckNow = BuildingDoorStuckOpenProp.GetValue(multiDoor) is true;
            bool prevStuck = MultiTileDoorTmpStuckOpenField.GetValue(multiDoor) is true;
            if (stuckNow != prevStuck)
            {
                MultiTileDoorTmpStuckOpenField.SetValue(multiDoor, stuckNow);
                changed = true;
            }
        }

        int cur = GetDoorTicksSinceOpen(door);
        int targetMax = ResolveDoorTicksToOpen(door, fallbackTicksToOpen);
        int next = door.Open
            ? Math.Min(targetMax, cur + steps)
            : Math.Max(0, cur - steps);

        if (next == cur)
            return changed;

        DoorTicksSinceOpenField.SetValue(door, next);
        if (door.Spawned && door.Map != null &&
            door.def != null && door.def.drawerType != DrawerType.RealtimeOnly)
        {
            try { door.Map.mapDrawer?.MapMeshDirty(door.Position, MapMeshFlagDefOf.Things); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch4", ex); }
        }

        return true;
    }

    public static void UpdateOnMainThread(float deltaTime)
    {
        if (!RimCoopSession.IsMirrorClient ||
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
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch19", ex);
        }

        // PLAY-41 & Multi-map: Even while paused, DynamicDrawManager and minimap overlays render spawned Projectiles.
        // Sweep corrupt/unconfigured projectiles across ALL live maps so off-screen maps cannot leak into the global cap.
        var allMaps = Current.Game?.Maps;
        if (allMaps != null && allMaps.Count > 0)
        {
            for (int m = 0; m < allMaps.Count; m++)
            {
                var liveMap = allMaps[m];
                if (liveMap != null && !liveMap.Disposed &&
                    liveMap.listerThings?.ThingsInGroup(ThingRequestGroup.Projectile) is { Count: > 0 })
                {
                    MirrorSyncRuntime.RunVisualPlayback(() => SanitizeMapProjectiles(liveMap));
                }
            }
        }
        else if (Find.CurrentMap is { } fallbackCurMap &&
                 fallbackCurMap.listerThings?.ThingsInGroup(ThingRequestGroup.Projectile) is { Count: > 0 })
        {
            MirrorSyncRuntime.RunVisualPlayback(() => SanitizeMapProjectiles(fallbackCurMap));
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
        if (steps > MaxVisualStepsPerFrame)
        {
            steps = MaxVisualStepsPerFrame;
            _visualTickAccumulator = 0f;
        }

        _recentMemoryTickCounter += steps;
        bool refreshRecentMemory = false;
        if (_recentMemoryTickCounter >= 60)
        {
            _recentMemoryTickCounter %= 60;
            refreshRecentMemory = true;
        }

        if (allMaps != null && allMaps.Count > 0)
        {
            for (int m = 0; m < allMaps.Count; m++)
            {
                var liveMap = allMaps[m];
                if (liveMap != null && !liveMap.Disposed)
                    StepMapVisuals(liveMap, steps, refreshRecentMemory, sanitizeProjectiles: false);
            }
        }
        else if (Find.CurrentMap is { } map)
        {
            StepMapVisuals(map, steps, refreshRecentMemory, sanitizeProjectiles: false);
        }
    }

    public static void StepMapVisuals(Map? map, int steps = 1, bool refreshRecentMemory = false) =>
        StepMapVisuals(map, steps, refreshRecentMemory, sanitizeProjectiles: true);

    private static void StepMapVisuals(Map? map, int steps, bool refreshRecentMemory, bool sanitizeProjectiles)
    {
        if (map == null || steps <= 0)
            return;

        MirrorSyncRuntime.RunVisualPlayback(() =>
        {
            bool isCurrentMap = Current.Game == null || ReferenceEquals(map, Find.CurrentMap);
            StepCachedMapBuildingVisuals(map, steps, refreshRecentMemory, isCurrentMap);
            StepSkyfallersAndFlyers(map.listerThings, steps);
            var spawnedPawns = map.mapPawns?.AllPawnsSpawned;
            StepPawnStances(spawnedPawns, steps);
            StepPawnFlights(spawnedPawns, steps);
            if (isCurrentMap && Find.CameraDriver != null && spawnedPawns != null && spawnedPawns.Count > 0)
            {
                StepPawnPostTickVisuals(spawnedPawns, Find.CameraDriver.CurrentViewRect.ExpandedBy(3), steps);
            }
            if (refreshRecentMemory)
                StepPawnRecentMemories(map.mapPawns?.AllHumanlikeSpawned);
            if (sanitizeProjectiles)
                SanitizeMapProjectiles(map);
            StepTrackedProjectilesForMap(map, steps);

            MoteSnapshotBuffer.Clear();
            try
            {
                CollectNonRealTimeMotes(map.listerThings, MoteSnapshotBuffer);
                bool tickWeatherOverlays = Current.Game == null || ReferenceEquals(map, Find.CurrentMap);

                int envSteps = Math.Min(steps, MaxVisualStepsPerFrame);
                for (int s = 0; s < envSteps; s++)
                {
                    try { map.windManager?.WindManagerTick(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch5", ex); }
                    try { map.flecks?.FleckManagerTick(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch6", ex); }
                    if (tickWeatherOverlays)
                        StepWeatherAndConditionOverlays(map);

                    for (int i = 0; i < MoteSnapshotBuffer.Count; i++)
                    {
                        if (MoteSnapshotBuffer[i] is Mote { Spawned: true, Destroyed: false } mote)
                        {
                            try { mote.DoTick(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch7", ex); }
                        }
                    }
                }

                StepWeatherAmbientSounds(map);
            }
            finally
            {
                MoteSnapshotBuffer.Clear();
            }
        });
    }

    internal static void StepWeatherAndConditionOverlays(Map? map)
    {
        if (map == null)
            return;

        TickedSkyOverlaysScratch.Clear();
        try
        {
            var wm = map.weatherManager;
            if (wm != null)
            {
                float curLerp = wm.TransitionLerpFactor;
                TickWeatherWorkerOverlays(map, wm.curWeather, curLerp);
                if (curLerp < 1f && wm.lastWeather != null)
                    TickWeatherWorkerOverlays(map, wm.lastWeather, 1f - curLerp);
            }

            TickConditionManagerOverlays(map, map.gameConditionManager);
        }
        finally
        {
            TickedSkyOverlaysScratch.Clear();
        }
    }

    private static void TickWeatherWorkerOverlays(Map map, WeatherDef? weather, float lerpFactor)
    {
        if (weather?.workerClass == null)
            return;
        var overlays = weather.Worker?.overlays;
        if (overlays == null)
            return;
        for (int i = 0; i < overlays.Count; i++)
        {
            var overlay = overlays[i];
            if (overlay != null && TickedSkyOverlaysScratch.Add(overlay))
                overlay.TickOverlay(map, lerpFactor);
        }
    }

    private static void TickConditionManagerOverlays(Map map, GameConditionManager? mgr)
    {
        bool hasWorldGrid = Current.Game?.World?.grid != null;
        while (mgr != null)
        {
            var conditions = mgr.ActiveConditions;
            if (conditions != null)
            {
                for (int i = 0; i < conditions.Count; i++)
                {
                    var cond = conditions[i];
                    if (cond == null)
                        continue;
                    if (cond.def != null && hasWorldGrid && !cond.CanApplyOnMap(map))
                        continue;
                    var overlays = cond.SkyOverlays(map);
                    if (overlays == null)
                        continue;
                    for (int j = 0; j < overlays.Count; j++)
                    {
                        var overlay = overlays[j];
                        if (overlay != null && TickedSkyOverlaysScratch.Add(overlay))
                            overlay.TickOverlay(map, 1f);
                    }
                }
            }
            mgr = (mgr.ownerMap != null && Current.Game?.World != null) ? mgr.Parent : null;
        }
    }

    internal static void StepWeatherAmbientSounds(Map? map)
    {
        if (map?.weatherManager?.curWeather?.ambientSounds == null || Find.SoundRoot == null)
            return;
        if (!ReferenceEquals(map, Find.CurrentMap))
            return;
        WeatherManagerAmbientSoundsTickMethod?.Invoke(map.weatherManager, null);
    }

    /// <summary>
    /// PLAY-03: Collects spawned non-realTime Motes in O(numDefsOnMap) via ListerThings.listsByDef
    /// instead of linearly scanning all 30k+ map things up to 6 times per frame.
    /// </summary>
    internal static void ApplyVisualPawnAimStance(
        Pawn? pawn,
        byte stanceKind,
        LocalTargetInfo focusTarg,
        int ticksLeft,
        float pieSizeFactor,
        bool drawAimPie,
        bool neverAimWeapon)
    {
        if (pawn?.stances == null)
            return;

        if (stanceKind == 0 || ticksLeft <= 0)
        {
            pawn.stances.curStance = new Stance_Mobile { stanceTracker = pawn.stances };
            return;
        }

        if (stanceKind == 1)
        {
            var warmup = Current.Game?.tickManager != null
                ? new Stance_Warmup()
                : (Stance_Warmup)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Stance_Warmup));
            warmup.stanceTracker = pawn.stances;
            warmup.ticksLeft = ticksLeft;
            warmup.focusTarg = focusTarg;
            warmup.neverAimWeapon = neverAimWeapon;
            warmup.verb = null;
            StanceWarmupDrawAimPieField?.SetValue(warmup, drawAimPie);
            StanceBusyPieSizeFactorField?.SetValue(warmup, pieSizeFactor > 0f ? pieSizeFactor : 1f);
            pawn.stances.curStance = warmup;
            return;
        }

        if (stanceKind == 2)
        {
            var cooldown = Current.Game?.tickManager != null
                ? new Stance_Cooldown()
                : (Stance_Cooldown)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Stance_Cooldown));
            cooldown.stanceTracker = pawn.stances;
            cooldown.ticksLeft = ticksLeft;
            cooldown.focusTarg = focusTarg;
            cooldown.neverAimWeapon = neverAimWeapon;
            cooldown.verb = null;
            pawn.stances.curStance = cooldown;
        }
    }

    internal static void RefreshPawnRecentMemory(Pawn? pawn)
    {
        if (pawn == null || !pawn.Spawned || pawn.Destroyed || Current.Game?.tickManager == null)
            return;
        var map = pawn.Map;
        if (map == null || !pawn.Position.InBounds(map))
            return;
        if (pawn.mindState != null &&
            map.gasGrid != null &&
            map.gasGrid.DensityAt(pawn.Position, GasType.RotStink) > 0 &&
            GasUtility.IsAffectedByExposure(pawn))
        {
            pawn.mindState.lastRotStinkTick = Current.Game.tickManager.TicksGame;
        }
        var mem = pawn.needs?.mood?.recentMemory;
        if (mem == null || map.glowGrid == null || map.regionGrid == null)
            return;
        mem.RecentMemoryInterval();
    }

    internal static void StepPawnRecentMemories(IReadOnlyList<Pawn>? pawns)
    {
        if (pawns == null || pawns.Count == 0 || Current.Game?.tickManager == null)
            return;
        for (int i = 0; i < pawns.Count; i++)
        {
            RefreshPawnRecentMemory(pawns[i]);
            ThingScribeSerializer.RefreshSituationalThoughts(pawns[i]);
        }
    }

    internal static void StepPawnStances(IReadOnlyList<Pawn>? pawns, int steps)
    {
        if (pawns == null || pawns.Count == 0 || steps <= 0)
            return;

        for (int i = 0; i < pawns.Count; i++)
        {
            Pawn pawn = pawns[i];
            if (pawn == null || !pawn.Spawned || pawn.Destroyed || pawn.stances == null)
                continue;
            if (pawn.stances.curStance is Stance_Busy busy)
            {
                busy.ticksLeft -= steps;
                if (busy.ticksLeft <= 0)
                {
                    pawn.stances.curStance = new Stance_Mobile { stanceTracker = pawn.stances };
                }
            }
        }
    }

    internal static void StepSkyfallersAndFlyers(ListerThings? listerThings, int steps)
    {
        if (listerThings == null || steps <= 0)
            return;

        if (ListerThingsListsByDefField?.GetValue(listerThings) is Dictionary<ThingDef, List<Thing>> listsByDef)
        {
            foreach (KeyValuePair<ThingDef, List<Thing>> kv in listsByDef)
            {
                Type? tc = kv.Key?.thingClass;
                if (tc == null) continue;
                bool isSkyfaller = typeof(Skyfaller).IsAssignableFrom(tc);
                bool isFlyer = !isSkyfaller && typeof(PawnFlyer).IsAssignableFrom(tc);
                if (!isSkyfaller && !isFlyer) continue;

                List<Thing>? bucket = kv.Value;
                if (bucket == null || bucket.Count == 0) continue;
                for (int i = 0; i < bucket.Count; i++)
                {
                    StepSingleAirborneVisual(bucket[i], steps);
                }
            }
            return;
        }

        List<Thing>? allThings = listerThings.AllThings;
        if (allThings is not { Count: > 0 })
            return;
        for (int i = 0; i < allThings.Count; i++)
        {
            StepSingleAirborneVisual(allThings[i], steps);
        }
    }

    private static void StepSingleAirborneVisual(Thing? thing, int steps)
    {
        if (thing == null || !thing.Spawned || thing.Destroyed)
            return;

        if (thing is Skyfaller sky)
        {
            if (sky.def?.skyfaller?.reversed == true)
            {
                int leave = Math.Max(1, sky.LeaveMapAfterTicks);
                sky.ticksToImpact = Math.Min(leave, sky.ticksToImpact + steps);
                sky.ageTicks = Math.Min(leave, sky.ageTicks + steps);
            }
            else
            {
                sky.ticksToImpact = Math.Max(0, sky.ticksToImpact - steps);
                sky.ageTicks += steps;
            }
        }
        else if (thing is PawnFlyer flyer && PawnFlyerTicksFlyingField != null && PawnFlyerTicksFlightTimeField != null)
        {
            int cur = PawnFlyerTicksFlyingField.GetValue(flyer) is int f ? f : 0;
            int max = PawnFlyerTicksFlightTimeField.GetValue(flyer) is int m ? m : 0;
            if (max > 0 && cur < max)
            {
                PawnFlyerTicksFlyingField.SetValue(flyer, Math.Min(max, cur + steps));
            }
        }
    }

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
                catch (Exception ex)
                {
                    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch20", ex);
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
                    catch (Exception ex)
                    {
                        SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch21", ex);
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

    private static void StepCachedMapBuildingVisuals(Map map, int steps, bool refreshPeriodic, bool isCurrentMap)
    {
        var lister = map.listerBuildings;
        if (lister == null)
            return;

        var colonist = lister.allBuildingsColonist;
        var nonColonist = lister.allBuildingsNonColonist;
        int colonistCount = colonist?.Count ?? 0;
        int nonColonistCount = nonColonist?.Count ?? 0;
        long nowMs = Environment.TickCount64;

        if (!MapBuildingCaches.TryGetValue(map.uniqueID, out var cache))
        {
            cache = new MapVisualBuildingCache();
            MapBuildingCaches[map.uniqueID] = cache;
        }

        if (cache.LastRefreshMs == 0 ||
            refreshPeriodic ||
            cache.LastColonistCount != colonistCount ||
            cache.LastNonColonistCount != nonColonistCount ||
            nowMs - cache.LastRefreshMs >= BuildingCacheRefreshIntervalMs)
        {
            cache.Clear();
            CollectAnimatedBuildingsIntoCache(colonist, cache);
            CollectAnimatedBuildingsIntoCache(nonColonist, cache);
            cache.LastColonistCount = colonistCount;
            cache.LastNonColonistCount = nonColonistCount;
            cache.LastRefreshMs = nowMs;
        }

        int ticksGame = Current.Game?.tickManager?.TicksGame ?? 0;
        bool hasWorldGrid = Current.Game?.tickManager != null && Current.Game.World?.grid != null;

        for (int i = 0; i < cache.Doors.Count; i++)
        {
            var door = cache.Doors[i];
            if (door != null && !door.Destroyed && door.Spawned)
                StepDoorVisualTicks(door, steps);
        }

        for (int i = 0; i < cache.Turrets.Count; i++)
        {
            var turret = cache.Turrets[i];
            if (turret != null && !turret.Destroyed && turret.Spawned)
                StepTurretTopVisual(turret, steps, ticksGame);
        }

        for (int i = 0; i < cache.Instruments.Count; i++)
        {
            var instrument = cache.Instruments[i];
            if (instrument != null && !instrument.Destroyed && instrument.Spawned)
                StepMusicalInstrumentVisual(instrument, isCurrentMap);
        }

        for (int i = 0; i < cache.WindPlants.Count; i++)
        {
            var wind = cache.WindPlants[i];
            if (wind.parent != null && !wind.parent.Destroyed && wind.parent.Spawned)
                StepWindTurbineSpin(wind, steps);
        }

        for (int i = 0; i < cache.WaterPlants.Count; i++)
        {
            var water = cache.WaterPlants[i];
            if (water.parent != null && !water.parent.Destroyed && water.parent.Spawned)
                StepWatermillSpin(water, steps);
        }

        for (int i = 0; i < cache.Lightballs.Count; i++)
        {
            var lb = cache.Lightballs[i];
            if (lb.parent != null && !lb.parent.Destroyed && lb.parent.Spawned)
                StepLightballVisual(lb, refreshPeriodic, isCurrentMap);
        }

        for (int i = 0; i < cache.Loudspeakers.Count; i++)
        {
            var sp = cache.Loudspeakers[i];
            if (sp.parent != null && !sp.parent.Destroyed && sp.parent.Spawned)
                StepLoudspeakerVisual(sp, refreshPeriodic);
        }

        if (refreshPeriodic)
        {
            for (int i = 0; i < cache.SolarPlants.Count; i++)
            {
                var solar = cache.SolarPlants[i];
                if (solar.parent != null && !solar.parent.Destroyed && solar.parent.Spawned &&
                    solar.props != null && solar.parent.Map?.skyManager != null && solar.parent.Map.roofGrid != null)
                {
                    solar.UpdateDesiredPowerOutput();
                }
            }

            for (int i = 0; i < cache.Electroharvesters.Count; i++)
            {
                var electro = cache.Electroharvesters[i];
                if (electro.parent != null && !electro.parent.Destroyed && electro.parent.Spawned &&
                    electro.props != null && electro.parent.Map != null)
                {
                    electro.UpdateDesiredPowerOutput();
                }
            }

            if (hasWorldGrid)
            {
                for (int i = 0; i < cache.Schedules.Count; i++)
                {
                    var schedule = cache.Schedules[i];
                    if (schedule.parent != null && !schedule.parent.Destroyed && schedule.parent.Spawned &&
                        schedule.props != null)
                    {
                        schedule.RecalculateAllowed();
                    }
                }
            }
        }
    }

    private static void CollectAnimatedBuildingsIntoCache(List<Building>? buildings, MapVisualBuildingCache cache)
    {
        if (buildings == null)
            return;

        for (int i = 0; i < buildings.Count; i++)
        {
            Building? b = buildings[i];
            if (b == null || b.Destroyed || !b.Spawned)
                continue;

            if (b is Building_Door door)
                cache.Doors.Add(door);
            else if (b is Building_TurretGun turret)
                cache.Turrets.Add(turret);
            else if (b is Building_MusicalInstrument instrument)
                cache.Instruments.Add(instrument);

            var comps = b.AllComps;
            if (comps == null)
                continue;

            for (int c = 0; c < comps.Count; c++)
            {
                ThingComp comp = comps[c];
                if (comp is CompPowerPlantWind wind)
                    cache.WindPlants.Add(wind);
                else if (comp is CompPowerPlantWater water)
                    cache.WaterPlants.Add(water);
                else if (comp is CompLightball lightball)
                    cache.Lightballs.Add(lightball);
                else if (comp is CompLoudspeaker speaker)
                    cache.Loudspeakers.Add(speaker);
                else if (comp is CompPowerPlantSolar solar)
                    cache.SolarPlants.Add(solar);
                else if (comp is CompPowerPlantElectroharvester electro)
                    cache.Electroharvesters.Add(electro);
                else if (comp is CompSchedule schedule)
                    cache.Schedules.Add(schedule);
            }
        }
    }

    internal static void StepWindTurbineSpin(CompPowerPlantWind? wind, int steps)
    {
        if (wind == null || steps <= 0 || WindPlantSpinPositionRef == null)
            return;
        if (!wind.PowerOn || wind.PowerOutput <= 0.01f || wind.Props == null)
            return;
        float maxOutput = -wind.Props.PowerConsumption * 1.5f;
        if (maxOutput <= 0.001f)
            return;
        ref float cur = ref WindPlantSpinPositionRef(wind);
        cur += (wind.PowerOutput / maxOutput) * WindTurbineSpinRateFactor * steps;
    }

    internal static void StepWatermillSpin(CompPowerPlantWater? water, int steps)
    {
        if (water == null || steps <= 0 || WaterPlantSpinPositionRef == null)
            return;
        if (water.PowerOutput <= 0.01f)
            return;
        const float TwoPi = MathF.PI * 2f;
        ref float cur = ref WaterPlantSpinPositionRef(water);
        float rate = WaterPlantSpinRateRef != null ? WaterPlantSpinRateRef(water) : 1f;
        float next = (cur + WatermillSpinRateFactor * rate * steps) % TwoPi;
        if (next < 0f) next += TwoPi;
        cur = next;
    }

    internal static void StepPawnFlightVisual(Pawn? pawn, int steps)
    {
        var flight = pawn?.flight;
        if (flight == null || steps <= 0 || PawnFlightStateGetter == null || PawnFlightLerpTickRef == null)
            return;
        int state = PawnFlightStateGetter(flight);
        if (state is 2 or 3)
        {
            ref int cur = ref PawnFlightLerpTickRef(flight);
            if (cur < 50)
                cur = Math.Min(50, cur + steps);
        }
        if (pawn!.Drawer?.renderer != null && PawnFlightCheckFlyAnimationDelegate != null)
        {
            try { PawnFlightCheckFlyAnimationDelegate(flight); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch8", ex); }
        }
    }

    private static void StepPawnFlights(IReadOnlyList<Pawn>? pawns, int steps)
    {
        if (pawns == null || steps <= 0) return;
        for (int i = 0; i < pawns.Count; i++)
        {
            var p = pawns[i];
            if (p != null && !p.Destroyed && p.Spawned && p.flight != null)
                StepPawnFlightVisual(p, steps);
        }
    }

    internal static void StepPawnPostTickVisuals(IReadOnlyList<Pawn>? pawns, CellRect viewRect, int steps)
    {
        if (pawns == null || pawns.Count == 0 || steps <= 0)
            return;
        Rand.PushState();
        try
        {
            for (int i = 0; i < pawns.Count; i++)
            {
                var p = pawns[i];
                if (p == null || p.Destroyed || !p.Spawned || p.Suspended || !viewRect.Contains(p.Position))
                    continue;
                try { p.Drawer?.ProcessPostTickVisuals(steps); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch9", ex); }
            }
        }
        finally
        {
            Rand.PopState();
        }
    }

    internal static void StepMusicalInstrumentVisual(Building_MusicalInstrument? instrument, bool isCurrentMap)
    {
        if (instrument == null || MusicalInstrumentSoundPlayingField == null)
            return;
        var sustainer = MusicalInstrumentSoundPlayingField.GetValue(instrument) as Sustainer;
        if (instrument.IsBeingPlayed && isCurrentMap && instrument.Spawned && instrument.Map != null && instrument.def?.soundPlayInstrument != null)
        {
            if (sustainer == null || sustainer.Ended)
            {
                try
                {
                    sustainer = instrument.def.soundPlayInstrument.TrySpawnSustainer(
                        SoundInfo.InMap(new TargetInfo(instrument.Position, instrument.Map), MaintenanceType.PerTick));
                    MusicalInstrumentSoundPlayingField.SetValue(instrument, sustainer);
                }
                catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch10", ex); }
            }
            try { sustainer?.Maintain(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch11", ex); }
        }
        else if (sustainer != null)
        {
            try { if (!sustainer.Ended) sustainer.End(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientVisualTicker.Catch12", ex); }
            MusicalInstrumentSoundPlayingField.SetValue(instrument, null);
        }
    }

    private static void StepLightballVisual(CompLightball lightball, bool refreshPeriodic, bool isCurrentMap)
    {
        var parent = lightball.parent;
        if (parent == null || !parent.Spawned || parent.Map == null || CompLightballInRitualField == null)
            return;
        int numSpeakers = CompLightballNumSpeakersField?.GetValue(lightball) is int ns ? ns : -1;
        bool inRitual = CompLightballInRitualField.GetValue(lightball) is true;
        if (refreshPeriodic || numSpeakers == -1)
        {
            inRitual = parent.IsRitualTarget();
            CompLightballInRitualField.SetValue(lightball, inRitual);
            if (lightball.props is CompProperties_Lightball lbProps &&
                ThingDefOf.Loudspeaker != null &&
                parent.Map.listerBuldingOfDefInProximity != null)
            {
                numSpeakers = 0;
                Room? parentRoom = parent.GetRoom();
                foreach (Thing item in parent.Map.listerBuldingOfDefInProximity.GetForCell(parent.Position, lbProps.maxSpeakerDistance, ThingDefOf.Loudspeaker))
                {
                    var pwr = item.TryGetComp<CompPowerTrader>();
                    if (pwr != null && pwr.PowerOn && item.GetRoom() == parentRoom)
                        numSpeakers++;
                }
                CompLightballNumSpeakersField?.SetValue(lightball, numSpeakers);
            }
        }
        var power = parent.GetComp<CompPowerTrader>();
        if (power != null && power.PowerOn && inRitual)
        {
            if (lightball.props is CompProperties_Lightball lbProps)
            {
                SoundDef? sDef = isCurrentMap && numSpeakers > 0 && !lbProps.soundDefsPerSpeakerCount.NullOrEmpty()
                    ? lbProps.soundDefsPerSpeakerCount[Math.Min(numSpeakers, lbProps.soundDefsPerSpeakerCount.Count) - 1]
                    : null;
                CompLightballSoundToPlayField?.SetValue(lightball, sDef);
            }
            var rotMote = CompLightballRotationMoteField?.GetValue(lightball) as Mote;
            if ((rotMote == null || rotMote.Destroyed) && ThingDefOf.Mote_LightBall != null)
            {
                rotMote = MoteMaker.MakeStaticMote(parent.TrueCenter(), parent.Map, ThingDefOf.Mote_LightBall);
                CompLightballRotationMoteField?.SetValue(lightball, rotMote);
            }
            rotMote?.Maintain();

            var lightsMote = CompLightballLightsMoteField?.GetValue(lightball) as Mote;
            if ((lightsMote == null || lightsMote.Destroyed) && ThingDefOf.Mote_LightBallLights != null)
            {
                lightsMote = MoteMaker.MakeStaticMote(parent.TrueCenter(), parent.Map, ThingDefOf.Mote_LightBallLights);
                if (lightsMote != null) lightsMote.rotationRate = -3f;
                CompLightballLightsMoteField?.SetValue(lightball, lightsMote);
            }
            lightsMote?.Maintain();
        }
        else
        {
            CompLightballSoundToPlayField?.SetValue(lightball, null);
            if (CompLightballRotationMoteField?.GetValue(lightball) is Mote rm && !rm.Destroyed)
                rm.Destroy();
            CompLightballRotationMoteField?.SetValue(lightball, null);
            if (CompLightballLightsMoteField?.GetValue(lightball) is Mote lm && !lm.Destroyed)
                lm.Destroy();
            CompLightballLightsMoteField?.SetValue(lightball, null);
        }
    }

    private static void StepLoudspeakerVisual(CompLoudspeaker speaker, bool refreshPeriodic)
    {
        var parent = speaker.parent;
        if (parent == null || !parent.Spawned || parent.Map == null || CompLoudspeakerInRitualField == null)
            return;
        bool inRitual = CompLoudspeakerInRitualField.GetValue(speaker) is true;
        if (refreshPeriodic)
        {
            inRitual = false;
            var lords = parent.Map.lordManager?.lords;
            if (lords != null && ThingDefOf.LightBall != null)
            {
                Room? room = parent.GetRoom();
                for (int i = 0; i < lords.Count; i++)
                {
                    if (lords[i]?.LordJob is LordJob_Ritual r &&
                        r.selectedTarget.Thing != null &&
                        r.selectedTarget.Thing.def == ThingDefOf.LightBall &&
                        r.selectedTarget.Thing.GetRoom() == room)
                    {
                        inRitual = true;
                        break;
                    }
                }
            }
            CompLoudspeakerInRitualField.SetValue(speaker, inRitual);
        }
        var power = parent.GetComp<CompPowerTrader>();
        if (power != null && power.PowerOn && inRitual)
        {
            var lightsMote = CompLoudspeakerLightsMoteField?.GetValue(speaker) as Mote;
            if (parent.Rotation == Rot4.North && (lightsMote == null || lightsMote.Destroyed) && ThingDefOf.Mote_LoudspeakerLights != null)
            {
                lightsMote = MoteMaker.MakeStaticMote(parent.TrueCenter(), parent.Map, ThingDefOf.Mote_LoudspeakerLights);
                CompLoudspeakerLightsMoteField?.SetValue(speaker, lightsMote);
            }
            lightsMote?.Maintain();
        }
        else
        {
            if (CompLoudspeakerLightsMoteField?.GetValue(speaker) is Mote lm && !lm.Destroyed)
                lm.Destroy();
            CompLoudspeakerLightsMoteField?.SetValue(speaker, null);
        }
    }

    internal static void StepTurretTopVisual(Building_TurretGun? turret, int steps, int ticksGame)
    {
        if (turret?.Top == null || steps <= 0 || !turret.Active)
            return;
        if (turret.GetComp<CompMannable>() is { MannedNow: false })
            return;
        if (turret.GetComp<CompStunnable>()?.StunHandler?.Stunned == true)
            return;

        Rand.PushState(turret.thingIDNumber ^ ticksGame);
        try
        {
            for (int s = 0; s < steps; s++)
                turret.Top.TurretTopTick();
        }
        finally
        {
            Rand.PopState();
        }
    }
}
