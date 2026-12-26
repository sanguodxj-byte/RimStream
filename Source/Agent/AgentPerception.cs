using System.Reflection;
using System.Text.Json.Nodes;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimCoop.UI;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI.Group;

namespace RimCoop.Agent;

/// <summary>
/// Read-only, low-token, fog-of-war-safe perception snapshots for companion play and automated playtesting.
/// Strictly bounded: never dumps full DefDatabase, unbounded map scans, or unexplored fogged interiors.
/// </summary>
internal static class AgentPerception
{
    private const BindingFlags DialogBinding = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // Dialog_GiveName
    internal static readonly FieldInfo? GiveNameCurNameField = typeof(Dialog_GiveName).GetField("curName", DialogBinding);
    internal static readonly FieldInfo? GiveNameUseSecondField = typeof(Dialog_GiveName).GetField("useSecondName", DialogBinding);
    internal static readonly FieldInfo? GiveNameCurSecondField = typeof(Dialog_GiveName).GetField("curSecondName", DialogBinding);
    internal static readonly FieldInfo? GiveNameMsgKeyField = typeof(Dialog_GiveName).GetField("nameMessageKey", DialogBinding);
    internal static readonly FieldInfo? GiveNameGainedMsgKeyField = typeof(Dialog_GiveName).GetField("gainedNameMessageKey", DialogBinding);
    internal static readonly FieldInfo? GiveNameInvalidMsgKeyField = typeof(Dialog_GiveName).GetField("invalidNameMessageKey", DialogBinding);
    internal static readonly MethodInfo? GiveNameIsValidMethod = typeof(Dialog_GiveName).GetMethod("IsValidName", DialogBinding);
    internal static readonly MethodInfo? GiveNameIsValidSecondMethod = typeof(Dialog_GiveName).GetMethod("IsValidSecondName", DialogBinding);
    internal static readonly MethodInfo? GiveNameNamedMethod = typeof(Dialog_GiveName).GetMethod("Named", DialogBinding);
    internal static readonly MethodInfo? GiveNameNamedSecondMethod = typeof(Dialog_GiveName).GetMethod("NamedSecond", DialogBinding);

    // Dialog_NodeTree / DiaOption
    internal static readonly FieldInfo? NodeTreeTitleField = typeof(Dialog_NodeTree).GetField("title", DialogBinding);
    internal static readonly FieldInfo? NodeTreeCurNodeField = typeof(Dialog_NodeTree).GetField("curNode", DialogBinding);
    internal static readonly FieldInfo? DiaOptionTextField = typeof(DiaOption).GetField("text", DialogBinding);
    internal static readonly MethodInfo? DiaOptionActivateMethod = typeof(DiaOption).GetMethod("Activate", DialogBinding);

    // FloatMenu & Dialog_Slider
    internal static readonly FieldInfo? FloatMenuOptionsField = typeof(FloatMenu).GetField("options", DialogBinding);
    internal static readonly FieldInfo? FloatMenuTitleField = typeof(FloatMenu).GetField("title", DialogBinding);
    internal static readonly FieldInfo? SliderConfirmActionField = typeof(Dialog_Slider).GetField("confirmAction", DialogBinding);
    internal static readonly FieldInfo? SliderCurValueField = typeof(Dialog_Slider).GetField("curValue", DialogBinding);

    // Dialog_NamePawn & Dialog_GrowthMomentChoices
    internal static readonly FieldInfo? NamePawnTargetField = typeof(Dialog_NamePawn).GetField("pawn", DialogBinding);
    internal static readonly FieldInfo? NamePawnNamesField = typeof(Dialog_NamePawn).GetField("names", DialogBinding);
    internal static readonly PropertyInfo? NamePawnCurNickProp = typeof(Dialog_NamePawn).GetProperty("CurPawnNick", DialogBinding);
    internal static readonly PropertyInfo? NamePawnCurTitleProp = typeof(Dialog_NamePawn).GetProperty("CurPawnTitle", DialogBinding);
    internal static readonly MethodInfo? NamePawnBuildNameMethod = typeof(Dialog_NamePawn).GetMethod("BuildName", DialogBinding);
    internal static readonly FieldInfo? GrowthLetterField = typeof(Dialog_GrowthMomentChoices).GetField("letter", DialogBinding);
    internal static readonly FieldInfo? GrowthChosenPassionsField = typeof(Dialog_GrowthMomentChoices).GetField("chosenPassions", DialogBinding);
    internal static readonly FieldInfo? GrowthChosenTraitField = typeof(Dialog_GrowthMomentChoices).GetField("chosenTrait", DialogBinding);

    // Transferable & Caravan Route Dialogs
    internal static readonly FieldInfo? FormCaravanTransferablesField = typeof(Dialog_FormCaravan).GetField("transferables", DialogBinding);
    internal static readonly FieldInfo? FormCaravanReformField = typeof(Dialog_FormCaravan).GetField("reform", DialogBinding);
    internal static readonly FieldInfo? FormCaravanAutoSelectSuppliesField = typeof(Dialog_FormCaravan).GetField("autoSelectTravelSupplies", DialogBinding);
    internal static readonly MethodInfo? FormCaravanTrySendMethod = typeof(Dialog_FormCaravan).GetMethod("TryFormAndSendCaravan", DialogBinding);
    internal static readonly MethodInfo? FormCaravanTryReformMethod = typeof(Dialog_FormCaravan).GetMethod("TryReformCaravan", DialogBinding);
    internal static readonly MethodInfo? FormCaravanNotifyChangedMethod = typeof(Dialog_FormCaravan).GetMethod("Notify_TransferablesChanged", DialogBinding);
    internal static readonly MethodInfo? FormCaravanNotifyChoseRouteMethod = typeof(Dialog_FormCaravan).GetMethod("Notify_ChoseRoute", DialogBinding);
    internal static readonly FieldInfo? RoutePlannerCurrentDialogField = typeof(WorldRoutePlanner).GetField("currentFormCaravanDialog", DialogBinding);
    internal static readonly FieldInfo? RoutePlannerWaypointsField = typeof(WorldRoutePlanner).GetField("waypoints", DialogBinding);
    internal static readonly FieldInfo? SplitCaravanTransferablesField = typeof(Dialog_SplitCaravan).GetField("transferables", DialogBinding);
    internal static readonly MethodInfo? SplitCaravanTrySplitMethod = typeof(Dialog_SplitCaravan).GetMethod("TrySplitCaravan", DialogBinding);
    internal static readonly FieldInfo? LoadTransportersTransferablesField = typeof(Dialog_LoadTransporters).GetField("transferables", DialogBinding);
    internal static readonly MethodInfo? LoadTransportersTryAcceptMethod = typeof(Dialog_LoadTransporters).GetMethod("TryAccept", DialogBinding);
    internal static readonly FieldInfo? EnterPortalTransferablesField = typeof(Dialog_EnterPortal).GetField("transferables", DialogBinding);
    internal static readonly MethodInfo? EnterPortalTryAcceptMethod = typeof(Dialog_EnterPortal).GetMethod("TryAccept", DialogBinding);

    // Ritual / Launch Dialogs
    internal static readonly FieldInfo? BeginRitualAssignmentsField = typeof(Dialog_BeginRitual).GetField("assignments", DialogBinding);
    internal static readonly FieldInfo? BeginPsychicRitualAssignmentsField = typeof(Dialog_BeginPsychicRitual).GetField("assignments", DialogBinding);
    internal static readonly MethodInfo? BeginLordJobStartMethod = typeof(Dialog_BeginLordJob).GetMethod("Start", DialogBinding);

    // Gizmo_Slider
    internal static readonly PropertyInfo? GizmoSliderTargetProp = typeof(Gizmo_Slider).GetProperty("Target", DialogBinding);
    internal static readonly PropertyInfo? GizmoSliderValuePercentProp = typeof(Gizmo_Slider).GetProperty("ValuePercent", DialogBinding);
    internal static readonly PropertyInfo? GizmoSliderDragRangeProp = typeof(Gizmo_Slider).GetProperty("DragRange", DialogBinding);
    internal static readonly PropertyInfo? GizmoSliderIsDraggableProp = typeof(Gizmo_Slider).GetProperty("IsDraggable", DialogBinding);
    internal static readonly PropertyInfo? GizmoSliderBarLabelProp = typeof(Gizmo_Slider).GetProperty("BarLabel", DialogBinding);
    internal static readonly PropertyInfo? GizmoSliderTitleProp = typeof(Gizmo_Slider).GetProperty("Title", DialogBinding);
    internal static readonly PropertyInfo? GizmoSliderDraggingBarProp = typeof(Gizmo_Slider).GetProperty("DraggingBar", DialogBinding);

    // Targeter & WorldTargeter
    internal static readonly FieldInfo? TargeterActionField = typeof(Targeter).GetField("action", DialogBinding);
    internal static readonly FieldInfo? TargeterCasterField = typeof(Targeter).GetField("caster", DialogBinding);
    internal static readonly FieldInfo? TargeterParamsField = typeof(Targeter).GetField("targetParams", DialogBinding);
    internal static readonly FieldInfo? TargeterValidatorField = typeof(Targeter).GetField("targetValidator", DialogBinding);
    internal static readonly FieldInfo? WorldTargeterActionField = typeof(WorldTargeter).GetField("action", DialogBinding);
    internal static readonly FieldInfo? WorldTargeterCanTargetTilesField = typeof(WorldTargeter).GetField("canTargetTiles", DialogBinding);
    internal static readonly FieldInfo? WorldTargeterCanSelectTargetField = typeof(WorldTargeter).GetField("canSelectTarget", DialogBinding);

    public static IReadOnlyList<string> VerifyReflectionBindings()
    {
        var missing = new List<string>();
        void Check(string name, MemberInfo? member)
        {
            if (member == null) missing.Add(name);
        }

        Check("Dialog_GiveName.curName", GiveNameCurNameField);
        Check("Dialog_GiveName.IsValidName", GiveNameIsValidMethod);
        Check("Dialog_GiveName.Named", GiveNameNamedMethod);
        Check("Dialog_NodeTree.curNode", NodeTreeCurNodeField);
        Check("DiaOption.text", DiaOptionTextField);
        Check("DiaOption.Activate", DiaOptionActivateMethod);
        Check("FloatMenu.options", FloatMenuOptionsField);
        Check("Dialog_Slider.confirmAction", SliderConfirmActionField);
        Check("Dialog_Slider.curValue", SliderCurValueField);
        Check("Dialog_NamePawn.pawn", NamePawnTargetField);
        Check("Dialog_NamePawn.names", NamePawnNamesField);
        Check("Dialog_NamePawn.CurPawnNick", NamePawnCurNickProp);
        Check("Dialog_NamePawn.BuildName", NamePawnBuildNameMethod);
        Check("Dialog_GrowthMomentChoices.letter", GrowthLetterField);
        Check("Dialog_GrowthMomentChoices.chosenPassions", GrowthChosenPassionsField);
        Check("Dialog_GrowthMomentChoices.chosenTrait", GrowthChosenTraitField);
        Check("Dialog_FormCaravan.transferables", FormCaravanTransferablesField);
        Check("Dialog_FormCaravan.reform", FormCaravanReformField);
        Check("Dialog_FormCaravan.TryFormAndSendCaravan", FormCaravanTrySendMethod);
        Check("Dialog_FormCaravan.TryReformCaravan", FormCaravanTryReformMethod);
        Check("Dialog_FormCaravan.Notify_TransferablesChanged", FormCaravanNotifyChangedMethod);
        Check("Dialog_FormCaravan.Notify_ChoseRoute", FormCaravanNotifyChoseRouteMethod);
        Check("WorldRoutePlanner.currentFormCaravanDialog", RoutePlannerCurrentDialogField);
        Check("WorldRoutePlanner.waypoints", RoutePlannerWaypointsField);
        Check("Dialog_SplitCaravan.transferables", SplitCaravanTransferablesField);
        Check("Dialog_SplitCaravan.TrySplitCaravan", SplitCaravanTrySplitMethod);
        Check("Dialog_LoadTransporters.transferables", LoadTransportersTransferablesField);
        Check("Dialog_LoadTransporters.TryAccept", LoadTransportersTryAcceptMethod);
        Check("Dialog_EnterPortal.transferables", EnterPortalTransferablesField);
        Check("Dialog_EnterPortal.TryAccept", EnterPortalTryAcceptMethod);
        Check("Dialog_BeginLordJob.Start", BeginLordJobStartMethod);
        Check("Gizmo_Slider.Target", GizmoSliderTargetProp);
        Check("Gizmo_Slider.DragRange", GizmoSliderDragRangeProp);
        Check("Gizmo_Slider.IsDraggable", GizmoSliderIsDraggableProp);
        Check("Gizmo_Slider.Title", GizmoSliderTitleProp);
        Check("Gizmo_Slider.DraggingBar", GizmoSliderDraggingBarProp);
        Check("Targeter.action", TargeterActionField);
        Check("Targeter.caster", TargeterCasterField);
        Check("Targeter.targetParams", TargeterParamsField);
        Check("Targeter.targetValidator", TargeterValidatorField);
        Check("WorldTargeter.action", WorldTargeterActionField);
        Check("WorldTargeter.canTargetTiles", WorldTargeterCanTargetTilesField);
        Check("WorldTargeter.canSelectTarget", WorldTargeterCanSelectTargetField);
        return missing;
    }

