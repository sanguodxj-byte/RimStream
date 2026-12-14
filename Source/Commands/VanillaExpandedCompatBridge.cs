using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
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
/// Zero-hard-dependency framework-level soft reflection bridges for the Vanilla Expanded ecosystem:
/// 1. VEF Abilities Framework (<c>VEF.Abilities.CompAbilities</c> &amp; <c>VEF.Abilities.Ability</c>):
///    covers VPE, VE Factions/Races/Animals/Genes, and all third-party mods built on VEF.Abilities.
/// 2. VEF PipeSystem &amp; Dual-Fuel Buildings (<c>PipeSystem.Window_Overclock</c>,
///    <c>VEF.Buildings.Gizmo_SetSecondaryFuelLevel</c>): covers VFE-Power, VE Chemfuel/Helixien/NutrientPaste, etc.
/// 3. Vanilla Psycasts Expanded (<c>Hediff_PsycastAbilities</c>, <c>Dialog_CreatePsyring</c>):
///    covers VPE's custom psycast tree ITab upgrades, path/meditation unlocks, resets, and psyring crafting.
/// </summary>
public static class VanillaExpandedCompatBridge
{
    private static bool _patched;

    // VEF.Abilities reflection handles
    private static Type? _compAbilitiesType;
    private static PropertyInfo? _compLearnedAbilitiesProp;
    private static PropertyInfo? _abilityCasterProp;
    private static FieldInfo? _abilityPawnField;
    private static FieldInfo? _abilityDefField;
    private static FieldInfo? _abilityAutoCastField;
    private static FieldInfo? _abilityTargetingIndexField;
    private static MethodInfo? _abilityCreateCastJobGlobalMethod;

    // PipeSystem.Window_Overclock reflection handles
    private static FieldInfo? _overclockBuildingField;
    private static FieldInfo? _overclockCachedField;
    private static FieldInfo? _processorMultiplierField;
    private static PropertyInfo? _processorProcessProp;
    private static MethodInfo? _processNotifyOverclockMethod;

