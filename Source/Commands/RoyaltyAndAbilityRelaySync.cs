using System.Reflection;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Item 29 (Royalty Psycasts, Farskip, Permits, Shuttle Launch) & Universal Ability Sync,
/// built directly on top of <see cref="UniversalActionRelay"/> (zero custom wire codecs).
/// Covers:
/// - All RimWorld/DLC/Mod <see cref="Ability"/> casts: 1-target, 2-target DestinationSelector (Skip),
///   self-cast, and world-map casts (Farskip) via <see cref="Ability.QueueCastingJob"/>.
/// - All <see cref="RoyalTitlePermitWorker_Targeted"/> subclasses (CallShuttle, CallAid,
///   DropResources, CallLaborers, OrbitalStrike, and custom mod permits) + caravan permits.
/// - Royalty permit shuttle world-map launch (<see cref="ShipJob_Wait.Launch"/>).
/// </summary>
public static class RoyaltyAndAbilityRelaySync
{
    private static readonly FieldInfo? PermitCallerField =
        typeof(RoyalTitlePermitWorker_Targeted).GetField("caller", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PermitMapField =
        typeof(RoyalTitlePermitWorker_Targeted).GetField("map", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PermitFreeField =
        typeof(RoyalTitlePermitWorker_Targeted).GetField("free", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly MethodInfo? ShipJobWaitLaunchMethod =
        typeof(ShipJob_Wait).GetMethod("Launch", BindingFlags.Instance | BindingFlags.NonPublic,
            null, new[] { typeof(PlanetTile), typeof(TransportersArrivalAction) }, null);

    private static readonly MethodInfo? CallShuttleToCaravanMethod =
        typeof(RoyalTitlePermitWorker_CallShuttle).GetMethod("CallShuttleToCaravan", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? CallResourcesToCaravanMethod =
        typeof(RoyalTitlePermitWorker_DropResources).GetMethod("CallResourcesToCaravan", BindingFlags.Instance | BindingFlags.NonPublic);

    private static bool _patched;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        // 1. Declarative registration of RimWorld's universal Ability casting entry points
        //    (Royalty Wallraise/Waterskip/Skip/Neuroquake/Farskip + Biotech/Ideology/Anomaly/VPE/Mod abilities).
        UniversalActionRelay.Register(
            AccessTools.Method(typeof(Ability), nameof(Ability.QueueCastingJob),
                new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo) }),
            RelayMode.HostOnly);

        UniversalActionRelay.Register(
            AccessTools.Method(typeof(Ability), nameof(Ability.QueueCastingJob),
                new[] { typeof(GlobalTargetInfo) }),
            RelayMode.HostOnly);

        // 2. Auto-register [RimStreamSync] methods in RimStream assembly (validates attribute scanner end-to-end).
        UniversalActionRelay.RegisterAssemblyAttributes(typeof(RoyaltyAndAbilityRelaySync).Assembly);

        // 3. Allow Royalty "Call royal aid" FloatMenu and permit shuttle "Launch" WorldTargeter to open locally on Client.
        UniversalIntentPatches.RegisterLocalOnlyGizmoPredicate(IsLocalRoyaltyOrShuttleGizmo);

        // 4. Generic hook on all non-abstract RoyalTitlePermitWorker_Targeted subclasses (vanilla + mod permits).
        var permitPrefix = new HarmonyMethod(typeof(RoyaltyAndAbilityRelaySync), nameof(PermitWorker_OrderForceTarget_Prefix));
        foreach (var subType in GenTypes.AllSubclassesNonAbstract(typeof(RoyalTitlePermitWorker_Targeted)))
        {
            var m = subType.GetMethod(
                nameof(RoyalTitlePermitWorker_Targeted.OrderForceTarget),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
                null, new[] { typeof(LocalTargetInfo) }, null);
            if (m != null)
                harmony.Patch(m, prefix: permitPrefix);
        }

        // 5. Caravan Royalty permits (CallShuttleToCaravan, CallResourcesToCaravan).
        var caravanPermitPrefix = new HarmonyMethod(typeof(RoyaltyAndAbilityRelaySync), nameof(PermitWorker_CaravanPermit_Prefix));
        if (CallShuttleToCaravanMethod != null)
            harmony.Patch(CallShuttleToCaravanMethod, prefix: caravanPermitPrefix);
        if (CallResourcesToCaravanMethod != null)
            harmony.Patch(CallResourcesToCaravanMethod, prefix: caravanPermitPrefix);

        // 6. Royalty permit shuttle world-map launch (ShipJob_Wait.Launch).
        if (ShipJobWaitLaunchMethod != null)
        {
            harmony.Patch(
                ShipJobWaitLaunchMethod,
                prefix: new HarmonyMethod(typeof(RoyaltyAndAbilityRelaySync), nameof(ShipJobWait_Launch_Prefix)));
        }
    }

    private static bool IsLocalRoyaltyOrShuttleGizmo(Command cmd)
    {
        if (cmd is not Command_Action) return false;
        string label = cmd.defaultLabel ?? string.Empty;
        if (string.IsNullOrEmpty(label)) return false;

        if (label == "CommandCallRoyalAid".Translate())
            return true;

        if (label == "CommandLaunchGroup".Translate() && HasSelectedShuttle())
            return true;

        return false;
    }

    private static bool HasSelectedShuttle()
    {
        var selected = Find.Selector?.SelectedObjectsListForReading;
        if (selected == null) return false;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i] is ThingWithComps twc && twc.GetComp<CompShuttle>() != null)
                return true;
        }
        return false;
    }

    private static bool PermitWorker_OrderForceTarget_Prefix(
        RoyalTitlePermitWorker_Targeted __instance,
        LocalTargetInfo target)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return true;

        var caller = PermitCallerField?.GetValue(__instance) as Pawn;
        var def = __instance.def;
        if (caller == null || def == null) return false;

        bool free = PermitFreeField?.GetValue(__instance) is true;
        var faction = GetWorkerFaction(__instance);
        float biocodeChance = GetWorkerBiocodeChance(__instance);

        ExecuteTargetedPermit(caller, def, faction, free, biocodeChance, target);
        return false;
    }

    private static bool PermitWorker_CaravanPermit_Prefix(
        RoyalTitlePermitWorker __instance,
        Pawn caller,
        Faction faction,
        bool free)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return true;

        if (caller == null || __instance.def == null) return false;
        ExecuteCaravanPermit(caller, __instance.def, faction, free);
        return false;
    }

    private static bool ShipJobWait_Launch_Prefix(
        ShipJob_Wait __instance,
        PlanetTile destinationTile,
        TransportersArrivalAction arrivalAction)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return true;

        var shipThing = __instance.transportShip?.shipThing;
        if (shipThing == null) return false;

        CameraJumper.TryHideWorld();
        ExecuteShuttleLaunch(shipThing, destinationTile, arrivalAction);
        return false;
    }

    /// <summary>
    /// Relayed via <see cref="UniversalActionRelay"/> from Client to Host for all targeted Royalty permits.
    /// </summary>
    [RimStreamSync(RelayMode.HostOnly)]
    public static void ExecuteTargetedPermit(
        Pawn caller,
        RoyalTitlePermitDef permitDef,
        Faction? faction,
        bool free,
        float biocodeChance,
        LocalTargetInfo target)
    {
        if (caller == null || permitDef == null || caller.MapHeld == null) return;
        if (permitDef.Worker is not RoyalTitlePermitWorker_Targeted worker) return;

        PermitCallerField?.SetValue(worker, caller);
        PermitMapField?.SetValue(worker, caller.MapHeld);
        PermitFreeField?.SetValue(worker, free);
        SetWorkerFaction(worker, faction);
        SetWorkerBiocodeChance(worker, biocodeChance);

        worker.OrderForceTarget(target);
    }

    /// <summary>
    /// Relayed via <see cref="UniversalActionRelay"/> from Client to Host for caravan Royalty permits.
    /// </summary>
    [RimStreamSync(RelayMode.HostOnly)]
    public static void ExecuteCaravanPermit(
        Pawn caller,
        RoyalTitlePermitDef permitDef,
        Faction? faction,
        bool free)
    {
        if (caller == null || permitDef == null || faction == null) return;
        var worker = permitDef.Worker;
        if (worker is RoyalTitlePermitWorker_CallShuttle)
            CallShuttleToCaravanMethod?.Invoke(worker, new object[] { caller, faction, free });
        else if (worker is RoyalTitlePermitWorker_DropResources)
            CallResourcesToCaravanMethod?.Invoke(worker, new object[] { caller, faction, free });
    }

    /// <summary>
    /// Relayed via <see cref="UniversalActionRelay"/> from Client to Host for Royalty permit shuttle launch.
    /// </summary>
    [RimStreamSync(RelayMode.HostOnly)]
    public static void ExecuteShuttleLaunch(
        Thing shipThing,
        PlanetTile destinationTile,
        TransportersArrivalAction? arrivalAction)
    {
        if (shipThing is not ThingWithComps twc) return;
        var shuttle = twc.GetComp<CompShuttle>();
        if (shuttle?.shipParent?.curJob is not ShipJob_Wait waitJob) return;
        if (ShipJobWaitLaunchMethod == null) return;

        ShipJobWaitLaunchMethod.Invoke(waitJob, new object?[] { destinationTile, arrivalAction });
    }

    private static Faction? GetWorkerFaction(RoyalTitlePermitWorker_Targeted worker)
    {
        var t = worker.GetType();
        var f = t.GetField("calledFaction", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
             ?? t.GetField("faction", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        return f?.GetValue(worker) as Faction;
    }

    private static void SetWorkerFaction(RoyalTitlePermitWorker_Targeted worker, Faction? faction)
    {
        var t = worker.GetType();
        var f = t.GetField("calledFaction", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
             ?? t.GetField("faction", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (f != null && typeof(Faction).IsAssignableFrom(f.FieldType))
            f.SetValue(worker, faction);
    }

    private static float GetWorkerBiocodeChance(RoyalTitlePermitWorker_Targeted worker)
    {
        var f = worker.GetType().GetField("biocodeChance", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        return f != null && f.FieldType == typeof(float) && f.GetValue(worker) is float v ? v : 1f;
    }

    private static void SetWorkerBiocodeChance(RoyalTitlePermitWorker_Targeted worker, float chance)
    {
        var f = worker.GetType().GetField("biocodeChance", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (f != null && f.FieldType == typeof(float))
            f.SetValue(worker, chance);
    }
}