    public static bool ShouldIncludeCellInPlayerScan(bool isFogged) => !isFogged;

    internal static bool IsCellFogged(Map map, IntVec3 cell) =>
        map.fogGrid != null && cell.InBounds(map) && map.fogGrid.IsFogged(cell);

    internal static bool IsThingFogged(Map map, Thing? thing) =>
        thing == null || !thing.Spawned || IsCellFogged(map, thing.Position);

    public static JsonObject GetSessionStatus(AgentPolicy policy)
    {
        var rosterArr = new JsonArray();
        var roster = CoopPresenceManager.GetPlayerRosterSnapshot();
        for (int i = 0; i < roster.Count; i++)
        {
            var r = roster[i];
            rosterArr.Add(new JsonObject
            {
                ["peerId"] = r.PeerId,
                ["name"] = r.Name,
                ["isHost"] = r.IsHost,
                ["isSpectator"] = r.IsSpectator,
                ["rttMs"] = r.RttMs,
                ["isReady"] = r.IsReady
            });
        }

        var pendingArr = new JsonArray();
        if (RimCoopSession.IsHost)
        {
            foreach (int pid in MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot())
                pendingArr.Add(pid);
        }

        double sendKBps = 0, recvKBps = 0;
        if (RimCoopSession.IsHost && RimCoopSession.HostServer is { } srv)
        {
            sendKBps = Math.Round(srv.Stats.SendKBps, 2);
            recvKBps = Math.Round(srv.Stats.RecvKBps, 2);
        }
        else if (RimCoopSession.IsMirrorClient && RimCoopSession.ClientConnection is { } cli)
        {
            sendKBps = Math.Round(cli.Stats.SendKBps, 2);
            recvKBps = Math.Round(cli.Stats.RecvKBps, 2);
        }

        bool isHost = RimCoopSession.IsHost;
        int hostPeerCount = RimCoopSession.HostPeerCount;
        int authenticatedPeerCount = RimCoopSession.AuthenticatedPeerCount;
        bool isClientConnected = isHost
            ? hostPeerCount > 0
            : RimCoopSession.IsClientConnected;
        bool isClientAuthenticated = isHost
            ? authenticatedPeerCount > 0
            : RimCoopSession.IsClientAuthenticated;
        string clientHandshakePhase = isHost
            ? (authenticatedPeerCount > 0
                ? "Authenticated"
                : (hostPeerCount > 0 ? "WaitingWelcome" : "Disconnected"))
            : RimCoopSession.ClientHandshakePhase.ToString();

        return new JsonObject
        {
            ["ok"] = true,
            ["role"] = RimCoopSession.Role.ToString(),
            ["localPeerId"] = isHost ? 0 : RimCoopSession.LocalPeerId,
            ["playerName"] = RimCoopSession.LocalPlayerName,
            ["hostPort"] = RimCoopSession.HostPort,
            ["clientTarget"] = RimCoopSession.ClientTargetEndpoint,
            ["hostEpoch"] = RimCoopSession.HostEpoch,
            ["isConnectedToRoom"] = isHost || RimCoopSession.IsClientAuthenticated,
            ["connectedPeerCount"] = isHost
                ? authenticatedPeerCount
                : (RimCoopSession.IsClientAuthenticated ? 1 : 0),
            ["isClientConnected"] = isClientConnected,
            ["isClientAuthenticated"] = isClientAuthenticated,
            ["clientHandshakePhase"] = clientHandshakePhase,
            ["clientRttMs"] = RimCoopSession.ClientRttMs,
            ["clientRttPreciseMs"] = Math.Round(RimCoopSession.ClientRttPreciseMs, 3),
            ["programState"] = Current.ProgramState.ToString(),
            ["hasCurrentGame"] = Current.Game != null,
            ["mapCount"] = Find.Maps?.Count ?? 0,
            ["isMirrorWorld"] = MirrorWorldBootstrap.IsCurrentGameMirror,
            ["isMirrorWorldReady"] = MirrorWorldBootstrap.IsMirrorWorldReady,
            ["isMirrorWorldLoading"] = MirrorWorldBootstrap.IsMirrorWorldLoading,
            ["snapshotProgress"] = Math.Round(MirrorWorldBootstrap.SnapshotProgress01, 3),
            ["autoApproveJoin"] = RimCoopMod.Settings.AutoApproveJoin,
            ["authenticatedPeerCount"] = authenticatedPeerCount,
            ["pendingApprovalPeers"] = pendingArr,
            ["roster"] = rosterArr,
            ["sendKBps"] = sendKBps,
            ["recvKBps"] = recvKBps,
            ["policy"] = policy.CaptureSnapshot().ToJson()
        };
    }

    public static JsonObject GetPresence()
    {
        var presences = new JsonArray();
        foreach (var kv in CoopPresenceManager.Presences)
        {
            var p = kv.Value;
            presences.Add(new JsonObject
            {
                ["peerId"] = p.PeerId,
                ["name"] = p.Name,
                ["mapId"] = p.MapId,
                ["cameraX"] = Math.Round(p.CameraX, 1),
                ["cameraZ"] = Math.Round(p.CameraZ, 1),
                ["selectedThingId"] = p.SelectedThingId
            });
        }

        var cursors = new JsonArray();
        foreach (var kv in CoopPresenceManager.Cursors)
        {
            var c = kv.Value;
            cursors.Add(new JsonObject
            {
                ["peerId"] = c.PeerId,
                ["name"] = c.Name,
                ["mapId"] = c.MapId,
                ["x"] = Math.Round(c.TargetX, 1),
                ["z"] = Math.Round(c.TargetZ, 1),
                ["isLeftDown"] = c.IsLeftDown,
                ["isRightDown"] = c.IsRightDown,
                ["isDragging"] = c.IsDragging,
                ["actionLabel"] = c.ActionLabel
            });
        }

        var pings = new JsonArray();
        var activePings = CoopPresenceManager.Pings;
        for (int i = 0; i < activePings.Count; i++)
        {
            var pg = activePings[i];
            pings.Add(new JsonObject
            {
                ["senderPeerId"] = pg.SenderPeerId,
                ["senderName"] = pg.SenderName,
                ["mapId"] = pg.MapId,
                ["x"] = Math.Round(pg.PosX, 1),
                ["z"] = Math.Round(pg.PosZ, 1),
                ["label"] = pg.Label
            });
        }

        var vc = CoopPresenceManager.GetVirtualCursorSnapshot();
        var localCursor = new JsonObject
        {
            ["active"] = vc.Active,
            ["isScreenSpace"] = vc.IsScreenSpace,
            ["mapId"] = vc.MapId,
            ["x"] = Math.Round(vc.CurrentX, 1),
            ["y"] = Math.Round(vc.CurrentY, 1),
            ["label"] = vc.Label ?? string.Empty
        };

        return new JsonObject
        {
            ["ok"] = true,
            ["presences"] = presences,
            ["cursors"] = cursors,
            ["pings"] = pings,
            ["localVirtualCursor"] = localCursor
        };
    }

    internal static bool IsWorldPlayable()
    {
        if (LongEventHandler.AnyEventNowOrWaiting) return false;
        if (Current.ProgramState != ProgramState.Playing) return false;
        var game = Current.Game;
        if (game == null || game.Maps == null || game.World == null) return false;
        if (Find.FactionManager?.OfPlayer == null) return false;
        return !MirrorWorldBootstrap.IsCurrentGameMirror || MirrorWorldBootstrap.IsMirrorWorldReady;
    }

