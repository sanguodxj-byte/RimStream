using System.Reflection;
using HarmonyLib;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Declarative soft-reflection registration table for Vanilla Expanded frameworks (ARCH-U23 consolidated):
/// - All receiver resolution (<c>VEF.Abilities.Ability</c>, <c>PipeSystem.Process</c>, <c>Dialog_CreatePsyring</c>)
///   now routes 100% through <see cref="UniversalActionRelay"/> generic <c>ThingSubObject</c> and
///   <see cref="UniversalActionRelay.RegisterWindowAction"/> without bespoke wire target codecs.
/// - Gizmo right-click <c>autoCast</c> and <c>ITab_Pawn_Psycasts</c> / <c>Window_Overclock</c> field edits
///   reuse <c>GizmoInvoke</c>, <see cref="GenericITabCompSync"/>, and <see cref="UniversalConfigDialogRelay"/>.
/// </summary>
public static class VanillaExpandedCompatBridge
{
    private static bool _patched;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        ApplyVefAbilitiesBridge();
        ApplyVefPipeSystemBridge();
        ApplyVpeBridge();
    }

    internal static int BindAbilityFrameworkMethods(Type? compType, Type? abilityType, Type? abilityDefType)
    {
        int registered = 0;

        if (compType != null && abilityDefType != null &&
            UniversalActionRelay.TryRegisterHostOnly(compType, "GiveAbility", [abilityDefType]))
        {
            registered++;
        }

        if (abilityType != null)
        {
            var targetIndexField = FindHierarchyField(abilityType, "currentTargetingIndex", typeof(int));
            var createCastJob = AccessTools.Method(abilityType, "CreateCastJob", [typeof(GlobalTargetInfo[])]);
            if (createCastJob != null &&
                (createCastJob.ReturnType == typeof(void) || createCastJob.ReturnType == typeof(bool)) &&
                UniversalActionRelay.Register(createCastJob, RelayMode.HostOnly))
            {
                UniversalActionRelay.RegisterClientIntercept(createCastJob, (instance, _, submit) =>
                {
                    if (Sync.CoopPresenceManager.IsLocalSpectator)
                        return false;
                    submit();
                    if (UniversalActionRelay.LastClientSubmitSucceeded)
                        ResetTargetingIndexField(instance, targetIndexField);
                    else
                        NotifyClientSendFailed();
                    return false;
                });
                registered++;
            }
        }

        return registered;
    }

    internal static void ResetClientAbilityTargetingIndex(object? ability)
    {
        if (ability == null) return;
        var field = FindHierarchyField(ability.GetType(), "currentTargetingIndex", typeof(int));
        ResetTargetingIndexField(ability, field);
    }

    private static void ResetTargetingIndexField(object? ability, FieldInfo? field)
    {
        if (ability == null || field == null)
            return;
        if (field.DeclaringType?.IsInstanceOfType(ability) == true)
            field.SetValue(ability, -1);
    }

    internal static int BindPipeProcessMethods(Type? processType)
    {
        if (processType == null)
            return 0;

        var notifyOverclock = AccessTools.Method(processType, "Notify_OverclockChange", [typeof(float)]);
        if (notifyOverclock == null || !UniversalActionRelay.Register(notifyOverclock, RelayMode.HostOnly))
            return 0;

        // Flush tracked open-window Scribe diffs (e.g. CompAdvancedResourceProcessor.overclockMultiplier)
        // with baseline advance BEFORE forwarding Notify_OverclockChange(oldMultiplier) from PostClose,
        // preventing local double-scaling of tickLeft and suppressing redundant close diffs.
        UniversalActionRelay.RegisterClientIntercept(notifyOverclock, static (_, _, submit) =>
        {
            if (Sync.CoopPresenceManager.IsLocalSpectator)
                return false;
            if (!MirrorWorldBootstrap.IsMirrorWorldReady || Core.RimCoopSession.HostEpoch <= 0)
            {
                NotifyClientSendFailed();
                return false;
            }
            UniversalConfigDialogRelay.FlushAllActiveTrackedWindowDiffs(advanceBaseline: true);
            submit();
            if (!UniversalActionRelay.LastClientSubmitSucceeded)
                NotifyClientSendFailed();
            return false;
        });
        return 1;
    }

    private static void NotifyClientSendFailed()
    {
        if (Sync.CoopPresenceManager.IsLocalSpectator || LanguageDatabase.activeLanguage == null)
            return;
        MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
            Messages.Message("RimCoop_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false));
    }

    internal static int BindVpeMethods(Type? hediffType, Type? pathDefType, Type? dialogCreatePsyringType, Type? abilityDefType)
    {
        int registered = 0;

        if (hediffType != null)
        {
            if (UniversalActionRelay.TryRegisterHostOnly(hediffType, "SpentPoints", [typeof(int)])) registered++;
            if (UniversalActionRelay.TryRegisterHostOnly(hediffType, "ImproveStats", [typeof(int)])) registered++;
            if (pathDefType != null && UniversalActionRelay.TryRegisterHostOnly(hediffType, "UnlockPath", [pathDefType])) registered++;
            if (UniversalActionRelay.TryRegisterHostOnly(hediffType, "UnlockMeditationFocus", [typeof(MeditationFocusDef)])) registered++;
            if (UniversalActionRelay.TryRegisterHostOnly(hediffType, "Reset", Type.EmptyTypes)) registered++;
            if (UniversalActionRelay.TryRegisterHostOnly(hediffType, "ChangeLevel", [typeof(int), typeof(bool)])) registered++;
            if (UniversalActionRelay.TryRegisterHostOnly(hediffType, "GainExperience", [typeof(float), typeof(bool)])) registered++;
        }

        if (dialogCreatePsyringType != null && abilityDefType != null)
        {
            var createMethod = AccessTools.Method(dialogCreatePsyringType, "Create", [abilityDefType]);
            if (UniversalActionRelay.RegisterWindowAction(createMethod, RelayMode.HostOnly))
                registered++;
        }

        return registered;
    }

    private static void ApplyVefAbilitiesBridge()
    {
        var compType = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.CompAbilities");
        var abilityType = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.Ability");
        var abilityDefType = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.AbilityDef");
        if (compType == null && abilityType == null)
            return;

        int registered = BindAbilityFrameworkMethods(compType, abilityType, abilityDefType);
        if (registered > 0)
            Log.Message($"[RimCoop.ModCompat] VEF.Abilities soft relay bridge activated ({registered} hooks).");
    }

    private static void ApplyVefPipeSystemBridge()
    {
        var processType = GenTypes.GetTypeInAnyAssembly("PipeSystem.Process");
        int registered = BindPipeProcessMethods(processType);
        if (registered > 0)
            Log.Message($"[RimCoop.ModCompat] VEF PipeSystem soft relay bridge activated ({registered} hooks).");
    }

    private static void ApplyVpeBridge()
    {
        var hediffType = GenTypes.GetTypeInAnyAssembly("VanillaPsycastsExpanded.Hediff_PsycastAbilities");
        var pathDefType = GenTypes.GetTypeInAnyAssembly("VanillaPsycastsExpanded.PsycasterPathDef");
        var abilityDefType = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.AbilityDef");
        var dialogType = GenTypes.GetTypeInAnyAssembly("VanillaPsycastsExpanded.Technomancer.Dialog_CreatePsyring");

        int registered = BindVpeMethods(hediffType, pathDefType, dialogType, abilityDefType);
        if (registered > 0)
            Log.Message($"[RimCoop.ModCompat] Vanilla Psycasts Expanded soft relay bridge activated ({registered} hooks).");
    }

    private static FieldInfo? FindHierarchyField(Type type, string name, Type expectedFieldType)
    {
        for (Type? cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            var f = cur.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null && expectedFieldType.IsAssignableFrom(f.FieldType))
                return f;
        }
        return null;
    }
}
