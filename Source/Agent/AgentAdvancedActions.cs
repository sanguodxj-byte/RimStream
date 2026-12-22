using System.Reflection;
using System.Text.Json.Nodes;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop.Agent;

/// <summary>
/// High-cohesion gameplay extensions covering combat/ability Targeter confirmation,
/// Letters &amp; Quests, Storage filters &amp; Building ownership/bed modes, Prisoner/Medical/Animal care,
/// and Trade &amp; World Caravan operations across both Host and Mirror Client with zero Harmony patch additions.
/// </summary>
internal static class AgentAdvancedActions
{
    // ==================== 1. Map & World Targeter (select_target) ====================

    public static JsonObject SelectTarget(JsonObject args, AgentPolicy policy)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");

        string action = AgentPerception.ReadString(args, "action", "confirm").ToLowerInvariant();
        if (action == "inspect")
        {
            var state = AgentPerception.CaptureTargetingState();
            state["ok"] = true;
            return state;
        }

        if (!policy.TryAuthorizeAction("target", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        var worldT = Find.World?.UI?.targeter;
        var mapT = Find.MapUI?.targeter;
        bool preferWorld = AgentPerception.ReadBool(args, "world", false) ||
                           (worldT?.IsTargeting == true && mapT?.IsTargeting != true);

        if (action == "cancel")
        {
            bool cancelledMap = false, cancelledWorld = false;
            if (mapT?.IsTargeting == true)
            {
                mapT.StopTargeting();
                cancelledMap = true;
            }
            if (worldT?.IsTargeting == true)
            {
                worldT.StopTargeting();
                cancelledWorld = true;
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "cancel",
                ["cancelledMap"] = cancelledMap,
                ["cancelledWorld"] = cancelledWorld,
                ["targeting"] = AgentPerception.CaptureTargetingState()
            };
        }

        if (action != "confirm")
            return AgentHttpMcpServer.ErrorJson("Unknown target action. Use inspect, confirm, or cancel.");

        if (preferWorld)
        {
            if (worldT == null || !worldT.IsTargeting)
                return AgentHttpMcpServer.ErrorJson("Find.WorldTargeter is not active.");

            int tileId = AgentPerception.ReadInt(args, "tileId", -1);
            int layerId = AgentPerception.ReadInt(args, "layerId", 0);
            int worldObjId = AgentPerception.ReadInt(args, "worldObjectId", -1);

            GlobalTargetInfo gti;
            if (worldObjId > 0)
            {
                var wo = Find.WorldObjects?.AllWorldObjects?.FirstOrDefault(w => w != null && w.ID == worldObjId);
                if (wo == null)
                    return AgentHttpMcpServer.ErrorJson($"WorldObject {worldObjId} not found.");
                gti = new GlobalTargetInfo(wo);
            }
            else if (tileId >= 0)
            {
                gti = new GlobalTargetInfo(new PlanetTile(tileId, layerId));
            }
            else
            {
                return AgentHttpMcpServer.ErrorJson("Specify tileId >= 0 or worldObjectId > 0 for WorldTargeter.");
            }

            if (AgentPerception.WorldTargeterCanSelectTargetField?.GetValue(worldT) is Func<GlobalTargetInfo, bool> canSel && !canSel(gti))
                return AgentHttpMcpServer.ErrorJson("WorldTargeter rejected the selected world target.");

            var wAct = AgentPerception.WorldTargeterActionField?.GetValue(worldT) as Func<GlobalTargetInfo, bool>;
            bool accepted = wAct != null && wAct(gti);
            if (accepted)
                worldT.StopTargeting();

            return new JsonObject
            {
                ["ok"] = accepted,
                ["action"] = "confirm",
                ["world"] = true,
                ["tileId"] = gti.Tile.Valid ? gti.Tile.tileId : -1,
                ["worldObjectId"] = gti.HasWorldObject ? gti.WorldObject.ID : -1,
                ["stillTargeting"] = worldT.IsTargeting
            };
        }

        if (mapT == null || !mapT.IsTargeting)
            return AgentHttpMcpServer.ErrorJson("Find.Targeter is not active.");

        var map = AgentPerception.ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");
        AgentPerception.EnsureActiveCurrentMap(map);

        int casterId = ((AgentPerception.TargeterCasterField?.GetValue(mapT) as Pawn) ?? mapT.targetingSource?.CasterPawn)?.thingIDNumber ?? -1;
        if (casterId > 0 && !policy.TryAuthorizeAction("target", casterId, out string casterDeny))
            return AgentHttpMcpServer.ErrorJson(casterDeny);

        int thingId = AgentPerception.ReadEntityId(args, "thingId", "targetThingId");
        LocalTargetInfo lti;
        if (thingId > 0)
        {
            var thing = EntityLookup.FindThingOnMap(map, thingId);
            if (thing == null || !thing.Spawned)
                return AgentHttpMcpServer.ErrorJson($"Spawned Thing {thingId} not found on map.");
            if (AgentPerception.IsThingFogged(map, thing))
                return AgentHttpMcpServer.ErrorJson($"Thing {thingId} is in an unexplored fogged area.");
            lti = new LocalTargetInfo(thing);
        }
        else
        {
            int x = AgentPerception.ReadInt(args, "x", -1);
            int z = AgentPerception.ReadInt(args, "z", -1);
            var cell = new IntVec3(x, 0, z);
            if (!cell.InBounds(map))
                return AgentHttpMcpServer.ErrorJson($"Cell ({x}, {z}) is out of bounds.");
            if (AgentPerception.IsCellFogged(map, cell))
                return AgentHttpMcpServer.ErrorJson($"Cell ({x}, {z}) is in an unexplored fogged area.");

            var pawn = map.thingGrid?.ThingAt<Pawn>(cell);
            lti = pawn != null ? new LocalTargetInfo(pawn) : new LocalTargetInfo(cell);

            bool isMeleeSrc = mapT.targetingSource is Verb_MeleeAttack ||
                              (mapT.targetingSource is Verb mv ? mv.verbProps?.IsMeleeAttack == true : mapT.targetingSource?.IsMeleeAttack == true);
            if (!lti.HasThing && isMeleeSrc && mapT.targetingSource is { } meleeSrc && map.thingGrid != null)
            {
                var thingsAt = map.thingGrid.ThingsListAt(cell);
                for (int i = 0; i < thingsAt.Count; i++)
                {
                    var cand = thingsAt[i];
                    if (cand == null || cand.Destroyed || !cand.Spawned || cand == meleeSrc.Caster) continue;
                    var candLti = new LocalTargetInfo(cand);
                    if (meleeSrc.ValidateTarget(candLti))
                    {
                        lti = candLti;
                        break;
                    }
                }
            }
        }

        bool requireMeleeThing = mapT.targetingSource is Verb_MeleeAttack ||
                                 (mapT.targetingSource is Verb mv2 ? mv2.verbProps?.IsMeleeAttack == true : mapT.targetingSource?.IsMeleeAttack == true);
        if (requireMeleeThing && !lti.HasThing)
            return AgentHttpMcpServer.ErrorJson("Melee targeting requires a valid Thing at the target cell.");

        var tp = AgentPerception.TargeterParamsField?.GetValue(mapT) as TargetingParameters;
        var validator = AgentPerception.TargeterValidatorField?.GetValue(mapT) as Func<LocalTargetInfo, bool>;
        lti = ResolveLocationTargetFallback(
            lti,
            requireMeleeThing,
            cand => tp == null || tp.CanTarget(cand.ToTargetInfo(map)),
            cand => validator == null || validator(cand),
            cand => mapT.targetingSource == null || mapT.targetingSource.ValidateTarget(cand));

        if (tp != null && !tp.CanTarget(lti.ToTargetInfo(map)))
            return AgentHttpMcpServer.ErrorJson("TargetingParameters rejected the target.");

        if (validator != null && !validator(lti))
            return AgentHttpMcpServer.ErrorJson("Target validator rejected the target.");

        if (mapT.targetingSource != null && !mapT.targetingSource.ValidateTarget(lti))
            return AgentHttpMcpServer.ErrorJson("ITargetingSource.ValidateTarget rejected the target.");

        CoopPresenceManager.SetVirtualCursorMap(
            map.uniqueID,
            lti.HasThing ? lti.Thing.DrawPos.x : lti.Cell.x + 0.5f,
            lti.HasThing ? lti.Thing.DrawPos.z : lti.Cell.z + 0.5f,
            durationMs: 160,
            isLeftDown: true,
            label: lti.HasThing ? lti.Thing.LabelShortCap : "Target");

        // Mirror Client pending Command_VerbTarget / Command_Target relay:
        if (UniversalIntentPatches.TryConfirmPendingTargetedGizmoFromAgent(lti))
        {
            mapT.StopTargeting();
        }
        else if (mapT.targetingSource != null)
        {
            var prevSrc = mapT.targetingSource;
            var prevAct = AgentPerception.TargeterActionField?.GetValue(mapT);
            prevSrc.OrderForceTarget(lti);
            // Preserve active Targeter if OrderForceTarget chained into a 2nd target step (e.g. Skip DestinationSelector).
            if (ReferenceEquals(mapT.targetingSource, prevSrc) &&
                ReferenceEquals(AgentPerception.TargeterActionField?.GetValue(mapT), prevAct))
            {
                mapT.StopTargeting();
            }
        }
        else if (AgentPerception.TargeterActionField?.GetValue(mapT) is Action<LocalTargetInfo> act)
        {
            mapT.StopTargeting();
            act(lti);
        }
        else
        {
            return AgentHttpMcpServer.ErrorJson("Targeter has neither targetingSource nor action delegate.");
        }

        if (casterId > 0 && EntityLookup.FindThingOnMap(map, casterId) is Thing casterThing)
            AgentGameplayActions.NotifyHostThingMutated(casterThing, map);

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "confirm",
            ["world"] = false,
            ["x"] = lti.Cell.x,
            ["z"] = lti.Cell.z,
            ["thingId"] = lti.HasThing ? lti.Thing.thingIDNumber : -1,
            ["stillTargeting"] = mapT.IsTargeting,
            ["worldTargeting"] = worldT?.IsTargeting == true,
            ["relayed"] = MirrorWorldBootstrap.IsCurrentGameMirror
        };
    }