    public static JsonObject GetColonyBrief(JsonObject args, AgentPolicy policy)
    {
        if (!IsWorldPlayable())
        {
            return new JsonObject
            {
                ["ok"] = true,
                ["inGame"] = false,
                ["programState"] = Current.ProgramState.ToString(),
                ["longEventActive"] = LongEventHandler.AnyEventNowOrWaiting,
                ["role"] = RimCoopSession.Role.ToString()
            };
        }

        var map = ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map found.");

        int ticks = Find.TickManager?.TicksGame ?? 0;
        var latLong = Find.WorldGrid != null && map.Tile.Valid
            ? Find.WorldGrid.LongLatOf(map.Tile)
            : Vector2.zero;

        var colonistsArr = new JsonArray();
        var colonists = map.mapPawns?.FreeColonistsSpawned ?? [];
        var colonistIds = new HashSet<int>();
        var livingColonists = new List<Pawn>(colonists.Count);
        bool anyColonistInDanger = false;
        for (int i = 0; i < colonists.Count; i++)
        {
            var p = colonists[i];
            if (p == null) continue;
            colonistIds.Add(p.thingIDNumber);
            if (!p.Dead)
                livingColonists.Add(p);
            float bleedRate = p.health?.hediffSet?.BleedRateTotal ?? 0f;
            bool recentlyHarmed = p.mindState != null && p.mindState.lastHarmTick > 0 && ticks - p.mindState.lastHarmTick <= 900;
            bool inDanger = IsColonistInActiveDanger(p, ticks);
            if (inDanger)
                anyColonistInDanger = true;
            colonistsArr.Add(new JsonObject
            {
                ["thingId"] = p.thingIDNumber,
                ["name"] = p.LabelShortCap,
                ["pos"] = new JsonArray(p.Position.x, p.Position.z),
                ["drafted"] = p.Drafted,
                ["downed"] = p.Downed,
                ["healthPct"] = Math.Round((p.health?.summaryHealth?.SummaryHealthPercent ?? 1f) * 100f, 1),
                ["bleedRate"] = Math.Round(bleedRate, 2),
                ["recentlyHarmed"] = recentlyHarmed,
                ["inDanger"] = inDanger,
                ["moodPct"] = p.needs?.mood != null ? Math.Round(p.needs.mood.CurLevelPercentage * 100f, 1) : null,
                ["foodPct"] = p.needs?.food != null ? Math.Round(p.needs.food.CurLevelPercentage * 100f, 1) : null,
                ["restPct"] = p.needs?.rest != null ? Math.Round(p.needs.rest.CurLevelPercentage * 100f, 1) : null,
                ["job"] = p.CurJobDef?.defName ?? "Idle",
                ["jobReport"] = p.GetJobReport() ?? string.Empty,
                ["weapon"] = p.equipment?.Primary?.LabelCap.ToString() ?? string.Empty,
                ["mentalState"] = p.MentalStateDef?.defName ?? string.Empty,
                ["assignedToAgent"] = policy.IsPawnAssigned(p.thingIDNumber)
            });
        }

        var controlledUnitsArr = new JsonArray();
        var prisonersArr = new JsonArray();
        int prisonerCount = 0;
        int hostileCount = 0;
        var rankedThreats = new List<(Pawn Pawn, float Dist, bool PredatorHunt)>();
        float minThreatDist = float.MaxValue;
        var allPawns = map.mapPawns?.AllPawnsSpawned;
        if (allPawns != null)
        {
            for (int i = 0; i < allPawns.Count; i++)
            {
                var p = allPawns[i];
                if (p == null || p.Dead) continue;

                // Never leak unexplored fogged interiors (e.g. unopened Ancient Dangers or mountain pockets).
                if (IsThingFogged(map, p)) continue;

                if (p.IsPrisonerOfColony || p.IsSlaveOfColony)
                {
                    prisonerCount++;
                    if (prisonersArr.Count < 8)
                    {
                        prisonersArr.Add(new JsonObject
                        {
                            ["thingId"] = p.thingIDNumber,
                            ["name"] = p.LabelShortCap,
                            ["isSlave"] = p.IsSlaveOfColony,
                            ["pos"] = new JsonArray(p.Position.x, p.Position.z),
                            ["downed"] = p.Downed,
                            ["healthPct"] = Math.Round((p.health?.summaryHealth?.SummaryHealthPercent ?? 1f) * 100f, 1),
                            ["interactionMode"] = p.guest?.ExclusiveInteractionMode?.defName ?? string.Empty,
                            ["resistance"] = p.guest != null ? Math.Round(p.guest.resistance, 1) : 0,
                            ["will"] = p.guest != null ? Math.Round(p.guest.will, 1) : 0
                        });
                    }
                    continue;
                }

                if (p.Faction == Faction.OfPlayer && !colonistIds.Contains(p.thingIDNumber))
                {
                    bool controllable = p.IsColonyMech || p.IsGhoul || p.drafter != null || p.training != null;
                    if (controllable && controlledUnitsArr.Count < 24)
                    {
                        string unitKind = p.IsColonyMech ? "mech"
                            : p.IsGhoul ? "ghoul"
                            : p.RaceProps?.Animal == true ? "animal"
                            : "unit";
                        controlledUnitsArr.Add(new JsonObject
                        {
                            ["thingId"] = p.thingIDNumber,
                            ["name"] = p.LabelShortCap,
                            ["defName"] = p.def.defName,
                            ["kind"] = unitKind,
                            ["pos"] = new JsonArray(p.Position.x, p.Position.z),
                            ["drafted"] = p.Drafted,
                            ["downed"] = p.Downed,
                            ["healthPct"] = Math.Round((p.health?.summaryHealth?.SummaryHealthPercent ?? 1f) * 100f, 1),
                            ["job"] = p.CurJobDef?.defName ?? "Idle",
                            ["assignedToAgent"] = policy.IsPawnAssigned(p.thingIDNumber)
                        });
                    }
                    continue;
                }

                if (IsPawnActivelyThreateningPlayer(p, out bool isPredatorHunt))
                {
                    hostileCount++;
                    float d = ComputeNearestColonistDistance(p.Position, livingColonists);
                    if (d < minThreatDist)
                        minThreatDist = d;
                    rankedThreats.Add((p, d, isPredatorHunt));
                }
            }
        }

        rankedThreats.Sort(static (a, b) => a.Dist.CompareTo(b.Dist));
        var nearestHostiles = new JsonArray();
        for (int i = 0; i < rankedThreats.Count && i < 12; i++)
        {
            var entry = rankedThreats[i];
            var hp = entry.Pawn;
            nearestHostiles.Add(new JsonObject
            {
                ["thingId"] = hp.thingIDNumber,
                ["label"] = hp.LabelShortCap,
                ["defName"] = hp.def.defName,
                ["faction"] = hp.Faction?.Name ?? string.Empty,
                ["pos"] = new JsonArray(hp.Position.x, hp.Position.z),
                ["weapon"] = hp.equipment?.Primary?.LabelCap.ToString() ?? string.Empty,
                ["nearestColonistDist"] = entry.Dist < float.MaxValue ? Math.Round(entry.Dist, 1) : null,
                ["isPredatorHunting"] = entry.PredatorHunt
            });
        }

        var resources = new JsonObject();
        if (map.resourceCounter != null)
        {
            resources["silver"] = map.resourceCounter.GetCount(ThingDefOf.Silver);
            resources["wood"] = map.resourceCounter.GetCount(ThingDefOf.WoodLog);
            resources["steel"] = map.resourceCounter.GetCount(ThingDefOf.Steel);
            resources["components"] = map.resourceCounter.GetCount(ThingDefOf.ComponentIndustrial);
            resources["medicine"] = map.resourceCounter.GetCountIn(ThingCategoryDefOf.Medicine);
            resources["totalFoodNutrition"] = Math.Round(map.resourceCounter.TotalHumanEdibleNutrition, 1);
        }

        var lettersArr = new JsonArray();
        var letters = Find.LetterStack?.LettersListForReading;
        if (letters != null)
        {
            int start = Math.Max(0, letters.Count - 8);
            for (int i = start; i < letters.Count; i++)
            {
                var l = letters[i];
                if (l == null) continue;
                lettersArr.Add(new JsonObject
                {
                    ["id"] = l.ID,
                    ["def"] = l.def?.defName ?? string.Empty,
                    ["label"] = l.Label.ToString(),
                    ["isChoice"] = l is ChoiceLetter,
                    ["questId"] = l is ChoiceLetter cl && cl.quest != null ? cl.quest.id : -1
                });
            }
        }

        var chatArr = new JsonArray();
        var recentChat = CoopPresenceManager.GetChatSnapshot(0, 6);
        for (int i = 0; i < recentChat.Count; i++)
        {
            var c = recentChat[i];
            chatArr.Add(new JsonObject
            {
                ["seq"] = c.Sequence,
                ["sender"] = c.SenderName,
                ["text"] = c.Text
            });
        }

        var currentResearch = Find.ResearchManager?.GetProject();
        int caravanCount = Find.WorldObjects?.Caravans?.Count(static c => c != null && c.IsPlayerControlled) ?? 0;
        bool forcedNormalSpeed = Find.TickManager?.slower?.ForcedNormalSpeed == true;
        bool underAttack = forcedNormalSpeed || anyColonistInDanger || minThreatDist <= 24f;

        return new JsonObject
        {
            ["ok"] = true,
            ["inGame"] = true,
            ["role"] = RimCoopSession.Role.ToString(),
            ["mapId"] = map.uniqueID,
            ["mapSize"] = new JsonArray(map.Size.x, map.Size.z),
            ["ticksGame"] = ticks,
            ["day"] = GenDate.DaysPassed,
            ["quadrum"] = GenDate.Quadrum(Find.TickManager?.TicksAbs ?? 0, latLong.x).ToString(),
            ["hour"] = GenLocalDate.HourInteger(map),
            ["timeSpeed"] = Find.TickManager?.CurTimeSpeed.ToString() ?? "Paused",
            ["forcedNormalSpeed"] = forcedNormalSpeed,
            ["effectiveTickRate"] = Math.Round(Find.TickManager?.TickRateMultiplier ?? 0f, 2),
            ["underAttack"] = underAttack,
            ["paused"] = Find.TickManager?.Paused == true,
            ["pausedReason"] = ComputePausedReason(),
            ["blockingDialogs"] = CaptureDialogs(blockingOnly: true),
            ["openPopups"] = CaptureDialogs(blockingOnly: false),
            ["targeting"] = CaptureTargetingState(),
            ["tradeActive"] = TradeSession.Active,
            ["caravanCount"] = caravanCount,
            ["weather"] = map.weatherManager?.curWeather?.defName ?? string.Empty,
            ["outdoorTempC"] = Math.Round(map.mapTemperature?.OutdoorTemp ?? 0f, 1),
            ["currentResearch"] = currentResearch != null
                ? new JsonObject
                {
                    ["defName"] = currentResearch.defName,
                    ["label"] = currentResearch.LabelCap.ToString(),
                    ["progressPct"] = Math.Round(currentResearch.ProgressPercent * 100f, 1)
                }
                : null,
            ["resources"] = resources,
            ["colonists"] = colonistsArr,
            ["controlledUnits"] = controlledUnitsArr,
            ["prisonerCount"] = prisonerCount,
            ["prisonersSample"] = prisonersArr,
            ["hostileCount"] = hostileCount,
            ["hostilesSample"] = nearestHostiles,
            ["recentLetters"] = lettersArr,
            ["recentChat"] = chatArr,
            ["activePingCount"] = CoopPresenceManager.Pings.Count,
            ["latestEventSeq"] = RimCoopAgentServer.Events.LatestSequence
        };
    }

    internal static bool IsPawnActivelyThreateningPlayer(Pawn? pawn, out bool isPredatorHunting)
    {
        isPredatorHunting = false;
        if (pawn == null || pawn.Dead || pawn.Downed)
            return false;
        if (pawn.HostileTo(Faction.OfPlayer) || pawn.InAggroMentalState)
            return true;
        var curJob = pawn.CurJob;
        if (curJob?.def == null)
            return false;
        if (curJob.def == JobDefOf.PredatorHunt &&
            curJob.targetA.Thing is Pawn prey &&
            prey.Faction == Faction.OfPlayer)
        {
            isPredatorHunting = true;
            return true;
        }
        if ((curJob.def == JobDefOf.AttackMelee || curJob.def == JobDefOf.AttackStatic) &&
            curJob.targetA.Thing is Pawn target &&
            target.Faction == Faction.OfPlayer)
        {
            return true;
        }
        return false;
    }

    internal static bool IsColonistInActiveDanger(Pawn? colonist, int currentTicks)
    {
        if (colonist == null || colonist.Dead)
            return false;
        if (colonist.mindState != null && colonist.mindState.lastHarmTick > 0 && currentTicks - colonist.mindState.lastHarmTick <= 900)
            return true;
        if ((colonist.health?.hediffSet?.BleedRateTotal ?? 0f) >= 0.05f)
            return true;
        var jobDef = colonist.CurJobDef;
        if (jobDef != null &&
            (jobDef == JobDefOf.FleeAndCower ||
             jobDef == JobDefOf.FleeAndCowerShort ||
             jobDef == JobDefOf.Flee ||
             jobDef == JobDefOf.AttackMelee ||
             jobDef == JobDefOf.AttackStatic ||
             jobDef == JobDefOf.Wait_Combat))
        {
            return true;
        }
        return false;
    }

    internal static float ComputeNearestColonistDistance(IntVec3 pos, IReadOnlyList<Pawn> livingColonists)
    {
        float bestSq = float.MaxValue;
        for (int i = 0; i < livingColonists.Count; i++)
        {
            var c = livingColonists[i];
            if (c == null || c.Dead) continue;
            float sq = (pos - c.Position).LengthHorizontalSquared;
            if (sq < bestSq)
                bestSq = sq;
        }
        return bestSq < float.MaxValue ? (float)Math.Sqrt(bestSq) : float.MaxValue;
    }

