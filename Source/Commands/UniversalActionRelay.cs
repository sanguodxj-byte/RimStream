using System.Collections;
using System.Reflection;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Unified, declarative method-call forwarding engine for Host-Authoritative Mirror World.
/// Allows vanilla, DLC, and third-party Mod methods to opt into multiplayer synchronization
/// in a single <see cref="Register"/> call (or <see cref="RimStreamSyncAttribute"/>) without
/// adding new protocol enums or hand-written serialization boilerplate.
/// </summary>
public static class UniversalActionRelay
{
    private sealed class RegisteredEntry
    {
        public required string Key;
        public required MethodBase Method;
        public required RelayMode Mode;
        public Func<object?, RelayArgValue>? CustomTargetEncoder;
        public Func<RelayArgValue, object?>? CustomTargetResolver;
        public Func<object?, object?[]?, bool>? CallGuard;
        public Func<object?, object?[]?, bool>? TryDispatchOverride;
        public bool BindSelectedPawnSelection;
        public bool InjectHostTicksGameLastArg;
    }

    private static readonly Dictionary<string, RegisteredEntry> RegistryByKey = new(StringComparer.Ordinal);
    private static readonly Dictionary<MethodBase, RegisteredEntry> RegistryByMethod = new();
    private static readonly Dictionary<Type, FieldInfo?> PawnFieldCache = new();
    private static readonly Dictionary<Type, FieldInfo?> WorldObjectFieldCache = new();
    private static readonly Dictionary<string, Type?> ResolvedTypeCache = new(StringComparer.Ordinal);
    private static readonly HarmonyMethod SharedPrefix =
        new(typeof(UniversalActionRelay), nameof(Universal_Prefix));
    private static readonly HarmonyMethod SharedBoolPrefix =
        new(typeof(UniversalActionRelay), nameof(Universal_BoolPrefix));
    private static readonly HarmonyMethod SharedPostfix =
        new(typeof(UniversalActionRelay), nameof(Universal_Postfix));

    private static Harmony? _harmony;
    private static bool _initialized;

    public static int RegisteredCount => RegistryByKey.Count;

    public static void Initialize(Harmony harmony)
    {
        _harmony = harmony;
        if (_initialized) return;
        _initialized = true;

        // Patch any methods registered before Initialize()
        foreach (var entry in RegistryByKey.Values)
            PatchEntry(harmony, entry);
    }

    /// <summary>
    /// Scans all loaded types in an assembly for <see cref="RimStreamSyncAttribute"/> and registers them.
    /// Useful for third-party mods integrating via Item 23 SDK.
    /// </summary>
    public static int RegisterAssemblyAttributes(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        int count = 0;
        Type[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }

        for (int i = 0; i < types.Length; i++)
        {
            var methods = types[i].GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            for (int j = 0; j < methods.Length; j++)
            {
                var attr = methods[j].GetCustomAttribute<RimStreamSyncAttribute>();
                if (attr != null && Register(methods[j], attr.Mode))
                    count++;
            }
        }
        return count;
    }

    public static bool Register(
        Type declaringType,
        string methodName,
        Type[]? parameterTypes = null,
        RelayMode mode = RelayMode.HostAndBroadcast,
        Func<object?, RelayArgValue>? customTargetEncoder = null,
        Func<RelayArgValue, object?>? customTargetResolver = null,
        Func<object?, object?[]?, bool>? callGuard = null)
    {
        MethodBase? method = parameterTypes != null
            ? AccessTools.Method(declaringType, methodName, parameterTypes)
            : AccessTools.Method(declaringType, methodName);
        if (method == null)
        {
            Log.Warning($"[RimStream.Relay] Could not find method {declaringType.FullName}.{methodName}");
            return false;
        }
        return Register(method, mode, customTargetEncoder, customTargetResolver, callGuard);
    }

    public static bool Register(
        MethodBase method,
        RelayMode mode = RelayMode.HostAndBroadcast,
        Func<object?, RelayArgValue>? customTargetEncoder = null,
        Func<RelayArgValue, object?>? customTargetResolver = null,
        Func<object?, object?[]?, bool>? callGuard = null)
    {
        ArgumentNullException.ThrowIfNull(method);
        method = method.GetDeclaredMember();
        string key = UniversalRelayCodec.BuildMethodKey(method);
        if (RegistryByKey.ContainsKey(key) || LocalEndpoints.ContainsKey(method)) return false;

        var entry = new RegisteredEntry
        {
            Key = key,
            Method = method,
            Mode = mode,
            CustomTargetEncoder = customTargetEncoder,
            CustomTargetResolver = customTargetResolver,
            CallGuard = callGuard
        };
        RegistryByKey[key] = entry;
        RegistryByMethod[method] = entry;

        if (_harmony != null)
            PatchEntry(_harmony, entry);

        return true;
    }

    /// <summary>
    /// ARCH-U13: Registers a frame-level hotkey or UI action that implicitly operates on
    /// <c>Find.Selector.SingleSelectedThing as Pawn</c> (e.g., <c>TryCastForSelectedPawn(SlotEnum, int tick)</c>).
    /// Encodes the client's selected <see cref="Pawn"/> inside <see cref="RelayCallEnvelope.Target"/> and runs
    /// the static or instance method inside an isolated <see cref="RemoteActionContext"/> on the Host.
    /// </summary>
    public static bool RegisterSelectedPawnSlotAction(
        MethodBase method,
        bool injectHostTicksGameLastArg = true,
        RelayMode mode = RelayMode.HostOnly)
    {
        ArgumentNullException.ThrowIfNull(method);
        method = method.GetDeclaredMember();
        string key = UniversalRelayCodec.BuildMethodKey(method);
        if (RegistryByKey.ContainsKey(key) || LocalEndpoints.ContainsKey(method)) return false;

        var entry = new RegisteredEntry
        {
            Key = key,
            Method = method,
            Mode = mode,
            BindSelectedPawnSelection = true,
            InjectHostTicksGameLastArg = injectHostTicksGameLastArg
        };
        RegistryByKey[key] = entry;
        RegistryByMethod[method] = entry;

        if (_harmony != null)
            PatchEntry(_harmony, entry);

        return true;
    }

    internal static bool RegisterDispatchOverride(MethodBase method, Func<object?, object?[]?, bool> dispatch)
    {
        if (!RegistryByMethod.TryGetValue(method.GetDeclaredMember(), out var entry) ||
            entry.TryDispatchOverride != null) return false;
        entry.TryDispatchOverride = dispatch;
        return true;
    }

