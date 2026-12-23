using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// ARCH-U12: Zero-hard-dependency reflection bridge for third-party mods that embed or reference
/// <c>0MultiplayerAPI</c> (<c>Multiplayer.API.SyncMethodAttribute</c>, <c>Multiplayer.API.SyncFieldAttribute</c>,
/// <c>MP.RegisterSyncMethod</c>, <c>MP.RegisterSyncField</c>, <c>MP.WatchBegin/Watch/WatchEnd</c>).
///
/// Design invariants for RimCoop's Host-Authoritative Mirror World:
/// 1. Does NOT flip <c>MP.enabled</c> or <c>MP.IsInMultiplayer</c> globally (which would activate lockstep
///    deterministic-RNG / pipe-grid assumptions designed for Zetrith Multiplayer).
/// 2. Scans all loaded non-core assemblies for <c>[SyncMethod]</c> and <c>[SyncField]</c> attributes, AND
///    patches every loaded <c>Multiplayer.API.MP</c> copy so explicit <c>RegisterSyncMethod</c> /
///    <c>RegisterSyncField</c> / <c>Watch*</c> calls (or static MP bootstrap classes gated on <c>if (MP.enabled)</c>)
///    route cleanly onto <see cref="UniversalActionRelay"/> without writing a single per-mod packet.
/// 3. Strictly ignores non-void internal RNG/AI helpers (e.g., <c>FindPartner() -&gt; Pawn</c>), by-ref/out helpers,
///    and compiler display-class closures, registering only wire-encodable authoritative action methods.
/// </summary>
public static class MultiplayerApiShim
{
    private sealed record WatchedFieldSample(
        object Target,
        string MemberPath,
        FieldInfo LeafField,
        object LeafOwner,
        object? BeforeValue);

    private static readonly Dictionary<string, (Type DeclaringType, FieldInfo[] Chain)> FieldChainCache = new(StringComparer.Ordinal);
    private static readonly HashSet<string> RegisteredFieldKeys = new(StringComparer.Ordinal);
    private static readonly HashSet<Assembly> ScannedAssemblies = new();
    private static readonly List<WatchedFieldSample> ActiveWatchSamples = new();

    private static int _watchDepth;
    private static bool _patched;

    public static int BridgedMethodCount { get; private set; }
    public static int BridgedFieldCount { get; private set; }

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        var assemblies = AppDomain.CurrentDomain.GetAssemblies();

        // 1. Patch every loaded copy of 0MultiplayerAPI's Multiplayer.API.MP (mods often bundle their own copy)
        for (int i = 0; i < assemblies.Length; i++)
        {
            TryPatchMpTypeInAssembly(harmony, assemblies[i]);
        }

        // 2. Scan all loaded non-core mod assemblies for [SyncMethod], [SyncField], and MP bootstrapper classes
        for (int i = 0; i < assemblies.Length; i++)
        {
            ScanAssembly(assemblies[i]);
        }

        if (BridgedMethodCount > 0 || BridgedFieldCount > 0)
        {
            Log.Message($"[RimCoop.MPShim] 0MultiplayerAPI universal bridge active ({BridgedMethodCount} sync methods, {BridgedFieldCount} sync fields).");
        }