    /// <summary>
    /// Ground-targeted AoE abilities/spells (e.g. Fireball, Meteor, mortars, jump packs) declare
    /// canTargetLocations=true and canTargetPawns=false. When an agent confirms either a targetThingId
    /// or a cell currently occupied by a pawn, fall back from the Thing target to its cell coordinate
    /// whenever the targeter rejects the Thing but accepts the cell—matching vanilla mouse-cell targeting.
    /// </summary>
    internal static LocalTargetInfo ResolveLocationTargetFallback(
        LocalTargetInfo candidate,
        bool requireMeleeThing,
        Func<LocalTargetInfo, bool> acceptsParams,
        Func<LocalTargetInfo, bool> acceptsValidator,
        Func<LocalTargetInfo, bool> acceptsSource)
    {
        if (!candidate.HasThing || requireMeleeThing)
            return candidate;
        if (acceptsParams(candidate) && acceptsValidator(candidate) && acceptsSource(candidate))
            return candidate;
        var cellTarget = new LocalTargetInfo(candidate.Cell);
        if (acceptsParams(cellTarget) && acceptsValidator(cellTarget) && acceptsSource(cellTarget))
            return cellTarget;
        return candidate;
    }

    // ==================== 2. Quests & Letters (quests_and_letters) ====================

    public static JsonObject QuestsAndLetters(JsonObject args, AgentPolicy policy)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");

        string action = AgentPerception.ReadString(args, "action", "list_letters").ToLowerInvariant();
        bool isReadOnly = action is "list_letters" or "list_quests";
        if (!isReadOnly && !policy.TryAuthorizeAction("quest", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        switch (action)
        {
            case "list_letters":
            {
                var arr = new JsonArray();
                var letters = Find.LetterStack?.LettersListForReading;
                if (letters != null)
                {
                    for (int i = 0; i < letters.Count; i++)
                    {
                        var l = letters[i];
                        if (l == null) continue;
                        string text = string.Empty;
                        if (l is ChoiceLetter cl)
                            text = cl.Text.Resolve().ToString().StripTags().Trim();
                        if (text.Length > 320) text = text[..320];

                        arr.Add(new JsonObject
                        {
                            ["letterId"] = l.ID,
                            ["defName"] = l.def?.defName ?? string.Empty,
                            ["label"] = l.Label.ToString(),
                            ["isChoiceLetter"] = l is ChoiceLetter,
                            ["questId"] = l is ChoiceLetter qcl && qcl.quest != null ? qcl.quest.id : -1,
                            ["textPreview"] = text
                        });
                    }
                }
                return new JsonObject { ["ok"] = true, ["letters"] = arr };
            }

            case "open_letter":
            {
                int letterId = AgentPerception.ReadInt(args, "letterId", -1);
                var letter = Find.LetterStack?.LettersListForReading?.FirstOrDefault(l => l != null && l.ID == letterId);
                if (letter == null)
                    return AgentHttpMcpServer.ErrorJson($"Letter {letterId} not found in LetterStack.");
                letter.OpenLetter();
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "open_letter",
                    ["letterId"] = letter.ID,
                    ["label"] = letter.Label.ToString(),
                    ["openPopups"] = AgentPerception.CaptureDialogs(blockingOnly: false)
                };
            }

            case "dismiss_letter":
            {
                int letterId = AgentPerception.ReadInt(args, "letterId", -1);
                var letter = Find.LetterStack?.LettersListForReading?.FirstOrDefault(l => l != null && l.ID == letterId);
                if (letter == null)
                    return AgentHttpMcpServer.ErrorJson($"Letter {letterId} not found in LetterStack.");
                Find.LetterStack!.RemoveLetter(letter);
                return new JsonObject { ["ok"] = true, ["action"] = "dismiss_letter", ["letterId"] = letterId };
            }

            case "list_quests":
            {
                string stateFilter = AgentPerception.ReadString(args, "state", "active").ToLowerInvariant();
                var arr = new JsonArray();
                var quests = Find.QuestManager?.QuestsListForReading;
                if (quests != null)
                {
                    int limit = Math.Clamp(AgentPerception.ReadInt(args, "limit", 30), 1, 100);
                    for (int i = quests.Count - 1; i >= 0 && arr.Count < limit; i--)
                    {
                        var q = quests[i];
                        if (q == null || q.hidden) continue;
                        if (stateFilter == "available" && q.State != QuestState.NotYetAccepted) continue;
                        if (stateFilter == "active" && q.State is not (QuestState.NotYetAccepted or QuestState.Ongoing)) continue;

                        var choicesArr = new JsonArray();
                        var parts = q.PartsListForReading;
                        if (parts != null)
                        {
                            for (int pi = 0; pi < parts.Count; pi++)
                            {
                                if (parts[pi] is not QuestPart_Choice qp || qp.choices == null) continue;
                                for (int ci = 0; ci < qp.choices.Count; ci++)
                                {
                                    var ch = qp.choices[ci];
                                    var rewardsArr = new JsonArray();
                                    if (ch?.rewards != null)
                                    {
                                        for (int ri = 0; ri < ch.rewards.Count; ri++)
                                        {
                                            var rw = ch.rewards[ri];
                                            if (rw != null)
                                                rewardsArr.Add($"{rw.GetType().Name} (~{Math.Round(rw.TotalMarketValue, 0)})");
                                        }
                                    }
                                    choicesArr.Add(new JsonObject
                                    {
                                        ["choiceIndex"] = ci,
                                        ["rewards"] = rewardsArr
                                    });
                                }
                            }
                        }

                        string desc = q.description.Resolve().ToString().StripTags().Replace('\r', ' ').Replace('\n', ' ').Trim();
                        if (desc.Length > 280) desc = desc[..280];

                        arr.Add(new JsonObject
                        {
                            ["questId"] = q.id,
                            ["name"] = q.name?.StripTags() ?? string.Empty,
                            ["state"] = q.State.ToString(),
                            ["ticksUntilExpiry"] = q.TicksUntilExpiry,
                            ["accepterRequired"] = q.RequiresAccepter,
                            ["choices"] = choicesArr,
                            ["descriptionPreview"] = desc
                        });
                    }
                }
                return new JsonObject { ["ok"] = true, ["quests"] = arr };
            }

            case "accept_quest":
            {
                int questId = AgentPerception.ReadInt(args, "questId", -1);
                var quest = Find.QuestManager?.QuestsListForReading?.FirstOrDefault(q => q != null && q.id == questId);
                if (quest == null)
                    return AgentHttpMcpServer.ErrorJson($"Quest {questId} not found.");
                if (quest.State != QuestState.NotYetAccepted)
                    return AgentHttpMcpServer.ErrorJson($"Quest '{quest.name}' is in state {quest.State}, not NotYetAccepted.");

                int choiceIndex = AgentPerception.ReadInt(args, "choiceIndex", 0);
                var parts = quest.PartsListForReading;
                if (parts != null)
                {
                    for (int i = 0; i < parts.Count; i++)
                    {
                        if (parts[i] is not QuestPart_Choice qp || qp.choiceUsed || qp.choices == null || qp.choices.Count == 0)
                            continue;
                        int idx = Math.Clamp(choiceIndex, 0, qp.choices.Count - 1);
                        qp.Choose(qp.choices[idx]);
                    }
                }

                Pawn? accepter = null;
                int accepterId = AgentPerception.ReadEntityId(args, "accepterPawnId", "pawnId");
                var map = AgentPerception.ResolveMap(args);
                if (accepterId > 0)
                    accepter = AgentPerception.FindPawn(map, accepterId);
                if (quest.RequiresAccepter && accepter == null)
                    accepter = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
                if (quest.RequiresAccepter && accepter == null)
                    return AgentHttpMcpServer.ErrorJson("Quest requires an accepter colonist; specify accepterPawnId.");

                quest.Accept(accepter);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "accept_quest",
                    ["questId"] = quest.id,
                    ["name"] = quest.name?.StripTags() ?? string.Empty,
                    ["choiceIndex"] = choiceIndex,
                    ["accepterPawnId"] = accepter?.thingIDNumber ?? -1,
                    ["relayed"] = MirrorWorldBootstrap.IsCurrentGameMirror
                };
            }

            case "dismiss_quest":
            {
                int questId = AgentPerception.ReadInt(args, "questId", -1);
                var quest = Find.QuestManager?.QuestsListForReading?.FirstOrDefault(q => q != null && q.id == questId);
                if (quest == null)
                    return AgentHttpMcpServer.ErrorJson($"Quest {questId} not found.");
                WorldEventSync.DismissQuestSynced(quest, dismissed: true);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "dismiss_quest",
                    ["questId"] = questId,
                    ["relayed"] = MirrorWorldBootstrap.IsCurrentGameMirror
                };
            }