    // VPE.Technomancer.Dialog_CreatePsyring reflection handles
    private static Type? _dialogCreatePsyringType;
    private static FieldInfo? _psyringFuelField;
    private static MethodInfo? _psyringCreateMethod;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        WindowLifecycleHub.EnsurePatched(harmony);
        ApplyVefAbilitiesBridge();
        ApplyVefPipeAndBuildingsBridge();
        ApplyVpeBridge();
    }

    // -------------------------------------------------------------------------
    // 1. VEF Abilities Framework Bridge
    // -------------------------------------------------------------------------
    private static void ApplyVefAbilitiesBridge()
    {
        var compType = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.CompAbilities");
        var abilityType = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.Ability");
        var abilityDefType = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.AbilityDef");

        if (compType == null && abilityType == null)
            return;

        int registered = 0;

        if (compType != null && abilityDefType != null)
        {
            _compAbilitiesType = compType;
            _compLearnedAbilitiesProp = AccessTools.Property(compType, "LearnedAbilities");
            if (TryRegisterHostOnly(compType, "GiveAbility", new[] { abilityDefType }))
                registered++;
        }

        if (abilityType != null)
        {
            _abilityCasterProp = AccessTools.Property(abilityType, "Caster");
            _abilityPawnField = AccessTools.Field(abilityType, "pawn");
            _abilityDefField = AccessTools.Field(abilityType, "def");
            _abilityAutoCastField = AccessTools.Field(abilityType, "autoCast");
            _abilityTargetingIndexField = AccessTools.Field(abilityType, "currentTargetingIndex");
            _abilityCreateCastJobGlobalMethod = AccessTools.Method(
                abilityType,
                "CreateCastJob",
                new[] { typeof(GlobalTargetInfo[]) });

            if (_abilityCreateCastJobGlobalMethod != null && _abilityDefField != null &&
                (_abilityCreateCastJobGlobalMethod.ReturnType == typeof(void) || _abilityCreateCastJobGlobalMethod.ReturnType == typeof(bool)) &&
                UniversalActionRelay.Register(_abilityCreateCastJobGlobalMethod, RelayMode.HostOnly, EncodeVefAbilityTarget, ResolveVefAbilityTarget))
            {
                registered++;
            }

            var doActionMethod = AccessTools.Method(abilityType, "DoAction", Type.EmptyTypes);
            if (doActionMethod != null && _abilityAutoCastField != null && _abilityDefField != null)
            {
                if (UniversalActionRelay.ObserveCall(doActionMethod, false,
                    (ability, _) => CaptureAutoCast(ability!))) registered++;
            }
        }

        if (registered > 0)
            Log.Message($"[RimStream.ModCompat] VEF.Abilities soft relay bridge activated ({registered} hooks).");
    }

    private static RelayArgValue EncodeVefAbilityTarget(object? abilityObj)
    {
        if (abilityObj == null) return RelayArgValue.NullValue;
        var caster = ResolveVefAbilityCaster(abilityObj);
        var defName = (_abilityDefField?.GetValue(abilityObj) as Def)?.defName;
        if (caster == null || string.IsNullOrEmpty(defName))
            return RelayArgValue.NullValue;

        if (MirrorWorldBootstrap.IsCurrentGameMirror && !MirrorSyncRuntime.IsApplyingRemote)
        {
            try { _abilityTargetingIndexField?.SetValue(abilityObj, -1); } catch { }
        }
        return RelayArgValue.FromString($"{caster.MapHeld?.uniqueID ?? -1}|{caster.thingIDNumber}|{defName}");
    }

    private static object? ResolveVefAbilityTarget(RelayArgValue val)
    {
        if (val.Kind != RelayArgKind.String || string.IsNullOrEmpty(val.StrA)) return null;
        int sep1 = val.StrA.IndexOf('|');
        if (sep1 <= 0) return null;
        int sep2 = val.StrA.IndexOf('|', sep1 + 1);
        if (sep2 <= sep1 + 1) return null;
        if (!int.TryParse(val.StrA.AsSpan(0, sep1), out int mapId) ||
            !int.TryParse(val.StrA.AsSpan(sep1 + 1, sep2 - sep1 - 1), out int thingId))
            return null;

        string abilityDefName = val.StrA.Substring(sep2 + 1);
        var map = EntityLookup.FindMap(mapId);
        var caster = map != null ? EntityLookup.FindThingOnMap(map, thingId) : EntityLookup.FindThingOrWorldPawn(mapId, thingId);
        return caster != null ? FindVefAbility(caster, abilityDefName) : null;
    }

    private static void CaptureAutoCast(object __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return;

        if (Event.current == null || Event.current.button != 1)
            return;

        var caster = ResolveVefAbilityCaster(__instance);
        var defName = (_abilityDefField?.GetValue(__instance) as Def)?.defName;
        if (caster == null || string.IsNullOrEmpty(defName) || _abilityAutoCastField == null)
            return;

        if (_abilityAutoCastField.GetValue(__instance) is bool autoCast)
            ExecuteVefAbilitySetAutoCast(caster, defName, autoCast);
    }

    [RimStreamSync(RelayMode.HostOnly)]
    public static void ExecuteVefAbilitySetAutoCast(Thing caster, string abilityDefName, bool autoCast)
    {
        var ability = FindVefAbility(caster, abilityDefName);
        if (ability == null || _abilityAutoCastField == null)
            return;

        _abilityAutoCastField.SetValue(ability, autoCast);
    }

    private static Thing? ResolveVefAbilityCaster(object ability)
    {
        if (_abilityCasterProp?.GetValue(ability) is Thing caster)
            return caster;
        return _abilityPawnField?.GetValue(ability) as Thing;
    }

    private static object? FindVefAbility(Thing caster, string abilityDefName)
    {
        if (caster is not ThingWithComps twc || _compAbilitiesType == null || _compLearnedAbilitiesProp == null || _abilityDefField == null)
            return null;

        ThingComp? comp = null;
        var comps = twc.AllComps;
        for (int i = 0; i < comps.Count; i++)
        {
            if (_compAbilitiesType.IsInstanceOfType(comps[i]))
            {
                comp = comps[i];
                break;
            }
        }
        if (comp == null) return null;

        if (_compLearnedAbilitiesProp.GetValue(comp) is not IEnumerable list)
            return null;

        foreach (var ab in list)
        {
            if (ab != null && string.Equals((_abilityDefField.GetValue(ab) as Def)?.defName, abilityDefName, StringComparison.Ordinal))
                return ab;
        }
        return null;
    }

    // -------------------------------------------------------------------------
    // 2. VEF PipeSystem & Dual-Fuel Buildings Bridge
    // -------------------------------------------------------------------------
    private static void ApplyVefPipeAndBuildingsBridge()
    {
        int registered = 0;

        var overclockWinType = GenTypes.GetTypeInAnyAssembly("PipeSystem.Window_Overclock");
        var processorCompType = GenTypes.GetTypeInAnyAssembly("PipeSystem.CompAdvancedResourceProcessor");
        if (overclockWinType != null && processorCompType != null)
        {
            _overclockBuildingField = AccessTools.Field(overclockWinType, "building");
            _overclockCachedField = AccessTools.Field(overclockWinType, "cachedOverclocking");
            _processorMultiplierField = AccessTools.Field(processorCompType, "overclockMultiplier");
            _processorProcessProp = AccessTools.Property(processorCompType, "Process");

            if (_overclockBuildingField != null && _processorMultiplierField != null)
            {
                WindowLifecycleHub.RegisterRemovePostfix("ProcessorSettings", (window, removed) =>
                {
                    if (removed && overclockWinType.IsInstanceOfType(window)) CaptureProcessorSettings(window);
                });
                registered++;
            }
        }

        if (registered > 0)
            Log.Message($"[RimStream.ModCompat] VEF PipeSystem soft relay bridge activated ({registered} hooks).");
    }

    private static void CaptureProcessorSettings(object __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return;

        // Note: Overclock multiplier field persistence is also generically synced on window close by ARCH-U15
        // (bound ThingComp window Scribe diff). This thin post-close hook only triggers PipeSystem's transient
        // in-memory Process.Notify_OverclockChange(oldMultiplier) recalculation immediately on the Host.
        var comp = _overclockBuildingField?.GetValue(__instance) as ThingComp;
        if (comp == null || _processorMultiplierField == null)
            return;

        float newMult = _processorMultiplierField.GetValue(comp) is float f1 ? f1 : 1f;
        float oldMult = _overclockCachedField?.GetValue(__instance) is float f0 ? f0 : newMult;
        if (Math.Abs(newMult - oldMult) > 0.0001f)
            ExecutePipeOverclock(comp, newMult, oldMult);

    }

    [RimStreamSync(RelayMode.HostOnly)]
    public static void ExecutePipeOverclock(ThingComp processorComp, float newMultiplier, float oldMultiplier)
    {
        if (processorComp == null || _processorMultiplierField == null)
            return;

        _processorMultiplierField.SetValue(processorComp, newMultiplier);
        var process = _processorProcessProp?.GetValue(processorComp);
        if (process != null)
        {
            _processNotifyOverclockMethod ??= AccessTools.Method(process.GetType(), "Notify_OverclockChange", new[] { typeof(float) });
            _processNotifyOverclockMethod?.Invoke(process, new object[] { oldMultiplier });
        }
    }

    // -------------------------------------------------------------------------
    // 3. Vanilla Psycasts Expanded (VPE) Bridge
    // -------------------------------------------------------------------------
    private static void ApplyVpeBridge()
    {
        int registered = 0;

        var hediffType = GenTypes.GetTypeInAnyAssembly("VanillaPsycastsExpanded.Hediff_PsycastAbilities");
        var pathDefType = GenTypes.GetTypeInAnyAssembly("VanillaPsycastsExpanded.PsycasterPathDef");
        if (hediffType != null)
        {
            if (TryRegisterHostOnly(hediffType, "SpentPoints", new[] { typeof(int) })) registered++;
            if (TryRegisterHostOnly(hediffType, "ImproveStats", new[] { typeof(int) })) registered++;
            if (pathDefType != null && TryRegisterHostOnly(hediffType, "UnlockPath", new[] { pathDefType })) registered++;
            if (TryRegisterHostOnly(hediffType, "UnlockMeditationFocus", new[] { typeof(MeditationFocusDef) })) registered++;
            if (TryRegisterHostOnly(hediffType, "Reset", Type.EmptyTypes)) registered++;
            if (TryRegisterHostOnly(hediffType, "ChangeLevel", new[] { typeof(int), typeof(bool) })) registered++;
            if (TryRegisterHostOnly(hediffType, "GainExperience", new[] { typeof(float), typeof(bool) })) registered++;
        }

        var abilityDefType = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.AbilityDef");
        _dialogCreatePsyringType = GenTypes.GetTypeInAnyAssembly("VanillaPsycastsExpanded.Technomancer.Dialog_CreatePsyring");
        if (_dialogCreatePsyringType != null && abilityDefType != null)
        {
            _psyringFuelField = AccessTools.Field(_dialogCreatePsyringType, "fuel");
            _psyringCreateMethod = AccessTools.Method(_dialogCreatePsyringType, "Create", new[] { abilityDefType });
            if (_psyringFuelField != null && _psyringCreateMethod != null)
            {
                if (UniversalActionRelay.Register(_psyringCreateMethod, RelayMode.HostOnly,
                    EncodeWindowOwner, ResolveWindowOwner)) registered++;
            }
        }

        if (registered > 0)
            Log.Message($"[RimStream.ModCompat] Vanilla Psycasts Expanded soft relay bridge activated ({registered} hooks).");
    }

    private static RelayArgValue EncodeWindowOwner(object? window)
    {
        int map = -1;
        return _psyringFuelField?.GetValue(window) is Thing owner &&
            UniversalActionRelay.TryEncodeValue(owner, out var value, ref map) ? value : RelayArgValue.NullValue;
    }

    private static object? ResolveWindowOwner(RelayArgValue value)
    {
        if (_dialogCreatePsyringType == null || _psyringFuelField == null ||
            !UniversalActionRelay.TryDecodeValue(value, typeof(Thing), -1, out var owner) || owner is not Thing)
            return null;
        var dialog = RuntimeHelpers.GetUninitializedObject(_dialogCreatePsyringType);
        _psyringFuelField.SetValue(dialog, owner);
        return dialog;
    }

    private static bool TryRegisterHostOnly(Type type, string methodName, Type[] paramTypes)
    {
        var method = AccessTools.Method(type, methodName, paramTypes);
        if (method == null) return false;
        return UniversalActionRelay.Register(method, RelayMode.HostOnly);
    }
}