        RimCoopSession.NetworkPumped += ResetLeakedWatchScope;
        CommandSessionBridge.SessionReset += ResetLeakedWatchScope;
    }

    internal static void ResetLeakedWatchScope()
    {
        if (_watchDepth > 0 || ActiveWatchSamples.Count > 0)
        {
            _watchDepth = 0;
            ActiveWatchSamples.Clear();
        }
    }

    public static int ScanAssembly(Assembly? assembly)
    {
        if (assembly == null || assembly.IsDynamic || !ScannedAssemblies.Add(assembly))
            return 0;

        string asmName = assembly.GetName().Name ?? string.Empty;
        if (asmName is "RimCoop" or "0Harmony" or "0MultiplayerAPI" or "Multiplayer" ||
            asmName.StartsWith("System", StringComparison.Ordinal) ||
            asmName.StartsWith("Microsoft", StringComparison.Ordinal) ||
            asmName.StartsWith("Unity", StringComparison.Ordinal) ||
            asmName.StartsWith("Waylith", StringComparison.Ordinal) ||
            asmName.StartsWith("Brutal", StringComparison.Ordinal) ||
            asmName.StartsWith("K4os", StringComparison.Ordinal) ||
            assembly == typeof(Thing).Assembly ||
            assembly == typeof(object).Assembly)
        {
            return 0;
        }

        Type[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }

        int added = 0;
        for (int i = 0; i < types.Length; i++)
        {
            var t = types[i];
            if (t == null) continue;

            // Scan methods for [Multiplayer.API.SyncMethodAttribute] (or any attribute full-named *.SyncMethodAttribute)
            var methods = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            for (int j = 0; j < methods.Length; j++)
            {
                var m = methods[j];
                if (!HasMpAttribute(m, "SyncMethodAttribute", out int syncContext))
                    continue;
                if (TryRegisterMpSyncMethod(m, syncContext))
                    added++;
            }

            // Scan fields for [Multiplayer.API.SyncFieldAttribute]
            var fields = t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            for (int j = 0; j < fields.Length; j++)
            {
                var f = fields[j];
                if (!HasMpAttribute(f, "SyncFieldAttribute", out _))
                    continue;
                if (TryRegisterMpSyncField(t, f.Name))
                    added++;
            }

            // Replay explicit MP.RegisterSyncMethod / RegisterSyncField calls in dedicated MP compat classes
            // (including soft-reflection HarmonyLib.Traverse registrations with no hard 0MultiplayerAPI reference)
            if (IsDedicatedMpBootstrapType(t))
            {
                added += TryHarvestExplicitMpRegistrationsFromType(t);
            }
        }

        return added;
    }

    public static bool IsEligibleMpSyncMethod(MethodInfo? method)
    {
        if (method == null || method.IsAbstract || method.IsGenericMethodDefinition)
            return false;

        // Only void action/command methods are safe to intercept and skip locally on the Mirror Client.
        // Non-void [SyncMethod] methods in mods (e.g. FindPartner() -> Pawn) are lockstep RNG simulation helpers
        // that already run exclusively on the Host.
        if (method.ReturnType != typeof(void))
            return false;

        var decl = method.DeclaringType;
        if (decl == null || decl.IsGenericTypeDefinition || IsCompilerClosureType(decl))
            return false;

        if (!method.IsStatic && !IsSupportedWireType(decl, isTarget: true))
            return false;

        var parms = method.GetParameters();
        if (parms.Length > UniversalRelayCodec.MaxArgs)
            return false;

        for (int i = 0; i < parms.Length; i++)
        {
            var pt = parms[i].ParameterType;
            if (pt.IsByRef || pt.IsPointer || IsCompilerClosureType(pt) || !IsSupportedWireType(pt, isTarget: false))
                return false;
        }

        return true;
    }

    internal static bool TryRegisterMpSyncMethod(MethodInfo? method, int syncContext = 0)
    {
        if (!IsEligibleMpSyncMethod(method))
            return false;

        // SyncContext is a [Flags] enum in 0MultiplayerAPI (MapSelected == 2).
        bool registered = ((syncContext & 2) != 0 && method!.IsStatic && method.GetParameters().Length > 0)
            ? UniversalActionRelay.RegisterMapSelectedAction(method, mode: RelayMode.HostOnly)
            : UniversalActionRelay.Register(method!, RelayMode.HostOnly);

        if (registered)
            BridgedMethodCount++;
        return registered;
    }

    internal static bool TryRegisterMpSyncField(Type? targetType, string? memberPath)
    {
        if (targetType == null || string.IsNullOrWhiteSpace(memberPath))
            return false;
        if (!TryResolveFieldChain(targetType, memberPath, out var chain) || chain.Length == 0)
            return false;

        var leafType = chain[^1].FieldType;
        if (!IsSupportedWireType(targetType, isTarget: true) || !IsSupportedWireType(leafType, isTarget: false))
            return false;

        string key = $"{targetType.FullName}::{memberPath}";
        if (RegisteredFieldKeys.Add(key))
        {
            BridgedFieldCount++;
            return true;
        }
        return false;
    }

    // ==================== Explicit MP.WatchBegin / Watch / WatchEnd Runtime Support ====================

    public static void BeginWatchScope()
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror && !ColonyStateSync.CanBroadcastFromHost)
            return;
        if (MirrorSyncRuntime.IsApplyingRemote)
            return;
        if (_watchDepth == 0)
        {
            var ev = UnityEngine.Event.current;
            if (ev != null && (ev.type == UnityEngine.EventType.Repaint || ev.type == UnityEngine.EventType.Layout))
                return;
        }
        _watchDepth++;
    }

    public static void TrackWatchedField(Type? targetType, object? target, string? memberPath)
    {
        if (_watchDepth <= 0 || MirrorSyncRuntime.IsApplyingRemote || string.IsNullOrWhiteSpace(memberPath))
            return;

        Type? resolvedType = target?.GetType() ?? targetType;
        if (resolvedType == null || target == null)
            return;

        if (!TryResolveFieldChain(resolvedType, memberPath, out var chain) || chain.Length == 0)
            return;
        if (!IsSupportedWireType(resolvedType, isTarget: true) || !IsSupportedWireType(chain[^1].FieldType, isTarget: false))
            return;

        object? owner = target;
        for (int i = 0; i < chain.Length - 1; i++)
        {
            owner = chain[i].GetValue(owner);
            if (owner == null) return;
        }

        var leaf = chain[^1];
        object? val = leaf.GetValue(owner);
        ActiveWatchSamples.Add(new WatchedFieldSample(target, memberPath, leaf, owner, val));
    }

    public static void EndWatchScope()
    {
        if (_watchDepth <= 0) return;
        _watchDepth--;
        if (_watchDepth > 0 || ActiveWatchSamples.Count == 0)
            return;

        try
        {
            if (MirrorSyncRuntime.IsApplyingRemote)
                return;
            bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
            bool isHost = ColonyStateSync.CanBroadcastFromHost;
            if (!isClient && !isHost)
                return;

            for (int i = 0; i < ActiveWatchSamples.Count; i++)
            {
                var sample = ActiveWatchSamples[i];
                object? afterValue = sample.LeafField.GetValue(sample.LeafOwner);
                if (Equals(sample.BeforeValue, afterValue))
                    continue;

                ApplyWatchedFieldMutation(sample.Target, sample.MemberPath, afterValue, isClient);
            }
        }
        finally
        {
            ActiveWatchSamples.Clear();
        }
    }

    [RimCoopSync(RelayMode.HostAndBroadcast)]
    public static void ApplySyncedFieldEnvelope(int mapId, string envelopeB64)
    {
        if (string.IsNullOrEmpty(envelopeB64))
            return;
        if (!UniversalRelayCodec.TryDecodeEnvelopeFromBase64(envelopeB64, out var env) ||
            string.IsNullOrEmpty(env.MethodKey) ||
            env.Args.Length != 1)
            return;

        if (env.Target.Kind == RelayArgKind.ExposableXml ||
            !UniversalActionRelay.TryDecodeValue(env.Target, typeof(object), mapId, out var holder) || holder == null)
            return;

        if (!TryResolveFieldChain(holder.GetType(), env.MethodKey, out var chain) || chain.Length == 0)
            return;

        var owners = new object[chain.Length];
        owners[0] = holder;
        for (int i = 0; i < chain.Length - 1; i++)
        {
            object? next = chain[i].GetValue(owners[i]);
            if (next == null) return;
            owners[i + 1] = next;
        }

        var leaf = chain[^1];
        if (!UniversalActionRelay.TryDecodeValue(env.Args[0], leaf.FieldType, mapId, out var decoded))
            return;

        SetFieldChainValue(owners, chain, decoded);

        if (RimCoopSession.IsHost)
        {
            if (holder is Thing t && t.Map != null && t is not Pawn)
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(t, t.Map);
            else if (holder is ThingComp tc && tc.parent?.Map != null && tc.parent is not Pawn)
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(tc.parent, tc.parent.Map);
            else if (holder is MapComponent mc && mc.map != null)
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(mc.map, MapSubstateKind.ModComponents);
            else if (holder is GameComponent or WorldComponent)
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.ModComponents);
            else if (holder is Zone z && z.Map != null)
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(z.Map, MapSubstateKind.Zones);
            else if (holder is Area a && a.Map != null)
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(a.Map, MapSubstateKind.Areas);
            else if (holder is WorldObject or WorldObjectComp)
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
        }
    }

    internal static void SetFieldChainValue(object[] owners, FieldInfo[] chain, object? value)
    {
        chain[^1].SetValue(owners[^1], value);
        for (int i = chain.Length - 2; i >= 0; i--)
        {
            if (chain[i].FieldType.IsValueType)
                chain[i].SetValue(owners[i], owners[i + 1]);
        }
    }

    private static void ApplyWatchedFieldMutation(object target, string memberPath, object? afterValue, bool isClient)
    {
        if (!isClient && !ColonyStateSync.CanBroadcastFromHost)
            return;

        int mapId = Find.CurrentMap?.uniqueID ?? -1;
        if (!UniversalActionRelay.TryEncodeReceiver(target, out var holderVal, ref mapId))
            return;
        if (!UniversalActionRelay.TryEncodeValue(afterValue, out var argVal, ref mapId))
            return;

        var env = new RelayCallEnvelope(memberPath, RelayMode.HostAndBroadcast, holderVal, new[] { argVal });
        string b64 = UniversalRelayCodec.EncodeEnvelopeToBase64(env);

        int suppressThingId = holderVal.Kind switch
        {
            RelayArgKind.Thing or RelayArgKind.ThingComp or RelayArgKind.Bill or
            RelayArgKind.PawnTracker or RelayArgKind.Ability or RelayArgKind.Hediff or
            RelayArgKind.Gene or RelayArgKind.AbilityComp or RelayArgKind.HediffComp => holderVal.IntB,
            _ => -1
        };
        if (isClient && suppressThingId >= 0)
            MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(suppressThingId, 350);

        ApplySyncedFieldEnvelope(mapId, b64);
    }

    // ==================== 0MultiplayerAPI Runtime Patching & IL Harvesting ====================

    private static void TryPatchMpTypeInAssembly(Harmony harmony, Assembly asm)
    {
        Type? mpType;
        try { mpType = asm.GetType("Multiplayer.API.MP", throwOnError: false); }
        catch { return; }
        if (mpType == null) return;

        try
        {
            var regAllAsm = AccessTools.DeclaredMethod(mpType, "RegisterAll", new[] { typeof(Assembly) });
            if (regAllAsm != null)
                harmony.Patch(regAllAsm, postfix: new HarmonyMethod(typeof(MultiplayerApiShim), nameof(MP_RegisterAll_Postfix)));

            foreach (var m in mpType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name == "RegisterSyncMethod")
                {
                    var ps = m.GetParameters();
                    if (ps.Length >= 1 && ps[0].ParameterType == typeof(MethodInfo))
                        harmony.Patch(m, postfix: new HarmonyMethod(typeof(MultiplayerApiShim), nameof(MP_RegisterSyncMethod_MethodInfo_Postfix)));
                    else if (ps.Length >= 2 && ps[0].ParameterType == typeof(Type) && ps[1].ParameterType == typeof(string))
                        harmony.Patch(m, postfix: new HarmonyMethod(typeof(MultiplayerApiShim), nameof(MP_RegisterSyncMethod_ByName_Postfix)));
                }
                else if (m.Name == "RegisterSyncField")
                {
                    var ps = m.GetParameters();
                    if (ps.Length >= 1 && ps[0].ParameterType == typeof(FieldInfo))
                        harmony.Patch(m, postfix: new HarmonyMethod(typeof(MultiplayerApiShim), nameof(MP_RegisterSyncField_FieldInfo_Postfix)));
                    else if (ps.Length >= 2 && ps[0].ParameterType == typeof(Type) && ps[1].ParameterType == typeof(string))
                        harmony.Patch(m, postfix: new HarmonyMethod(typeof(MultiplayerApiShim), nameof(MP_RegisterSyncField_ByPath_Postfix)));
                }
                else if (m.Name == "WatchBegin" && m.GetParameters().Length == 0)
                {
                    harmony.Patch(m, postfix: new HarmonyMethod(typeof(MultiplayerApiShim), nameof(MP_WatchBegin_Postfix)));
                }
                else if (m.Name == "WatchEnd" && m.GetParameters().Length == 0)
                {
                    harmony.Patch(m, postfix: new HarmonyMethod(typeof(MultiplayerApiShim), nameof(MP_WatchEnd_Postfix)));
                }
                else if (m.Name == "Watch")
                {
                    var ps = m.GetParameters();
                    if (ps.Length >= 2 && ps[0].ParameterType == typeof(object) && ps[1].ParameterType == typeof(string))
                        harmony.Patch(m, postfix: new HarmonyMethod(typeof(MultiplayerApiShim), nameof(MP_Watch_ObjField_Postfix)));
                    else if (ps.Length >= 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(object))
                        harmony.Patch(m, postfix: new HarmonyMethod(typeof(MultiplayerApiShim), nameof(MP_Watch_PathObj_Postfix)));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.MPShim] Optional MP hook skipped in {asm.GetName().Name}: {ex.Message}");
        }
    }

    private static void MP_RegisterAll_Postfix(Assembly? __0) => ScanAssembly(__0);
    private static void MP_RegisterSyncMethod_MethodInfo_Postfix(MethodInfo? __0) => TryRegisterMpSyncMethod(__0);
    private static void MP_RegisterSyncMethod_ByName_Postfix(Type? __0, string? __1)
    {
        if (__0 == null || string.IsNullOrEmpty(__1)) return;
        var method = AccessTools.Method(__0, __1) ?? AccessTools.PropertySetter(__0, __1);
        TryRegisterMpSyncMethod(method);
    }
    private static void MP_RegisterSyncField_FieldInfo_Postfix(FieldInfo? __0)
    {
        if (__0?.DeclaringType != null)
            TryRegisterMpSyncField(__0.DeclaringType, __0.Name);
    }
    private static void MP_RegisterSyncField_ByPath_Postfix(Type? __0, string? __1) => TryRegisterMpSyncField(__0, __1);
    private static void MP_WatchBegin_Postfix() => BeginWatchScope();
    private static void MP_WatchEnd_Postfix() => EndWatchScope();
    private static void MP_Watch_ObjField_Postfix(object? __0, string? __1) => TrackWatchedField(__0?.GetType(), __0, __1);
    private static void MP_Watch_PathObj_Postfix(string? __0, object? __1) => TrackWatchedField(__1?.GetType(), __1, __0);

    private static bool IsDedicatedMpBootstrapType(Type t)
    {
        string n = t.Name;
        return n is "Multiplayer" or "MultiplayerCompat" or "MultiplayerSupport" ||
               n.EndsWith("_Multiplayer", StringComparison.Ordinal);
    }

    /// <summary>
    /// Harvests <c>AccessTools.Method(typeof(T), "Foo")</c> / <c>MP.RegisterSyncMethod(typeof(T), "Foo")</c>
    /// and <c>MP.RegisterSyncField(typeof(T), "field")</c> literals from static MP registration constructors
    /// that skipped execution at game startup because <c>MP.enabled</c> was false.
    /// </summary>
    internal static int TryHarvestExplicitMpRegistrationsFromType(Type bootstrapType)
    {
        int count = 0;
        var methods = bootstrapType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Cast<MethodBase>()
            .Concat(bootstrapType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly));

        foreach (var mb in methods)
        {
            List<CodeInstruction> instructions;
            try { instructions = PatchProcessor.GetCurrentInstructions(mb); }
            catch { continue; }
            if (instructions == null || instructions.Count < 3) continue;

            Type? lastLoadedType = null;
            string? lastLoadedString = null;
            string? pendingTraverseRegistration = null;

            for (int i = 0; i < instructions.Count; i++)
            {
                var ins = instructions[i];
                if (ins.opcode == OpCodes.Ldtoken)
                {
                    if (ins.operand is Type t) lastLoadedType = t;
                }
                else if (ins.opcode == OpCodes.Ldstr)
                {
                    if (ins.operand is string s)
                    {
                        if (string.Equals(s, "RegisterSyncMethod", StringComparison.Ordinal) ||
                            string.Equals(s, "RegisterSyncField", StringComparison.Ordinal))
                        {
                            pendingTraverseRegistration = s;
                        }
                        lastLoadedString = s;
                    }
                }
                else if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) && ins.operand is MethodBase called)
                {
                    string? declName = called.DeclaringType?.FullName;
                    if (declName == "HarmonyLib.AccessTools" && called.Name == "Method" &&
                        lastLoadedType != null && !string.IsNullOrEmpty(lastLoadedString))
                    {
                        var targetMethod = AccessTools.Method(lastLoadedType, lastLoadedString);
                        if (TryRegisterMpSyncMethod(targetMethod))
                            count++;
                        lastLoadedType = null;
                        lastLoadedString = null;
                    }
                    else if (declName == "Multiplayer.API.MP" &&
                             lastLoadedType != null && !string.IsNullOrEmpty(lastLoadedString))
                    {
                        if (called.Name == "RegisterSyncMethod")
                        {
                            var targetMethod = AccessTools.Method(lastLoadedType, lastLoadedString) ??
                                               AccessTools.PropertySetter(lastLoadedType, lastLoadedString);
                            if (TryRegisterMpSyncMethod(targetMethod))
                                count++;
                        }
                        else if (called.Name == "RegisterSyncField")
                        {
                            if (TryRegisterMpSyncField(lastLoadedType, lastLoadedString))
                                count++;
                        }
                        lastLoadedType = null;
                        lastLoadedString = null;
                    }
                    else if (declName == "HarmonyLib.Traverse" && called.Name == "GetValue" &&
                             !string.IsNullOrEmpty(pendingTraverseRegistration) &&
                             lastLoadedType != null && !string.IsNullOrEmpty(lastLoadedString) &&
                             !string.Equals(lastLoadedString, pendingTraverseRegistration, StringComparison.Ordinal))
                    {
                        if (string.Equals(pendingTraverseRegistration, "RegisterSyncMethod", StringComparison.Ordinal))
                        {
                            var targetMethod = AccessTools.Method(lastLoadedType, lastLoadedString) ??
                                               AccessTools.PropertySetter(lastLoadedType, lastLoadedString);
                            if (TryRegisterMpSyncMethod(targetMethod))
                                count++;
                        }
                        else if (string.Equals(pendingTraverseRegistration, "RegisterSyncField", StringComparison.Ordinal))
                        {
                            if (TryRegisterMpSyncField(lastLoadedType, lastLoadedString))
                                count++;
                        }
                        lastLoadedType = null;
                        lastLoadedString = null;
                    }
                }
            }
        }
        return count;
    }

    private static bool HasMpAttribute(MemberInfo member, string shortAttrName, out int syncContext)
    {
        syncContext = 0;
        IList<CustomAttributeData> attrs;
        try { attrs = member.GetCustomAttributesData(); }
        catch { return false; }

        for (int i = 0; i < attrs.Count; i++)
        {
            string? fullName = attrs[i].AttributeType.FullName;
            if (fullName == null) continue;
            if (string.Equals(fullName, "Multiplayer.API." + shortAttrName, StringComparison.Ordinal) ||
                fullName.EndsWith("." + shortAttrName, StringComparison.Ordinal))
            {
                if (attrs[i].ConstructorArguments.Count > 0 && TryConvertSyncContext(attrs[i].ConstructorArguments[0].Value, out int ctx))
                    syncContext = ctx;
                foreach (var named in attrs[i].NamedArguments)
                {
                    if (string.Equals(named.MemberName, "context", StringComparison.OrdinalIgnoreCase) &&
                        TryConvertSyncContext(named.TypedValue.Value, out int namedCtx))
                    {
                        syncContext = namedCtx;
                    }
                }
                return true;
            }
        }
        return false;
    }

    private static bool TryConvertSyncContext(object? value, out int syncContext)
    {
        syncContext = 0;
        if (value == null) return false;
        try
        {
            syncContext = Convert.ToInt32(value);
            return true;
        }
        catch { return false; }
    }

    private static bool TryResolveFieldChain(Type rootType, string memberPath, out FieldInfo[] chain)
    {
        string key = $"{rootType.FullName}|{memberPath}";
        if (FieldChainCache.TryGetValue(key, out var cached))
        {
            chain = cached.Chain;
            return chain.Length > 0;
        }

        string[] segments = memberPath.Split('/', '.');
        var list = new List<FieldInfo>(segments.Length);
        Type cur = rootType;
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i].Trim();
            if (string.IsNullOrEmpty(seg))
            {
                chain = Array.Empty<FieldInfo>();
                FieldChainCache[key] = (rootType, chain);
                return false;
            }
            var f = AccessTools.Field(cur, seg);
            if (f == null)
            {
                chain = Array.Empty<FieldInfo>();
                FieldChainCache[key] = (rootType, chain);
                return false;
            }
            list.Add(f);
            cur = f.FieldType;
        }

        chain = list.ToArray();
        FieldChainCache[key] = (rootType, chain);
        return chain.Length > 0;
    }

    private static bool IsCompilerClosureType(Type t)
    {
        if (t.Name.Contains("<>c", StringComparison.Ordinal) ||
            t.Name.Contains("DisplayClass", StringComparison.Ordinal))
            return true;
        return t.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);
    }

    public static bool IsSupportedWireType(Type type, bool isTarget) =>
        UniversalActionRelay.IsWireTypeSupported(type, isTarget);
}