            default:
                return AgentHttpMcpServer.ErrorJson("Unknown quests_and_letters action. Use list_letters, open_letter, dismiss_letter, list_quests, accept_quest, or dismiss_quest.");
        }
    }

    // ==================== 3. Storage Filters & Building Ownership / Bed Modes (manage_storage_and_building) ====================

    public static JsonObject ManageStorageAndBuilding(JsonObject args, AgentPolicy policy)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");
        var map = AgentPerception.ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");

        string action = AgentPerception.ReadString(args, "action", "inspect").ToLowerInvariant();
        if (action != "inspect" && !policy.TryAuthorizeAction("storage", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        int zoneId = AgentPerception.ReadInt(args, "zoneId", -1);
        int thingId = AgentPerception.ReadInt(args, "thingId", -1);

        Zone? targetZone = zoneId >= 0 ? map.zoneManager?.AllZones?.FirstOrDefault(z => z != null && z.ID == zoneId) : null;
        Thing? targetThing = thingId > 0 ? EntityLookup.FindThingOnMap(map, thingId) : null;
        if (targetThing != null && AgentPerception.IsThingFogged(map, targetThing))
            return AgentHttpMcpServer.ErrorJson($"Building {thingId} is in a fogged area.");

        IStoreSettingsParent? storeParent = (targetZone as IStoreSettingsParent) ?? (targetThing as IStoreSettingsParent);
        CompAssignableToPawn? assignable = (targetThing as ThingWithComps)?.GetComp<CompAssignableToPawn>();
        Building_Bed? bed = targetThing as Building_Bed;

        if (targetZone == null && targetThing == null)
            return AgentHttpMcpServer.ErrorJson("Target zoneId or thingId not found on map.");

        if (action == "inspect")
        {
            var res = new JsonObject
            {
                ["ok"] = true,
                ["zoneId"] = targetZone?.ID ?? -1,
                ["thingId"] = targetThing?.thingIDNumber ?? -1,
                ["label"] = targetZone?.label ?? targetThing?.LabelCap.ToString() ?? string.Empty
            };
            if (storeParent?.GetStoreSettings() is { } ss)
            {
                res["storagePriority"] = ss.Priority.ToString();
                res["allowedDefsCount"] = ss.filter?.AllowedDefCount ?? 0;
                res["hpRange"] = ss.filter != null ? new JsonArray(Math.Round(ss.filter.AllowedHitPointsPercents.min, 2), Math.Round(ss.filter.AllowedHitPointsPercents.max, 2)) : null;
                res["qualityRange"] = ss.filter != null ? new JsonArray(ss.filter.AllowedQualityLevels.min.ToString(), ss.filter.AllowedQualityLevels.max.ToString()) : null;
            }
            if (assignable != null)
            {
                var owners = new JsonArray();
                foreach (var p in assignable.AssignedPawnsForReading)
                    owners.Add(new JsonObject { ["pawnId"] = p.thingIDNumber, ["name"] = p.LabelShortCap });
                res["maxAssignedPawns"] = assignable.MaxAssignedPawnsCount;
                res["assignedPawns"] = owners;
            }
            if (bed != null)
            {
                res["forPrisoners"] = bed.ForPrisoners;
                res["forOwnerType"] = bed.ForOwnerType.ToString();
                res["medical"] = bed.Medical;
            }
            return res;
        }

        if (action is "assign_owner" or "unassign_owner")
        {
            if (assignable == null)
                return AgentHttpMcpServer.ErrorJson("Target building has no CompAssignableToPawn.");
            int pawnId = AgentPerception.ReadInt(args, "pawnId", -1);
            var pawn = AgentPerception.FindPawn(map, pawnId);
            if (pawn == null)
                return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} not found.");
            if (action == "assign_owner")
            {
                if (!assignable.IdeoligionForbids(pawn))
                    assignable.TryAssignPawn(pawn);
                else
                    return AgentHttpMcpServer.ErrorJson($"Ideoligion forbids assigning pawn {pawnId} to this building.");
            }
            else
            {
                assignable.TryUnassignPawn(pawn);
            }
            if (targetThing != null)
                AgentGameplayActions.NotifyHostThingMutated(targetThing, map);
            return new JsonObject { ["ok"] = true, ["action"] = action, ["thingId"] = thingId, ["pawnId"] = pawnId };
        }

        if (action == "set_bed_mode")
        {
            if (bed == null)
                return AgentHttpMcpServer.ErrorJson("Target thing is not a Building_Bed.");
            AgentPerception.EnsureActiveCurrentMap(map);
            var (cmds, _) = AgentGameplayActions.CollectVisibleGizmos(bed, isWorldObject: false, selectTemporarily: false);

            if (TryResolveDesiredBedOwnerType(args, out BedOwnerType desiredOwnerType))
            {
                if (bed.ForOwnerType != desiredOwnerType)
                {
                    bed.ForOwnerType = desiredOwnerType;
                }
            }
            if (args.ContainsKey("medical"))
            {
                bool wantMedical = AgentPerception.ReadBool(args, "medical", false);
                if (bed.Medical != wantMedical)
                {
                    var toggle = cmds.OfType<Command_Toggle>().FirstOrDefault(c =>
                        (c.defaultLabel?.Contains("Medical", StringComparison.OrdinalIgnoreCase) == true) ||
                        (c.Label?.Contains("医疗", StringComparison.OrdinalIgnoreCase) == true) ||
                        (c.Label?.Contains("Medical", StringComparison.OrdinalIgnoreCase) == true));
                    if (toggle != null && !toggle.Disabled)
                    {
                        Find.Selector?.ClearSelection();
                        Find.Selector?.Select(bed, playSound: false, forceDesignatorDeselect: false);
                        using (new AgentGameplayActions.MirrorWorldViewScope(wantWorldView: false))
                        {
                            toggle.ProcessInput(new Event { type = EventType.MouseDown, button = 0 });
                        }
                    }
                    else if (!MirrorWorldBootstrap.IsCurrentGameMirror)
                    {
                        bed.Medical = wantMedical;
                    }
                }
            }
            AgentGameplayActions.NotifyHostThingMutated(bed, map);
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "set_bed_mode",
                ["thingId"] = bed.thingIDNumber,
                ["forPrisoners"] = bed.ForPrisoners,
                ["forOwnerType"] = bed.ForOwnerType.ToString(),
                ["medical"] = bed.Medical
            };
        }

        if (storeParent == null)
            return AgentHttpMcpServer.ErrorJson("Target has no IStoreSettingsParent (StorageSettings).");

        var settings = storeParent.GetStoreSettings();
        var parentFilter = storeParent.GetParentStoreSettings()?.filter;
        var filter = settings.filter;

        switch (action)
        {
            case "set_priority":
            {
                string prioStr = AgentPerception.ReadString(args, "priority", "Normal").Trim();
                if (!Enum.TryParse<StoragePriority>(prioStr, ignoreCase: true, out var prio))
                    return AgentHttpMcpServer.ErrorJson($"Invalid StoragePriority '{prioStr}'. Use Low, Normal, Preferred, Important, or Critical.");
                settings.Priority = prio;
                break;
            }
            case "allow_all":
                filter.SetAllowAll(parentFilter);
                break;
            case "disallow_all":
                filter.SetDisallowAll();
                break;
            case "set_category":
            {
                string catName = AgentPerception.ReadString(args, "categoryDefName").Trim();
                var cat = DefDatabase<ThingCategoryDef>.GetNamedSilentFail(catName);
                if (cat == null)
                    return AgentHttpMcpServer.ErrorJson($"Unknown ThingCategoryDef '{catName}'.");
                bool allow = AgentPerception.ReadBool(args, "allow", true);
                filter.SetAllow(cat, allow);
                break;
            }
            case "set_def":
            {
                string defName = AgentPerception.ReadString(args, "thingDefName").Trim();
                var td = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                if (td == null)
                    return AgentHttpMcpServer.ErrorJson($"Unknown ThingDef '{defName}'.");
                bool allow = AgentPerception.ReadBool(args, "allow", true);
                filter.SetAllow(td, allow);
                break;
            }
            case "set_special":
            {
                string sfName = AgentPerception.ReadString(args, "specialFilterDefName").Trim();
                var sf = DefDatabase<SpecialThingFilterDef>.GetNamedSilentFail(sfName);
                if (sf == null)
                    return AgentHttpMcpServer.ErrorJson($"Unknown SpecialThingFilterDef '{sfName}'.");
                bool allow = AgentPerception.ReadBool(args, "allow", true);
                filter.SetAllow(sf, allow);
                break;
            }
            case "set_hp_range":
            {
                float minHp = Mathf.Clamp01(AgentPerception.ReadFloat(args, "minHp", 0f));
                float maxHp = Mathf.Clamp01(AgentPerception.ReadFloat(args, "maxHp", 1f));
                filter.AllowedHitPointsPercents = new FloatRange(Math.Min(minHp, maxHp), Math.Max(minHp, maxHp));
                break;
            }
            case "set_quality_range":
            {
                string minQStr = AgentPerception.ReadString(args, "minQuality", "Awful");
                string maxQStr = AgentPerception.ReadString(args, "maxQuality", "Legendary");
                if (!Enum.TryParse<QualityCategory>(minQStr, ignoreCase: true, out var minQ) ||
                    !Enum.TryParse<QualityCategory>(maxQStr, ignoreCase: true, out var maxQ))
                    return AgentHttpMcpServer.ErrorJson("Invalid QualityCategory. Use Awful, Poor, Normal, Good, Excellent, Masterwork, or Legendary.");
                filter.AllowedQualityLevels = new QualityRange((QualityCategory)Math.Min((int)minQ, (int)maxQ), (QualityCategory)Math.Max((int)minQ, (int)maxQ));
                break;
            }
            default:
                return AgentHttpMcpServer.ErrorJson("Unknown storage/building action.");
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = action,
            ["zoneId"] = targetZone?.ID ?? -1,
            ["thingId"] = targetThing?.thingIDNumber ?? -1,
            ["priority"] = settings.Priority.ToString(),
            ["allowedDefsCount"] = filter.AllowedDefCount
        };
    }

    internal static bool TryResolveDesiredBedOwnerType(JsonObject args, out BedOwnerType ownerType)
    {
        if (args.ContainsKey("forOwnerType"))
        {
            string raw = AgentPerception.ReadString(args, "forOwnerType").Trim();
            if (Enum.TryParse<BedOwnerType>(raw, ignoreCase: true, out ownerType))
                return true;
        }
        if (args.ContainsKey("forPrisoners"))
        {
            ownerType = AgentPerception.ReadBool(args, "forPrisoners", false)
                ? BedOwnerType.Prisoner
                : BedOwnerType.Colonist;
            return true;
        }
        ownerType = BedOwnerType.Colonist;
        return false;
    }

    // ==================== 4. Prisoner, Medical Surgery & Animal Care (manage_pawn_care) ====================

    public static JsonObject ManagePawnCare(JsonObject args, AgentPolicy policy)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");
        var map = AgentPerception.ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");

        string action = AgentPerception.ReadString(args, "action", "inspect").ToLowerInvariant();
        int pawnId = AgentPerception.ReadEntityId(args, "pawnId", "thingId");
        var pawn = AgentPerception.FindPawn(map, pawnId);
        if (pawn == null)
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} not found.");
        if (pawn.Faction != Faction.OfPlayer && !pawn.IsPrisonerOfColony && AgentPerception.IsThingFogged(map, pawn))
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} is in a fogged area.");

        bool isReadOnly = action is "inspect" or "list_surgeries";
        int? policyPawn = pawn.Faction == Faction.OfPlayer ? pawn.thingIDNumber : null;
        if (!isReadOnly && !policy.TryAuthorizeAction("care", policyPawn, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        switch (action)
        {
            case "inspect":
                return AgentPerception.GetPawnDetail(args, policy);

            case "set_prisoner_mode":
            {
                if (!pawn.IsPrisonerOfColony && !pawn.IsSlaveOfColony)
                    return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} is neither a prisoner nor a slave of the colony.");
                if (pawn.guest == null)
                    return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} has no GuestTracker.");

                string modeName = AgentPerception.ReadString(args, "interactionMode").Trim();
                var modeDef = DefDatabase<PrisonerInteractionModeDef>.GetNamedSilentFail(modeName);
                if (modeDef == null)
                {
                    var validNames = string.Join(", ", DefDatabase<PrisonerInteractionModeDef>.AllDefsListForReading.Select(static d => d.defName));
                    return AgentHttpMcpServer.ErrorJson($"Unknown PrisonerInteractionModeDef '{modeName}'. Valid: {validNames}");
                }

                if (modeDef.isNonExclusiveInteraction)
                    pawn.guest.ToggleNonExclusiveInteraction(modeDef, AgentPerception.ReadBool(args, "enabled", true));
                else
                    pawn.guest.SetExclusiveInteraction(modeDef);

                AgentGameplayActions.NotifyHostThingMutated(pawn, map);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "set_prisoner_mode",
                    ["pawnId"] = pawnId,
                    ["interactionMode"] = pawn.guest.ExclusiveInteractionMode?.defName ?? modeDef.defName
                };
            }

            case "set_medical_care":
            {
                if (pawn.playerSettings == null)
                    return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} has no Pawn_PlayerSettings.");

                if (args.ContainsKey("medCare"))
                {
                    string careStr = AgentPerception.ReadString(args, "medCare").Trim();
                    if (!Enum.TryParse<MedicalCareCategory>(careStr, ignoreCase: true, out var care))
                        return AgentHttpMcpServer.ErrorJson("Invalid MedicalCareCategory. Use NoCare, NoMeds, HerbalOrWorse, NormalOrWorse, or Best.");
                    ColonyStateSync.TrySetPawnMedicalCare(pawn, care);
                }
                if (args.ContainsKey("selfTend") && pawn.IsColonist)
                {
                    bool selfTend = AgentPerception.ReadBool(args, "selfTend", false);
                    ColonyStateSync.TrySetPawnSelfTend(pawn, selfTend);
                }
                if (args.ContainsKey("hostilityResponse"))
                {
                    string respStr = AgentPerception.ReadString(args, "hostilityResponse").Trim();
                    if (!Enum.TryParse<HostilityResponseMode>(respStr, ignoreCase: true, out var resp))
                        return AgentHttpMcpServer.ErrorJson("Invalid HostilityResponseMode. Use Ignore, Attack, or Flee.");
                    if (resp == HostilityResponseMode.Attack && pawn.WorkTagIsDisabled(WorkTags.Violent))
                        return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} is incapable of violence and cannot use Attack hostilityResponse.");
                    ColonyStateSync.TrySetPawnHostilityResponse(pawn, resp);
                }

                AgentGameplayActions.NotifyHostThingMutated(pawn, map);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "set_medical_care",
                    ["pawnId"] = pawnId,
                    ["medCare"] = pawn.playerSettings.medCare.ToString(),
                    ["selfTend"] = pawn.playerSettings.selfTend,
                    ["hostilityResponse"] = pawn.playerSettings.hostilityResponse.ToString()
                };
            }

            case "list_surgeries":
            {
                var curArr = new JsonArray();
                if (pawn.BillStack?.Bills != null)
                {
                    for (int i = 0; i < pawn.BillStack.Bills.Count; i++)
                    {
                        var b = pawn.BillStack.Bills[i];
                        curArr.Add(new JsonObject
                        {
                            ["index"] = i,
                            ["recipe"] = b.recipe?.defName ?? string.Empty,
                            ["label"] = b.LabelCap,
                            ["part"] = (b as Bill_Medical)?.Part?.Label ?? string.Empty,
                            ["suspended"] = b.suspended
                        });
                    }
                }

                var availArr = new JsonArray();
                var recipes = pawn.def.AllRecipes;
                if (recipes != null)
                {
                    for (int i = 0; i < recipes.Count && availArr.Count < 50; i++)
                    {
                        var r = recipes[i];
                        if (r == null || !r.AvailableNow || !r.AvailableOnNow(pawn)) continue;
                        availArr.Add(new JsonObject
                        {
                            ["defName"] = r.defName,
                            ["label"] = r.LabelCap.ToString(),
                            ["targetsBodyPart"] = r.targetsBodyPart
                        });
                    }
                }
                return new JsonObject { ["ok"] = true, ["pawnId"] = pawnId, ["surgeries"] = curArr, ["availableRecipes"] = availArr };
            }

            case "add_surgery":
            {
                if (pawn.BillStack == null)
                    return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} has no BillStack.");
                string recName = AgentPerception.ReadString(args, "recipeDefName").Trim();
                var recipe = DefDatabase<RecipeDef>.GetNamedSilentFail(recName);
                if (recipe == null || !recipe.AvailableNow)
                    return AgentHttpMcpServer.ErrorJson($"Available surgery RecipeDef '{recName}' not found.");

                BodyPartRecord? part = null;
                if (recipe.targetsBodyPart)
                {
                    string partQuery = AgentPerception.ReadString(args, "bodyPart").Trim();
                    var parts = recipe.Worker.GetPartsToApplyOn(pawn, recipe).ToList();
                    if (parts.Count == 0)
                        return AgentHttpMcpServer.ErrorJson($"No valid body part on pawn {pawnId} for recipe '{recipe.defName}'.");
                    if (!string.IsNullOrEmpty(partQuery))
                    {
                        part = parts.FirstOrDefault(p =>
                            string.Equals(p.def?.defName, partQuery, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(p.Label, partQuery, StringComparison.OrdinalIgnoreCase) ||
                            p.Label.Contains(partQuery, StringComparison.OrdinalIgnoreCase));
                        if (part == null)
                            return AgentHttpMcpServer.ErrorJson($"Body part '{partQuery}' not valid for '{recipe.defName}'. Valid parts: {string.Join(", ", parts.Select(static p => p.Label))}");
                    }
                    else
                    {
                        part = parts[0];
                    }
                }

                var bill = new Bill_Medical(recipe, null);
                pawn.BillStack.AddBill(bill);
                if (part != null)
                    bill.Part = part;
                ColonyStateSync.NotifyBillStackMutated(pawn.BillStack);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "add_surgery",
                    ["pawnId"] = pawnId,
                    ["recipe"] = recipe.defName,
                    ["part"] = part?.Label ?? string.Empty,
                    ["billCount"] = pawn.BillStack.Count
                };
            }

            case "remove_surgery":
            {
                if (pawn.BillStack == null)
                    return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} has no BillStack.");
                int idx = AgentPerception.ReadInt(args, "billIndex", -1);
                if (idx < 0 || idx >= pawn.BillStack.Count)
                    return AgentHttpMcpServer.ErrorJson("Invalid billIndex.");
                pawn.BillStack.Delete(pawn.BillStack.Bills[idx]);
                ColonyStateSync.NotifyBillStackMutated(pawn.BillStack);
                return new JsonObject { ["ok"] = true, ["action"] = "remove_surgery", ["pawnId"] = pawnId, ["billCount"] = pawn.BillStack.Count };
            }

            case "suspend_surgery":
            {
                if (pawn.BillStack == null)
                    return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} has no BillStack.");
                int idx = AgentPerception.ReadInt(args, "billIndex", -1);
                if (idx < 0 || idx >= pawn.BillStack.Count)
                    return AgentHttpMcpServer.ErrorJson("Invalid billIndex.");
                bool susp = AgentPerception.ReadBool(args, "suspended", true);
                pawn.BillStack.Bills[idx].suspended = susp;
                ColonyStateSync.NotifyBillStackMutated(pawn.BillStack);
                return new JsonObject { ["ok"] = true, ["action"] = "suspend_surgery", ["pawnId"] = pawnId, ["billIndex"] = idx, ["suspended"] = susp };
            }

            case "set_animal":
            {
                if (pawn.Faction != Faction.OfPlayer || pawn.RaceProps?.Animal != true)
                    return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} is not a tamed colony animal.");

                if (args.ContainsKey("masterPawnId") && pawn.playerSettings != null)
                {
                    int masterId = AgentPerception.ReadInt(args, "masterPawnId", -1);
                    pawn.playerSettings.Master = masterId <= 0 ? null : AgentPerception.FindPawn(map, masterId);
                }
                if (args.ContainsKey("followDrafted") && pawn.playerSettings != null)
                {
                    bool val = AgentPerception.ReadBool(args, "followDrafted", true);
                    if (!TryInvokePawnCheckboxColumn("FollowDrafted", pawn, val) && !MirrorWorldBootstrap.IsCurrentGameMirror)
                        pawn.playerSettings.followDrafted = val;
                }
                if (args.ContainsKey("followFieldwork") && pawn.playerSettings != null)
                {
                    bool val = AgentPerception.ReadBool(args, "followFieldwork", true);
                    if (!TryInvokePawnCheckboxColumn("FollowFieldwork", pawn, val) && !MirrorWorldBootstrap.IsCurrentGameMirror)
                        pawn.playerSettings.followFieldwork = val;
                }

                string trainName = AgentPerception.ReadString(args, "trainableDefName").Trim();
                if (!string.IsNullOrEmpty(trainName) && pawn.training != null)
                {
                    var td = DefDatabase<TrainableDef>.GetNamedSilentFail(trainName);
                    if (td == null)
                        return AgentHttpMcpServer.ErrorJson($"Unknown TrainableDef '{trainName}'.");
                    pawn.training.SetWantedRecursive(td, AgentPerception.ReadBool(args, "wanted", true));
                }

                AgentGameplayActions.NotifyHostThingMutated(pawn, map);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "set_animal",
                    ["pawnId"] = pawnId,
                    ["masterPawnId"] = pawn.playerSettings?.Master?.thingIDNumber ?? -1,
                    ["followDrafted"] = pawn.playerSettings?.followDrafted == true,
                    ["followFieldwork"] = pawn.playerSettings?.followFieldwork == true
                };
            }

            default:
                return AgentHttpMcpServer.ErrorJson("Unknown manage_pawn_care action. Use inspect, set_prisoner_mode, set_medical_care, list_surgeries, add_surgery, remove_surgery, suspend_surgery, or set_animal.");
        }
    }

    // ==================== 5. World Caravans & Trade Sessions (world_and_trade) ====================

    public static JsonObject WorldAndTrade(JsonObject args, AgentPolicy policy)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");

        string action = AgentPerception.ReadString(args, "action", "world_summary").ToLowerInvariant();
        bool isTrade = action.StartsWith("trade_", StringComparison.Ordinal) || action == "hail_trader";
        bool isReadOnly = action is "world_summary" or "inspect_tile" or "trade_inspect";

        if (!isReadOnly && !policy.TryAuthorizeAction(isTrade ? "trade" : "caravan", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        switch (action)
        {
            case "world_summary":
            {
                var caravansArr = new JsonArray();
                var caravans = Find.WorldObjects?.Caravans;
                if (caravans != null)
                {
                    for (int i = 0; i < caravans.Count; i++)
                    {
                        var c = caravans[i];
                        if (c == null || !c.IsPlayerControlled) continue;
                        caravansArr.Add(new JsonObject
                        {
                            ["worldObjectId"] = c.ID,
                            ["label"] = c.LabelCap,
                            ["tileId"] = c.Tile.tileId,
                            ["moving"] = c.pather?.Moving == true,
                            ["paused"] = c.pather?.Paused == true,
                            ["destTileId"] = c.pather != null && c.pather.Destination.Valid ? c.pather.Destination.tileId : -1,
                            ["pawnCount"] = c.PawnsListForReading?.Count ?? 0,
                            ["daysWorthOfFood"] = Math.Round(c.DaysWorthOfFood.days, 2),
                            ["massUsage"] = Math.Round(c.MassUsage, 1),
                            ["massCapacity"] = Math.Round(c.MassCapacity, 1)
                        });
                    }
                }

                var sitesArr = new JsonArray();
                var allWo = Find.WorldObjects?.AllWorldObjects;
                if (allWo != null)
                {
                    int maxSites = Math.Clamp(AgentPerception.ReadInt(args, "maxSites", 30), 1, 100);
                    for (int i = 0; i < allWo.Count && sitesArr.Count < maxSites; i++)
                    {
                        var wo = allWo[i];
                        if (wo == null || wo is Caravan) continue;
                        bool isPlayerHome = wo is MapParent mp && mp.HasMap && mp.Faction == Faction.OfPlayer;
                        bool isQuestOrSite = wo is Site || (wo is MapParent mp2 && mp2.HasMap) ||
                                             (Find.QuestManager?.QuestsListForReading?.Any(q =>
                                                 q != null && q.State == QuestState.Ongoing &&
                                                 q.QuestLookTargets.Any(lt => lt.WorldObject == wo)) == true);
                        if (!isPlayerHome && !isQuestOrSite && AgentPerception.ReadBool(args, "activeSitesOnly", true))
                            continue;

                        sitesArr.Add(new JsonObject
                        {
                            ["worldObjectId"] = wo.ID,
                            ["type"] = wo.GetType().Name,
                            ["defName"] = wo.def?.defName ?? string.Empty,
                            ["label"] = wo.LabelCap,
                            ["tileId"] = wo.Tile.tileId,
                            ["faction"] = wo.Faction?.Name ?? string.Empty,
                            ["hasMap"] = wo is MapParent mp3 && mp3.HasMap
                        });
                    }
                }

                var orbitalArr = new JsonArray();
                var map = AgentPerception.ResolveMap(args);
                if (map?.passingShipManager?.passingShips != null)
                {
                    foreach (var ps in map.passingShipManager.passingShips)
                    {
                        if (ps != null)
                            orbitalArr.Add(new JsonObject { ["name"] = ps.FullTitle, ["type"] = ps.GetType().Name, ["canTrade"] = ps is TradeShip });
                    }
                }

                return new JsonObject
                {
                    ["ok"] = true,
                    ["tradeActive"] = TradeSession.Active,
                    ["caravans"] = caravansArr,
                    ["worldObjects"] = sitesArr,
                    ["orbitalShips"] = orbitalArr
                };
            }

            case "inspect_tile":
            {
                var worldGrid = Find.WorldGrid;
                if (worldGrid == null)
                    return AgentHttpMcpServer.ErrorJson("WorldGrid is unavailable.");
                int layerId = AgentPerception.ReadInt(args, "layerId", 0);
                int centerTileId = AgentPerception.ReadInt(args, "tileId", -1);
                if (centerTileId < 0)
                {
                    var curMap = AgentPerception.ResolveMap(args);
                    if (curMap != null && curMap.Tile.Valid)
                    {
                        centerTileId = curMap.Tile.tileId;
                        layerId = curMap.Tile.Layer?.LayerID ?? 0;
                    }
                    else
                    {
                        var firstCaravan = Find.WorldObjects?.Caravans?.FirstOrDefault(static c => c != null && c.Faction == Faction.OfPlayer);
                        if (firstCaravan != null && firstCaravan.Tile.Valid)
                        {
                            centerTileId = firstCaravan.Tile.tileId;
                            layerId = firstCaravan.Tile.Layer?.LayerID ?? 0;
                        }
                    }
                }
                if (centerTileId < 0 || centerTileId >= worldGrid.TilesCount)
                    return AgentHttpMcpServer.ErrorJson("Specify a valid tileId or have an active map/caravan.");

                int radius = Math.Clamp(AgentPerception.ReadInt(args, "radius", 1), 0, 2);
                var centerPlanetTile = new PlanetTile(centerTileId, layerId);
                JsonObject DescribeTile(PlanetTile pt)
                {
                    Tile t = worldGrid[pt];
                    var wo = Find.WorldObjects?.AnyWorldObjectAt(pt) == true
                        ? Find.WorldObjects.ObjectsAt(pt).FirstOrDefault()
                        : null;
                    string settleFail = string.Empty;
                    bool canSettle = false;
                    try
                    {
                        var sb = new System.Text.StringBuilder();
                        canSettle = TileFinder.IsValidTileForNewSettlement(pt, sb);
                        settleFail = sb.ToString();
                    }
                    catch { }
                    return new JsonObject
                    {
                        ["tileId"] = pt.tileId,
                        ["layerId"] = pt.Layer?.LayerID ?? 0,
                        ["biome"] = t?.PrimaryBiome?.defName ?? string.Empty,
                        ["biomeLabel"] = t?.PrimaryBiome?.label ?? string.Empty,
                        ["hilliness"] = t?.hilliness.ToString() ?? string.Empty,
                        ["impassable"] = Find.World?.Impassable(pt) ?? true,
                        ["avgTempC"] = t != null ? Math.Round(t.temperature, 1) : 0.0,
                        ["rainfallMm"] = t != null ? Math.Round(t.rainfall, 0) : 0.0,
                        ["canSettle"] = canSettle,
                        ["settleFailReason"] = settleFail,
                        ["worldObject"] = wo != null ? $"{wo.def?.defName}:{wo.LabelCap}#{wo.ID}" : string.Empty
                    };
                }

                var neighborsArr = new JsonArray();
                if (radius > 0)
                {
                    var visited = new HashSet<int> { centerTileId };
                    var frontier = new Queue<(PlanetTile Tile, int Dist)>();
                    frontier.Enqueue((centerPlanetTile, 0));
                    var buf = new List<PlanetTile>(8);
                    while (frontier.Count > 0)
                    {
                        var (cur, dist) = frontier.Dequeue();
                        if (dist >= radius) continue;
                        buf.Clear();
                        worldGrid.GetTileNeighbors(cur, buf);
                        for (int i = 0; i < buf.Count; i++)
                        {
                            var nb = buf[i];
                            if (!visited.Add(nb.tileId)) continue;
                            var obj = DescribeTile(nb);
                            obj["hops"] = dist + 1;
                            neighborsArr.Add(obj);
                            if (dist + 1 < radius)
                                frontier.Enqueue((nb, dist + 1));
                        }
                    }
                }

                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "inspect_tile",
                    ["tile"] = DescribeTile(centerPlanetTile),
                    ["neighbors"] = neighborsArr
                };
            }

            case "open_form_caravan":
            case "reform_caravan":
            {
                var map = AgentPerception.ResolveMap(args);
                if (map == null)
                    return AgentHttpMcpServer.ErrorJson("No active map.");
                bool isReform = action == "reform_caravan";
                if (isReform && map.IsPlayerHome)
                    return AgentHttpMcpServer.ErrorJson("Cannot reform_caravan on a permanent player home map; use open_form_caravan.");

                var dlg = new Dialog_FormCaravan(map, reform: isReform);
                Find.WindowStack?.Add(dlg);

                // Dialog_FormCaravan.PostOpen() invokes Find.WorldRoutePlanner.Start(this), which removes dlg
                // from Find.WindowStack and switches WorldRenderMode to Planet until a route is chosen.
                // Stop the route planner, restore map view, and ensure dlg remains open on WindowStack so
                // subsequent manage_dialogs / map tools operate cleanly without orphaned world windows.
                if (Find.WorldRoutePlanner?.Active == true)
                    Find.WorldRoutePlanner.Stop();
                if (Find.World?.renderer != null && Find.World.renderer.wantedMode != WorldRenderMode.None)
                    Find.World.renderer.wantedMode = WorldRenderMode.None;
                if (Find.WindowStack != null && !Find.WindowStack.IsOpen(dlg))
                    Find.WindowStack.Add(dlg);

                int destTileId = AgentPerception.ReadInt(args, "destTileId", -1);
                int destWoId = AgentPerception.ReadInt(args, "destWorldObjectId", -1);
                if (destWoId > 0)
                {
                    var wo = Find.WorldObjects?.AllWorldObjects?.FirstOrDefault(w => w != null && w.ID == destWoId);
                    if (wo != null) destTileId = wo.Tile.tileId;
                }
                if (destTileId >= 0)
                {
                    var destTile = new PlanetTile(destTileId, AgentPerception.ReadInt(args, "layerId", 0));
                    AgentPerception.FormCaravanNotifyChoseRouteMethod?.Invoke(dlg, [destTile]);
                }

                var list = AgentPerception.FormCaravanTransferablesField?.GetValue(dlg) as List<TransferableOneWay>;
                bool autoSelectSupplies = AgentPerception.ReadBool(args, "autoSelectTravelSupplies", !isReform);
                if (!autoSelectSupplies)
                {
                    AgentPerception.FormCaravanAutoSelectSuppliesField?.SetValue(dlg, false);
                    if (list != null)
                    {
                        foreach (var tr in list)
                        {
                            if (tr != null && tr.AnyThing is not Pawn && tr.CountToTransfer != 0)
                                tr.AdjustTo(0);
                        }
                    }
                }
                int[] selectPawns = AgentPerception.ReadEntityIds(args, "pawnIds", "pawnId", "thingId");
                if (list != null && selectPawns.Length > 0)
                {
                    var pawnSet = new HashSet<int>(selectPawns);
                    foreach (var tr in list)
                    {
                        if (tr?.AnyThing is Pawn p && pawnSet.Contains(p.thingIDNumber))
                            tr.AdjustTo(1);
                    }
                    AgentPerception.FormCaravanNotifyChangedMethod?.Invoke(dlg, null);
                }

                if (AgentPerception.ReadBool(args, "sendImmediately", false))
                {
                    var method = isReform ? AgentPerception.FormCaravanTryReformMethod : AgentPerception.FormCaravanTrySendMethod;
                    bool sent = method?.Invoke(dlg, null) is bool b && b;
                    if (sent && Find.WindowStack?.IsOpen(dlg) == true)
                        dlg.Close(doCloseSound: false);
                    return new JsonObject
                    {
                        ["ok"] = sent,
                        ["action"] = action,
                        ["sent"] = sent,
                        ["destTileId"] = destTileId,
                        ["stillOpen"] = Find.WindowStack?.IsOpen(dlg) == true
                    };
                }

                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = action,
                    ["dialogOpened"] = true,
                    ["destTileId"] = destTileId,
                    ["transferableCount"] = list?.Count ?? 0,
                    ["hint"] = "Use manage_dialogs (adjust_transferable / confirm) to adjust supplies and dispatch."
                };
            }

            case "caravan_move":
            case "caravan_orders":
            {
                var caravan = ResolvePlayerCaravan(args);
                if (caravan == null)
                    return AgentHttpMcpServer.ErrorJson("Player Caravan not found (specify caravanId / worldObjectId).");

                int destTileId = AgentPerception.ReadInt(args, "destTileId", -1);
                int destWoId = AgentPerception.ReadInt(args, "destWorldObjectId", -1);
                WorldObject? destWo = destWoId > 0
                    ? Find.WorldObjects?.AllWorldObjects?.FirstOrDefault(w => w != null && w.ID == destWoId)
                    : null;
                if (destTileId < 0 && destWo != null)
                    destTileId = destWo.Tile.tileId;
                if (destTileId < 0)
                    return AgentHttpMcpServer.ErrorJson("Specify destTileId >= 0 or destWorldObjectId > 0.");

                var destTile = new PlanetTile(destTileId, AgentPerception.ReadInt(args, "layerId", 0));
                var opts = FloatMenuMakerWorld.ChoicesAtFor(destTile, caravan) ?? [];

                if (action == "caravan_orders" && !args.ContainsKey("optionIndex") && string.IsNullOrWhiteSpace(AgentPerception.ReadString(args, "optionLabel")))
                {
                    var optArr = new JsonArray();
                    for (int i = 0; i < opts.Count; i++)
                        optArr.Add(new JsonObject { ["index"] = i, ["label"] = opts[i].Label, ["disabled"] = opts[i].Disabled });
                    return new JsonObject { ["ok"] = true, ["caravanId"] = caravan.ID, ["destTileId"] = destTileId, ["options"] = optArr };
                }

                int optIdx = AgentPerception.ReadInt(args, "optionIndex", -1);
                string optLabel = AgentPerception.ReadString(args, "optionLabel");
                if (optIdx >= 0 || !string.IsNullOrWhiteSpace(optLabel) || opts.Count > 0)
                {
                    var entries = opts.Select(static o => (Text: o.Label ?? string.Empty, Disabled: o.Disabled || o.action == null)).ToList();
                    int chosenIdx = (optIdx >= 0 || !string.IsNullOrWhiteSpace(optLabel))
                        ? AgentGameplayActions.SelectDialogOptionIndex(entries, optIdx, optLabel)
                        : entries.FindIndex(static e => !e.Disabled);

                    if (chosenIdx < 0)
                        return AgentHttpMcpServer.ErrorJson("No enabled Caravan arrival option matched.");

                    var chosen = opts[chosenIdx];
                    chosen.action?.Invoke();
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["action"] = action,
                        ["caravanId"] = caravan.ID,
                        ["destTileId"] = destTileId,
                        ["executedOption"] = chosen.Label,
                        ["moving"] = caravan.pather?.Moving == true
                    };
                }

                caravan.pather?.StartPath(destTile, null, repathImmediately: true);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "caravan_move",
                    ["caravanId"] = caravan.ID,
                    ["destTileId"] = destTileId,
                    ["moving"] = caravan.pather?.Moving == true
                };
            }

            case "caravan_pause":
            {
                var caravan = ResolvePlayerCaravan(args);
                if (caravan?.pather == null)
                    return AgentHttpMcpServer.ErrorJson("Player Caravan not found.");
                bool paused = AgentPerception.ReadBool(args, "paused", !caravan.pather.Paused);
                if (caravan.pather.Moving)
                    caravan.pather.Paused = paused;
                return new JsonObject { ["ok"] = true, ["caravanId"] = caravan.ID, ["paused"] = caravan.pather.Paused };
            }

            case "split_caravan":
            {
                var caravan = ResolvePlayerCaravan(args);
                if (caravan == null)
                    return AgentHttpMcpServer.ErrorJson("Player Caravan not found.");
                Find.WindowStack?.Add(new Dialog_SplitCaravan(caravan));
                return new JsonObject { ["ok"] = true, ["action"] = "split_caravan", ["caravanId"] = caravan.ID, ["dialogOpened"] = true };
            }

            case "hail_trader":
            {
                var map = AgentPerception.ResolveMap(args);
                if (map == null)
                    return AgentHttpMcpServer.ErrorJson("No active map.");
                var console = map.listerBuildings?.AllBuildingsColonistOfClass<Building_CommsConsole>()
                    ?.FirstOrDefault(static c => c != null && c.CanUseCommsNow);
                if (console == null)
                    return AgentHttpMcpServer.ErrorJson("No powered and usable Building_CommsConsole found on map.");

                int negId = AgentPerception.ReadEntityId(args, "negotiatorPawnId", "pawnId");
                Pawn? negotiator = negId > 0
                    ? AgentPerception.FindPawn(map, negId)
                    : map.mapPawns?.FreeColonistsSpawned?.FirstOrDefault(static p => p != null && !p.Downed && !p.WorkTagIsDisabled(WorkTags.Social));
                if (negotiator == null)
                    return AgentHttpMcpServer.ErrorJson("No capable negotiator colonist found.");

                string shipQuery = AgentPerception.ReadString(args, "shipName").Trim();
                var ship = map.passingShipManager?.passingShips?.FirstOrDefault(s =>
                    s is TradeShip && (string.IsNullOrEmpty(shipQuery) || s.FullTitle.Contains(shipQuery, StringComparison.OrdinalIgnoreCase)));
                if (ship == null)
                    return AgentHttpMcpServer.ErrorJson("No orbital TradeShip currently in range.");

                ship.TryOpenComms(negotiator);
                return new JsonObject
                {
                    ["ok"] = TradeSession.Active,
                    ["action"] = "hail_trader",
                    ["ship"] = ship.FullTitle,
                    ["negotiator"] = negotiator.LabelShortCap,
                    ["tradeActive"] = TradeSession.Active
                };
            }

            case "trade_inspect":
            case "trade_adjust":
            case "trade_reset":
            case "trade_accept":
            case "trade_cancel":
                return HandleTradeSession(action, args);

            default:
                return AgentHttpMcpServer.ErrorJson("Unknown world_and_trade action.");
        }
    }

    private static Caravan? ResolvePlayerCaravan(JsonObject args)
    {
        int id = AgentPerception.ReadEntityId(args, "caravanId", "worldObjectId");
        var caravans = Find.WorldObjects?.Caravans;
        if (caravans == null) return null;
        if (id > 0)
            return caravans.FirstOrDefault(c => c != null && c.IsPlayerControlled && c.ID == id);
        return caravans.FirstOrDefault(static c => c != null && c.IsPlayerControlled);
    }

    private static JsonObject HandleTradeSession(string action, JsonObject args)
    {
        if (!TradeSession.Active || TradeSession.deal == null)
            return AgentHttpMcpServer.ErrorJson("TradeSession is not active (open trade via float menu on trader pawn or hail_trader on CommsConsole).");

        var deal = TradeSession.deal;
        var all = deal.AllTradeables ?? new List<Tradeable>();

        if (action == "trade_cancel")
        {
            CloseOpenTradeWindows();
            if (TradeSession.Active)
                TradeSession.Close();
            return new JsonObject { ["ok"] = true, ["action"] = "trade_cancel", ["active"] = TradeSession.Active };
        }

        if (action == "trade_reset")
        {
            deal.Reset();
        }
        else if (action == "trade_adjust")
        {
            int idx = AgentPerception.ReadInt(args, "index", -1);
            string query = AgentPerception.ReadString(args, "query").Trim();
            int count = AgentPerception.ReadInt(args, "countToTransfer", AgentPerception.ReadInt(args, "count", 0));

            Tradeable? match = null;
            if (idx >= 0 && idx < all.Count)
            {
                match = all[idx];
            }
            else if (!string.IsNullOrEmpty(query))
            {
                match = all.FirstOrDefault(t =>
                    t != null && !t.IsCurrency &&
                    ((t.ThingDef?.defName?.Equals(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                     (t.Label?.Equals(query, StringComparison.OrdinalIgnoreCase) ?? false)))
                    ?? all.FirstOrDefault(t =>
                    t != null && !t.IsCurrency &&
                    ((t.ThingDef?.defName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                     (t.Label?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)));
            }

            if (match == null)
                return AgentHttpMcpServer.ErrorJson($"Matching Tradeable not found for index={idx}, query='{query}'.");
            if (!match.TraderWillTrade)
                return AgentHttpMcpServer.ErrorJson($"Trader will not trade '{match.Label}'.");

            int clamped = Math.Clamp(count, match.GetMinimumToTransfer(), match.GetMaximumToTransfer());
            match.AdjustTo(clamped);
            deal.UpdateCurrencyCount();
        }
        else if (action == "trade_accept")
        {
            deal.UpdateCurrencyCount();
            bool isMirror = MirrorWorldBootstrap.IsCurrentGameMirror;
            bool hadPendingBefore = ColonyStateSync.HasPendingTrade;
            bool executed = deal.TryExecute(out bool actuallyTraded);
            if (executed)
            {
                CloseOpenTradeWindows();
                if (TradeSession.Active)
                    TradeSession.Close();
            }
            bool queuedOnMirror = isMirror && !hadPendingBefore && ColonyStateSync.HasPendingTrade;
            return new JsonObject
            {
                ["ok"] = isMirror ? queuedOnMirror : executed,
                ["action"] = "trade_accept",
                ["executed"] = executed,
                ["queued"] = queuedOnMirror,
                ["actuallyTraded"] = actuallyTraded,
                ["active"] = TradeSession.Active,
                ["relayed"] = isMirror
            };
        }

        deal.UpdateCurrencyCount();
        var currency = deal.CurrencyTradeable;
        int silverColony = currency?.CountHeldBy(Transactor.Colony) ?? 0;
        int silverTrader = currency?.CountHeldBy(Transactor.Trader) ?? 0;
        int silverDelta = currency?.CountToTransfer ?? 0;

        string filter = AgentPerception.ReadString(args, "filter", "all").ToLowerInvariant();
        string qFilter = AgentPerception.ReadString(args, "query").Trim();
        int maxResults = Math.Clamp(AgentPerception.ReadInt(args, "maxResults", 60), 1, 200);

        var itemsArr = new JsonArray();
        for (int i = 0; i < all.Count && itemsArr.Count < maxResults; i++)
        {
            var t = all[i];
            if (t == null || t.IsCurrency) continue;
            int cCol = t.CountHeldBy(Transactor.Colony);
            int cTrd = t.CountHeldBy(Transactor.Trader);
            if (filter == "trader" && cTrd <= 0) continue;
            if (filter == "colony" && cCol <= 0) continue;
            if (filter == "changed" && t.CountToTransfer == 0) continue;
            if (!string.IsNullOrEmpty(qFilter) &&
                !(t.ThingDef?.defName?.Contains(qFilter, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !(t.Label?.Contains(qFilter, StringComparison.OrdinalIgnoreCase) ?? false))
                continue;

            itemsArr.Add(new JsonObject
            {
                ["index"] = i,
                ["defName"] = t.ThingDef?.defName ?? string.Empty,
                ["label"] = t.Label ?? string.Empty,
                ["colonyCount"] = cCol,
                ["traderCount"] = cTrd,
                ["countToTransfer"] = t.CountToTransfer,
                ["minTransfer"] = t.GetMinimumToTransfer(),
                ["maxTransfer"] = t.GetMaximumToTransfer(),
                ["buyPrice"] = cTrd > 0 ? Math.Round(t.GetPriceFor(TradeAction.PlayerBuys), 2) : 0.0,
                ["sellPrice"] = cCol > 0 ? Math.Round(t.GetPriceFor(TradeAction.PlayerSells), 2) : 0.0,
                ["willTrade"] = t.TraderWillTrade
            });
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["active"] = true,
            ["action"] = action,
            ["trader"] = TradeSession.trader?.TraderName ?? string.Empty,
            ["negotiator"] = TradeSession.playerNegotiator?.LabelShortCap ?? string.Empty,
            ["giftMode"] = TradeSession.giftMode,
            ["silverColony"] = silverColony,
            ["silverTrader"] = silverTrader,
            ["silverDelta"] = silverDelta,
            ["silverColonyPostDeal"] = currency?.CountPostDealFor(Transactor.Colony) ?? silverColony,
            ["items"] = itemsArr
        };
    }

    private static readonly MethodInfo? CheckboxWorkerSetValueMethod =
        typeof(PawnColumnWorker_Checkbox).GetMethod("SetValue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Pawn), typeof(bool), typeof(PawnTable) }, null);

    private static bool TryInvokePawnCheckboxColumn(string columnDefName, Pawn pawn, bool value)
    {
        if (CheckboxWorkerSetValueMethod == null) return false;
        var worker = DefDatabase<PawnColumnDef>.GetNamedSilentFail(columnDefName)?.Worker as PawnColumnWorker_Checkbox;
        if (worker == null) return false;
        CheckboxWorkerSetValueMethod.Invoke(worker, [pawn, value, null]);
        return true;
    }

    private static void CloseOpenTradeWindows()
    {
        var ws = Find.WindowStack?.Windows;
        if (ws == null) return;
        var toClose = ws.Where(static w => w != null &&
            (w is Dialog_Trade || w.GetType().Name.Contains("Trade", StringComparison.OrdinalIgnoreCase))).ToList();
        for (int i = 0; i < toClose.Count; i++)
            toClose[i].Close(doCloseSound: false);
    }
}