    internal static bool HasAnyActiveColonistDanger()
    {
        var maps = Find.Maps;
        if (maps == null || maps.Count == 0)
            return false;
        int ticks = Find.TickManager?.TicksGame ?? 0;
        for (int m = 0; m < maps.Count; m++)
        {
            var map = maps[m];
            var cols = map?.mapPawns?.FreeColonistsSpawned;
            if (map == null || cols == null || cols.Count == 0)
                continue;
            var living = new List<Pawn>(cols.Count);
            for (int i = 0; i < cols.Count; i++)
            {
                var c = cols[i];
                if (c == null || c.Dead) continue;
                if (IsColonistInActiveDanger(c, ticks))
                    return true;
                living.Add(c);
            }
            if (living.Count == 0)
                continue;
            var allPawns = map.mapPawns?.AllPawnsSpawned;
            if (allPawns == null)
                continue;
            for (int i = 0; i < allPawns.Count; i++)
            {
                var p = allPawns[i];
                if (p == null || p.Dead || IsThingFogged(map, p)) continue;
                if (IsPawnActivelyThreateningPlayer(p, out _) && ComputeNearestColonistDistance(p.Position, living) <= 20f)
                    return true;
            }
        }
        return false;
    }

    public static JsonObject GetPawnDetail(JsonObject args, AgentPolicy policy)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");
        int pawnId = ReadEntityId(args, "pawnId", "thingId");
        var map = ResolveMap(args);
        var pawn = FindPawn(map, pawnId);
        if (pawn == null)
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} not found.");
        if (map != null && pawn.Faction != Faction.OfPlayer && !pawn.IsPrisonerOfColony && IsThingFogged(map, pawn))
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} is in an unexplored fogged area.");

        var skillsArr = new JsonArray();
        if (pawn.skills?.skills != null)
        {
            foreach (var sk in pawn.skills.skills)
            {
                skillsArr.Add(new JsonObject
                {
                    ["defName"] = sk.def.defName,
                    ["level"] = sk.Level,
                    ["passion"] = sk.passion.ToString(),
                    ["disabled"] = sk.TotallyDisabled
                });
            }
        }

        var workArr = new JsonArray();
        if (pawn.workSettings != null && pawn.workSettings.EverWork)
        {
            foreach (var wt in DefDatabase<WorkTypeDef>.AllDefsListForReading)
            {
                if (pawn.WorkTypeIsDisabled(wt)) continue;
                workArr.Add(new JsonObject
                {
                    ["defName"] = wt.defName,
                    ["priority"] = pawn.workSettings.GetPriority(wt)
                });
            }
        }

        var hediffsArr = new JsonArray();
        if (pawn.health?.hediffSet?.hediffs != null)
        {
            var hs = pawn.health.hediffSet.hediffs;
            for (int i = 0; i < hs.Count && hediffsArr.Count < 24; i++)
            {
                var h = hs[i];
                if (!h.Visible) continue;
                hediffsArr.Add(new JsonObject
                {
                    ["defName"] = h.def.defName,
                    ["label"] = h.LabelCap,
                    ["part"] = h.Part?.Label ?? string.Empty,
                    ["severity"] = Math.Round(h.Severity, 2),
                    ["bleeding"] = h.Bleeding,
                    ["tendable"] = h.TendableNow()
                });
            }
        }

        var apparelArr = new JsonArray();
        var apparelDetailsArr = new JsonArray();
        if (pawn.apparel?.WornApparel != null)
        {
            foreach (var a in pawn.apparel.WornApparel)
            {
                apparelArr.Add(a.LabelCap.ToString());
                apparelDetailsArr.Add(new JsonObject
                {
                    ["thingId"] = a.thingIDNumber,
                    ["defName"] = a.def.defName,
                    ["label"] = a.LabelCap.ToString(),
                    ["hp"] = a.HitPoints,
                    ["maxHp"] = a.MaxHitPoints
                });
            }
        }

        var equipArr = new JsonArray();
        if (pawn.equipment?.AllEquipmentListForReading != null)
        {
            foreach (var eq in pawn.equipment.AllEquipmentListForReading)
            {
                equipArr.Add(new JsonObject
                {
                    ["thingId"] = eq.thingIDNumber,
                    ["defName"] = eq.def.defName,
                    ["label"] = eq.LabelCap.ToString()
                });
            }
        }

        var invArr = new JsonArray();
        if (pawn.inventory?.innerContainer != null)
        {
            for (int i = 0; i < pawn.inventory.innerContainer.Count && invArr.Count < 32; i++)
            {
                var inv = pawn.inventory.innerContainer[i];
                if (inv == null) continue;
                invArr.Add(new JsonObject
                {
                    ["thingId"] = inv.thingIDNumber,
                    ["defName"] = inv.def.defName,
                    ["label"] = inv.LabelCap.ToString(),
                    ["stackCount"] = inv.stackCount
                });
            }
        }

        var medBillsArr = new JsonArray();
        if (pawn.BillStack?.Bills != null)
        {
            for (int i = 0; i < pawn.BillStack.Bills.Count; i++)
            {
                var mb = pawn.BillStack.Bills[i];
                medBillsArr.Add(new JsonObject
                {
                    ["index"] = i,
                    ["recipe"] = mb.recipe?.defName ?? string.Empty,
                    ["label"] = mb.LabelCap,
                    ["part"] = (mb as Bill_Medical)?.Part?.Label ?? string.Empty,
                    ["suspended"] = mb.suspended
                });
            }
        }

        JsonObject? prisonerObj = null;
        if (pawn.IsPrisonerOfColony || pawn.IsSlaveOfColony)
        {
            prisonerObj = new JsonObject
            {
                ["isPrisoner"] = pawn.IsPrisonerOfColony,
                ["isSlave"] = pawn.IsSlaveOfColony,
                ["interactionMode"] = pawn.guest?.ExclusiveInteractionMode?.defName ?? string.Empty,
                ["resistance"] = pawn.guest != null ? Math.Round(pawn.guest.resistance, 2) : 0,
                ["will"] = pawn.guest != null ? Math.Round(pawn.guest.will, 2) : 0,
                ["recruitable"] = pawn.guest?.Recruitable == true
            };
        }

        var resultObj = new JsonObject
        {
            ["ok"] = true,
            ["thingId"] = pawn.thingIDNumber,
            ["defName"] = pawn.def.defName,
            ["name"] = pawn.Name?.ToStringFull ?? pawn.LabelCap,
            ["pos"] = new JsonArray(pawn.Position.x, pawn.Position.z),
            ["faction"] = pawn.Faction?.Name ?? string.Empty,
            ["isColonist"] = pawn.IsColonist,
            ["isPrisoner"] = pawn.IsPrisonerOfColony,
            ["isSlave"] = pawn.IsSlaveOfColony,
            ["isColonyMech"] = pawn.IsColonyMech,
            ["drafted"] = pawn.Drafted,
            ["downed"] = pawn.Downed,
            ["dead"] = pawn.Dead,
            ["assignedToAgent"] = policy.IsPawnAssigned(pawn.thingIDNumber),
            ["job"] = pawn.CurJobDef?.defName ?? "Idle",
            ["jobReport"] = pawn.GetJobReport() ?? string.Empty,
            ["allowedArea"] = pawn.playerSettings?.AreaRestrictionInPawnCurrentMap?.Label ?? "Unrestricted",
            ["medCare"] = pawn.playerSettings?.medCare.ToString() ?? string.Empty,
            ["selfTend"] = pawn.playerSettings?.selfTend == true,
            ["hostilityResponse"] = pawn.playerSettings?.hostilityResponse.ToString() ?? string.Empty,
            ["policies"] = new JsonObject
            {
                ["apparel"] = pawn.outfits?.CurrentApparelPolicy?.label ?? string.Empty,
                ["food"] = pawn.foodRestriction?.CurrentFoodPolicy?.label ?? string.Empty,
                ["drug"] = pawn.drugs?.CurrentPolicy?.label ?? string.Empty,
                ["reading"] = pawn.reading?.CurrentPolicy?.label ?? string.Empty
            },
            ["prisonerInfo"] = prisonerObj,
            ["weapon"] = pawn.equipment?.Primary?.LabelCap.ToString() ?? string.Empty,
            ["equipmentList"] = equipArr,
            ["apparel"] = apparelArr,
            ["apparelDetails"] = apparelDetailsArr,
            ["inventory"] = invArr,
            ["skills"] = skillsArr,
            ["workPriorities"] = workArr,
            ["hediffs"] = hediffsArr,
            ["medicalBills"] = medBillsArr,
            ["inspectTabs"] = AgentModIntegration.BuildInspectTabsSummary(pawn)
        };
        if (AgentModIntegration.BuildPawnModSummary(pawn) is { } modProg)
            resultObj["modProgression"] = modProg;
        return resultObj;
    }

    public static JsonObject ScanMap(JsonObject args)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");
        var map = ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");

        IntVec3 center = new(
            ReadInt(args, "x", map.Center.x),
            0,
            ReadInt(args, "z", map.Center.z));
        if (!center.InBounds(map))
            center = map.Center;

        int radius = Math.Clamp(ReadInt(args, "radius", 12), 1, 30);
        int maxItems = Math.Clamp(ReadInt(args, "maxItems", 100), 1, 200);
        string filter = ReadString(args, "filter", "all").ToLowerInvariant();

        int walkable = 0, buildable = 0, fertile = 0, fogged = 0, totalCells = 0;
        var seenThings = new HashSet<int>();
        var pawnCandidates = new List<(int DistSq, Pawn Pawn)>();
        var buildingCandidates = new List<(int Priority, int DistSq, Thing Building)>();
        var itemCandidates = new List<(int DistSq, Thing Item)>();
        var plantCandidates = new List<(int Priority, int DistSq, Plant Plant)>();
        var zonesArr = new JsonArray();
        var seenZones = new HashSet<int>();
        int totalZones = 0;

        int minX = Math.Max(0, center.x - radius);
        int maxX = Math.Min(map.Size.x - 1, center.x + radius);
        int minZ = Math.Max(0, center.z - radius);
        int maxZ = Math.Min(map.Size.z - 1, center.z + radius);

        for (int z = minZ; z <= maxZ; z++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                var c = new IntVec3(x, 0, z);
                totalCells++;

                // Strict Fog-of-War isolation: never inspect terrain, items, buildings, or enemies inside fogged cells.
                if (!ShouldIncludeCellInPlayerScan(IsCellFogged(map, c)))
                {
                    fogged++;
                    continue;
                }

                if (c.Walkable(map)) walkable++;
                var terr = c.GetTerrain(map);
                if (terr != null)
                {
                    if (terr.affordances?.Contains(TerrainAffordanceDefOf.Light) == true) buildable++;
                    if (terr.fertility >= 0.7f) fertile++;
                }

                var zone = map.zoneManager?.ZoneAt(c);
                if (zone != null && seenZones.Add(zone.ID))
                {
                    totalZones++;
                    if (zonesArr.Count < 32)
                    {
                        var zObj = new JsonObject
                        {
                            ["zoneId"] = zone.ID,
                            ["label"] = zone.label,
                            ["type"] = zone.GetType().Name,
                            ["cellCount"] = zone.CellCount
                        };
                        if (zone is Zone_Growing zg)
                            zObj["plantDefName"] = zg.GetPlantDefToGrow()?.defName ?? string.Empty;
                        if (zone is Zone_Stockpile zs)
                            zObj["priority"] = zs.settings?.Priority.ToString() ?? string.Empty;
                        zonesArr.Add(zObj);
                    }
                }

                var list = c.GetThingList(map);
                for (int i = 0; i < list.Count; i++)
                {
                    var t = list[i];
                    if (t == null || !seenThings.Add(t.thingIDNumber)) continue;

                    int dx = t.Position.x - center.x;
                    int dz = t.Position.z - center.z;
                    int distSq = dx * dx + dz * dz;

                    if (t is Pawn p)
                    {
                        if (filter is not ("all" or "pawns" or "hostiles")) continue;
                        if (filter == "hostiles" && !p.HostileTo(Faction.OfPlayer)) continue;
                        pawnCandidates.Add((distSq, p));
                    }
                    else if (t is Building || t.def.IsBlueprint || t.def.IsFrame)
                    {
                        if (filter is not ("all" or "buildings")) continue;
                        int priority = ComputeBuildingScanPriority(t);
                        buildingCandidates.Add((priority, distSq, t));
                    }
                    else if (t.def.category == ThingCategory.Item)
                    {
                        if (filter is not ("all" or "items")) continue;
                        itemCandidates.Add((distSq, t));
                    }
                    else if (t is Plant plant)
                    {
                        if (filter is not ("all" or "plants")) continue;
                        if (plant.def?.plant == null) continue;
                        if (filter == "all" && !plant.HarvestableNow) continue;
                        int priority = plant.HarvestableNow ? 0 : (plant.def.plant.IsTree ? 1 : 2);
                        plantCandidates.Add((priority, distSq, plant));
                    }
                }
            }
        }

        pawnCandidates.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));
        buildingCandidates.Sort(static (a, b) =>
        {
            int cmp = a.Priority.CompareTo(b.Priority);
            return cmp != 0 ? cmp : a.DistSq.CompareTo(b.DistSq);
        });
        itemCandidates.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));
        plantCandidates.Sort(static (a, b) =>
        {
            int cmp = a.Priority.CompareTo(b.Priority);
            return cmp != 0 ? cmp : a.DistSq.CompareTo(b.DistSq);
        });

        var pawnsArr = new JsonArray();
        for (int i = 0; i < pawnCandidates.Count && i < maxItems; i++)
        {
            var p = pawnCandidates[i].Pawn;
            pawnsArr.Add(new JsonObject
            {
                ["thingId"] = p.thingIDNumber,
                ["label"] = p.LabelShortCap,
                ["defName"] = p.def.defName,
                ["faction"] = p.Faction?.Name ?? string.Empty,
                ["hostile"] = p.HostileTo(Faction.OfPlayer),
                ["isAnimal"] = p.RaceProps?.Animal == true,
                ["isPrisoner"] = p.IsPrisonerOfColony,
                ["downed"] = p.Downed,
                ["dead"] = p.Dead,
                ["pos"] = new JsonArray(p.Position.x, p.Position.z)
            });
        }

        var buildingsArr = new JsonArray();
        for (int i = 0; i < buildingCandidates.Count && i < maxItems; i++)
        {
            var t = buildingCandidates[i].Building;
            var bObj = new JsonObject
            {
                ["thingId"] = t.thingIDNumber,
                ["defName"] = t.def.defName,
                ["label"] = t.LabelCap.ToString(),
                ["faction"] = t.Faction?.Name ?? string.Empty,
                ["pos"] = new JsonArray(t.Position.x, t.Position.z),
                ["isBlueprint"] = t.def.IsBlueprint,
                ["isFrame"] = t.def.IsFrame,
                ["isNatural"] = IsNaturalBuilding(t),
                ["hp"] = t.HitPoints,
                ["maxHp"] = t.MaxHitPoints
            };
            if (t is Building_PlantGrower pg)
                bObj["plantDefName"] = pg.GetPlantDefToGrow()?.defName ?? string.Empty;
            if (t is Building_Bed bed)
            {
                bObj["forPrisoners"] = bed.ForPrisoners;
                bObj["medical"] = bed.Medical;
            }
            buildingsArr.Add(bObj);
        }

        var itemsArr = new JsonArray();
        for (int i = 0; i < itemCandidates.Count && i < maxItems; i++)
        {
            var t = itemCandidates[i].Item;
            itemsArr.Add(new JsonObject
            {
                ["thingId"] = t.thingIDNumber,
                ["defName"] = t.def.defName,
                ["label"] = t.LabelCap.ToString(),
                ["stackCount"] = t.stackCount,
                ["forbidden"] = t.IsForbidden(Faction.OfPlayer),
                ["pos"] = new JsonArray(t.Position.x, t.Position.z)
            });
        }

        var plantsArr = new JsonArray();
        for (int i = 0; i < plantCandidates.Count && i < maxItems; i++)
        {
            var pl = plantCandidates[i].Plant;
            plantsArr.Add(new JsonObject
            {
                ["thingId"] = pl.thingIDNumber,
                ["defName"] = pl.def.defName,
                ["label"] = pl.LabelCap.ToString(),
                ["harvestable"] = pl.HarvestableNow,
                ["isTree"] = pl.def.plant?.IsTree == true,
                ["growthPct"] = Math.Round(pl.Growth * 100f, 1),
                ["pos"] = new JsonArray(pl.Position.x, pl.Position.z)
            });
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["mapId"] = map.uniqueID,
            ["center"] = new JsonArray(center.x, center.z),
            ["radius"] = radius,
            ["terrainSummary"] = new JsonObject
            {
                ["totalCells"] = totalCells,
                ["fogged"] = fogged,
                ["walkable"] = walkable,
                ["buildable"] = buildable,
                ["fertile"] = fertile
            },
            ["totalMatched"] = new JsonObject
            {
                ["pawns"] = pawnCandidates.Count,
                ["buildings"] = buildingCandidates.Count,
                ["items"] = itemCandidates.Count,
                ["plants"] = plantCandidates.Count,
                ["zones"] = totalZones
            },
            ["truncated"] = new JsonObject
            {
                ["pawns"] = pawnCandidates.Count > maxItems,
                ["buildings"] = buildingCandidates.Count > maxItems,
                ["items"] = itemCandidates.Count > maxItems,
                ["plants"] = plantCandidates.Count > maxItems,
                ["zones"] = totalZones > 32
            },
            ["pawns"] = pawnsArr,
            ["buildings"] = buildingsArr,
            ["items"] = itemsArr,
            ["plants"] = plantsArr,
            ["zones"] = zonesArr
        };
    }

    private static bool IsNaturalBuilding(Thing t) =>
        t.def?.building?.isNaturalRock == true || t.def?.building?.isResourceRock == true;

    private static int ComputeBuildingScanPriority(Thing t)
    {
        if (t is IBillGiver) return 0;
        if (t.def.IsBlueprint || t.def.IsFrame) return 1;
        if (!IsNaturalBuilding(t)) return 2;
        return 3;
    }

    internal static JsonObject CaptureTargetingState()
    {
        var mapT = Find.MapUI?.targeter;
        var worldT = Find.World?.UI?.targeter;

        bool mapActive = mapT?.IsTargeting == true;
        var mapObj = new JsonObject
        {
            ["active"] = mapActive
        };
        if (mapActive && mapT != null)
        {
            var src = mapT.targetingSource;
            bool isMelee = src is Verb_MeleeAttack ||
                           (src is Verb mv ? mv.verbProps?.IsMeleeAttack == true : src?.IsMeleeAttack == true);
            var caster = (TargeterCasterField?.GetValue(mapT) as Pawn) ?? (src?.CasterPawn);
            mapObj["casterPawnId"] = caster?.thingIDNumber ?? -1;
            mapObj["sourceType"] = src?.GetType().Name ?? string.Empty;
            mapObj["hasActionDelegate"] = TargeterActionField?.GetValue(mapT) != null;
            mapObj["isMelee"] = isMelee;
        }

        bool worldActive = worldT?.IsTargeting == true;
        var worldObj = new JsonObject
        {
            ["active"] = worldActive
        };
        if (worldActive && worldT != null)
        {
            worldObj["canTargetTiles"] = WorldTargeterCanTargetTilesField?.GetValue(worldT) is true;
        }

        return new JsonObject
        {
            ["mapTargeting"] = mapObj,
            ["worldTargeting"] = worldObj
        };
    }

    internal static string ComputePausedReason()
    {
        var tm = Find.TickManager;
        if (tm == null) return "no_game";
        if (!tm.Paused) return "running";
        if (LongEventHandler.ForcePause) return "long_event";
        if (Find.WindowStack?.WindowsForcePause == true) return "blocking_dialogs";
        if (MirrorWorldBootstrap.IsCurrentGameMirror) return "mirror_host_paused";
        return "user_paused";
    }

    internal static string ReadDiaOptionText(DiaOption opt)
    {
        if (opt == null) return string.Empty;
        string? raw = DiaOptionTextField?.GetValue(opt) as string;
        return string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.StripTags().Trim();
    }

    internal static bool IsDialogRenameWindow(Window? w)
    {
        if (w == null) return false;
        for (Type? t = w.GetType(); t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
        {
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dialog_Rename<>))
                return true;
        }
        return false;
    }

    internal static bool TryGetTransferableDialogInfo(
        Window w,
        out List<TransferableOneWay>? transferables,
        out MethodInfo? acceptMethod)
    {
        transferables = null;
        acceptMethod = null;
        switch (w)
        {
            case Dialog_FormCaravan fc:
                transferables = FormCaravanTransferablesField?.GetValue(fc) as List<TransferableOneWay>;
                acceptMethod = (FormCaravanReformField?.GetValue(fc) is true) ? FormCaravanTryReformMethod : FormCaravanTrySendMethod;
                return true;
            case Dialog_SplitCaravan sc:
                transferables = SplitCaravanTransferablesField?.GetValue(sc) as List<TransferableOneWay>;
                acceptMethod = SplitCaravanTrySplitMethod;
                return true;
            case Dialog_LoadTransporters lt:
                transferables = LoadTransportersTransferablesField?.GetValue(lt) as List<TransferableOneWay>;
                acceptMethod = LoadTransportersTryAcceptMethod;
                return true;
            case Dialog_EnterPortal ep:
                transferables = EnterPortalTransferablesField?.GetValue(ep) as List<TransferableOneWay>;
                acceptMethod = EnterPortalTryAcceptMethod;
                return true;
            default:
                return false;
        }
    }

    internal static FieldInfo? FindFieldInHierarchy(Type? type, string fieldName)
    {
        for (Type? t = type; t != null && t != typeof(object); t = t.BaseType)
        {
            var f = t.GetField(fieldName, DialogBinding | BindingFlags.DeclaredOnly);
            if (f != null) return f;
        }
        return null;
    }

    internal static MethodInfo? FindMethodInHierarchy(Type? type, string methodName)
    {
        for (Type? t = type; t != null && t != typeof(object); t = t.BaseType)
        {
            var m = t.GetMethod(methodName, DialogBinding | BindingFlags.DeclaredOnly);
            if (m != null) return m;
        }
        return null;
    }

    internal static JsonArray CaptureDialogs(bool blockingOnly)
    {
        var arr = new JsonArray();
        var windows = Find.WindowStack?.Windows;
        if (windows == null) return arr;

        for (int i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (w == null) continue;
            bool isSpecialPopup = w is FloatMenu or Dialog_Slider or Dialog_GrowthMomentChoices or Dialog_NamePawn or Dialog_BeginLordJob ||
                                  IsDialogRenameWindow(w) ||
                                  TryGetTransferableDialogInfo(w, out _, out _);

            if (blockingOnly && !w.forcePause) continue;
            if (!blockingOnly && !w.forcePause && !isSpecialPopup && w.layer != WindowLayer.Dialog && w.layer != WindowLayer.SubSuper) continue;

            string typeName = w.GetType().FullName ?? w.GetType().Name;
            string kind = w switch
            {
                Dialog_GiveName => "give_name",
                Dialog_NodeTree => "node_tree",
                Dialog_MessageBox => "message_box",
                FloatMenu => "float_menu",
                Dialog_Slider => "slider",
                Dialog_GrowthMomentChoices => "growth_moment",
                Dialog_NamePawn => "name_pawn",
                Dialog_BeginLordJob => "ritual",
                _ when IsDialogRenameWindow(w) => "rename",
                _ when TryGetTransferableDialogInfo(w, out _, out _) => "transferable",
                _ => "window"
            };

            var obj = new JsonObject
            {
                ["index"] = i,
                ["typeName"] = typeName,
                ["kind"] = kind,
                ["forcePause"] = w.forcePause,
                ["closeOnCancel"] = w.closeOnCancel,
                ["closeOnClickedOutside"] = w.closeOnClickedOutside,
                ["safeToDismiss"] = IsSafeToDismissDialog(w),
                ["canConfirm"] = w is Dialog_GiveName or Dialog_MessageBox or Dialog_Slider or Dialog_NamePawn or Dialog_GrowthMomentChoices or Dialog_BeginLordJob ||
                                 IsDialogRenameWindow(w) ||
                                 TryGetTransferableDialogInfo(w, out _, out _),
                ["canChoose"] = w is Dialog_NodeTree or Dialog_MessageBox or FloatMenu or Dialog_GrowthMomentChoices,
                ["textPreview"] = ExtractDialogPreview(w)
            };

            if (w is Dialog_GiveName gn)
            {
                string curName = GiveNameCurNameField?.GetValue(gn) as string ?? string.Empty;
                bool useSecond = GiveNameUseSecondField?.GetValue(gn) is true;
                obj["curName"] = curName;
                obj["useSecondName"] = useSecond;
                if (useSecond)
                    obj["curSecondName"] = GiveNameCurSecondField?.GetValue(gn) as string ?? string.Empty;
            }
            else if (w is Dialog_NodeTree nt)
            {
                string? ntTitle = NodeTreeTitleField?.GetValue(nt) as string;
                if (!string.IsNullOrWhiteSpace(ntTitle))
                    obj["title"] = ntTitle.StripTags().Trim();

                var node = NodeTreeCurNodeField?.GetValue(nt) as DiaNode;
                var optsArr = new JsonArray();
                int enabledCount = 0;
                if (node?.options != null)
                {
                    for (int oi = 0; oi < node.options.Count; oi++)
                    {
                        var opt = node.options[oi];
                        if (opt == null) continue;
                        if (!opt.disabled) enabledCount++;
                        optsArr.Add(new JsonObject
                        {
                            ["index"] = oi,
                            ["text"] = ReadDiaOptionText(opt),
                            ["disabled"] = opt.disabled,
                            ["disabledReason"] = opt.disabledReason ?? string.Empty,
                            ["resolveTree"] = opt.resolveTree
                        });
                    }
                }
                obj["canConfirm"] = enabledCount == 1;
                obj["options"] = optsArr;
            }
            else if (w is Dialog_MessageBox mb)
            {
                var optsArr = new JsonArray();
                if (!string.IsNullOrWhiteSpace(mb.buttonAText))
                {
                    optsArr.Add(new JsonObject
                    {
                        ["index"] = optsArr.Count,
                        ["slot"] = "A",
                        ["text"] = mb.buttonAText.StripTags().Trim(),
                        ["destructive"] = mb.buttonADestructive
                    });
                }
                if (!string.IsNullOrWhiteSpace(mb.buttonBText))
                {
                    optsArr.Add(new JsonObject
                    {
                        ["index"] = optsArr.Count,
                        ["slot"] = "B",
                        ["text"] = mb.buttonBText.StripTags().Trim(),
                        ["destructive"] = false
                    });
                }
                if (!string.IsNullOrWhiteSpace(mb.buttonCText))
                {
                    optsArr.Add(new JsonObject
                    {
                        ["index"] = optsArr.Count,
                        ["slot"] = "C",
                        ["text"] = mb.buttonCText.StripTags().Trim(),
                        ["destructive"] = false
                    });
                }
                obj["options"] = optsArr;
            }
            else if (w is FloatMenu fm)
            {
                var fmOpts = FloatMenuOptionsField?.GetValue(fm) as List<FloatMenuOption>;
                var optsArr = new JsonArray();
                if (fmOpts != null)
                {
                    for (int oi = 0; oi < fmOpts.Count && optsArr.Count < 40; oi++)
                    {
                        var opt = fmOpts[oi];
                        if (opt == null) continue;
                        optsArr.Add(new JsonObject
                        {
                            ["index"] = oi,
                            ["text"] = opt.Label ?? string.Empty,
                            ["disabled"] = opt.Disabled
                        });
                    }
                }
                obj["options"] = optsArr;
            }
            else if (w is Dialog_Slider sl)
            {
                int cur = SliderCurValueField?.GetValue(sl) is int cv ? cv : sl.from;
                obj["from"] = sl.from;
                obj["to"] = sl.to;
                obj["curValue"] = cur;
                obj["label"] = sl.textGetter != null ? sl.textGetter(cur) : cur.ToString();
            }
            else if (w is Dialog_NamePawn np)
            {
                var p = NamePawnTargetField?.GetValue(np) as Pawn;
                obj["pawnId"] = p?.thingIDNumber ?? -1;
                obj["curName"] = NamePawnCurNickProp?.GetValue(np) as string ?? string.Empty;
            }
            else if (IsDialogRenameWindow(w))
            {
                obj["curName"] = FindFieldInHierarchy(w.GetType(), "curName")?.GetValue(w) as string ?? string.Empty;
            }
            else if (w is Dialog_GrowthMomentChoices gm)
            {
                var letter = GrowthLetterField?.GetValue(gm) as ChoiceLetter_GrowthMoment;
                obj["pawnId"] = letter?.pawn?.thingIDNumber ?? -1;
                obj["passionGainsCount"] = letter?.passionGainsCount ?? 0;
                var passionsArr = new JsonArray();
                if (letter?.passionChoices != null)
                {
                    for (int pi = 0; pi < letter.passionChoices.Count; pi++)
                        passionsArr.Add(letter.passionChoices[pi]?.defName ?? string.Empty);
                }
                var traitsArr = new JsonArray();
                if (letter?.traitChoices != null)
                {
                    for (int ti = 0; ti < letter.traitChoices.Count; ti++)
                    {
                        var tr = letter.traitChoices[ti];
                        if (tr != null)
                            traitsArr.Add(new JsonObject { ["defName"] = tr.def.defName, ["degree"] = tr.Degree, ["label"] = tr.LabelCap });
                    }
                }
                obj["passionChoices"] = passionsArr;
                obj["traitChoices"] = traitsArr;
            }
            else if (TryGetTransferableDialogInfo(w, out var trList, out _))
            {
                obj["transferableCount"] = trList?.Count ?? 0;
                obj["selectedItems"] = trList?.Count(static t => t != null && t.CountToTransfer > 0) ?? 0;
            }

            arr.Add(obj);
        }
        return arr;
    }

    internal static bool IsSafeToDismissDialog(Window w)
    {
        if (w == null) return false;
        string name = w.GetType().Name;
        if (name.Contains("SaveFile", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("LoadFile", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("MainMenu", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Options", StringComparison.OrdinalIgnoreCase) ||
            w is Page)
        {
            return false;
        }
        return w.closeOnCancel || w.closeOnClickedOutside ||
               w is Dialog_MessageBox or Dialog_NodeTree or FloatMenu or Dialog_Slider;
    }

    private static string ExtractDialogPreview(Window w)
    {
        string raw = string.Empty;
        if (w is Dialog_MessageBox mb)
        {
            raw = $"{mb.title} {mb.text}".Trim();
        }
        else if (w is Dialog_NodeTree nt)
        {
            string? ntTitle = NodeTreeTitleField?.GetValue(nt) as string;
            var node = NodeTreeCurNodeField?.GetValue(nt) as DiaNode;
            string nodeText = node != null ? node.text.Resolve().ToString() : string.Empty;
            raw = $"{ntTitle} {nodeText}".Trim();
        }
        else if (w is Dialog_GiveName gn)
        {
            string key = GiveNameMsgKeyField?.GetValue(gn) as string ?? w.GetType().Name;
            string curName = GiveNameCurNameField?.GetValue(gn) as string ?? string.Empty;
            bool useSecond = GiveNameUseSecondField?.GetValue(gn) is true;
            string curSecond = useSecond ? (GiveNameCurSecondField?.GetValue(gn) as string ?? string.Empty) : string.Empty;
            raw = useSecond ? $"{key}: {curName} / {curSecond}" : $"{key}: {curName}";
        }
        else if (w is Dialog_Slider sl)
        {
            int cur = SliderCurValueField?.GetValue(sl) is int cv ? cv : sl.from;
            raw = sl.textGetter != null ? sl.textGetter(cur) : $"{cur} ({sl.from}..{sl.to})";
        }
        else if (w is FloatMenu fm)
        {
            string? title = FloatMenuTitleField?.GetValue(fm) as string;
            var opts = FloatMenuOptionsField?.GetValue(fm) as List<FloatMenuOption>;
            raw = !string.IsNullOrWhiteSpace(title) ? title : $"FloatMenu ({opts?.Count ?? 0} options)";
        }
        else if (w is Dialog_GrowthMomentChoices gm)
        {
            var letter = GrowthLetterField?.GetValue(gm) as ChoiceLetter_GrowthMoment;
            raw = letter?.Label.ToString() ?? "Growth Moment";
        }
        else if (!string.IsNullOrWhiteSpace(w.optionalTitle))
        {
            raw = w.optionalTitle;
        }
        else
        {
            var field = w.GetType().GetField("text", DialogBinding);
            if (field?.GetValue(w) is TaggedString ts) raw = ts.ToString();
            else if (field?.GetValue(w) is string s) raw = s;
        }
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        raw = raw.StripTags().Replace('\r', ' ').Replace('\n', ' ').Trim();
        return raw.Length > 240 ? raw[..240] : raw;
    }

    internal static List<(int Repeats, string Text)> SelectRecentDiagnosticErrors(
        IEnumerable<(int Repeats, string Text)> entries,
        int maxErrors,
        int maxTextLength)
    {
        int cap = Math.Clamp(maxErrors, 1, 100);
        int textCap = Math.Clamp(maxTextLength, 120, 4000);
        var tail = new Queue<(int Repeats, string Text)>(cap);
        foreach (var entry in entries)
        {
            if (tail.Count == cap)
                tail.Dequeue();
            string raw = entry.Text ?? string.Empty;
            string clipped = raw.Length > textCap ? raw[..textCap] : raw;
            tail.Enqueue((entry.Repeats, clipped));
        }
        return new List<(int Repeats, string Text)>(tail);
    }

    public static JsonObject GetSyncDiagnostics(JsonObject args)
    {
        int maxLogLines = Math.Clamp(ReadInt(args, "maxErrors", 20), 1, 100);
        int maxTextLength = Math.Clamp(ReadInt(args, "maxTextLength", 1600), 120, 4000);
        int verseErrors = 0, verseWarnings = 0;
        var allErrors = new List<(int Repeats, string Text)>();
        foreach (var msg in Log.Messages)
        {
            if (msg.type == LogMessageType.Error)
            {
                verseErrors += Math.Max(1, msg.repeats);
                allErrors.Add((msg.repeats, msg.text ?? string.Empty));
            }
            else if (msg.type == LogMessageType.Warning)
            {
                verseWarnings += Math.Max(1, msg.repeats);
            }
        }

        var recentErrors = new JsonArray();
        foreach (var entry in SelectRecentDiagnosticErrors(allErrors, maxLogLines, maxTextLength))
        {
            recentErrors.Add(new JsonObject
            {
                ["repeats"] = entry.Repeats,
                ["text"] = entry.Text
            });
        }

        var manifest = RimCoopSession.CaptureLocalModManifest();
        long nowMs = Environment.TickCount64;
        var relayMismatches = UniversalActionRelay.AuditRegistrations()
            .Where(static item => !item.Installed)
            .Select(static item => item.Key)
            .ToArray();
        var relayMismatchArr = new JsonArray();
        for (int i = 0; i < Math.Min(relayMismatches.Length, 32); i++)
            relayMismatchArr.Add(relayMismatches[i]);

        var reconciler = SectorIntegrityReconciler.Shared;
        var repairer = TargetedIntegrityRepairer.Shared;
        var replay = ShortDisconnectReplayService.Shared;
        var applier = MirrorSyncRuntime.ClientApplier;
        var compat = MirrorCompatibilityRegistry.GetSessionMetricsSnapshot(isHost: RimCoopSession.IsHost);

        var faultArr = new JsonArray();
        foreach (var row in FeatureFaultRegistry.Shared.Snapshot())
        {
            faultArr.Add(new JsonObject
            {
                ["packageId"] = row.Identity.SourcePackageId,
                ["runtimeType"] = row.Identity.RuntimeTypeName,
                ["capability"] = row.Identity.Capability,
                ["stage"] = row.Identity.OperationStage,
                ["consecutiveFailures"] = row.ConsecutiveFailures,
                ["totalFailures"] = row.TotalFailures,
                ["isolated"] = row.BackoffUntilMs > nowMs || row.ProbeInFlight > 0,
                ["backoffRemainingMs"] = Math.Max(0L, row.BackoffUntilMs - nowMs),
                ["probeInFlight"] = row.ProbeInFlight > 0,
                ["lastReason"] = row.LastReason
            });
        }

        var tracerObj = new JsonObject
        {
            ["enabled"] = ModOperationTracer.Shared.Enabled,
            ["count"] = ModOperationTracer.Shared.Count
        };
        if (ReadBool(args, "includeTraces", false))
        {
            var traceArr = new JsonArray();
            var records = ModOperationTracer.Shared.SnapshotRecords();
            int start = Math.Max(0, records.Count - 24);
            for (int i = start; i < records.Count; i++)
            {
                var r = records[i];
                traceArr.Add(new JsonObject
                {
                    ["traceId"] = r.TraceId,
                    ["sourceMod"] = r.SourceMod,
                    ["controlName"] = r.ControlName,
                    ["targetIdentity"] = r.TargetIdentity,
                    ["lastSuccessfulStage"] = r.LastSuccessfulStage.ToString(),
                    ["outcome"] = r.Outcome.ToString(),
                    ["failureReason"] = r.FailureReason,
                    ["broadcastDeliveredPeers"] = r.BroadcastDeliveredPeers
                });
            }
            tracerObj["recent"] = traceArr;
        }

        var (frameP50Ms, frameP95Ms, frameP99Ms) = FrameHitchMonitor.ComputePercentiles();
        var saveSnap = ThingScribeSerializer.GetScribeSaveTimingSnapshot();
        var hitchArr = new JsonArray();
        foreach (var h in FrameHitchMonitor.GetRecentHitchesSnapshot())
        {
            hitchArr.Add(new JsonObject
            {
                ["tick"] = h.ObservedAtTick,
                ["wallMs"] = h.ObservedAtWallMs,
                ["frameMs"] = h.FrameMs,
                ["pumpMs"] = h.NetworkPumpMs,
                ["scribeSaveMs"] = h.ScribeSaveMs,
                ["scribeLoadMs"] = h.ScribeLoadMs,
                ["agentRpcMs"] = h.AgentRpcMs,
                ["gc0"] = h.GcGen0Delta,
                ["gc1"] = h.GcGen1Delta,
                ["gc2"] = h.GcGen2Delta,
                ["label"] = h.Label
            });
        }
        var slowSavesArr = new JsonArray();
        foreach (var s in FrameHitchMonitor.GetSlowScribeSavesSnapshot())
        {
            slowSavesArr.Add(new JsonObject
            {
                ["label"] = s.Label,
                ["count"] = s.Count,
                ["totalMs"] = Math.Round(s.TotalMs, 3),
                ["maxMs"] = Math.Round(s.MaxMs, 3),
                ["maxChars"] = s.MaxChars,
                ["lastWallMs"] = s.LastWallMs
            });
        }
        var perfPeaksObj = new JsonObject
        {
            ["framesObserved"] = FrameHitchMonitor.FramesObserved,
            ["lastFrameMs"] = Math.Round(FrameHitchMonitor.LastFrameMs, 3),
            ["p50FrameMs"] = Math.Round(frameP50Ms, 3),
            ["p95FrameMs"] = Math.Round(frameP95Ms, 3),
            ["p99FrameMs"] = Math.Round(frameP99Ms, 3),
            ["maxFrameMs"] = Math.Round(FrameHitchMonitor.MaxFrameMs, 3),
            ["hitchesOver33Ms"] = FrameHitchMonitor.HitchesOver33Ms,
            ["hitchesOver50Ms"] = FrameHitchMonitor.HitchesOver50Ms,
            ["hitchesOver100Ms"] = FrameHitchMonitor.HitchesOver100Ms,
            ["hitchesOver250Ms"] = FrameHitchMonitor.HitchesOver250Ms,
            ["hitchesOver500Ms"] = FrameHitchMonitor.HitchesOver500Ms,
            ["hitchesOver1000Ms"] = FrameHitchMonitor.HitchesOver1000Ms,
            ["maxNetworkPumpMs"] = Math.Round(FrameHitchMonitor.MaxNetworkPumpMs, 3),
            ["maxAgentRpcMs"] = Math.Round(FrameHitchMonitor.MaxAgentRpcMs, 3),
            ["maxScribeSaveMs"] = Math.Round(FrameHitchMonitor.MaxScribeSaveMs, 3),
            ["maxScribeSaveChars"] = FrameHitchMonitor.MaxScribeSaveChars,
            ["maxScribeSaveLabel"] = FrameHitchMonitor.MaxScribeSaveLabel,
            ["totalScribeSaveCalls"] = FrameHitchMonitor.TotalScribeSaveCalls,
            ["maxScribeLoadMs"] = Math.Round(FrameHitchMonitor.MaxScribeLoadMs, 3),
            ["maxScribeLoadLabel"] = FrameHitchMonitor.MaxScribeLoadLabel,
            ["totalScribeLoadCalls"] = FrameHitchMonitor.TotalScribeLoadCalls,
            ["totalGcGen0"] = FrameHitchMonitor.TotalGcGen0,
            ["totalGcGen1"] = FrameHitchMonitor.TotalGcGen1,
            ["totalGcGen2"] = FrameHitchMonitor.TotalGcGen2,
            ["managedHeapMb"] = Math.Round(GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0), 2),
            ["scribeSaveTiming"] = new JsonObject
            {
                ["saveCalls"] = saveSnap.SaveCalls,
                ["lastSaveMs"] = Math.Round(saveSnap.LastSaveMs, 3),
                ["maxSaveMs"] = Math.Round(saveSnap.MaxSaveMs, 3),
                ["maxSaveChars"] = saveSnap.MaxSaveChars,
                ["maxSaveLabel"] = saveSnap.MaxSaveLabel,
                ["peakSaveAllocBytes"] = saveSnap.PeakSaveAllocBytes
            },
            ["slowScribeSaves"] = slowSavesArr,
            ["recentHitches"] = hitchArr
        };

        return new JsonObject
        {
            ["ok"] = true,
            ["role"] = RimCoopSession.Role.ToString(),
            ["hostEpoch"] = RimCoopSession.HostEpoch,
            ["clientRttMs"] = RimCoopSession.ClientRttMs,
            ["clientRttPreciseMs"] = Math.Round(RimCoopSession.ClientRttPreciseMs, 3),
            ["clientMainThreadLagMs"] = RimCoopSession.ClientMainThreadLagMs,
            ["simulatedRttMs"] = RimCoopSession.TestSimulatedClientRttMs,
            ["lastNetworkPumpMs"] = Math.Round(RimCoopSession.LastNetworkPumpMs, 3),
            ["perfPeaks"] = perfPeaksObj,
            ["activeModCount"] = manifest.ActiveMods.Count,
            ["fingerprintHex"] = manifest.FingerprintHex,
            ["isMirrorWorld"] = MirrorWorldBootstrap.IsCurrentGameMirror,
            ["isMirrorWorldLoading"] = MirrorWorldBootstrap.IsMirrorWorldLoading,
            ["isMirrorWorldReady"] = MirrorWorldBootstrap.IsMirrorWorldReady,
            ["pendingHostTransfers"] = MirrorWorldBootstrap.PendingHostTransfers,
            ["spectatorRejectedCount"] = PeerPermissionManager.Shared.SpectatorRejectedCount,
            ["conflictRejectedCount"] = PeerPermissionManager.Shared.ConflictRejectedCount,
            ["relay"] = new JsonObject
            {
                ["relayRegistered"] = UniversalActionRelay.RegisteredCount,
                ["relayMismatchCount"] = relayMismatches.Length,
                ["relayMismatches"] = relayMismatchArr,
                ["relayFailedAttempts"] = UniversalActionRelay.FailedInstallAttempts,
                ["isLocalSpectator"] = CoopPresenceManager.IsLocalSpectator
            },
            ["integrity"] = new JsonObject
            {
                ["probesSent"] = reconciler.ProbesSent,
                ["reportsEvaluated"] = reconciler.ReportsEvaluated,
                ["mismatchesDetected"] = reconciler.MismatchesDetected,
                ["skippedInFlightEntities"] = reconciler.SkippedInFlightEntities,
                ["deferredInFlightProbes"] = reconciler.DeferredInFlightProbes,
                ["unpersistedRuntimeFieldsExcluded"] = SectorIntegrityReconciler.UnpersistedRuntimeFieldsExcluded,
                ["lastScanDurationMs"] = Math.Round(reconciler.LastScanDurationMs, 3),
                ["totalProbeWireBytes"] = reconciler.TotalWireBytes,
                ["repairBatchesSent"] = repairer.RepairBatchesSent,
                ["repairOpsApplied"] = repairer.RepairOpsApplied,
                ["repairsConverged"] = repairer.RepairsConverged,
                ["totalRepairBytesSent"] = repairer.TotalRepairBytesSent,
                ["staleOpsSkipped"] = repairer.StaleOpsSkipped,
                ["queueRejections"] = repairer.QueueRejections,
                ["snapshotFallbacksTriggered"] = repairer.SnapshotFallbacksTriggered,
                ["snapshotFallbacksThrottled"] = repairer.SnapshotFallbacksThrottled,
                ["lastFallbackReason"] = repairer.LastFallbackReason,
                ["lastRepairApplyDurationMs"] = Math.Round(repairer.LastRepairApplyDurationMs, 3)
            },
            ["replay"] = new JsonObject
            {
                ["currentHostStateSeq"] = replay.CurrentHostStateSeq,
                ["bufferedJournalFrames"] = replay.BufferedJournalFrames,
                ["bufferedJournalBytes"] = replay.BufferedJournalBytes,
                ["peakBufferedBytes"] = replay.PeakBufferedBytes,
                ["peakBufferedFrames"] = replay.PeakBufferedFrames,
                ["clientLastContiguousStateSeq"] = replay.ClientLastContiguousStateSeq,
                ["hasResumableClientTicket"] = replay.HasResumableClientTicket,
                ["isClientCatchingUp"] = replay.IsClientCatchingUp,
                ["resumeOffersEvaluated"] = replay.ResumeOffersEvaluated,
                ["resumeSucceededCount"] = replay.ResumeSucceededCount,
                ["resumeFallbackCount"] = replay.ResumeFallbackCount,
                ["catchupInPlaceRepairsSent"] = replay.CatchupInPlaceRepairsSent,
                ["lastFallbackReason"] = replay.LastFallbackReason.ToString(),
                ["lastResumeTransferredBytes"] = replay.LastResumeTransferredBytes,
                ["lastResumeDurationMs"] = Math.Round(replay.LastResumeDurationMs, 3),
                ["lastVerificationFailureDetail"] = replay.LastVerificationFailureDetail,
                ["lastPendingOpsUnackedCommands"] = replay.LastPendingOpsUnackedCommands,
                ["lastPendingOpsActiveTrade"] = replay.LastPendingOpsActiveTrade,
                ["lastPendingOpsInterruptedUnresolvedTrade"] = replay.LastPendingOpsInterruptedUnresolvedTrade
            },
            ["task3"] = new JsonObject
            {
                ["enableActionPrediction"] = UI.RimCoopMod.Settings?.EnableActionPrediction ?? true,
                ["enableFeatureFaultIsolation"] = UI.RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true,
                ["activePredictionCount"] = PredictionLedger.Shared.Count,
                ["activeIsolatedFaultCount"] = FeatureFaultRegistry.Shared.ActiveIsolatedCount(nowMs),
                ["totalTrackedFaultCount"] = FeatureFaultRegistry.Shared.Count,
                ["faultEntries"] = faultArr
            },
            ["tracer"] = tracerObj,
            ["modCompat"] = new JsonObject
            {
                ["isClientCompatibilityActive"] = MirrorCompatibilityRegistry.IsClientCompatibilityActive,
                ["missingModCount"] = compat.MissingModCount,
                ["versionMismatchModCount"] = compat.VersionMismatchModCount,
                ["readOnlyEntityCount"] = compat.ReadOnlyEntityCount,
                ["visualPlaceholderCount"] = compat.VisualPlaceholderCount,
                ["sanitizedPrunedItemCount"] = compat.SanitizedPrunedItemCount,
                ["rejectedWriteCount"] = compat.RejectedWriteCount,
                ["catalogRetryCount"] = compat.CatalogRetryCount,
                ["singlePeerRecoveryCount"] = compat.SinglePeerRecoveryCount,
                ["lastRecoveryOutcome"] = compat.LastRecoveryOutcome
            },
            ["clientApplier"] = new JsonObject
            {
                ["lastReceivedStateSeq"] = applier.LastReceivedStateSeq,
                ["lastContiguousAppliedStateSeq"] = applier.LastContiguousAppliedStateSeq,
                ["unresolvedStateSeqCount"] = applier.UnresolvedStateSeqCount,
                ["deferredSuppressedCount"] = applier.DeferredSuppressedCount,
                ["deferredRefreshEntitySeqCount"] = applier.DeferredRefreshEntitySeqCount,
                ["refreshesDeferred"] = applier.RefreshesDeferred,
                ["refreshesDeferredApplied"] = applier.RefreshesDeferredApplied,
                ["refreshesDeferredDiscarded"] = applier.RefreshesDeferredDiscarded,
                ["stagedArrivalsCount"] = applier.StagedArrivalsCount,
                ["pendingWorkReservationsCount"] = applier.PendingWorkReservationsCount,
                ["deferredBindingsWaiting"] = repairer.DeferredBindingsWaiting,
                ["gasGridApplies"] = ClientSyncApplier.GasGridApplies,
                ["lastGasGridScribeMs"] = Math.Round(ClientSyncApplier.LastGasGridScribeMs, 3),
                ["maxGasGridScribeMs"] = Math.Round(ClientSyncApplier.MaxGasGridScribeMs, 3),
                ["lastGasGridMeshMs"] = Math.Round(ClientSyncApplier.LastGasGridMeshMs, 3),
                ["maxGasGridMeshMs"] = Math.Round(ClientSyncApplier.MaxGasGridMeshMs, 3),
                ["lastGasGridDirtyCells"] = ClientSyncApplier.LastGasGridDirtyCells,
                ["referenceBatchesApplied"] = applier.ReferenceBatchesApplied,
                ["lastWorldRefsApplyMs"] = Math.Round(applier.LastWorldRefsApplyMs, 3),
                ["maxWorldRefsApplyMs"] = Math.Round(applier.MaxWorldRefsApplyMs, 3),
                ["lordRefreshesApplied"] = applier.LordRefreshesApplied,
                ["lastLordsApplyMs"] = Math.Round(applier.LastLordsApplyMs, 3),
                ["maxLordsApplyMs"] = Math.Round(applier.MaxLordsApplyMs, 3),
                ["peakSubstateApplyMs"] = Math.Round(applier.PeakSubstateApplyMs, 3),
                ["peakSubstateApplyKind"] = applier.PeakSubstateApplyKind,
                ["scribeTiming"] = new JsonObject
                {
                    ["loadCalls"] = ThingScribeSerializer.GetScribeTimingSnapshot().LoadCalls,
                    ["elementRefreshCalls"] = ThingScribeSerializer.GetScribeTimingSnapshot().ElementRefreshCalls,
                    ["directoryBuildCount"] = ThingScribeSerializer.GetScribeTimingSnapshot().DirectoryBuildCount,
                    ["cacheHitCount"] = ThingScribeSerializer.LiveCrossRefCacheHitCount,
                    ["zeroSkipCount"] = ThingScribeSerializer.LiveCrossRefZeroSkipCount,
                    ["dirSeedP95Ms"] = Math.Round(ThingScribeSerializer.GetScribeTimingSnapshot().DirSeedP95Ms, 3),
                    ["dirSeedMaxMs"] = Math.Round(ThingScribeSerializer.GetScribeTimingSnapshot().DirSeedMaxMs, 3),
                    ["totalP95Ms"] = Math.Round(ThingScribeSerializer.GetScribeTimingSnapshot().TotalP95Ms, 3),
                    ["totalMaxMs"] = Math.Round(ThingScribeSerializer.GetScribeTimingSnapshot().TotalMaxMs, 3),
                    ["peakAllocBytes"] = ThingScribeSerializer.GetScribeTimingSnapshot().PeakAllocBytes
                },
                ["lordTimingLast"] = new JsonObject
                {
                    ["unbindMs"] = Math.Round(ThingScribeSerializer.LastLordRefreshTiming.UnbindMs, 3),
                    ["deserializeMs"] = Math.Round(ThingScribeSerializer.LastLordRefreshTiming.DeserializeMs, 3),
                    ["graphRebuildMs"] = Math.Round(ThingScribeSerializer.LastLordRefreshTiming.GraphRebuildMs, 3),
                    ["rebindMs"] = Math.Round(ThingScribeSerializer.LastLordRefreshTiming.RebindMs, 3),
                    ["totalMs"] = Math.Round(ThingScribeSerializer.LastLordRefreshTiming.TotalMs, 3),
                    ["allocBytes"] = ThingScribeSerializer.LastLordRefreshTiming.AllocBytes,
                    ["totalLords"] = ThingScribeSerializer.LastLordRefreshTiming.TotalLords,
                    ["keptUnchanged"] = ThingScribeSerializer.LastLordRefreshTiming.KeptUnchangedCount,
                    ["changedOrAdded"] = ThingScribeSerializer.LastLordRefreshTiming.ChangedOrAddedCount,
                    ["removed"] = ThingScribeSerializer.LastLordRefreshTiming.RemovedCount,
                    ["usedIncrementalPath"] = ThingScribeSerializer.LastLordRefreshTiming.UsedIncrementalPath
                }
            },
            ["verseErrors"] = verseErrors,
            ["verseWarnings"] = verseWarnings,
            ["recentErrors"] = recentErrors
        };
    }

    internal static Map? ResolveMap(JsonObject? args)
    {
        if (LongEventHandler.AnyEventNowOrWaiting || Current.Game == null)
            return null;

        var maps = Find.Maps;
        if (maps == null || maps.Count == 0)
            return null;

        if (args != null && args.ContainsKey("mapId") && args["mapId"] != null)
        {
            int mapId = ReadInt(args, "mapId", -1);
            if (mapId < 0)
                return null;
            for (int i = 0; i < maps.Count; i++)
            {
                if (maps[i].uniqueID == mapId)
                    return maps[i];
            }
            return null;
        }
        if (Find.CurrentMap != null)
            return Find.CurrentMap;
        if (Find.FactionManager?.OfPlayer != null)
        {
            var home = Find.AnyPlayerHomeMap;
            if (home != null) return home;
        }
        return maps[0];
    }

    internal static void EnsureActiveCurrentMap(Map map)
    {
        if (Current.Game != null && Find.CurrentMap != map && Find.Maps?.Contains(map) == true)
            Current.Game.CurrentMap = map;
    }

    internal static Pawn? FindPawn(Map? map, int thingId)
    {
        if (thingId <= 0) return null;
        if (map != null)
        {
            var t = EntityLookup.FindThingOnMap(map, thingId) as Pawn;
            if (t != null) return t;
            return EntityLookup.FindPawnEverywhere(map.uniqueID, thingId);
        }
        return null;
    }

    public static int ReadEntityId(JsonObject args, string primaryKey, string aliasKey)
    {
        int primary = ReadInt(args, primaryKey, -1);
        return primary > 0 ? primary : ReadInt(args, aliasKey, -1);
    }

    public static int[] ReadEntityIds(JsonObject args, string arrayKey, string primaryKey, string aliasKey)
    {
        var result = new List<int>(4);
        var seen = new HashSet<int>();
        if (args.TryGetPropertyValue(arrayKey, out var arrNode) && arrNode is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item == null) continue;
                int id = -1;
                if (item.AsValue().TryGetValue<int>(out int iv)) id = iv;
                else if (item.AsValue().TryGetValue<long>(out long lv)) id = (int)lv;
                else if (item.AsValue().TryGetValue<string>(out string? s) && int.TryParse(s, out int pv)) id = pv;
                if (id > 0 && seen.Add(id))
                    result.Add(id);
            }
        }
        int single = ReadEntityId(args, primaryKey, aliasKey);
        if (single > 0 && seen.Add(single))
            result.Add(single);
        return result.ToArray();
    }

    internal static int ReadInt(JsonObject args, string key, int fallback)
    {
        if (args.TryGetPropertyValue(key, out var node) && node != null)
        {
            if (node.AsValue().TryGetValue<int>(out int iv)) return iv;
            if (node.AsValue().TryGetValue<long>(out long lv)) return (int)lv;
            if (node.AsValue().TryGetValue<double>(out double dv)) return (int)dv;
            if (node.AsValue().TryGetValue<string>(out string? s) && int.TryParse(s, out int pv)) return pv;
        }
        return fallback;
    }

    internal static float ReadFloat(JsonObject args, string key, float fallback)
    {
        if (args.TryGetPropertyValue(key, out var node) && node != null)
        {
            if (node.AsValue().TryGetValue<float>(out float fv)) return fv;
            if (node.AsValue().TryGetValue<double>(out double dv)) return (float)dv;
            if (node.AsValue().TryGetValue<int>(out int iv)) return iv;
            if (node.AsValue().TryGetValue<long>(out long lv)) return lv;
            if (node.AsValue().TryGetValue<string>(out string? s) &&
                float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float pv))
                return pv;
        }
        return fallback;
    }

    internal static long ReadLong(JsonObject args, string key, long fallback)
    {
        if (args.TryGetPropertyValue(key, out var node) && node != null)
        {
            if (node.AsValue().TryGetValue<long>(out long lv)) return lv;
            if (node.AsValue().TryGetValue<int>(out int iv)) return iv;
            if (node.AsValue().TryGetValue<string>(out string? s) && long.TryParse(s, out long pv)) return pv;
        }
        return fallback;
    }

    internal static bool ReadBool(JsonObject args, string key, bool fallback)
    {
        if (args.TryGetPropertyValue(key, out var node) && node != null)
        {
            if (node.AsValue().TryGetValue<bool>(out bool bv)) return bv;
            if (node.AsValue().TryGetValue<string>(out string? s) && bool.TryParse(s, out bool pv)) return pv;
        }
        return fallback;
    }

    internal static string ReadString(JsonObject args, string key, string fallback = "")
    {
        if (args.TryGetPropertyValue(key, out var node) && node != null && node.AsValue().TryGetValue<string>(out string? s))
            return s ?? fallback;
        return fallback;
    }
}
