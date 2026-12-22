using System.Reflection;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;

namespace RimCoop.Commands;

/// <summary>
/// Unified Harmony interception &amp; Host/Client execution for:
/// - Item 27: Transporter &amp; Shuttle loading (Dialog_LoadTransporters) and launch (CompLaunchable.TryLaunch)
/// - Item 28: Vanilla ship launch countdown &amp; victory credits sync (ShipCountdown)
/// - Item 30 &amp; 33: Ideology rituals (Dialog_BeginRitual) &amp; Odyssey Gravship launch (Dialog_BeginGravshipLaunch)
/// - Item 32: Anomaly psychic rituals (Dialog_BeginPsychicRitual)
/// Consolidated onto <see cref="UniversalActionRelay"/>, <see cref="UniversalTransferableRelay"/>,
/// and <see cref="UniversalRitualPayload"/>.
/// </summary>
public static class RitualAndLaunchSync
{
    private static readonly FieldInfo? BeginRitual_AssignmentsField =
        typeof(Dialog_BeginRitual).GetField("assignments", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BeginRitual_RitualField =
        typeof(Dialog_BeginRitual).GetField("ritual", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BeginRitual_TargetField =
        typeof(Dialog_BeginRitual).GetField("target", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BeginRitual_OrganizerField =
        typeof(Dialog_BeginRitual).GetField("organizer", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BeginRitual_MapField =
        typeof(Dialog_BeginRitual).GetField("map", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BeginRitual_ObligationField =
        typeof(Dialog_BeginRitual).GetField("obligation", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly FieldInfo? BeginRitual_ActionField =
        typeof(Dialog_BeginRitual).GetField("action", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Dialog_BeginRitual, Action>
        PendingAbilityConfirmCallbacks = new();

    internal static void AttachPostStartCallback(Dialog_BeginRitual dlg, Action onConfirm)
    {
        if (dlg == null || onConfirm == null) return;
        PendingAbilityConfirmCallbacks.Remove(dlg);
        PendingAbilityConfirmCallbacks.Add(dlg, onConfirm);
    }

    private static readonly FieldInfo? GravLaunch_ForceVisitorsField =
        typeof(Dialog_BeginGravshipLaunch).GetField("forceVisitorsToLeave", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GravLaunch_BoardAnimalsField =
        typeof(Dialog_BeginGravshipLaunch).GetField("boardColonyAnimals", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GravLaunch_BoardMechsField =
        typeof(Dialog_BeginGravshipLaunch).GetField("boardColonyMechs", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo? PsychicRitual_DefField =
        typeof(Dialog_BeginPsychicRitual).GetField("psychicRitualDef", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PsychicRitual_AssignmentsField =
        typeof(Dialog_BeginPsychicRitual).GetField("assignments", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PsychicRitual_MapField =
        typeof(Dialog_BeginPsychicRitual).GetField("map", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo? LoadTransporters_MapField =
        typeof(Dialog_LoadTransporters).GetField("map", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? LoadTransporters_TransportersField =
        typeof(Dialog_LoadTransporters).GetField("transporters", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? LoadTransporters_TransferablesField =
        typeof(Dialog_LoadTransporters).GetField("transferables", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly MethodInfo? LoadTransporters_CheckForErrorsMethod =
        typeof(Dialog_LoadTransporters).GetMethod("CheckForErrors", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(List<Pawn>) }, null);
    internal static readonly MethodInfo? LoadTransporters_TryAcceptMethod =
        typeof(Dialog_LoadTransporters).GetMethod("TryAccept", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);

    private static readonly FieldInfo? ShipCountdown_TimeLeftField =
        typeof(ShipCountdown).GetField("timeLeft", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly FieldInfo? ShipCountdown_ShipRootField =
        typeof(ShipCountdown).GetField("shipRoot", BindingFlags.Static | BindingFlags.NonPublic);

    private static readonly FieldInfo? GravController_LandingMarkerField =
        typeof(WorldComponent_GravshipController).GetField("landingMarker", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? GravController_AbortLandingMethod =
        AccessTools.DeclaredMethod(typeof(WorldComponent_GravshipController), "AbortLanding");
    private static readonly FieldInfo? MoveGravship_DeselectedRotField =
        typeof(Designator_MoveGravship).GetField("deselectedRotation", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? BestowingWait_StartRitualMethod =
        AccessTools.DeclaredMethod(typeof(LordToil_BestowingCeremony_Wait), "StartRitual", new[] { typeof(List<Pawn>) });

    internal const float MirrorClientMinCountdownSeconds = 0.25f;

    private static bool _patched;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        // ---- Item 28 & Full-Game Victory Endings: ShipCountdown, CompHibernatable & GameVictoryUtility (via UniversalActionRelay) ----
        UniversalActionRelay.Register(
            typeof(ShipCountdown),
            nameof(ShipCountdown.InitiateCountdown),
            new[] { typeof(Building) },
            RelayMode.HostAndBroadcast);

        UniversalActionRelay.Register(
            typeof(ShipCountdown),
            nameof(ShipCountdown.InitiateCountdown),
            new[] { typeof(string) },
            RelayMode.HostAndBroadcast);

        var cancelCountdownMethod = AccessTools.Method(
            typeof(ShipCountdown),
            nameof(ShipCountdown.CancelCountdown),
            Type.EmptyTypes);
        if (cancelCountdownMethod != null)
        {
            UniversalActionRelay.Register(
                cancelCountdownMethod,
                RelayMode.HostAndBroadcast,
                callGuard: (_, _) => ShipCountdown.CountingDown);
            UniversalActionRelay.RegisterClientIntercept(
                cancelCountdownMethod,
                (_, _, _) => false);
        }

        UniversalActionRelay.Register(
            typeof(CompHibernatable),
            nameof(CompHibernatable.Startup),
            Type.EmptyTypes,
            RelayMode.HostOnly);

        UniversalActionRelay.Register(
            typeof(GameVictoryUtility),
            nameof(GameVictoryUtility.ShowCredits),
            new[] { typeof(string), typeof(SongDef), typeof(bool), typeof(float) },
            RelayMode.HostAndBroadcast);

        // ---- Item 27: Transporter & Shuttle Launch (via UniversalActionRelay) ----
        UniversalActionRelay.Register(
            typeof(CompLaunchable),
            nameof(CompLaunchable.TryLaunch),
            new[] { typeof(PlanetTile), typeof(TransportersArrivalAction) },
            RelayMode.HostOnly);

        UniversalActionRelay.Register(
            typeof(CaravanShuttleUtility),
            nameof(CaravanShuttleUtility.LaunchShuttle),
            new[] { typeof(Caravan), typeof(PlanetTile), typeof(TransportersArrivalAction) },
            RelayMode.HostOnly);

        // ---- Item 30 & 33: Dialog_BeginRitual & Dialog_BeginGravshipLaunch ----
        var beginRitualStart = AccessTools.DeclaredMethod(typeof(Dialog_BeginRitual), "Start");
        if (beginRitualStart != null)
            harmony.Patch(beginRitualStart, prefix: new HarmonyMethod(typeof(RitualAndLaunchSync), nameof(Dialog_BeginRitual_Start_Prefix)));

        var gravLaunchStart = AccessTools.DeclaredMethod(typeof(Dialog_BeginGravshipLaunch), "Start");
        if (gravLaunchStart != null)
            harmony.Patch(gravLaunchStart, prefix: new HarmonyMethod(typeof(RitualAndLaunchSync), nameof(Dialog_BeginGravshipLaunch_Start_Prefix)));

        // ---- Item 32: Dialog_BeginPsychicRitual ----
        var psychicStart = AccessTools.DeclaredMethod(typeof(Dialog_BeginPsychicRitual), "Start");
        if (psychicStart != null)
            harmony.Patch(psychicStart, prefix: new HarmonyMethod(typeof(RitualAndLaunchSync), nameof(Dialog_BeginPsychicRitual_Start_Prefix)));

        // ---- Item 27: Dialog_LoadTransporters ----
        var loadAccept = AccessTools.DeclaredMethod(typeof(Dialog_LoadTransporters), "TryAccept");
        if (loadAccept != null)
            harmony.Patch(loadAccept, prefix: new HarmonyMethod(typeof(RitualAndLaunchSync), nameof(Dialog_LoadTransporters_TryAccept_Prefix)));

        // ---- Odyssey: WorldComponent_GravshipController Landing Area Confirmation HUD ----
        var moveGravDesignate = AccessTools.DeclaredMethod(typeof(Designator_MoveGravship), nameof(Designator_MoveGravship.DesignateSingleCell), new[] { typeof(IntVec3) });
        if (moveGravDesignate != null)
        {
            harmony.Patch(
                moveGravDesignate,
                prefix: new HarmonyMethod(typeof(RitualAndLaunchSync), nameof(MoveGravship_DesignateSingleCell_Prefix)),
                postfix: new HarmonyMethod(typeof(RitualAndLaunchSync), nameof(MoveGravship_DesignateSingleCell_HostPostfix)));
        }

        var beginLanding = AccessTools.DeclaredMethod(typeof(GravshipLandingMarker), nameof(GravshipLandingMarker.BeginLanding), new[] { typeof(WorldComponent_GravshipController) });
        if (beginLanding != null)
            harmony.Patch(beginLanding, prefix: new HarmonyMethod(typeof(RitualAndLaunchSync), nameof(GravshipMarker_BeginLanding_Prefix)));

        if (GravController_AbortLandingMethod != null)
            harmony.Patch(GravController_AbortLandingMethod, prefix: new HarmonyMethod(typeof(RitualAndLaunchSync), nameof(GravController_AbortLanding_Prefix)));
    }

    // ---- Host / Client Execution Dispatch (preserves legacy action kinds) ----

    /// <summary>
    /// Keeps Mirror Client <see cref="ShipCountdown.CountingDown"/> active during the 7.2s launch fade
    /// while preventing Client's local <see cref="ShipCountdown.ShipCountdownUpdate"/> from reaching 0
    /// and calling <c>CountdownEnded()</c> locally (which would either NRE after Host despawns <c>shipRoot</c>
    /// or destroy ship buildings locally outside remote apply). Once Host broadcasts authoritative
    /// <see cref="GameVictoryUtility.ShowCredits"/>, <see cref="ResetShipCountdownState"/> clears the timer.
    /// </summary>
    internal static bool ClampMirrorShipCountdown(bool isMirrorGame, bool creditsShowing)
    {
        if (!isMirrorGame || ShipCountdown_TimeLeftField == null)
            return false;

        float timeLeft = ShipCountdown_TimeLeftField.GetValue(null) is float v ? v : -1000f;
        if (timeLeft < 0f)
            return false;

        ShipCountdown_ShipRootField?.SetValue(null, null);
        if (creditsShowing)
        {
            ShipCountdown_TimeLeftField.SetValue(null, -1000f);
            return true;
        }

        if (timeLeft < MirrorClientMinCountdownSeconds)
        {
            ShipCountdown_TimeLeftField.SetValue(null, MirrorClientMinCountdownSeconds);
            return true;
        }

        return false;
    }

    internal static void ResetShipCountdownState()
    {
        ShipCountdown_ShipRootField?.SetValue(null, null);
        ShipCountdown_TimeLeftField?.SetValue(null, -1000f);
    }

    internal static bool TryApplyAction(in ColonyStateActionPayload act, bool isHost)
    {
        switch (act.Kind)
        {
            case ColonyStateActionKind.BeginRitual:
                return isHost && ApplyBeginRitualOnHost(act);

            case ColonyStateActionKind.BeginPsychicRitual:
                return isHost && ApplyBeginPsychicRitualOnHost(act);

            case ColonyStateActionKind.TransporterLoad:
                return isHost && ApplyTransporterLoadOnHost(act);

            default:
                return false;
        }
    }

    // ---- Item 30 & 33: Dialog_BeginRitual & Dialog_BeginGravshipLaunch ----

    private static bool Dialog_BeginRitual_Start_Prefix(Dialog_BeginRitual __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (BeginRitual_ActionField == null)
            return InterceptRitualStart(__instance, isGravshipLaunch: false);

        bool relayed = false;
        Dialog_BeginRitual.ActionCallback oneShot = _ =>
        {
            if (relayed) return false;
            relayed = true;
            InterceptRitualStart(__instance, isGravshipLaunch: false);
            return false;
        };
        BeginRitual_ActionField.SetValue(__instance, oneShot);
        return true;
    }

    private static bool Dialog_BeginGravshipLaunch_Start_Prefix(Dialog_BeginGravshipLaunch __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        return InterceptRitualStart(__instance, isGravshipLaunch: true);
    }

    private static bool InterceptRitualStart(Dialog_BeginRitual dlg, bool isGravshipLaunch)
    {
        var ritual = BeginRitual_RitualField?.GetValue(dlg) as Precept_Ritual;
        var assignments = BeginRitual_AssignmentsField?.GetValue(dlg) as RitualRoleAssignments;
        var map = BeginRitual_MapField?.GetValue(dlg) as Map ?? Current.Game?.CurrentMap;
        var organizer = BeginRitual_OrganizerField?.GetValue(dlg) as Pawn;
        var target = BeginRitual_TargetField?.GetValue(dlg) is TargetInfo ti ? ti : TargetInfo.Invalid;
        if (assignments == null || map == null) return false;

        if (CoopPresenceManager.IsLocalSpectator)
            return false;

        // Royalty Bestowing Ceremony opens Dialog_BeginRitual with ritual == null and organizer == bestower.
        if (ritual == null)
        {
            if (organizer?.GetLord()?.CurLordToil is LordToil_BestowingCeremony_Wait)
            {
                string bestowingPacked = UniversalRitualPayload.PackRitual(target, organizer.thingIDNumber, assignments);
                bool bestowingSent = ColonyStateSync.SendClientStateAction(
                    map.uniqueID,
                    ColonyStateActionKind.BeginRitual,
                    -1,
                    0,
                    "BestowingCeremony",
                    bestowingPacked);
                if (bestowingSent)
                    dlg.Close();
                else
                    NotifyClientSendFailed();
            }
            return false;
        }

        int flags = 0;
        if (isGravshipLaunch)
        {
            flags |= 1 << 0;
            if (GravLaunch_ForceVisitorsField?.GetValue(dlg) is bool fv && fv) flags |= 1 << 1;
            if (GravLaunch_BoardAnimalsField?.GetValue(dlg) is bool ba && ba) flags |= 1 << 2;
            if (GravLaunch_BoardMechsField?.GetValue(dlg) is bool bm && bm) flags |= 1 << 3;
        }

        var obligation = BeginRitual_ObligationField?.GetValue(dlg) as RitualObligation;
        string packed = UniversalRitualPayload.PackRitual(
            target, organizer?.thingIDNumber ?? -1, assignments, obligation?.ID ?? -1);
        bool sent = ColonyStateSync.SendClientStateAction(
            map.uniqueID,
            ColonyStateActionKind.BeginRitual,
            ritual.Id,
            flags,
            ritual.def?.defName ?? string.Empty,
            packed);
        if (!sent)
        {
            NotifyClientSendFailed();
            return false;
        }

        if (PendingAbilityConfirmCallbacks.TryGetValue(dlg, out var postStartConfirm))
        {
            PendingAbilityConfirmCallbacks.Remove(dlg);
            postStartConfirm();
        }

        dlg.Close();
        return false;
    }

    internal static bool IsLiveRitualParticipant(Pawn? p, Map m, bool allowDowned = false) =>
        p != null && p.Spawned && !p.Dead && (allowDowned || !p.Downed) && p.Map == m;

    internal static RitualObligation? ResolveRitualObligation(Precept_Ritual ritual, int obligationId)
    {
        if (obligationId >= 0)
            return ritual.activeObligations?.FirstOrDefault(o => o != null && o.ID == obligationId);
        // -2 = legacy wire payload without explicit obligation slot; -1 = explicit null obligation.
        return obligationId == -2 ? ritual.activeObligations?.FirstOrDefault() : null;
    }

    private static bool ApplyBeginRitualOnHost(in ColonyStateActionPayload act)
    {
        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null) return false;

        if (!UniversalRitualPayload.TryUnpackRitual(act.XmlPayload, map, out TargetInfo target, out int organizerId,
                out var rolePawnIds, out var spectatorIds, out string roleChangeDefName,
                out int obligationId, out var forcedRolePawnIds))
            return false;

        if (target.Thing != null && (target.Thing.Destroyed || !target.Thing.Spawned || target.Thing.Map != map))
            return false;

        if (act.TargetId == -1 && string.Equals(act.DefName, "BestowingCeremony", StringComparison.Ordinal))
        {
            int bestowMapId = act.MapId;
            var bestower = organizerId > 0 ? ColonyStateSync.FindPawn(bestowMapId, organizerId) : null;
            if (bestower?.GetLord()?.CurLordToil is not LordToil_BestowingCeremony_Wait waitToil || BestowingWait_StartRitualMethod == null)
                return false;

            var participants = new List<Pawn>();
            var seenBestow = new HashSet<Pawn>();
            void AddParticipant(int pid)
            {
                var p = ColonyStateSync.FindPawn(bestowMapId, pid);
                if (IsLiveRitualParticipant(p, map) && p != bestower && seenBestow.Add(p!))
                    participants.Add(p!);
            }
            foreach (var kv in rolePawnIds)
                for (int i = 0; i < kv.Value.Count; i++) AddParticipant(kv.Value[i]);
            for (int i = 0; i < spectatorIds.Count; i++) AddParticipant(spectatorIds[i]);
            if (waitToil.target != null && waitToil.target != bestower && seenBestow.Add(waitToil.target))
                participants.Add(waitToil.target);

            BestowingWait_StartRitualMethod.Invoke(waitToil, new object[] { participants });
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Lords);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return true;
        }

        Precept_Ritual? ritual = FindRitualOnHost(act.TargetId, act.DefName, target);
        if (ritual?.behavior == null) return false;

        var rolesById = new Dictionary<string, RitualRole>(StringComparer.Ordinal);
        bool anyRoleAllowsDowned = false;
        if (ritual.behavior.def?.roles != null)
        {
            for (int i = 0; i < ritual.behavior.def.roles.Count; i++)
            {
                var r = ritual.behavior.def.roles[i];
                if (r == null) continue;
                if (!string.IsNullOrEmpty(r.id))
                    rolesById[r.id] = r;
                if (r.allowDowned)
                    anyRoleAllowsDowned = true;
            }
        }

        Pawn? organizer = organizerId > 0 ? ColonyStateSync.FindPawn(act.MapId, organizerId) : null;
        if (!IsLiveRitualParticipant(organizer, map, allowDowned: anyRoleAllowsDowned))
            organizer = null;
        var allPawns = map.mapPawns.FreeColonistsAndPrisonersSpawned.ToList();
        var seen = new HashSet<Pawn>(allPawns);
        static void AddUnique(List<Pawn> list, HashSet<Pawn> set, Pawn? p)
        {
            if (p != null && set.Add(p))
                list.Add(p);
        }

        if (ritual.behavior.def?.roles != null)
        {
            for (int i = 0; i < ritual.behavior.def.roles.Count; i++)
            {
                if (ritual.behavior.def.roles[i] is { Animal: true })
                {
                    var animals = map.mapPawns.SpawnedColonyAnimals;
                    for (int j = 0; j < animals.Count; j++)
                        AddUnique(allPawns, seen, animals[j]);
                    break;
                }
            }
        }

        AddUnique(allPawns, seen, organizer);

        var resolvedRoles = new Dictionary<string, List<Pawn>>(rolePawnIds.Count, StringComparer.Ordinal);
        foreach (var kv in rolePawnIds)
        {
            bool allowDowned = rolesById.TryGetValue(kv.Key, out var rDef) && rDef.allowDowned;
            var list = new List<Pawn>(kv.Value.Count);
            for (int i = 0; i < kv.Value.Count; i++)
            {
                var pawn = ColonyStateSync.FindPawn(act.MapId, kv.Value[i]);
                if (IsLiveRitualParticipant(pawn, map, allowDowned))
                {
                    list.Add(pawn!);
                    AddUnique(allPawns, seen, pawn);
                }
            }
            resolvedRoles[kv.Key] = list;
        }

        Dictionary<string, Pawn>? forcedRoles = null;
        if (forcedRolePawnIds.Count > 0)
        {
            forcedRoles = new Dictionary<string, Pawn>(forcedRolePawnIds.Count, StringComparer.Ordinal);
            foreach (var kv in forcedRolePawnIds)
            {
                bool allowDowned = rolesById.TryGetValue(kv.Key, out var rDef) && rDef.allowDowned;
                var pawn = ColonyStateSync.FindPawn(act.MapId, kv.Value);
                if (IsLiveRitualParticipant(pawn, map, allowDowned))
                {
                    forcedRoles[kv.Key] = pawn!;
                    AddUnique(allPawns, seen, pawn);
                }
            }
            if (forcedRoles.Count == 0)
                forcedRoles = null;
        }

        var resolvedSpectators = new List<Pawn>(spectatorIds.Count);
        for (int i = 0; i < spectatorIds.Count; i++)
        {
            var pawn = ColonyStateSync.FindPawn(act.MapId, spectatorIds[i]);
            if (IsLiveRitualParticipant(pawn, map))
            {
                resolvedSpectators.Add(pawn!);
                AddUnique(allPawns, seen, pawn);
            }
        }

        var hostAssignments = new RitualRoleAssignments(ritual, target);
        hostAssignments.Setup(allPawns, new List<Pawn>(), forcedRoles, null, organizer);
        ApplyClientRitualAssignments(hostAssignments, resolvedRoles, resolvedSpectators);

        var allHostRoles = hostAssignments.AllRolesForReading;
        for (int i = 0; i < allHostRoles.Count; i++)
        {
            var r = allHostRoles[i];
            if (r is { required: true } && !hostAssignments.AssignedPawns(r).Any())
                return false;
        }

        if (!string.IsNullOrEmpty(roleChangeDefName) && ritual.ideo != null)
        {
            var precepts = ritual.ideo.PreceptsListForReading;
            for (int i = 0; i < precepts.Count; i++)
            {
                if (precepts[i] is Precept_Role pr && pr.def?.defName == roleChangeDefName)
                {
                    hostAssignments.SetRoleChangeSelection(pr);
                    break;
                }
            }
        }

        if ((act.IntParam & (1 << 0)) != 0 && ritual.behavior is RitualBehaviorWorker_GravshipLaunch gravBehavior)
        {
            gravBehavior.forceVisitorsToLeave = (act.IntParam & (1 << 1)) != 0;
            gravBehavior.boardColonyAnimals = (act.IntParam & (1 << 2)) != 0;
            gravBehavior.boardColonyMechs = (act.IntParam & (1 << 3)) != 0;
        }

        RitualObligation? obligation = ResolveRitualObligation(ritual, obligationId);
        ritual.behavior.TryExecuteOn(target, organizer, ritual, obligation, hostAssignments, playerForced: true);
        return true;
    }

    internal static void ApplyClientRitualAssignments(
        RitualRoleAssignments hostAssignments,
        IReadOnlyDictionary<string, List<Pawn>> resolvedRoles,
        IReadOnlyList<Pawn> resolvedSpectators)
    {
        foreach (var p in hostAssignments.AllCandidatePawns.ToArray())
            hostAssignments.RemoveParticipant(p);

        var roles = hostAssignments.AllRolesForReading;
        foreach (var kv in resolvedRoles)
        {
            RitualRole? role = null;
            for (int i = 0; i < roles.Count; i++)
            {
                if (string.Equals(roles[i].id, kv.Key, StringComparison.Ordinal))
                {
                    role = roles[i];
                    break;
                }
            }
            if (role == null) continue;
            for (int i = 0; i < kv.Value.Count; i++)
                hostAssignments.TryAssign(kv.Value[i], role, out _);
        }

        for (int i = 0; i < resolvedSpectators.Count; i++)
            hostAssignments.TryAssignSpectate(resolvedSpectators[i]);
    }

    private static Precept_Ritual? FindRitualOnHost(int ritualId, string ritualDefName, TargetInfo target)
    {
        var ideos = Find.IdeoManager?.IdeosListForReading;
        if (ideos != null)
        {
            for (int i = 0; i < ideos.Count; i++)
            {
                var precepts = ideos[i].PreceptsListForReading;
                for (int j = 0; j < precepts.Count; j++)
                {
                    if (precepts[j] is Precept_Ritual r && r.Id == ritualId)
                        return r;
                }
            }
        }

        // Fallback for Odyssey Gravship launch ritual: in RimWorld 1.7 Precept_GravshipLaunch lives on the player Ideo.
        if (target.HasThing && target.Thing is ThingWithComps twc && twc.GetComp<CompPilotConsole>() != null)
        {
            var gravDef = PreceptDefOf.GravshipLaunch;
            if (gravDef != null)
            {
                if (Faction.OfPlayerSilentFail?.ideos?.PrimaryIdeo?.GetPrecept(gravDef) is Precept_Ritual primaryGrav)
                    return primaryGrav;
                if (ideos != null)
                {
                    for (int i = 0; i < ideos.Count; i++)
                    {
                        if (ideos[i]?.GetPrecept(gravDef) is Precept_Ritual anyGrav)
                            return anyGrav;
                    }
                }
            }
        }

        if (!string.IsNullOrEmpty(ritualDefName) && ideos != null)
        {
            for (int i = 0; i < ideos.Count; i++)
            {
                var precepts = ideos[i].PreceptsListForReading;
                for (int j = 0; j < precepts.Count; j++)
                {
                    if (precepts[j] is Precept_Ritual r && r.def?.defName == ritualDefName)
                        return r;
                }
            }
        }

        return null;
    }

    // ---- Item 32: Dialog_BeginPsychicRitual ----

    private static bool Dialog_BeginPsychicRitual_Start_Prefix(Dialog_BeginPsychicRitual __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (CoopPresenceManager.IsLocalSpectator) return false;
        var def = PsychicRitual_DefField?.GetValue(__instance) as PsychicRitualDef;
        var assignments = PsychicRitual_AssignmentsField?.GetValue(__instance) as PsychicRitualRoleAssignments;
        var map = PsychicRitual_MapField?.GetValue(__instance) as Map ?? Current.Game?.CurrentMap;
        if (def == null || assignments == null || map == null) return false;

        string packed = UniversalRitualPayload.PackPsychicRitual(assignments);
        bool sent = ColonyStateSync.SendClientStateAction(
            map.uniqueID,
            ColonyStateActionKind.BeginPsychicRitual,
            assignments.Target.HasThing ? assignments.Target.Thing.thingIDNumber : -1,
            0,
            def.defName ?? string.Empty,
            packed);
        if (sent)
            __instance.Close();
        else
            NotifyClientSendFailed();
        return false;
    }

    private static void NotifyClientSendFailed()
    {
        if (CoopPresenceManager.IsLocalSpectator || LanguageDatabase.activeLanguage == null)
            return;
        MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
            Messages.Message("RimCoop_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false));
    }

    private static bool ApplyBeginPsychicRitualOnHost(in ColonyStateActionPayload act)
    {
        var map = ColonyStateSync.FindMap(act.MapId);
        var def = DefDatabase<PsychicRitualDef>.GetNamedSilentFail(act.DefName);
        if (map == null || def == null) return false;

        if (!UniversalRitualPayload.TryUnpackPsychicRitual(act.XmlPayload, map, out TargetInfo target, out var rolePawnIds))
            return false;

        if (!target.IsValid || target.ThingDestroyed || target.Map != map)
            return false;
        if (Find.PsychicRitualManager != null && !Find.PsychicRitualManager.CanInvoke(def, map))
            return false;
        if (!def.IsValidTarget(target, out _))
            return false;

        var roles = def.Roles ?? new List<PsychicRitualRoleDef>();
        var hostAssignments = new PsychicRitualRoleAssignments(roles, target);
        foreach (var kv in rolePawnIds)
        {
            var roleDef = DefDatabase<PsychicRitualRoleDef>.GetNamedSilentFail(kv.Key);
            if (roleDef == null) continue;
            for (int i = 0; i < kv.Value.Count; i++)
            {
                var pawn = ColonyStateSync.FindPawn(act.MapId, kv.Value[i]);
                if (pawn != null && pawn.Spawned && !pawn.Dead && pawn.Map == map)
                    hostAssignments.TryAssign(pawn, roleDef, out _);
            }
        }

        if (hostAssignments.BlockingIssues().Any() || def.BlockingIssues(hostAssignments, map).Any())
            return false;

        // Instantiate directly on the target map instead of PsychicRitualDef.MakeNewLord (which hardcodes
        // Find.CurrentMap and throws NRE when Host is on the World Map or registers on the wrong map).
        Lord? lord = LordMaker.MakeNewLord(
            Faction.OfPlayer,
            new LordJob_PsychicRitual(def, hostAssignments),
            map,
            hostAssignments.AllAssignedPawns);
        if (lord == null) return false;
        if (hostAssignments.Target.Thing is Building b)
            lord.AddBuilding(b);

        Find.PsychicRitualManager?.RegisterCooldown(def);
        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Lords);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        return true;
    }

    // ---- Item 27: Dialog_LoadTransporters & Legacy Launch Fallback ----

    private static bool Dialog_LoadTransporters_TryAccept_Prefix(Dialog_LoadTransporters __instance, ref bool __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        var map = LoadTransporters_MapField?.GetValue(__instance) as Map;
        var transporters = LoadTransporters_TransportersField?.GetValue(__instance) as List<CompTransporter>;
        var transferables = LoadTransporters_TransferablesField?.GetValue(__instance) as List<TransferableOneWay>;
        if (map == null || transporters == null || transporters.Count == 0 || transferables == null)
        {
            __result = false;
            return false;
        }

        var pawnsFromTransferables = TransferableUtility.GetPawnsFromTransferables(transferables);
        if (LoadTransporters_CheckForErrorsMethod?.Invoke(__instance, new object[] { pawnsFromTransferables }) is bool valid && !valid)
        {
            __result = false;
            return false;
        }

        var sb = new StringBuilder(256);
        for (int i = 0; i < transporters.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(transporters[i].parent.thingIDNumber);
        }
        sb.Append('|');
        UniversalTransferableRelay.AppendSelectedTransferables(sb, transferables);

        bool sent = !CoopPresenceManager.IsLocalSpectator && ColonyStateSync.SendClientStateAction(
            map.uniqueID,
            ColonyStateActionKind.TransporterLoad,
            transporters[0].parent.thingIDNumber,
            0,
            string.Empty,
            sb.ToString());

        if (!sent)
        {
            if (!CoopPresenceManager.IsLocalSpectator && LanguageDatabase.activeLanguage != null)
            {
                MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                    Messages.Message("RimCoop_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false));
            }
            __result = false;
            return false;
        }

        __result = true;
        return false;
    }

    private static bool ApplyTransporterLoadOnHost(in ColonyStateActionPayload act)
    {
        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null || string.IsNullOrEmpty(act.XmlPayload)) return false;

        int sep = act.XmlPayload.IndexOf('|');
        if (sep <= 0) return false;

        var transporters = new List<CompTransporter>();
        foreach (string idStr in act.XmlPayload.Substring(0, sep).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(idStr, out int tid)) continue;
            var comp = ColonyStateSync.FindThingOnMap(map, tid)?.TryGetComp<CompTransporter>();
            if (comp != null) transporters.Add(comp);
        }
        if (transporters.Count == 0) return false;

        var hostTransferables = new List<TransferableOneWay>();
        var addedThings = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
        foreach (var (thingId, count) in UniversalTransferableRelay.ParseEntries(act.XmlPayload.Substring(sep + 1)))
        {
            var thing = ResolveTransporterThing(map, transporters, thingId);
            if (thing == null || !addedThings.Add(thing)) continue;
            int clamped = Math.Clamp(count, 0, thing.stackCount);
            if (clamped <= 0) continue;

            var tow = TransferableUtility.TransferableMatching(thing, hostTransferables, TransferAsOneMode.PodsOrCaravanPacking);
            if (tow == null)
            {
                tow = new TransferableOneWay();
                hostTransferables.Add(tow);
            }
            tow.things.Add(thing);
            tow.AdjustBy(clamped);
        }

        if (LoadTransporters_TransferablesField != null && LoadTransporters_TryAcceptMethod != null)
        {
            var hostDlg = new Dialog_LoadTransporters(map, transporters);
            LoadTransporters_TransferablesField.SetValue(hostDlg, hostTransferables);
            if (LoadTransporters_TryAcceptMethod.Invoke(hostDlg, null) is not bool accepted || !accepted)
                return false;
        }
        else
        {
            if (!transporters[0].LoadingInProgressOrReadyToLaunch)
                TransporterUtility.InitiateLoading(transporters);

            var pawns = TransferableUtility.GetPawnsFromTransferables(hostTransferables);
            for (int i = 0; i < hostTransferables.Count; i++)
                transporters[i % transporters.Count].AddToTheToLoadList(hostTransferables[i], hostTransferables[i].CountToTransfer);
            TransporterUtility.MakeLordsAsAppropriate(pawns, transporters, map);
        }

        for (int i = 0; i < transporters.Count; i++)
        {
            var parent = transporters[i].parent;
            if (parent != null && parent.Spawned && parent.Map != null)
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(parent, parent.Map);
        }
        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Lords);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        return true;
    }

    // ==================== Odyssey Gravship Landing Confirmation HUD ====================

    private static bool MoveGravship_DesignateSingleCell_Prefix(Designator_MoveGravship __instance, IntVec3 c)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (CoopPresenceManager.IsLocalSpectator) return false;
        var marker = __instance?.marker;
        if (marker == null) return false;
        byte rot = marker.GravshipRotation.AsByte;
        ExecuteMoveGravshipOnHost(c, rot);
        if (UniversalActionRelay.LastClientSubmitSucceeded)
        {
            MoveGravship_DeselectedRotField?.SetValue(__instance, new Rot4(rot));
            Find.DesignatorManager?.Deselect();
        }
        else
        {
            NotifyClientSendFailed();
        }
        return false;
    }

    private static void MoveGravship_DesignateSingleCell_HostPostfix(Designator_MoveGravship __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !ColonyStateSync.CanBroadcastFromHost) return;
        var marker = __instance?.marker;
        if (marker != null && marker.Spawned && marker.Map != null)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(marker, marker.Map);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    private static bool GravshipMarker_BeginLanding_Prefix(GravshipLandingMarker __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        int mapId = __instance?.Map?.uniqueID ?? -1;
        ExecuteConfirmGravshipLandingOnHost(mapId);
        return false;
    }

    private static bool GravController_AbortLanding_Prefix()
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        ExecuteAbortGravshipLandingOnHost();
        return false;
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void ExecuteMoveGravshipOnHost(IntVec3 cell, int rotByte)
    {
        var ctrl = Find.GravshipController;
        var marker = ctrl != null ? GravController_LandingMarkerField?.GetValue(ctrl) as GravshipLandingMarker : null;
        if (ctrl == null || marker == null || !ctrl.LandingAreaConfirmationInProgress) return;
        var des = ctrl.MoveDesignator();
        if (des == null) return;
        if (rotByte is >= 0 and <= 3)
            marker.GravshipRotation = new Rot4((byte)rotByte);
        if (!des.CanDesignateCell(cell).Accepted) return;
        des.DesignateSingleCell(cell);
        if (marker.Spawned && marker.Map != null)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(marker, marker.Map);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    internal static Thing? ResolveTransporterThing(Map map, List<CompTransporter> pods, int thingId)
    {
        var onMap = ColonyStateSync.FindThingOnMap(map, thingId);
        if (onMap != null) return onMap;
        for (int i = 0; i < pods.Count; i++)
        {
            var inner = pods[i]?.innerContainer;
            if (inner == null) continue;
            for (int j = 0; j < inner.Count; j++)
            {
                if (inner[j]?.thingIDNumber == thingId)
                    return inner[j];
            }
        }
        return UniversalTransferableRelay.FindHeldThingOnMapPawns(map, thingId);
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void ExecuteConfirmGravshipLandingOnHost(int mapId)
    {
        var ctrl = Find.GravshipController;
        var marker = ctrl != null ? GravController_LandingMarkerField?.GetValue(ctrl) as GravshipLandingMarker : null;
        if (ctrl == null || marker == null || !marker.Spawned || !ctrl.LandingAreaConfirmationInProgress) return;
        if (mapId >= 0 && marker.Map?.uniqueID != mapId) return;
        marker.BeginLanding(ctrl);
        GravController_LandingMarkerField?.SetValue(ctrl, null);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void ExecuteAbortGravshipLandingOnHost()
    {
        var ctrl = Find.GravshipController;
        if (ctrl == null || !ctrl.LandingAreaConfirmationInProgress || ctrl.landingMap == null) return;
        GravController_AbortLandingMethod?.Invoke(ctrl, null);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }
}