    private static void PatchEntry(Harmony harmony, RegisteredEntry entry)
    {
        try
        {
            var prefix = entry.Method is MethodInfo mi && mi.ReturnType == typeof(bool)
                ? SharedBoolPrefix
                : SharedPrefix;
            harmony.Patch(
                entry.Method,
                prefix: prefix,
                postfix: entry.Mode == RelayMode.HostAndBroadcast ? SharedPostfix : null);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Relay] Failed to patch {entry.Key}: {ex.Message}");
        }
    }

    // Local UI / service methods that cannot be expressed as a portable call envelope.
    // The shared hooks own role checks, suppression, type checks and deduplication.
    // Adapters only convert arguments to/from existing channels. These methods never
    // enter RegistryByKey and cannot be invoked via an incoming relay envelope.
    private sealed record LocalEndpoint(Func<object?, object?[], object?>? Capture,
        Action<object?, object?[]>? Observe, bool Host, bool Suppress);
    private static readonly Dictionary<MethodBase, LocalEndpoint> LocalEndpoints = new();

    internal static bool SuppressMirrorService(MethodInfo? method) =>
        RegisterLocal(method, new(null, null, false, true));

    internal static bool CaptureMirrorInput(MethodInfo? method, Func<object?, object?[], object?> capture) =>
        RegisterLocal(method, new(capture, null, false, false));

    internal static bool ObserveCall(MethodInfo? method, bool onHost, Action<object?, object?[]> observe) =>
        RegisterLocal(method, new(null, observe, onHost, false));

    private static bool RegisterLocal(MethodInfo? method, LocalEndpoint endpoint)
    {
        if (_harmony == null || method == null || method.IsAbstract || method.ContainsGenericParameters) return false;
        var declared = method.GetDeclaredMember();
        if (RegistryByMethod.ContainsKey(declared) || !LocalEndpoints.TryAdd(declared, endpoint)) return false;
        try
        {
            if (endpoint.Observe != null)
                _harmony.Patch(declared, postfix: new HarmonyMethod(typeof(UniversalActionRelay), nameof(ObserveLocal)));
            else
            {
                string handler = endpoint.Suppress ? nameof(AllowLocalService) :
                    method.ReturnType == typeof(void) || method.ReturnType.IsValueType
                    ? nameof(CaptureLocal) : nameof(CaptureLocalResult);
                _harmony.Patch(declared, prefix: new HarmonyMethod(typeof(UniversalActionRelay), handler));
            }
            return true;
        }
        catch (Exception ex)
        {
            LocalEndpoints.Remove(declared);
            Log.Warning($"[RimStream.Relay] Could not register {declared}: {ex.Message}");
            return false;
        }
    }

    private static bool AllowLocalService() => !MirrorWorldBootstrap.IsCurrentGameMirror;

    private static bool CaptureLocal(MethodBase __originalMethod, object? __instance, object?[] __args)
    {
        object? unused = null;
        return CaptureLocalResult(__originalMethod, __instance, __args, ref unused);
    }

    private static bool CaptureLocalResult(MethodBase __originalMethod, object? __instance, object?[] __args, ref object? __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote ||
            Scribe.mode != LoadSaveMode.Inactive) return true;
        var endpoint = LocalEndpoints[__originalMethod];
        __result = endpoint.Capture!(__instance, __args);
        return false;
    }

    private static void ObserveLocal(MethodBase __originalMethod, object? __instance, object?[] __args, bool __runOriginal)
    {
        if (!__runOriginal || MirrorSyncRuntime.IsApplyingRemote || Scribe.mode != LoadSaveMode.Inactive) return;
        var endpoint = LocalEndpoints[__originalMethod];
        if (endpoint.Host ? ColonyStateSync.CanBroadcastFromHost : MirrorWorldBootstrap.IsMirrorWorldReady)
            endpoint.Observe!(__instance, __args);
    }

    // ==================== Unified Harmony Interceptors ====================

    private static bool Universal_Prefix(MethodBase __originalMethod, object? __instance, object?[]? __args)
    {
        if (Scribe.mode != LoadSaveMode.Inactive || MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;
        if (!RegistryByMethod.TryGetValue(__originalMethod, out var entry))
            return true;

        if (!TryBuildEnvelope(entry, __instance, __args, out var env, out int mapId))
            return false;

        string b64 = UniversalRelayCodec.EncodeEnvelopeToBase64(env);
        ColonyStateSync.SendClientStateAction(
            mapId, ColonyStateActionKind.UniversalMethodRelay, 0, (int)entry.Mode, string.Empty, b64);
        return false;
    }

    private static bool Universal_BoolPrefix(MethodBase __originalMethod, object? __instance, object?[]? __args, ref bool __result)
    {
        if (Scribe.mode != LoadSaveMode.Inactive || MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;
        if (!RegistryByMethod.TryGetValue(__originalMethod, out var entry))
            return true;

        if (!TryBuildEnvelope(entry, __instance, __args, out var env, out int mapId))
        {
            __result = false;
            return false;
        }

        string b64 = UniversalRelayCodec.EncodeEnvelopeToBase64(env);
        ColonyStateSync.SendClientStateAction(
            mapId, ColonyStateActionKind.UniversalMethodRelay, 0, (int)entry.Mode, string.Empty, b64);
        __result = true;
        return false;
    }

    private static void Universal_Postfix(MethodBase __originalMethod, object? __instance, object?[]? __args)
    {
        if (Scribe.mode != LoadSaveMode.Inactive || MirrorSyncRuntime.IsApplyingRemote || !ColonyStateSync.CanBroadcastFromHost)
            return;
        if (!RegistryByMethod.TryGetValue(__originalMethod, out var entry) || entry.Mode != RelayMode.HostAndBroadcast)
            return;

        if (!TryBuildEnvelope(entry, __instance, __args, out var env, out int mapId))
            return;

        string b64 = UniversalRelayCodec.EncodeEnvelopeToBase64(env);
        ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
            RimStreamSession.HostEpoch, mapId, 0, ColonyStateActionKind.UniversalMethodRelay, 0, (int)entry.Mode, string.Empty, b64));
    }

    // ==================== Authoritative Dispatch ====================

    internal static bool TryApplyAction(in ColonyStateActionPayload act, bool isHost)
    {
        if (act.Kind != ColonyStateActionKind.UniversalMethodRelay) return false;
        if (!UniversalRelayCodec.TryDecodeEnvelopeFromBase64(act.XmlPayload, out var env))
            return false;
        if (!RegistryByKey.TryGetValue(env.MethodKey, out var entry))
            return false;
        if (!isHost && entry.Mode != RelayMode.HostAndBroadcast)
            return true;

        object? target = null;
        Pawn? contextPawn = null;
        Map? contextMap = null;
        if (entry.BindSelectedPawnSelection)
        {
            if (!TryDecodeValue(env.Target, typeof(Pawn), act.MapId, out var decodedPawn) ||
                decodedPawn is not Pawn p || !p.Spawned || p.Map == null)
                return false;
            contextPawn = p;
            contextMap = p.Map;
        }

        if (!entry.Method.IsStatic)
        {
            if (entry.CustomTargetResolver != null)
            {
                target = entry.CustomTargetResolver(env.Target);
            }
            else if (!TryDecodeValue(env.Target, entry.Method.DeclaringType!, act.MapId, out target))
            {
                return false;
            }
            if (target == null) return false;
        }

        var parms = entry.Method.GetParameters();
        if (env.Args.Length != parms.Length) return false;
        var resolvedArgs = parms.Length == 0 ? Array.Empty<object?>() : new object?[parms.Length];
        for (int i = 0; i < parms.Length; i++)
        {
            if (!TryDecodeValue(env.Args[i], parms[i].ParameterType, act.MapId, out resolvedArgs[i]))
                return false;
        }

        if (entry.InjectHostTicksGameLastArg &&
            parms.Length > 0 &&
            parms[^1].ParameterType == typeof(int) &&
            Find.TickManager != null)
        {
            resolvedArgs[^1] = Find.TickManager.TicksGame;
        }

        if (entry.CallGuard != null && !entry.CallGuard(target, resolvedArgs))
            return false;

        try
        {
            using var ctx = contextPawn != null && contextMap != null
                ? RemoteActionContext.Enter(contextMap, new object[] { contextPawn }) : null;
            if (contextPawn != null && ctx == null) return false;
            if (entry.TryDispatchOverride?.Invoke(target, resolvedArgs) != true)
                entry.Method.Invoke(target, resolvedArgs);
            if (isHost)
            {
                if (target is Caravan_PathFollower && entry.Method.Name == "set_Paused")
                {
                    MirrorSyncRuntime.HostPublisher.NotifyWorldMovementChanged();
                }
                else if (env.Target.Kind is RelayArgKind.WorldObject or RelayArgKind.WorldObjectTracker or RelayArgKind.WorldObjectComp)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
                }
                else if (target is MapComponent mapPart && mapPart.map != null)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(mapPart.map, MapSubstateKind.ModComponents);
                }
                else if (target is GameComponent or WorldComponent)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.ModComponents);
                }
                else if (target is Zone targetZone && targetZone.Map != null)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(targetZone.Map, MapSubstateKind.Zones);
                }
                else if (target is Thing targetThing && targetThing is not Pawn && targetThing.Spawned && targetThing.Map != null)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(targetThing, targetThing.Map);
                }
                else if (target is ThingComp targetComp &&
                         targetComp.parent is { Spawned: true, Map: not null } compParent &&
                         compParent is not Pawn)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(compParent, compParent.Map);
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Relay] Invoke failed for {entry.Key}: {ex.InnerException?.Message ?? ex.Message}");
            return false;
        }
    }

    // ==================== Generic Value Encoder / Resolver ====================

    private static bool TryBuildEnvelope(
        RegisteredEntry entry, object? instance, object?[]? args, out RelayCallEnvelope env, out int mapId)
    {
        env = default;
        mapId = Find.CurrentMap?.uniqueID ?? -1;

        if (entry.CallGuard != null && !entry.CallGuard(instance, args))
            return false;

        RelayArgValue targetVal = RelayArgValue.NullValue;
        if (entry.BindSelectedPawnSelection)
        {
            if (Find.Selector?.SingleSelectedThing is not Pawn selPawn || !selPawn.Spawned || selPawn.Map == null)
                return false;
            mapId = selPawn.Map.uniqueID;
            targetVal = RelayArgValue.FromThing(mapId, selPawn.thingIDNumber);
        }
        else if (!entry.Method.IsStatic)
        {
            if (entry.CustomTargetEncoder != null)
            {
                targetVal = entry.CustomTargetEncoder(instance);
            }
            else if (!TryEncodeValue(instance, out targetVal, ref mapId))
            {
                return false;
            }
        }

        int argc = args?.Length ?? 0;
        var encodedArgs = argc == 0 ? Array.Empty<RelayArgValue>() : new RelayArgValue[argc];
        for (int i = 0; i < argc; i++)
        {
            if (!TryEncodeValue(args![i], out encodedArgs[i], ref mapId))
                return false;
        }

        env = new RelayCallEnvelope(entry.Key, entry.Mode, targetVal, encodedArgs);
        return true;
    }

    // The original parameter shape is preserved when a held Thing is wrapped in a target.
    private static bool TryEncodeHeld(Thing thing, HeldTargetKind shape, string component, out RelayArgValue encoded, ref int mapId)
    {
        encoded = RelayArgValue.NullValue;
        if (!EntityLookup.TryDescribeHeldThing(thing, out var map, out int rootId, out string path)) return false;
        if (EntityLookup.FindHeldThing(map.uniqueID, thing.thingIDNumber, rootId, path) != thing) return false;
        mapId = map.uniqueID;
        encoded = new RelayArgValue(RelayArgKind.HeldThing, IntA: mapId, IntB: thing.thingIDNumber,
            IntC: rootId, IntD: (int)shape, StrA: path, StrB: component);
        return true;
    }

    // The host owns these instances. Sending an XML clone or looking for a tracker
    // directly on the pawn cannot identify a particular gene or nested component.
    private static bool TryEncodePawnMember(object member, Pawn? pawn, int id, string? def,
        RelayArgKind kind, ref int mapId, out RelayArgValue value)
    {
        value = RelayArgValue.NullValue;
        if (pawn == null || pawn.thingIDNumber < 0 || id < 0 || string.IsNullOrWhiteSpace(def)) return false;
        string? key = member is Gene ? member.GetType().FullName : ComponentIdentity.Key(member);
        if (string.IsNullOrEmpty(key)) return false;
        int map = pawn.MapHeld?.uniqueID ?? -1;
        var candidate = new RelayArgValue(kind, IntA: map, IntB: pawn.thingIDNumber, IntC: id, StrA: def, StrB: key);
        if (!ReferenceEquals(ResolvePawnMember(pawn, candidate), member)) return false;
        if (map >= 0) mapId = map;
        value = candidate;
        return true;
    }

    private static object? ResolvePawnMember(Pawn pawn, RelayArgValue v)
    {
        if (v.IntC < 0 || string.IsNullOrEmpty(v.StrA) || string.IsNullOrEmpty(v.StrB)) return null;
        if (v.Kind == RelayArgKind.Gene && pawn.genes is { } genes)
        {
            Gene? match = null;
            bool Scan(List<Gene> list)
            {
                foreach (var gene in list)
                {
                    if (gene == null || gene.loadID != v.IntC) continue;
                    if (match != null || gene.pawn != pawn || gene.def?.defName != v.StrA ||
                        gene.GetType().FullName != v.StrB) return false;
                    match = gene;
                }
                return true;
            }
            return Scan(genes.Endogenes) && Scan(genes.Xenogenes) ? match : null;
        }
        if (v.Kind == RelayArgKind.HediffComp && pawn.health?.hediffSet?.hediffs is { } hediffs)
        {
            HediffWithComps? owner = null;
            foreach (var h in hediffs)
            {
                if (h == null || h.loadID != v.IntC) continue;
                if (owner != null || h is not HediffWithComps live || h.pawn != pawn || h.def?.defName != v.StrA) return null;
                owner = live;
            }
            var comp = ComponentIdentity.Resolve(owner?.comps, v.StrB);
            return comp?.parent == owner ? comp : null;
        }
        if (v.Kind == RelayArgKind.AbilityComp)
        {
            var owner = ResolveAbility(pawn, v);
            var comp = ComponentIdentity.Resolve(owner?.comps, v.StrB);
            return comp?.parent == owner ? comp : null;
        }
        return null;
    }

    private static Ability? ResolveAbility(Pawn? pawn, RelayArgValue v)
    {
        // Includes grants from apparel, health conditions and roles.
        if (v.IntC < 0 || pawn?.abilities?.AllAbilitiesForReading is not { } abilities) return null;
        Ability? match = null;
        foreach (var a in abilities)
        {
            if (a == null || a.Id != v.IntC) continue;
            if (match != null || a.pawn != pawn || (!string.IsNullOrEmpty(v.StrA) && a.def?.defName != v.StrA)) return null;
            match = a;
        }
        return match;
    }

    public static bool TryEncodeValue(object? val, out RelayArgValue encoded, ref int mapId)
    {
        encoded = RelayArgValue.NullValue;
        if (val == null) return true;

        switch (val)
        {
            case bool b: encoded = RelayArgValue.FromBool(b); return true;
            case int i: encoded = RelayArgValue.FromInt32(i); return true;
            case long l: encoded = RelayArgValue.FromInt64(l); return true;
            case float f: encoded = RelayArgValue.FromFloat(f); return true;
            case double d: encoded = RelayArgValue.FromDouble(d); return true;
            case string s: encoded = RelayArgValue.FromString(s); return true;
            case Enum e: encoded = RelayArgValue.FromEnum(e.GetType().FullName!, Convert.ToInt64(e)); return true;
            case Def def: encoded = RelayArgValue.FromDef(def.GetType().FullName!, def.defName); return true;
            case Thing thing:
            {
                if (!thing.Spawned && thing.ParentHolder != null && (thing.SpawnedParentOrMe != null || thing.MapHeld != null))
                    return TryEncodeHeld(thing, HeldTargetKind.Thing, "", out encoded, ref mapId);
                int m = thing.MapHeld?.uniqueID ?? mapId;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromThing(m, thing.thingIDNumber);
                return true;
            }
            case ThingComp comp when comp.parent != null:
            {
                string key = ComponentIdentity.Key(comp);
                if (ComponentIdentity.Resolve(comp.parent, key) != comp) return false;
                if (!comp.parent.Spawned && comp.parent.ParentHolder != null && (comp.parent.SpawnedParentOrMe != null || comp.parent.MapHeld != null))
                    return TryEncodeHeld(comp.parent, HeldTargetKind.Component, key, out encoded, ref mapId);
                int m = comp.parent.MapHeld?.uniqueID ?? mapId;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromThingComp(m, comp.parent.thingIDNumber, key);
                return true;
            }
            case Zone zone:
            {
                int m = zone.zoneManager?.map?.uniqueID ?? mapId;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromZone(m, zone.ID);
                return true;
            }
            case Area area:
            {
                int m = area.areaManager?.map?.uniqueID ?? mapId;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromArea(m, area.ID);
                return true;
            }
            case WorldObjectComp part:
            {
                var owner = part.parent;
                if (owner == null || string.IsNullOrWhiteSpace(owner.def?.defName) ||
                    !ReferenceEquals(EntityLookup.FindUniqueWorldObject(owner.ID), owner)) return false;
                string key = ComponentIdentity.Key(part);
                if (!ReferenceEquals(ComponentIdentity.Resolve(owner.AllComps, key), part)) return false;
                encoded = new(RelayArgKind.WorldObjectComp, IntA: owner.ID, StrA: owner.def.defName, StrB: key);
                return true;
            }
            case WorldObject wo:
                if (wo.ID < 0) return false;
                encoded = RelayArgValue.FromWorldObject(wo.ID);
                return true;
            case Faction fac:
                encoded = RelayArgValue.FromFaction(fac.loadID);
                return true;
            case IntVec3 iv:
                encoded = RelayArgValue.FromIntVec3(iv.x, iv.y, iv.z);
                return true;
            case Rot4 rot:
                encoded = RelayArgValue.FromRot4(rot.AsByte);
                return true;
            case Color c:
                encoded = RelayArgValue.FromColor(c.r, c.g, c.b, c.a);
                return true;
            case ColorInt ci:
                encoded = RelayArgValue.FromColorInt(ci.r, ci.g, ci.b, ci.a);
                return true;
            case FloatRange fr:
                encoded = RelayArgValue.FromFloatRange(fr.min, fr.max);
                return true;
            case IntRange ir:
                encoded = RelayArgValue.FromIntRange(ir.min, ir.max);
                return true;
            case GameComponent gc:
            {
                var key = ComponentIdentity.Key(gc);
                if (!ReferenceEquals(ComponentIdentity.Resolve(Current.Game?.components, key), gc)) return false;
                encoded = RelayArgValue.FromGameComponent(key);
                return true;
            }
            case WorldComponent wc:
            {
                var key = ComponentIdentity.Key(wc);
                if (wc.world == null || wc.world != Current.Game?.World ||
                    !ReferenceEquals(ComponentIdentity.Resolve(wc.world.components, key), wc)) return false;
                encoded = RelayArgValue.FromWorldComponent(key);
                return true;
            }
            case MapComponent mc:
            {
                var key = ComponentIdentity.Key(mc);
                if (mc.map == null || mc.map != ColonyStateSync.FindMap(mc.map.uniqueID) ||
                    !ReferenceEquals(ComponentIdentity.Resolve(mc.map.components, key), mc)) return false;
                mapId = mc.map.uniqueID;
                encoded = RelayArgValue.FromMapComponent(mapId, key);
                return true;
            }
            case Bill bill when bill.billStack?.billGiver is Thing billThing:
            {
                int m = billThing.MapHeld?.uniqueID ?? mapId;
                if (m >= 0) mapId = m;
                int idx = bill.billStack.Bills?.IndexOf(bill) ?? -1;
                encoded = RelayArgValue.FromBill(m, billThing.thingIDNumber, idx, GetBillLoadId(bill));
                return true;
            }
            case PlanetTile pt:
                encoded = RelayArgValue.FromPlanetTile(pt.tileId, pt.Valid && Find.World?.grid != null ? (pt.Layer?.LayerID ?? 0) : 0);
                return true;
            case Gene gene:
                return TryEncodePawnMember(gene, gene.pawn, gene.loadID, gene.def?.defName,
                    RelayArgKind.Gene, ref mapId, out encoded);
            case HediffComp health:
                return TryEncodePawnMember(health, health.parent?.pawn, health.parent?.loadID ?? -1,
                    health.parent?.def?.defName, RelayArgKind.HediffComp, ref mapId, out encoded);
            case AbilityComp effect:
                return TryEncodePawnMember(effect, effect.parent?.pawn, effect.parent?.Id ?? -1,
                    effect.parent?.def?.defName, RelayArgKind.AbilityComp, ref mapId, out encoded);
            case Ability ability when ability.pawn != null:
            {
                int m = ability.pawn.MapHeld?.uniqueID ?? -1;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromAbility(m, ability.pawn.thingIDNumber, ability.Id, ability.def?.defName ?? string.Empty);
                return true;
            }
            case Hediff hediff when hediff.pawn != null:
            {
                int m = hediff.pawn.MapHeld?.uniqueID ?? -1;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromHediff(m, hediff.pawn.thingIDNumber, hediff.loadID, hediff.def?.defName ?? string.Empty);
                return true;
            }
            case LocalTargetInfo lti:
            {
                if (!lti.IsValid)
                {
                    encoded = RelayArgValue.FromLocalTargetInvalid();
                    return true;
                }
                if (lti.HasThing && lti.Thing != null)
                {
                    if (!lti.Thing.Spawned && lti.Thing.ParentHolder != null && (lti.Thing.SpawnedParentOrMe != null || lti.Thing.MapHeld != null))
                        return TryEncodeHeld(lti.Thing, HeldTargetKind.Local, "", out encoded, ref mapId);
                    int m = lti.Thing.MapHeld?.uniqueID ?? mapId;
                    if (m >= 0) mapId = m;
                    encoded = RelayArgValue.FromLocalTargetThing(m, lti.Thing.thingIDNumber);
                    return true;
                }
                encoded = RelayArgValue.FromLocalTargetCell(lti.Cell.x, lti.Cell.y, lti.Cell.z);
                return true;
            }
            case GlobalTargetInfo gti:
            {
                if (!gti.IsValid)
                {
                    encoded = RelayArgValue.FromGlobalTargetInvalid();
                    return true;
                }
                if (gti.HasThing && gti.Thing != null)
                {
                    if (!gti.Thing.Spawned && gti.Thing.ParentHolder != null && (gti.Thing.SpawnedParentOrMe != null || gti.Thing.MapHeld != null))
                        return TryEncodeHeld(gti.Thing, HeldTargetKind.Global, "", out encoded, ref mapId);
                    int m = gti.Thing.MapHeld?.uniqueID ?? mapId;
                    if (m >= 0) mapId = m;
                    encoded = RelayArgValue.FromGlobalTargetThing(m, gti.Thing.thingIDNumber);
                    return true;
                }
                if (gti.HasWorldObject && gti.WorldObject != null)
                {
                    encoded = RelayArgValue.FromGlobalTargetWorldObject(gti.WorldObject.ID);
                    return true;
                }
                if (gti.Map != null)
                {
                    encoded = RelayArgValue.FromGlobalTargetCell(gti.Map.uniqueID, gti.Cell.x, gti.Cell.z);
                    return true;
                }
                if (gti.Tile.Valid)
                {
                    encoded = RelayArgValue.FromGlobalTargetTile(gti.Tile.tileId, Find.World?.grid != null ? (gti.Tile.Layer?.LayerID ?? 0) : 0);
                    return true;
                }
                encoded = RelayArgValue.FromGlobalTargetInvalid();
                return true;
            }
        }

        // Generic List<T> and 1D T[] arrays
        var type = val.GetType();
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) && val is IList list)
        {
            if (list.Count > UniversalRelayCodec.MaxListItems) return false;
            var elemType = type.GetGenericArguments()[0];
            var items = new RelayArgValue[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                if (!TryEncodeValue(list[i], out items[i], ref mapId))
                    return false;
            }
            encoded = RelayArgValue.FromList(elemType.FullName!, items);
            return true;
        }
        if (type.IsArray && type.GetArrayRank() == 1 && val is Array arr)
        {
            if (arr.Length > UniversalRelayCodec.MaxListItems) return false;
            var elemType = type.GetElementType()!;
            var items = new RelayArgValue[arr.Length];
            for (int i = 0; i < arr.Length; i++)
            {
                if (!TryEncodeValue(arr.GetValue(i), out items[i], ref mapId))
                    return false;
            }
            encoded = RelayArgValue.FromList(elemType.FullName!, items);
            return true;
        }

        // Colony policies (Apparel / Food / Drug / Reading)
        if (val is Policy policy)
        {
            int pKind = policy switch
            {
                ApparelPolicy => 0,
                FoodPolicy => 1,
                DrugPolicy => 2,
                ReadingPolicy => 3,
                _ => -1
            };
            if (pKind >= 0)
            {
                encoded = RelayArgValue.FromPolicy(pKind, policy.id);
                return true;
            }
        }

        // Pawn sub-trackers (Pawn_MindState, Pawn_StyleTracker, Pawn_TrainingTracker, etc.)
        if (TryGetOwnerPawn(val, out var ownerPawn) && ownerPawn != null)
        {
            int m = ownerPawn.MapHeld?.uniqueID ?? mapId;
            if (m >= 0) mapId = m;
            encoded = RelayArgValue.FromPawnTracker(m, ownerPawn.thingIDNumber, type.FullName!);
            return true;
        }

        // WorldObject sub-trackers (Caravan_PathFollower, Vehicles.World.VehicleCaravan_PathFollower, etc.)
        if (TryGetOwnerWorldObject(val, out var ownerWo) && ownerWo != null)
        {
            encoded = RelayArgValue.FromWorldObjectTracker(ownerWo.ID, type.FullName!);
            return true;
        }

        // Fallback: any IExposable via Scribe XML (use polymorphic Scribe_Deep for abstract-hierarchy subtypes)
        if (val is IExposable exp)
        {
            if (type.BaseType != null && type.BaseType.IsAbstract &&
                ThingScribeSerializer.TrySerializeDeepExposable(exp, out string deepXml))
            {
                encoded = RelayArgValue.FromExposableXml(type.FullName!, "DEEP:" + deepXml);
                return true;
            }
            if (ThingScribeSerializer.TrySerializeExposable(exp, out string xml))
            {
                encoded = RelayArgValue.FromExposableXml(type.FullName!, xml);
                return true;
            }
        }

        return false;
    }

    public static bool TryDecodeValue(in RelayArgValue v, Type expectedType, int fallbackMapId, out object? result)
    {
        result = null;
        if (v.Kind == RelayArgKind.Null) return true;

        var nonNullType = Nullable.GetUnderlyingType(expectedType) ?? expectedType;

        switch (v.Kind)
        {
            case RelayArgKind.Bool:
                result = v.IntA != 0;
                return true;
            case RelayArgKind.Int32:
                result = v.IntA;
                return true;
            case RelayArgKind.Int64:
                result = v.LongVal;
                return true;
            case RelayArgKind.Float:
                result = (float)v.DoubleVal;
                return true;
            case RelayArgKind.Double:
                result = v.DoubleVal;
                return true;
            case RelayArgKind.String:
                result = v.StrA;
                return true;
            case RelayArgKind.Enum:
            {
                var enumType = ResolveType(v.StrA, nonNullType);
                if (enumType == null || !enumType.IsEnum) return false;
                result = Enum.ToObject(enumType, v.LongVal);
                return true;
            }
            case RelayArgKind.Def:
            {
                var defType = ResolveType(v.StrA, nonNullType);
                if (defType == null) return false;
                result = GenDefDatabase.GetDefSilentFail(defType, v.StrB);
                return result != null;
            }
            case RelayArgKind.Thing:
            {
                int m = v.IntA >= 0 ? v.IntA : fallbackMapId;
                result = FindThingOrWorldPawn(m, v.IntB);
                return result != null;
            }
            case RelayArgKind.HeldThing:
            {
                var held = EntityLookup.FindHeldThing(v.IntA, v.IntB, v.IntC, v.StrA);
                if (held == null) return false;
                result = (HeldTargetKind)v.IntD switch
                {
                    HeldTargetKind.Thing => (object)held,
                    HeldTargetKind.Local => new LocalTargetInfo(held),
                    HeldTargetKind.Global => new GlobalTargetInfo(held),
                    HeldTargetKind.Component when held is ThingWithComps owner => ComponentIdentity.Resolve(owner, v.StrB),
                    _ => null
                };
                return result != null && nonNullType.IsInstanceOfType(result);
            }
            case RelayArgKind.ThingComp:
            {
                var map = ColonyStateSync.FindMap(v.IntA >= 0 ? v.IntA : fallbackMapId);
                if (map == null || ColonyStateSync.FindThingOnMap(map, v.IntB) is not ThingWithComps twc) return false;
                result = ComponentIdentity.Resolve(twc, v.StrA);
                return result != null && nonNullType.IsInstanceOfType(result);
            }
            case RelayArgKind.Zone:
            {
                int m = v.IntA >= 0 ? v.IntA : fallbackMapId;
                var zones = ColonyStateSync.FindMap(m)?.zoneManager?.AllZones;
                if (zones == null) return false;
                for (int i = 0; i < zones.Count; i++)
                {
                    if (zones[i].ID == v.IntB) { result = zones[i]; return true; }
                }
                return false;
            }
            case RelayArgKind.Area:
            {
                int m = v.IntA >= 0 ? v.IntA : fallbackMapId;
                var areas = ColonyStateSync.FindMap(m)?.areaManager?.AllAreas;
                if (areas == null) return false;
                for (int i = 0; i < areas.Count; i++)
                {
                    if (areas[i].ID == v.IntB) { result = areas[i]; return true; }
                }
                return false;
            }
            case RelayArgKind.WorldObject:
            case RelayArgKind.WorldObjectComp:
            {
                var owner = EntityLookup.FindUniqueWorldObject(v.IntA);
                if (owner == null) return false;
                object member = owner;
                if (v.Kind == RelayArgKind.WorldObjectComp)
                {
                    if (string.IsNullOrWhiteSpace(v.StrA) || owner.def?.defName != v.StrA) return false;
                    var part = ComponentIdentity.Resolve(owner.AllComps, v.StrB);
                    if (part == null || part.parent != owner || ComponentIdentity.Key(part) != v.StrB) return false;
                    member = part;
                }
                if (!nonNullType.IsInstanceOfType(member)) return false;
                result = member;
                return true;
            }
            case RelayArgKind.Faction:
            {
                int factionLoadId = v.IntA;
                result = Find.World?.factionManager?.AllFactionsListForReading?.Find(f => f != null && f.loadID == factionLoadId);
                return result != null;
            }
            case RelayArgKind.IntVec3:
                result = new IntVec3(v.IntA, v.IntB, v.IntC);
                return true;
            case RelayArgKind.Rot4:
                result = new Rot4((byte)v.IntA);
                return true;
            case RelayArgKind.Color:
                result = new Color(
                    BitConverter.Int32BitsToSingle(v.IntA),
                    BitConverter.Int32BitsToSingle(v.IntB),
                    BitConverter.Int32BitsToSingle(v.IntC),
                    BitConverter.Int32BitsToSingle(v.IntD));
                return true;
            case RelayArgKind.ColorInt:
                result = new ColorInt(v.IntA, v.IntB, v.IntC, v.IntD);
                return true;
            case RelayArgKind.FloatRange:
                result = new FloatRange(
                    BitConverter.Int32BitsToSingle(v.IntA),
                    BitConverter.Int32BitsToSingle(v.IntB));
                return true;
            case RelayArgKind.IntRange:
                result = new IntRange(v.IntA, v.IntB);
                return true;
            case RelayArgKind.GameComponent:
            case RelayArgKind.WorldComponent:
            case RelayArgKind.MapComponent:
            {
                // Resolve against the actual scope. A missing mod type must never fall back
                // to the first assignable instance of the declared parameter type.
                var map = v.Kind == RelayArgKind.MapComponent
                    ? ColonyStateSync.FindMap(v.IntA >= 0 ? v.IntA : fallbackMapId) : null;
                object? part = v.Kind switch
                {
                    RelayArgKind.GameComponent => ComponentIdentity.Resolve(Current.Game?.components, v.StrA),
                    RelayArgKind.WorldComponent => ComponentIdentity.Resolve(Current.Game?.World?.components, v.StrA),
                    _ => ComponentIdentity.Resolve(map?.components, v.StrA)
                };
                if (part == null || !nonNullType.IsInstanceOfType(part) || ComponentIdentity.Key(part) != v.StrA ||
                    part is WorldComponent wc && wc.world != Current.Game?.World ||
                    part is MapComponent mc && mc.map != map) return false;
                result = part;
                return true;
            }
            case RelayArgKind.Bill:
            {
                int m = v.IntA >= 0 ? v.IntA : fallbackMapId;
                var map = ColonyStateSync.FindMap(m);
                if (map == null || ColonyStateSync.FindThingOnMap(map, v.IntB) is not IBillGiver giver) return false;
                var bills = giver.BillStack?.Bills;
                if (bills == null || bills.Count == 0) return false;
                for (int i = 0; i < bills.Count; i++)
                {
                    if (bills[i] != null && v.IntD >= 0 && GetBillLoadId(bills[i]) == v.IntD) { result = bills[i]; return true; }
                }
                if (v.IntC >= 0 && v.IntC < bills.Count && bills[v.IntC] != null)
                {
                    result = bills[v.IntC];
                    return true;
                }
                return false;
            }
            case RelayArgKind.Policy:
            {
                int policyId = v.IntB;
                Policy? matched = v.IntA switch
                {
                    0 => Current.Game?.outfitDatabase?.AllOutfits?.Find(p => p != null && p.id == policyId),
                    1 => Current.Game?.foodRestrictionDatabase?.AllFoodRestrictions?.Find(p => p != null && p.id == policyId),
                    2 => Current.Game?.drugPolicyDatabase?.AllPolicies?.Find(p => p != null && p.id == policyId),
                    3 => Current.Game?.readingPolicyDatabase?.AllReadingPolicies?.Find(p => p != null && p.id == policyId),
                    _ => null
                };
                result = matched;
                return matched != null;
            }
            case RelayArgKind.WorldObjectTracker:
            {
                var wo = EntityLookup.FindUniqueWorldObject(v.IntA);
                if (wo == null) return false;
                var trackerType = ResolveType(v.StrA, nonNullType);
                if (trackerType == null || trackerType == typeof(object) || trackerType.FullName != v.StrA) return false;
                var tracker = FindTrackerOnObject(wo, trackerType);
                if (tracker == null || !nonNullType.IsInstanceOfType(tracker)) return false;
                result = tracker;
                return true;
            }
            case RelayArgKind.PlanetTile:
                result = new PlanetTile(v.IntA, v.IntB);
                return true;
            case RelayArgKind.PawnTracker:
            {
                var pawn = FindThingOrWorldPawn(v.IntA >= 0 ? v.IntA : fallbackMapId, v.IntB) as Pawn;
                if (pawn == null) return false;
                var trackerType = ResolveType(v.StrA, nonNullType);
                if (trackerType == null || trackerType == typeof(object)) return false;
                result = FindTrackerOnObject(pawn, trackerType);
                return result != null;
            }
            case RelayArgKind.Gene:
            case RelayArgKind.HediffComp:
            case RelayArgKind.AbilityComp:
            case RelayArgKind.Ability:
            {
                if (FindThingOrWorldPawn(v.IntA >= 0 ? v.IntA : fallbackMapId, v.IntB) is not Pawn pawn) return false;
                var member = v.Kind == RelayArgKind.Ability ? ResolveAbility(pawn, v) : ResolvePawnMember(pawn, v);
                if (member == null || !nonNullType.IsInstanceOfType(member)) return false;
                result = member;
                return true;
            }
            case RelayArgKind.Hediff:
            {
                var pawn = FindThingOrWorldPawn(v.IntA >= 0 ? v.IntA : fallbackMapId, v.IntB) as Pawn;
                var hediffs = pawn?.health?.hediffSet?.hediffs;
                if (hediffs == null) return false;
                if (v.IntC < 0) return false;
                for (int i = 0; i < hediffs.Count; i++)
                {
                    var candidate = hediffs[i];
                    if (candidate == null || candidate.loadID != v.IntC) continue;
                    if (result != null || !nonNullType.IsInstanceOfType(candidate) ||
                        (!string.IsNullOrEmpty(v.StrA) && candidate.def?.defName != v.StrA)) return false;
                    result = candidate;
                }
                return result != null;
            }
            case RelayArgKind.LocalTargetInfo:
            {
                switch (v.IntA)
                {
                    case 0:
                        result = LocalTargetInfo.Invalid;
                        return true;
                    case 1:
                        result = new LocalTargetInfo(new IntVec3(v.IntB, v.IntC, v.IntD));
                        return true;
                    case 2:
                        var t = FindThingOrWorldPawn(v.IntB >= 0 ? v.IntB : fallbackMapId, v.IntC);
                        if (t == null) return false;
                        result = new LocalTargetInfo(t);
                        return true;
                    default:
                        return false;
                }
            }
            case RelayArgKind.GlobalTargetInfo:
            {
                switch (v.IntA)
                {
                    case 0:
                        result = GlobalTargetInfo.Invalid;
                        return true;
                    case 1:
                        var t = FindThingOrWorldPawn(v.IntB >= 0 ? v.IntB : fallbackMapId, v.IntC);
                        if (t == null) return false;
                        result = new GlobalTargetInfo(t);
                        return true;
                    case 2:
                    {
                        var owner = EntityLookup.FindUniqueWorldObject(v.IntB);
                        if (owner == null) return false;
                        result = new GlobalTargetInfo(owner);
                        return true;
                    }
                    case 3:
                    {
                        var map = ColonyStateSync.FindMap(v.IntB >= 0 ? v.IntB : fallbackMapId);
                        if (map == null) return false;
                        result = new GlobalTargetInfo(new IntVec3(v.IntC, 0, v.IntD), map);
                        return true;
                    }
                    case 4:
                        result = new GlobalTargetInfo(new PlanetTile(v.IntB, v.IntC));
                        return true;
                    default:
                        return false;
                }
            }
            case RelayArgKind.List:
            {
                bool wantArray = nonNullType.IsArray && nonNullType.GetArrayRank() == 1;
                Type? elemFallback = wantArray
                    ? nonNullType.GetElementType()
                    : (nonNullType.IsGenericType && nonNullType.GetGenericTypeDefinition() == typeof(List<>)
                        ? nonNullType.GetGenericArguments()[0]
                        : null);
                var elemType = ResolveType(v.StrA, elemFallback);
                if (elemType == null) return false;
                var items = v.Items ?? Array.Empty<RelayArgValue>();
                if (wantArray)
                {
                    var arr = Array.CreateInstance(elemType, items.Length);
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (!TryDecodeValue(items[i], elemType, fallbackMapId, out var elem))
                            return false;
                        arr.SetValue(elem, i);
                    }
                    result = arr;
                    return true;
                }
                var listType = typeof(List<>).MakeGenericType(elemType);
                if (Activator.CreateInstance(listType) is not IList list) return false;
                for (int i = 0; i < items.Length; i++)
                {
                    if (!TryDecodeValue(items[i], elemType, fallbackMapId, out var elem))
                        return false;
                    list.Add(elem);
                }
                result = list;
                return true;
            }
            case RelayArgKind.ExposableXml:
            {
                var map = ColonyStateSync.FindMap(fallbackMapId);
                if (v.StrB.StartsWith("DEEP:", StringComparison.Ordinal))
                {
                    string deepXml = v.StrB.Substring(5);
                    if (!ThingScribeSerializer.TryDeserializeDeepExposable<IExposable>(deepXml, map, out var deepExp) || deepExp == null)
                        return false;
                    if (nonNullType != typeof(object) && !nonNullType.IsInstanceOfType(deepExp))
                        return false;
                    result = deepExp;
                    return true;
                }

                var expType = ResolveType(v.StrA, nonNullType);
                if (expType == null || expType.IsAbstract || expType.IsInterface) return false;
                if (Activator.CreateInstance(expType, nonPublic: true) is not IExposable exp) return false;
                if (!ThingScribeSerializer.TryRefreshExposableInPlace(exp, v.StrB, map)) return false;
                result = exp;
                return true;
            }
            default:
                return false;
        }
    }

    private static Type? ResolveType(string? typeName, Type? fallback = null)
    {
        if (string.IsNullOrEmpty(typeName)) return fallback;
        if (ResolvedTypeCache.TryGetValue(typeName, out var cached))
            return cached ?? fallback;

        Type? resolved = GenTypes.GetTypeInAnyAssembly(typeName) ?? Type.GetType(typeName, throwOnError: false);
        if (resolved == null)
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                resolved = assemblies[i].GetType(typeName, throwOnError: false);
                if (resolved != null) break;
            }
        }

        ResolvedTypeCache[typeName] = resolved;
        return resolved ?? fallback;
    }

    private static bool TryGetOwnerPawn(object obj, out Pawn? pawn)
    {
        pawn = null;
        var t = obj.GetType();
        if (!PawnFieldCache.TryGetValue(t, out var field))
        {
            field = t.GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field != null && field.FieldType != typeof(Pawn))
                field = null;
            PawnFieldCache[t] = field;
        }
        if (field == null) return false;
        pawn = field.GetValue(obj) as Pawn;
        return pawn != null;
    }

    private static bool TryGetOwnerWorldObject(object obj, out WorldObject? wo)
    {
        wo = null;
        if (obj is WorldObject or WorldObjectComp) return false;
        var t = obj.GetType();
        if (!WorldObjectFieldCache.TryGetValue(t, out var field))
        {
            for (Type? cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                var fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < fields.Length; i++)
                {
                    if (typeof(WorldObject).IsAssignableFrom(fields[i].FieldType))
                    {
                        field = fields[i];
                        break;
                    }
                }
                if (field != null) break;
            }
            WorldObjectFieldCache[t] = field;
        }
        if (field == null) return false;
        wo = field.GetValue(obj) as WorldObject;
        return wo != null;
    }

    private static object? FindTrackerOnObject(object owner, Type trackerType)
    {
        for (Type? cur = owner.GetType(); cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            var fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                if (trackerType.IsAssignableFrom(fields[i].FieldType))
                {
                    var val = fields[i].GetValue(owner);
                    if (val != null) return val;
                }
            }
        }
        return null;
    }

    public static bool IsWireTypeSupported(Type type, bool isTarget)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;

        if (!isTarget)
        {
            if (t == typeof(bool) || t == typeof(int) || t == typeof(long) ||
                t == typeof(float) || t == typeof(double) || t == typeof(string) ||
                t.IsEnum ||
                t == typeof(IntVec3) || t == typeof(Rot4) ||
                t == typeof(Color) || t == typeof(ColorInt) ||
                t == typeof(FloatRange) || t == typeof(IntRange) ||
                t == typeof(PlanetTile) || t == typeof(LocalTargetInfo) || t == typeof(GlobalTargetInfo))
            {
                return true;
            }

            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
                return IsWireTypeSupported(t.GetGenericArguments()[0], isTarget: false);
            if (t.IsArray && t.GetArrayRank() == 1)
                return IsWireTypeSupported(t.GetElementType()!, isTarget: false);
        }

        if (typeof(Def).IsAssignableFrom(t) ||
            typeof(Thing).IsAssignableFrom(t) ||
            typeof(ThingComp).IsAssignableFrom(t) ||
            typeof(Zone).IsAssignableFrom(t) ||
            typeof(Area).IsAssignableFrom(t) ||
            typeof(WorldObject).IsAssignableFrom(t) ||
            typeof(WorldObjectComp).IsAssignableFrom(t) ||
            typeof(Faction).IsAssignableFrom(t) ||
            typeof(Policy).IsAssignableFrom(t) ||
            typeof(Gene).IsAssignableFrom(t) ||
            typeof(HediffComp).IsAssignableFrom(t) ||
            typeof(AbilityComp).IsAssignableFrom(t) ||
            typeof(Ability).IsAssignableFrom(t) ||
            typeof(Hediff).IsAssignableFrom(t) ||
            typeof(GameComponent).IsAssignableFrom(t) ||
            typeof(WorldComponent).IsAssignableFrom(t) ||
            typeof(MapComponent).IsAssignableFrom(t) ||
            typeof(Bill).IsAssignableFrom(t))
        {
            return true;
        }

        if (!isTarget && typeof(IExposable).IsAssignableFrom(t))
        {
            if (t.IsAbstract)
                return t == typeof(CaravanArrivalAction) || t == typeof(TransportersArrivalAction) || t == typeof(IExposable);
            if (!t.IsInterface)
                return t.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) != null;
        }

        for (Type? cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            var pawnField = cur.GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (pawnField != null && pawnField.FieldType == typeof(Pawn))
                return true;
            var declared = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < declared.Length; i++)
            {
                if (typeof(WorldObject).IsAssignableFrom(declared[i].FieldType) && !typeof(WorldObject).IsAssignableFrom(t))
                    return true;
            }
        }

        return false;
    }

    private static Thing? FindThingOrWorldPawn(int mapId, int thingId) =>
        EntityLookup.FindThingOrWorldPawn(mapId, thingId);

    private static readonly FieldInfo? BillLoadIdField = AccessTools.Field(typeof(Bill), "loadID");

    internal static int GetBillLoadId(Bill bill)
    {
        if (BillLoadIdField != null)
        {
            try
            {
                if (BillLoadIdField.GetValue(bill) is int id) return id;
            }
            catch
            {
                // fall through
            }
        }
        string uniqueId = bill.GetUniqueLoadID();
        int sep = uniqueId != null ? uniqueId.LastIndexOf('_') : -1;
        if (sep >= 0 && int.TryParse(uniqueId!.Substring(sep + 1), out int parsed))
            return parsed;
        return -1;
    }
}
