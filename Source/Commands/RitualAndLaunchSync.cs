using System.Reflection;
using System.Text;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;

namespace RimStream.Commands;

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

    private static readonly FieldInfo? ShipCountdown_TimeLeftField =
        typeof(ShipCountdown).GetField("timeLeft", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly FieldInfo? ShipCountdown_ShipRootField =
        typeof(ShipCountdown).GetField("shipRoot", BindingFlags.Static | BindingFlags.NonPublic);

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

        UniversalActionRelay.Register(
            typeof(ShipCountdown),
            nameof(ShipCountdown.CancelCountdown),
            Type.EmptyTypes,
            RelayMode.HostAndBroadcast);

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
        return InterceptRitualStart(__instance, isGravshipLaunch: false);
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
        if (ritual == null || assignments == null || map == null) return false;

        int flags = 0;
        if (isGravshipLaunch)
        {
            flags |= 1 << 0;
            if (GravLaunch_ForceVisitorsField?.GetValue(dlg) is bool fv && fv) flags |= 1 << 1;
            if (GravLaunch_BoardAnimalsField?.GetValue(dlg) is bool ba && ba) flags |= 1 << 2;
            if (GravLaunch_BoardMechsField?.GetValue(dlg) is bool bm && bm) flags |= 1 << 3;
        }

        string packed = UniversalRitualPayload.PackRitual(target, organizer?.thingIDNumber ?? -1, assignments);
        ColonyStateSync.SendClientStateAction(
            map.uniqueID,
            ColonyStateActionKind.BeginRitual,
            ritual.Id,
            flags,
            ritual.def?.defName ?? string.Empty,
            packed);

        dlg.Close();
        return false;
    }

    private static bool ApplyBeginRitualOnHost(in ColonyStateActionPayload act)
    {
        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null) return false;

        if (!UniversalRitualPayload.TryUnpackRitual(act.XmlPayload, map, out TargetInfo target, out int organizerId,
                out var rolePawnIds, out var spectatorIds, out string roleChangeDefName))
            return false;

        Precept_Ritual? ritual = FindRitualOnHost(act.TargetId, act.DefName, target);
        if (ritual?.behavior == null) return false;

        Pawn? organizer = organizerId > 0 ? ColonyStateSync.FindPawn(act.MapId, organizerId) : null;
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
            var list = new List<Pawn>(kv.Value.Count);
            for (int i = 0; i < kv.Value.Count; i++)
            {
                var pawn = ColonyStateSync.FindPawn(act.MapId, kv.Value[i]);
                if (pawn != null)
                {
                    list.Add(pawn);
                    AddUnique(allPawns, seen, pawn);
                }
            }
            resolvedRoles[kv.Key] = list;
        }

        var resolvedSpectators = new List<Pawn>(spectatorIds.Count);
        for (int i = 0; i < spectatorIds.Count; i++)
        {
            var pawn = ColonyStateSync.FindPawn(act.MapId, spectatorIds[i]);
            if (pawn != null)
            {
                resolvedSpectators.Add(pawn);
                AddUnique(allPawns, seen, pawn);
            }
        }

        var hostAssignments = new RitualRoleAssignments(ritual, target);
        hostAssignments.Setup(allPawns, new List<Pawn>(), null, null, organizer);
        ApplyClientRitualAssignments(hostAssignments, resolvedRoles, resolvedSpectators);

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

        RitualObligation? obligation = ritual.activeObligations?.FirstOrDefault();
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

        // Fallback for non-ideo rituals (e.g. Precept_GravshipLaunch on CompPilotConsole / Building_GravEngine)
        if (target.HasThing && target.Thing is ThingWithComps twc)
        {
            var console = twc.GetComp<CompPilotConsole>();
            if (console != null)
            {
                var field = typeof(CompPilotConsole).GetField("ritual", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field?.GetValue(console) is Precept_Ritual gravRitual)
                    return gravRitual;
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
        var def = PsychicRitual_DefField?.GetValue(__instance) as PsychicRitualDef;
        var assignments = PsychicRitual_AssignmentsField?.GetValue(__instance) as PsychicRitualRoleAssignments;
        var map = PsychicRitual_MapField?.GetValue(__instance) as Map ?? Current.Game?.CurrentMap;
        if (def == null || assignments == null || map == null) return false;

        string packed = UniversalRitualPayload.PackPsychicRitual(assignments);
        ColonyStateSync.SendClientStateAction(
            map.uniqueID,
            ColonyStateActionKind.BeginPsychicRitual,
            assignments.Target.HasThing ? assignments.Target.Thing.thingIDNumber : -1,
            0,
            def.defName ?? string.Empty,
            packed);

        __instance.Close();
        return false;
    }

    private static bool ApplyBeginPsychicRitualOnHost(in ColonyStateActionPayload act)
    {
        var map = ColonyStateSync.FindMap(act.MapId);
        var def = DefDatabase<PsychicRitualDef>.GetNamedSilentFail(act.DefName);
        if (map == null || def == null) return false;

        if (!UniversalRitualPayload.TryUnpackPsychicRitual(act.XmlPayload, map, out TargetInfo target, out var rolePawnIds))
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
                if (pawn != null)
                    hostAssignments.TryAssign(pawn, roleDef, out _);
            }
        }

        def.MakeNewLord(hostAssignments);
        Find.PsychicRitualManager?.RegisterCooldown(def);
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

        var sb = new StringBuilder(256);
        for (int i = 0; i < transporters.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(transporters[i].parent.thingIDNumber);
        }
        sb.Append('|');
        UniversalTransferableRelay.AppendSelectedTransferables(sb, transferables);

        ColonyStateSync.SendClientStateAction(
            map.uniqueID,
            ColonyStateActionKind.TransporterLoad,
            transporters[0].parent.thingIDNumber,
            0,
            string.Empty,
            sb.ToString());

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

        if (!transporters[0].LoadingInProgressOrReadyToLaunch)
            TransporterUtility.InitiateLoading(transporters);

        var pawns = new List<Pawn>();
        int podIdx = 0;
        foreach (var (thingId, count) in UniversalTransferableRelay.ParseEntries(act.XmlPayload.Substring(sep + 1)))
        {
            var thing = ColonyStateSync.FindThingOnMap(map, thingId);
            if (thing == null) continue;
            var tow = new TransferableOneWay();
            tow.things.Add(thing);
            int clamped = Math.Min(count, thing.stackCount);
            tow.AdjustTo(clamped);

            transporters[podIdx % transporters.Count].AddToTheToLoadList(tow, clamped);
            podIdx++;
            if (thing is Pawn p) pawns.Add(p);
        }

        TransporterUtility.MakeLordsAsAppropriate(pawns, transporters, map);
        return true;
    }
}
