using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Gameplay;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimCoop.UI;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimCoop.Agent;

/// <summary>
/// Legitimate player-path multiplayer actions for both AI companions and simulated playtest agents.
/// Every action invokes standard RimWorld gameplay methods so Mirror Clients naturally traverse
/// RimCoop's multiplayer relay stack without cheating, fog-of-war leaks, or permission bypasses.
/// </summary>
internal static class AgentGameplayActions
{
    internal static bool ShouldUseFloatMenuForDraftedMove(bool queueOrder, FloatMenuOption? moveOpt) =>
        !queueOrder && moveOpt != null;

    // ==================== Session Control ====================

    public static JsonObject HostStart(JsonObject args, AgentPolicy policy)
    {
        if (!policy.TryAuthorizeAction("session", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        int port = AgentPerception.ReadInt(args, "port", RimCoopMod.Settings.Port);
        if (port < 1024 || port > 65535)
            return AgentHttpMcpServer.ErrorJson("Port must be between 1024 and 65535.");

        bool loopbackOnly = AgentPerception.ReadBool(args, "loopbackOnly", RimCoopMod.Settings.LoopbackOnly);
        if (args.ContainsKey("autoApproveJoin"))
            RimCoopMod.Settings.AutoApproveJoin = AgentPerception.ReadBool(args, "autoApproveJoin", true);

        string playerName = AgentPerception.ReadString(args, "playerName");
        if (!string.IsNullOrWhiteSpace(playerName))
            RimCoopSession.SetLocalPlayerNameOverride(playerName);

        try
        {
            RimCoopMod.ApplyHostDisclosureFromSettings();
            RimCoopSession.StartHost(port, loopbackOnly);
            return new JsonObject
            {
                ["ok"] = true,
                ["role"] = "Host",
                ["port"] = RimCoopSession.HostPort,
                ["epoch"] = RimCoopSession.HostEpoch
            };
        }
        catch (Exception ex)
        {
            return AgentHttpMcpServer.ErrorJson($"Failed to start host: {ex.Message}");
        }
    }

    public static JsonObject JoinRoom(JsonObject args, AgentPolicy policy)
    {
        if (!policy.TryAuthorizeAction("session", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        string host = AgentPerception.ReadString(args, "host", RimCoopMod.Settings.HostAddress).Trim();
        int port = AgentPerception.ReadInt(args, "port", RimCoopMod.Settings.Port);
        if (string.IsNullOrWhiteSpace(host))
            return AgentHttpMcpServer.ErrorJson("Host address is required.");
        if (port < 1024 || port > 65535)
            return AgentHttpMcpServer.ErrorJson("Port must be between 1024 and 65535.");

        string playerName = AgentPerception.ReadString(args, "playerName");
        if (!string.IsNullOrWhiteSpace(playerName))
            RimCoopSession.SetLocalPlayerNameOverride(playerName);

        try
        {
            RimCoopSession.StartClient(host, port);
            return new JsonObject
            {
                ["ok"] = true,
                ["role"] = "Client",
                ["target"] = RimCoopSession.ClientTargetEndpoint
            };
        }
        catch (Exception ex)
        {
            return AgentHttpMcpServer.ErrorJson($"Failed to join room: {ex.Message}");
        }
    }

    public static JsonObject StopSession(AgentPolicy policy)
    {
        if (!policy.TryAuthorizeAction("session", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        RimCoopSession.StopAll();
        return new JsonObject { ["ok"] = true, ["role"] = "Off" };
    }

    internal static bool CanStartSaveOrLoadOperation(bool anyLongEventActive, LoadSaveMode scribeMode) =>
        !anyLongEventActive && scribeMode == LoadSaveMode.Inactive;

    public static JsonObject ManageSave(JsonObject args, AgentPolicy policy)
    {
        string action = AgentPerception.ReadString(args, "action", "list").ToLowerInvariant();
        if (action == "list")
        {
            var arr = new JsonArray();
            int limit = Math.Clamp(AgentPerception.ReadInt(args, "limit", 40), 1, 200);
            foreach (var fi in GenFilePaths.AllSavedGameFiles)
            {
                arr.Add(new JsonObject
                {
                    ["name"] = Path.GetFileNameWithoutExtension(fi.Name),
                    ["sizeBytes"] = fi.Length,
                    ["lastWriteUtc"] = fi.LastWriteTimeUtc.ToString("O")
                });
                if (arr.Count >= limit) break;
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["saveFolder"] = GenFilePaths.SavedGamesFolderPath,
                ["saves"] = arr
            };
        }

        if (!policy.TryAuthorizeAction("session", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);
        if (RimCoopSession.IsMirrorClient)
            return AgentHttpMcpServer.ErrorJson("Only the Host (or standalone session) can load or save games.");

        string saveName = AgentPerception.ReadString(args, "saveName").Trim();
        if (string.IsNullOrWhiteSpace(saveName) ||
            saveName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            saveName.Contains("..", StringComparison.Ordinal) ||
            saveName.Contains('/') || saveName.Contains('\\'))
        {
            return AgentHttpMcpServer.ErrorJson("Invalid saveName (must be a single filename without path separators).");
        }

        if (action == "load")
        {
            if (!CanStartSaveOrLoadOperation(LongEventHandler.AnyEventNowOrWaiting, Scribe.mode))
                return AgentHttpMcpServer.ErrorJson("A save/load long event is already in progress; wait until longEventActive is false before loading.");

            string filePath = GenFilePaths.FilePathForSavedGame(saveName);
            if (!File.Exists(filePath))
                return AgentHttpMcpServer.ErrorJson($"Save '{saveName}' not found.");

            GameDataSaveLoader.LoadGame(saveName);
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "load",
                ["saveName"] = saveName,
                ["queued"] = true
            };
        }

        if (action == "save")
        {
            if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
                return AgentHttpMcpServer.ErrorJson("Cannot save when no active game is loaded.");
            if (!CanStartSaveOrLoadOperation(LongEventHandler.AnyEventNowOrWaiting, Scribe.mode))
                return AgentHttpMcpServer.ErrorJson("A save/load long event is already in progress; wait until longEventActive is false before saving.");

            GameDataSaveLoader.SaveGame(saveName);
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "save",
                ["saveName"] = saveName
            };
        }

        return AgentHttpMcpServer.ErrorJson("Unknown save action. Use list, load, or save.");
    }

    public static JsonObject ManagePeer(JsonObject args, AgentPolicy policy)
    {
        if (!policy.TryAuthorizeAction("session", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);
        if (!RimCoopSession.IsHost)
            return AgentHttpMcpServer.ErrorJson("Only the Host can manage peers.");

        string action = AgentPerception.ReadString(args, "action").ToLowerInvariant();
        int peerId = AgentPerception.ReadInt(args, "peerId", -1);

        switch (action)
        {
            case "approve_all":
                int approved = MirrorWorldBootstrap.ApproveAllPendingPeers();
                return new JsonObject { ["ok"] = true, ["action"] = action, ["approvedCount"] = approved };
            case "approve_peer":
                if (peerId <= 0) return AgentHttpMcpServer.ErrorJson("Valid peerId required.");
                return new JsonObject
                {
                    ["ok"] = MirrorWorldBootstrap.ApprovePeerSnapshotDisclosure(peerId),
                    ["action"] = action,
                    ["peerId"] = peerId
                };
            case "set_spectator":
                if (peerId <= 0) return AgentHttpMcpServer.ErrorJson("Valid peerId required.");
                bool spec = AgentPerception.ReadBool(args, "spectator", true);
                PeerPermissionManager.Shared.SetSpectatorMode(peerId, spec);
                return new JsonObject { ["ok"] = true, ["action"] = action, ["peerId"] = peerId, ["spectator"] = spec };
            case "kick":
                if (peerId <= 0) return AgentHttpMcpServer.ErrorJson("Valid peerId required.");
                return new JsonObject { ["ok"] = RimCoopSession.KickPeer(peerId), ["action"] = action, ["peerId"] = peerId };
            default:
                return AgentHttpMcpServer.ErrorJson("Unknown action. Use approve_all, approve_peer, set_spectator, or kick.");
        }
    }

    // ==================== Social & Companion Presence ====================

    public static JsonObject GetChat(JsonObject args)
    {
        long sinceSeq = AgentPerception.ReadLong(args, "sinceSeq", 0);
        int limit = Math.Clamp(AgentPerception.ReadInt(args, "limit", 50), 1, CoopPresenceManager.MaxChatHistory);
        var entries = CoopPresenceManager.GetChatSnapshot(sinceSeq, limit);
        var arr = new JsonArray();
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            arr.Add(new JsonObject
            {
                ["seq"] = e.Sequence,
                ["senderPeerId"] = e.SenderPeerId,
                ["senderName"] = e.SenderName,
                ["text"] = e.Text,
                ["utcUnixMs"] = e.UtcUnixMs
            });
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["latestSeq"] = CoopPresenceManager.LatestChatSequence,
            ["messages"] = arr
        };
    }

    public static JsonObject SendChat(JsonObject args)
    {
        string text = AgentPerception.ReadString(args, "text");
        if (string.IsNullOrWhiteSpace(text))
            return AgentHttpMcpServer.ErrorJson("Chat text cannot be empty.");

        if (!CoopPresenceManager.TrySendChat(text, out string err))
            return AgentHttpMcpServer.ErrorJson(string.IsNullOrWhiteSpace(err) ? "Could not send chat." : err);

        return new JsonObject
        {
            ["ok"] = true,
            ["latestSeq"] = CoopPresenceManager.LatestChatSequence,
            ["sent"] = text.Trim()
        };
    }

    public static JsonObject PingMap(JsonObject args)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");
        var map = AgentPerception.ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");

        var cell = new IntVec3(AgentPerception.ReadInt(args, "x", -1), 0, AgentPerception.ReadInt(args, "z", -1));
        if (!cell.InBounds(map))
            return AgentHttpMcpServer.ErrorJson($"Cell ({cell.x}, {cell.z}) is out of bounds.");

        string label = AgentPerception.ReadString(args, "label").Trim();
        if (label.Length > 48) label = label[..48];

        if (AgentPerception.ReadBool(args, "moveCursor", true))
            CoopPresenceManager.SetVirtualCursorMap(map.uniqueID, cell.x + 0.5f, cell.z + 0.5f, durationMs: 180, label: string.IsNullOrEmpty(label) ? "Ping" : label);

        CoopPresenceManager.SendMapPing(map, cell, label);
        return new JsonObject
        {
            ["ok"] = true,
            ["mapId"] = map.uniqueID,
            ["x"] = cell.x,
            ["z"] = cell.z,
            ["label"] = label
        };
    }

    public static JsonObject ControlCursor(JsonObject args)
    {
        string action = AgentPerception.ReadString(args, "action", "move").ToLowerInvariant();
        if (action == "clear")
        {
            CoopPresenceManager.ClearVirtualCursor();
            return new JsonObject { ["ok"] = true, ["action"] = "clear" };
        }

        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");
        var map = AgentPerception.ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");

        var cell = new IntVec3(AgentPerception.ReadInt(args, "x", map.Center.x), 0, AgentPerception.ReadInt(args, "z", map.Center.z));
        if (!cell.InBounds(map))
            return AgentHttpMcpServer.ErrorJson($"Cell ({cell.x}, {cell.z}) is out of bounds.");

        int durationMs = Math.Clamp(AgentPerception.ReadInt(args, "durationMs", 220), 0, 2000);
        string label = AgentPerception.ReadString(args, "label");

        switch (action)
        {
            case "move":
                CoopPresenceManager.SetVirtualCursorMap(map.uniqueID, cell.x + 0.5f, cell.z + 0.5f, durationMs: durationMs, label: label);
                return new JsonObject { ["ok"] = true, ["action"] = "move", ["x"] = cell.x, ["z"] = cell.z };
            case "click":
                bool right = AgentPerception.ReadBool(args, "rightClick", false);
                CoopPresenceManager.SetVirtualCursorMap(map.uniqueID, cell.x + 0.5f, cell.z + 0.5f, durationMs: durationMs, isLeftDown: !right, isRightDown: right, label: label);
                CoopPresenceManager.TriggerVirtualClick(false, map.uniqueID, cell.x + 0.5f, cell.z + 0.5f, right);
                return new JsonObject { ["ok"] = true, ["action"] = "click", ["x"] = cell.x, ["z"] = cell.z, ["rightClick"] = right };
            case "pan_camera":
                Find.CameraDriver?.JumpToCurrentMapLoc(cell);
                return new JsonObject { ["ok"] = true, ["action"] = "pan_camera", ["x"] = cell.x, ["z"] = cell.z };
            default:
                return AgentHttpMcpServer.ErrorJson("Unknown cursor action. Use move, click, clear, or pan_camera.");
        }
    }

    // ==================== Legitimate Gameplay Actions ====================

    public static JsonObject PawnAction(JsonObject args, AgentPolicy policy)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");
        var map = AgentPerception.ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");

        string action = AgentPerception.ReadString(args, "action").ToLowerInvariant();
        bool isReadOnlyAction = action == "list_float_menu";

        int[] requestedIds = AgentPerception.ReadEntityIds(args, "pawnIds", "pawnId", "thingId");
        if (requestedIds.Length == 0)
            return AgentHttpMcpServer.ErrorJson("Specify pawnId (or pawnIds).");

        var pawns = new List<Pawn>(requestedIds.Length);
        for (int i = 0; i < requestedIds.Length; i++)
        {
            int pid = requestedIds[i];
            if (!isReadOnlyAction && !policy.TryAuthorizeAction("pawn", pid, out string deny))
                return AgentHttpMcpServer.ErrorJson(deny);

            var p = AgentPerception.FindPawn(map, pid);
            if (p == null || !p.Spawned || p.Dead)
                return AgentHttpMcpServer.ErrorJson($"Active spawned pawn {pid} not found.");
            if (p.Faction != Faction.OfPlayer || p.IsPrisonerOfColony)
                return AgentHttpMcpServer.ErrorJson($"Pawn {pid} is not a controllable player-faction unit.");
            pawns.Add(p);
        }

        var primaryPawn = pawns[0];
        int pawnId = primaryPawn.thingIDNumber;
        bool isMirror = MirrorWorldBootstrap.IsCurrentGameMirror;
        var pawnIdsArr = new JsonArray();
        for (int i = 0; i < pawns.Count; i++)
            pawnIdsArr.Add(pawns[i].thingIDNumber);

        switch (action)
        {
            case "draft":
            case "undraft":
            {
                bool targetDraft = action == "draft";
                int changedCount = 0;
                string lastErr = string.Empty;
                for (int i = 0; i < pawns.Count; i++)
                {
                    var p = pawns[i];
                    if (p.drafter == null)
                    {
                        lastErr = $"Pawn {p.thingIDNumber} ({p.LabelShortCap}) has no drafter.";
                        continue;
                    }
                    if (TrySetPawnDraftedViaPlayerPath(p, targetDraft, out string draftErr))
                    {
                        NotifyHostThingMutated(p, map);
                        changedCount++;
                    }
                    else
                    {
                        lastErr = draftErr;
                    }
                }
                if (changedCount == 0)
                    return AgentHttpMcpServer.ErrorJson(string.IsNullOrEmpty(lastErr) ? "No pawns could be drafted/undrafted." : lastErr);

                CoopPresenceManager.SetVirtualCursorMap(map.uniqueID, primaryPawn.Position.x + 0.5f, primaryPawn.Position.z + 0.5f, durationMs: 160, label: targetDraft ? "Draft" : "Undraft");
                return new JsonObject
                {
                    ["ok"] = true,
                    ["pawnId"] = pawnId,
                    ["pawnIds"] = pawnIdsArr,
                    ["requestedDrafted"] = targetDraft,
                    ["drafted"] = primaryPawn.Drafted,
                    ["affectedCount"] = changedCount,
                    ["relayed"] = isMirror
                };
            }

            case "move":
            {
                var dest = new IntVec3(AgentPerception.ReadInt(args, "x", -1), 0, AgentPerception.ReadInt(args, "z", -1));
                if (!dest.InBounds(map) || AgentPerception.IsCellFogged(map, dest) || !dest.Walkable(map))
                    return AgentHttpMcpServer.ErrorJson($"Destination ({dest.x}, {dest.z}) is invalid, fogged, or unwalkable.");

                bool queueOrder = AgentPerception.ReadBool(args, "queue", false);
                var unDraftedOnMirror = new List<Pawn>();
                for (int i = 0; i < pawns.Count; i++)
                {
                    var p = pawns[i];
                    if (p.drafter != null && !p.Drafted)
                    {
                        if (!TrySetPawnDraftedViaPlayerPath(p, true, out string moveDraftErr))
                            return AgentHttpMcpServer.ErrorJson(moveDraftErr);
                        if (isMirror && !p.Drafted)
                            unDraftedOnMirror.Add(p);
                    }
                }

                CoopPresenceManager.SetVirtualCursorMap(map.uniqueID, dest.x + 0.5f, dest.z + 0.5f, durationMs: 180, isRightDown: true, label: "Move");

                // On Mirror Client, if draft was just relayed via GizmoInvoke over TCP, pawn.Drafted is not
                // flipped locally yet. Enqueue MovePawn / UniversalOrderedJob on the same FIFO TCP stream.
                if (isMirror && unDraftedOnMirror.Count == pawns.Count)
                {
                    bool allQueued = true;
                    for (int i = 0; i < unDraftedOnMirror.Count; i++)
                    {
                        var p = unDraftedOnMirror[i];
                        if (p.IsColonistPlayerControlled)
                        {
                            var order = new ColonyOrder.MovePawn(map.uniqueID, dest.x, dest.z, p.thingIDNumber, queueOrder);
                            allQueued &= ClientCommandOutbox.Shared.TrySend(order, out _);
                        }
                        else
                        {
                            var job = JobMaker.MakeJob(JobDefOf.Goto, dest);
                            allQueued &= p.jobs.TryTakeOrderedJob(job, JobTag.DraftedOrder, queueOrder);
                        }
                    }
                    return new JsonObject
                    {
                        ["ok"] = allQueued,
                        ["pawnId"] = pawnId,
                        ["pawnIds"] = pawnIdsArr,
                        ["action"] = "move",
                        ["x"] = dest.x,
                        ["z"] = dest.z,
                        ["relayed"] = true
                    };
                }

                // Ensure Find.CurrentMap matches map so FloatMenuMakerMap_GetOptions_Postfix tags FloatMenuOrigins on Mirror Client.
                AgentPerception.EnsureActiveCurrentMap(map);
                SelectPawnsOnMap(pawns);
                var opts = FloatMenuMakerMap.GetOptions(pawns, dest.ToVector3Shifted(), out _) ?? [];
                var moveOpt = opts.FirstOrDefault(static o => o != null && !o.Disabled && o.action != null);
                if (ShouldUseFloatMenuForDraftedMove(queueOrder, moveOpt))
                {
                    // Invoke Chosen() rather than raw action() so Mirror Client hits FloatMenuInvoke (33).
                    moveOpt!.Chosen(colonistOrdering: true, null);
                    for (int i = 0; i < pawns.Count; i++)
                        NotifyHostThingMutated(pawns[i], map);
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["pawnId"] = pawnId,
                        ["pawnIds"] = pawnIdsArr,
                        ["action"] = "move",
                        ["x"] = dest.x,
                        ["z"] = dest.z,
                        ["option"] = moveOpt.Label,
                        ["relayed"] = isMirror
                    };
                }

                int startedCount = 0;
                for (int i = 0; i < pawns.Count; i++)
                {
                    var job = JobMaker.MakeJob(JobDefOf.Goto, dest);
                    if (pawns[i].jobs.TryTakeOrderedJob(job, JobTag.DraftedOrder, queueOrder))
                    {
                        startedCount++;
                        NotifyHostThingMutated(pawns[i], map);
                    }
                }
                return new JsonObject
                {
                    ["ok"] = startedCount > 0,
                    ["pawnId"] = pawnId,
                    ["pawnIds"] = pawnIdsArr,
                    ["action"] = "move",
                    ["x"] = dest.x,
                    ["z"] = dest.z,
                    ["affectedCount"] = startedCount,
                    ["relayed"] = isMirror
                };
            }

            case "list_float_menu":
            case "execute_float_menu":
            {
                Vector3 clickPos;
                int targetThingId = AgentPerception.ReadInt(args, "targetThingId", -1);
                if (targetThingId > 0)
                {
                    var targetThing = EntityLookup.FindThingOnMap(map, targetThingId);
                    if (targetThing == null || !targetThing.Spawned)
                        return AgentHttpMcpServer.ErrorJson($"Target thing {targetThingId} not found on map.");
                    if (AgentPerception.IsThingFogged(map, targetThing))
                        return AgentHttpMcpServer.ErrorJson($"Target thing {targetThingId} is in an unexplored fogged area.");
                    clickPos = targetThing.TrueCenter();
                }
                else
                {
                    var cell = new IntVec3(AgentPerception.ReadInt(args, "x", -1), 0, AgentPerception.ReadInt(args, "z", -1));
                    if (!cell.InBounds(map))
                        return AgentHttpMcpServer.ErrorJson($"Target cell ({cell.x}, {cell.z}) is out of bounds.");
                    if (AgentPerception.IsCellFogged(map, cell))
                        return AgentHttpMcpServer.ErrorJson($"Target cell ({cell.x}, {cell.z}) is in an unexplored fogged area.");
                    clickPos = cell.ToVector3Shifted();
                }

                AgentPerception.EnsureActiveCurrentMap(map);
                SelectPawnsOnMap(pawns);
                var opts = FloatMenuMakerMap.GetOptions(pawns, clickPos, out _) ?? [];
                if (action == "list_float_menu")
                {
                    var arr = new JsonArray();
                    for (int i = 0; i < opts.Count; i++)
                    {
                        var o = opts[i];
                        arr.Add(new JsonObject
                        {
                            ["index"] = i,
                            ["label"] = o.Label,
                            ["disabled"] = o.Disabled || o.action == null
                        });
                    }
                    return new JsonObject { ["ok"] = true, ["pawnId"] = pawnId, ["pawnIds"] = pawnIdsArr, ["options"] = arr };
                }

                int optIndex = AgentPerception.ReadInt(args, "optionIndex", -1);
                string optLabel = AgentPerception.ReadString(args, "optionLabel");
                var entries = new List<(string Text, bool Disabled)>(opts.Count);
                for (int i = 0; i < opts.Count; i++)
                    entries.Add((opts[i]?.Label ?? string.Empty, opts[i] == null || opts[i].Disabled || opts[i].action == null));

                int matchedIdx = SelectDialogOptionIndex(entries, optIndex, optLabel);
                if (matchedIdx < 0)
                    return AgentHttpMcpServer.ErrorJson("Matching enabled float menu option not found.");

                var chosen = opts[matchedIdx];
                CoopPresenceManager.SetVirtualCursorMap(map.uniqueID, clickPos.x, clickPos.z, durationMs: 180, isRightDown: true, label: chosen.Label);
                // Invoke Chosen() so Mirror Client sends FloatMenuInvoke (33) to Host (and RemotePromptBridge captures chained sub-menus/sliders/trade).
                chosen.Chosen(colonistOrdering: true, null);
                for (int i = 0; i < pawns.Count; i++)
                    NotifyHostThingMutated(pawns[i], map);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["pawnId"] = pawnId,
                    ["pawnIds"] = pawnIdsArr,
                    ["executed"] = chosen.Label,
                    ["targetingActive"] = Find.Targeter?.IsTargeting == true,
                    ["relayed"] = isMirror
                };
            }

            case "drop_item":
            case "consume_item":
            {
                int itemId = AgentPerception.ReadInt(args, "targetThingId", -1);
                string itemDef = AgentPerception.ReadString(args, "itemDefName").Trim();
                Thing? found = FindPossessedThing(primaryPawn, itemId, itemDef);
                if (found == null)
                    return AgentHttpMcpServer.ErrorJson($"Item (targetThingId={itemId}, itemDefName='{itemDef}') not found in pawn {pawnId}'s equipment, apparel, or inventory.");

                if (action == "consume_item")
                {
                    FoodUtility.IngestFromInventoryNow(primaryPawn, found);
                    NotifyHostThingMutated(primaryPawn, map);
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["action"] = "consume_item",
                        ["pawnId"] = pawnId,
                        ["itemId"] = found.thingIDNumber,
                        ["label"] = found.LabelCap.ToString(),
                        ["relayed"] = isMirror
                    };
                }

                if (isMirror)
                {
                    ColonyStateSync.SendClientStateAction(
                        map.uniqueID,
                        ColonyStateActionKind.GearAction,
                        primaryPawn.thingIDNumber,
                        found.thingIDNumber,
                        "drop");
                }
                else
                {
                    if (found is Apparel ap && primaryPawn.apparel != null && primaryPawn.apparel.WornApparel.Contains(ap))
                        primaryPawn.jobs?.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.RemoveApparel, ap), JobTag.Misc);
                    else if (found is ThingWithComps eq && primaryPawn.equipment != null && primaryPawn.equipment.AllEquipmentListForReading.Contains(eq))
                        primaryPawn.equipment.TryDropEquipment(eq, out _, primaryPawn.PositionHeld, forbid: false);
                    else if (primaryPawn.inventory?.innerContainer != null && primaryPawn.inventory.innerContainer.Contains(found))
                        primaryPawn.inventory.innerContainer.TryDrop(found, primaryPawn.PositionHeld, primaryPawn.MapHeld, ThingPlaceMode.Near, out _);
                    NotifyHostThingMutated(primaryPawn, map);
                }

                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "drop_item",
                    ["pawnId"] = pawnId,
                    ["itemId"] = found.thingIDNumber,
                    ["label"] = found.LabelCap.ToString(),
                    ["relayed"] = isMirror
                };
            }

            default:
                return AgentHttpMcpServer.ErrorJson("Unknown pawn action. Use draft, undraft, move, list_float_menu, execute_float_menu, drop_item, or consume_item.");
        }
    }

    private static void SelectPawnsOnMap(List<Pawn> pawns)
    {
        var selector = Find.Selector;
        if (selector == null) return;
        selector.ClearSelection();
        for (int i = 0; i < pawns.Count; i++)
            selector.Select(pawns[i], playSound: false, forceDesignatorDeselect: false);
    }

    private static Thing? FindPossessedThing(Pawn pawn, int thingId, string itemDefName)
    {
        IEnumerable<Thing> EnumerateAll()
        {
            if (pawn.equipment?.AllEquipmentListForReading != null)
                foreach (var e in pawn.equipment.AllEquipmentListForReading) if (e != null) yield return e;
            if (pawn.apparel?.WornApparel != null)
                foreach (var a in pawn.apparel.WornApparel) if (a != null) yield return a;
            if (pawn.inventory?.innerContainer != null)
                foreach (var inv in pawn.inventory.innerContainer) if (inv != null) yield return inv;
        }

        foreach (var t in EnumerateAll())
        {
            if (thingId > 0 && t.thingIDNumber == thingId)
                return t;
            if (!string.IsNullOrEmpty(itemDefName) &&
                (string.Equals(t.def?.defName, itemDefName, StringComparison.OrdinalIgnoreCase) ||
                 t.LabelCap.ToString().Contains(itemDefName, StringComparison.OrdinalIgnoreCase)))
                return t;
        }
        return null;
    }

    public static JsonObject WorkAndPolicy(JsonObject args, AgentPolicy policy)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");

        var map = AgentPerception.ResolveMap(args);
        string action = AgentPerception.ReadString(args, "action").ToLowerInvariant();
        if (action == "list_policies" || action == "list")
        {
            var outfits = new JsonArray();
            if (Current.Game?.outfitDatabase?.AllOutfits != null)
                foreach (var o in Current.Game.outfitDatabase.AllOutfits) outfits.Add(o.label);
            var foods = new JsonArray();
            if (Current.Game?.foodRestrictionDatabase?.AllFoodRestrictions != null)
                foreach (var f in Current.Game.foodRestrictionDatabase.AllFoodRestrictions) foods.Add(f.label);
            var drugs = new JsonArray();
            if (Current.Game?.drugPolicyDatabase?.AllPolicies != null)
                foreach (var d in Current.Game.drugPolicyDatabase.AllPolicies) drugs.Add(d.label);
            var readings = new JsonArray();
            if (Current.Game?.readingPolicyDatabase?.AllReadingPolicies != null)
                foreach (var r in Current.Game.readingPolicyDatabase.AllReadingPolicies) readings.Add(r.label);
            var areas = new JsonArray { "Unrestricted" };
            if (map?.areaManager?.AllAreas != null)
                foreach (var a in map.areaManager.AllAreas) if (a.AssignableAsAllowed()) areas.Add(a.Label);

            return new JsonObject
            {
                ["ok"] = true,
                ["apparelPolicies"] = outfits,
                ["foodPolicies"] = foods,
                ["drugPolicies"] = drugs,
                ["readingPolicies"] = readings,
                ["allowedAreas"] = areas
            };
        }

        int pawnId = AgentPerception.ReadEntityId(args, "pawnId", "thingId");
        if (!policy.TryAuthorizeAction("work", pawnId > 0 ? pawnId : null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        var pawn = AgentPerception.FindPawn(map, pawnId);
        if (pawn == null || pawn.Faction != Faction.OfPlayer)
            return AgentHttpMcpServer.ErrorJson($"Player pawn {pawnId} not found.");

        var applied = new JsonArray();

        void ApplySingleWork(string wtName, int prio)
        {
            var wt = DefDatabase<WorkTypeDef>.GetNamedSilentFail(wtName);
            if (wt == null)
                throw new InvalidOperationException($"Unknown WorkTypeDef '{wtName}'.");
            if (pawn.workSettings == null || pawn.WorkTypeIsDisabled(wt))
                throw new InvalidOperationException($"Work type '{wtName}' is disabled for pawn {pawnId}.");
            if (prio < 0 || prio > 4)
                throw new InvalidOperationException($"Invalid work priority {prio}. Use an integer from 0 to 4.");
            ColonyStateSync.EnsureManualWorkPrioritiesEnabled();
            pawn.workSettings.SetPriority(wt, prio);
            applied.Add($"work:{wt.defName}={prio}");
        }

        try
        {
            string workTypeName = AgentPerception.ReadString(args, "workType");
            if (!string.IsNullOrWhiteSpace(workTypeName))
            {
                ApplySingleWork(workTypeName.Trim(), AgentPerception.ReadInt(args, "priority", 3));
            }

            string workEdits = AgentPerception.ReadString(args, "workEdits");
            if (!string.IsNullOrWhiteSpace(workEdits))
            {
                foreach (string part in workEdits.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    int sep = part.IndexOf(':');
                    if (sep <= 0 || !int.TryParse(part[(sep + 1)..].Trim(), out int pr)) continue;
                    ApplySingleWork(part[..sep].Trim(), pr);
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            return AgentHttpMcpServer.ErrorJson(ex.Message);
        }

        string timeAssignName = AgentPerception.ReadString(args, "timeAssignment");
        if (!string.IsNullOrWhiteSpace(timeAssignName) && pawn.timetable != null)
        {
            var ta = DefDatabase<TimeAssignmentDef>.GetNamedSilentFail(timeAssignName);
            if (ta == null)
                return AgentHttpMcpServer.ErrorJson($"Unknown TimeAssignmentDef '{timeAssignName}'.");
            int start = Math.Clamp(AgentPerception.ReadInt(args, "hourStart", 0), 0, 23);
            int end = Math.Clamp(AgentPerception.ReadInt(args, "hourEnd", start), start, 23);
            for (int h = start; h <= end; h++)
                pawn.timetable.SetAssignment(h, ta);
            applied.Add($"schedule:{start}-{end}={ta.defName}");
        }

        if (args.ContainsKey("areaLabel") && pawn.playerSettings != null && map != null)
        {
            string areaLabel = AgentPerception.ReadString(args, "areaLabel");
            if (string.IsNullOrWhiteSpace(areaLabel) || string.Equals(areaLabel, "Unrestricted", StringComparison.OrdinalIgnoreCase))
            {
                pawn.playerSettings.AreaRestrictionInPawnCurrentMap = null;
                applied.Add("area=Unrestricted");
            }
            else
            {
                var area = map.areaManager?.AllAreas.FirstOrDefault(a => a.AssignableAsAllowed() &&
                    string.Equals(a.Label, areaLabel, StringComparison.OrdinalIgnoreCase));
                if (area == null)
                    return AgentHttpMcpServer.ErrorJson($"Allowed area '{areaLabel}' not found.");
                pawn.playerSettings.AreaRestrictionInPawnCurrentMap = area;
                applied.Add($"area={area.Label}");
            }
        }

        string apparelPol = AgentPerception.ReadString(args, "apparelPolicy").Trim();
        if (!string.IsNullOrEmpty(apparelPol) && pawn.outfits != null)
        {
            var match = Current.Game?.outfitDatabase?.AllOutfits?.FirstOrDefault(p =>
                string.Equals(p.label, apparelPol, StringComparison.OrdinalIgnoreCase) ||
                p.label.Contains(apparelPol, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                return AgentHttpMcpServer.ErrorJson($"ApparelPolicy '{apparelPol}' not found.");
            pawn.outfits.CurrentApparelPolicy = match;
            applied.Add($"apparelPolicy={match.label}");
        }

        string foodPol = AgentPerception.ReadString(args, "foodPolicy").Trim();
        if (!string.IsNullOrEmpty(foodPol) && pawn.foodRestriction != null)
        {
            var match = Current.Game?.foodRestrictionDatabase?.AllFoodRestrictions?.FirstOrDefault(p =>
                string.Equals(p.label, foodPol, StringComparison.OrdinalIgnoreCase) ||
                p.label.Contains(foodPol, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                return AgentHttpMcpServer.ErrorJson($"FoodPolicy '{foodPol}' not found.");
            pawn.foodRestriction.CurrentFoodPolicy = match;
            applied.Add($"foodPolicy={match.label}");
        }

        string drugPol = AgentPerception.ReadString(args, "drugPolicy").Trim();
        if (!string.IsNullOrEmpty(drugPol) && pawn.drugs != null)
        {
            var match = Current.Game?.drugPolicyDatabase?.AllPolicies?.FirstOrDefault(p =>
                string.Equals(p.label, drugPol, StringComparison.OrdinalIgnoreCase) ||
                p.label.Contains(drugPol, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                return AgentHttpMcpServer.ErrorJson($"DrugPolicy '{drugPol}' not found.");
            pawn.drugs.CurrentPolicy = match;
            applied.Add($"drugPolicy={match.label}");
        }

        string readPol = AgentPerception.ReadString(args, "readingPolicy").Trim();
        if (!string.IsNullOrEmpty(readPol) && pawn.reading != null)
        {
            var match = Current.Game?.readingPolicyDatabase?.AllReadingPolicies?.FirstOrDefault(p =>
                string.Equals(p.label, readPol, StringComparison.OrdinalIgnoreCase) ||
                p.label.Contains(readPol, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                return AgentHttpMcpServer.ErrorJson($"ReadingPolicy '{readPol}' not found.");
            pawn.reading.CurrentPolicy = match;
            applied.Add($"readingPolicy={match.label}");
        }

        if (applied.Count == 0)
            return AgentHttpMcpServer.ErrorJson("Specify at least one of workType, workEdits, timeAssignment, areaLabel, apparelPolicy, foodPolicy, drugPolicy, or readingPolicy (or action='list_policies').");

        return new JsonObject { ["ok"] = true, ["pawnId"] = pawnId, ["applied"] = applied };
    }

    public static JsonObject BuildAndZone(JsonObject args, AgentPolicy policy)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");
        var map = AgentPerception.ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");

        string action = AgentPerception.ReadString(args, "action").ToLowerInvariant();
        bool isReadOnly = action is "check_place" or "list_buildables";
        string policyCategory = action is "deconstruct" or "cancel" or "delete_zone" or "shrink_zone" ? "deconstruct" : "build";

        if (!isReadOnly && !policy.TryAuthorizeAction(policyCategory, null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        AgentPerception.EnsureActiveCurrentMap(map);

        if (action == "list_buildables")
            return ListAvailableBuildables(args);

        if (action == "set_plant")
        {
            string plantName = AgentPerception.ReadString(args, "plantDefName").Trim();
            if (string.IsNullOrEmpty(plantName))
                plantName = AgentPerception.ReadString(args, "defName").Trim();
            var plantDef = DefDatabase<ThingDef>.GetNamedSilentFail(plantName);
            if (plantDef == null || plantDef.plant == null || !plantDef.plant.Sowable)
                return AgentHttpMcpServer.ErrorJson($"Valid sowable plant ThingDef '{plantName}' not found.");

            IPlantToGrowSettable? targetGrower = null;
            int zoneId = AgentPerception.ReadInt(args, "zoneId", -1);
            int thingId = AgentPerception.ReadInt(args, "thingId", -1);
            int cx = AgentPerception.ReadInt(args, "x", -1);
            int cz = AgentPerception.ReadInt(args, "z", -1);

            if (zoneId >= 0)
                targetGrower = map.zoneManager?.AllZones?.FirstOrDefault(z => z.ID == zoneId) as IPlantToGrowSettable;
            else if (thingId > 0)
                targetGrower = EntityLookup.FindThingOnMap(map, thingId) as IPlantToGrowSettable;
            else if (cx >= 0 && cz >= 0)
            {
                var c = new IntVec3(cx, 0, cz);
                if (c.InBounds(map) && !AgentPerception.IsCellFogged(map, c))
                {
                    targetGrower = (map.zoneManager?.ZoneAt(c) as IPlantToGrowSettable)
                                   ?? c.GetThingList(map).OfType<IPlantToGrowSettable>().FirstOrDefault();
                }
            }

            if (targetGrower == null)
                return AgentHttpMcpServer.ErrorJson("No Zone_Growing or Building_PlantGrower found at specified zoneId, thingId, or (x, z).");

            if (!targetGrower.CanAcceptSowNow())
                return AgentHttpMcpServer.ErrorJson($"Target grower cannot accept sowing '{plantDef.defName}' right now.");

            if (!DebugSettings.godMode && (!Command_SetPlantToGrow.IsPlantAvailable(plantDef, map) || !PlantUtility.CanSowOnGrower(plantDef, targetGrower)))
                return AgentHttpMcpServer.ErrorJson($"Plant '{plantDef.defName}' is not unlocked or cannot be sown on this grower.");

            targetGrower.SetPlantDefToGrow(plantDef);
            if (RimCoopSession.IsHost)
            {
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Zones);
                if (targetGrower is Thing growerThing)
                    NotifyHostThingMutated(growerThing, map);
                else
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "set_plant",
                ["plantDefName"] = plantDef.defName,
                ["label"] = plantDef.LabelCap.ToString()
            };
        }

        int x = AgentPerception.ReadInt(args, "x", -1);
        int z = AgentPerception.ReadInt(args, "z", -1);
        int w = Math.Clamp(AgentPerception.ReadInt(args, "width", 1), 1, 40);
        int h = Math.Clamp(AgentPerception.ReadInt(args, "height", 1), 1, 40);
        var origin = new IntVec3(x, 0, z);
        if (!origin.InBounds(map))
            return AgentHttpMcpServer.ErrorJson($"Origin ({x}, {z}) is out of bounds.");

        bool allowFoggedMineOrCancel = action is "mine" or "cancel" or "plan" or "remove_plan";
        var cells = new List<IntVec3>(w * h);
        for (int dz = 0; dz < h; dz++)
        {
            for (int dx = 0; dx < w; dx++)
            {
                var c = new IntVec3(x + dx, 0, z + dz);
                if (!c.InBounds(map)) continue;
                if (!allowFoggedMineOrCancel && AgentPerception.IsCellFogged(map, c)) continue;
                cells.Add(c);
            }
        }

        if (cells.Count == 0)
            return AgentHttpMcpServer.ErrorJson("Requested area lies completely outside bounds or inside unexplored fog.");

        try
        {
            switch (action)
            {
                case "check_place":
                case "place_blueprint":
                {
                    string defName = AgentPerception.ReadString(args, "defName");
                    BuildableDef? buildable = (BuildableDef?)DefDatabase<ThingDef>.GetNamedSilentFail(defName)
                                              ?? DefDatabase<TerrainDef>.GetNamedSilentFail(defName);
                    if (buildable == null)
                        return AgentHttpMcpServer.ErrorJson($"Unknown BuildableDef '{defName}'.");

                    if (!TryResolveAvailableBuildDesignator(buildable, out var architectDes, out string lockReason))
                    {
                        if (action == "check_place")
                        {
                            return new JsonObject
                            {
                                ["ok"] = true,
                                ["defName"] = defName,
                                ["acceptedCells"] = 0,
                                ["totalCells"] = cells.Count,
                                ["locked"] = true,
                                ["firstRejectReason"] = lockReason
                            };
                        }
                        return AgentHttpMcpServer.ErrorJson(lockReason);
                    }

                    // Clone via fresh Designator_Build after Architect visibility/tech-lock verification
                    // so we never mutate shared Architect menu rotation or stuff selection.
                    var des = new Designator_Build(buildable);
                    if (architectDes?.sourcePrecept != null)
                        des.sourcePrecept = architectDes.sourcePrecept;
                    string stuffName = AgentPerception.ReadString(args, "stuffDefName");
                    if (buildable.MadeFromStuff && !string.IsNullOrWhiteSpace(stuffName))
                    {
                        var stuff = DefDatabase<ThingDef>.GetNamedSilentFail(stuffName);
                        if (stuff == null)
                            return AgentHttpMcpServer.ErrorJson($"Unknown stuff ThingDef '{stuffName}'.");
                        if (!GenStuff.AllowedStuffsFor(buildable).Contains(stuff))
                            return AgentHttpMcpServer.ErrorJson($"Stuff '{stuffName}' is not allowed for '{defName}'.");
                        des.SetStuffDef(stuff);
                    }

                    int rot = AgentPerception.ReadInt(args, "rotation", 0) & 3;
                    SetDesignatorRotation(des, new Rot4(rot));

                    int acceptedCount = 0;
                    string firstReject = string.Empty;
                    var acceptedCells = new List<IntVec3>(cells.Count);
                    foreach (var c in cells)
                    {
                        var rep = des.CanDesignateCell(c);
                        if (rep.Accepted)
                        {
                            acceptedCount++;
                            acceptedCells.Add(c);
                        }
                        else if (string.IsNullOrEmpty(firstReject))
                        {
                            firstReject = rep.Reason ?? "Cannot place here.";
                        }
                    }

                    if (action == "check_place")
                    {
                        return new JsonObject
                        {
                            ["ok"] = true,
                            ["defName"] = defName,
                            ["acceptedCells"] = acceptedCount,
                            ["totalCells"] = cells.Count,
                            ["firstRejectReason"] = firstReject
                        };
                    }

                    if (acceptedCells.Count == 0)
                        return AgentHttpMcpServer.ErrorJson($"No valid placement cells: {firstReject}");

                    CoopPresenceManager.SetVirtualCursorMap(map.uniqueID, origin.x + 0.5f, origin.z + 0.5f, durationMs: 180, isLeftDown: true, isDragging: acceptedCells.Count > 1, dragStartX: origin.x + 0.5f, dragStartZ: origin.z + 0.5f, label: $"Build {buildable.LabelCap}");
                    if (acceptedCells.Count == 1)
                        des.DesignateSingleCell(acceptedCells[0]);
                    else
                        des.DesignateMultiCell(acceptedCells);

                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["action"] = "place_blueprint",
                        ["defName"] = defName,
                        ["placedCells"] = acceptedCells.Count
                    };
                }

                case "deconstruct":
                case "uninstall":
                case "cancel":
                case "mine":
                case "haul":
                case "cut_plants":
                case "harvest":
                case "unforbid":
                case "forbid":
                case "hunt":
                case "tame":
                case "slaughter":
                case "strip":
                case "claim":
                case "open":
                case "smooth_surface":
                case "plan":
                case "remove_plan":
                case "create_stockpile":
                case "create_growing_zone":
                case "delete_zone":
                case "shrink_zone":
                case "expand_home":
                case "clear_home":
                case "build_roof":
                case "remove_roof":
                case "ignore_roof":
                {
                    int expandZoneId = AgentPerception.ReadInt(args, "zoneId", -1);
                    if (expandZoneId >= 0 && action is "create_stockpile" or "create_growing_zone")
                    {
                        var existingZone = map.zoneManager?.AllZones?.FirstOrDefault(zn => zn.ID == expandZoneId);
                        if (existingZone != null)
                        {
                            Find.Selector?.ClearSelection();
                            Find.Selector?.Select(existingZone, playSound: false, forceDesignatorDeselect: false);
                        }
                    }

                    Designator des = action switch
                    {
                        "deconstruct" => new Designator_Deconstruct(),
                        "uninstall" => new Designator_Uninstall(),
                        "cancel" => new Designator_Cancel(),
                        "mine" => new Designator_Mine(),
                        "haul" => new Designator_Haul(),
                        "cut_plants" => new Designator_PlantsCut(),
                        "harvest" => new Designator_PlantsHarvest(),
                        "unforbid" => new Designator_Unforbid(),
                        "forbid" => new Designator_Forbid(),
                        "hunt" => new Designator_Hunt(),
                        "tame" => new Designator_Tame(),
                        "slaughter" => new Designator_Slaughter(),
                        "strip" => new Designator_Strip(),
                        "claim" => new Designator_Claim(),
                        "open" => new Designator_Open(),
                        "smooth_surface" => new Designator_SmoothSurface(),
                        "plan" => new Designator_Plan_Add(),
                        "remove_plan" => new Designator_Plan_Remove(),
                        "create_stockpile" => new Designator_ZoneAddStockpile_Resources(),
                        "create_growing_zone" => new Designator_ZoneAdd_Growing(),
                        "delete_zone" => new Designator_ZoneDelete(),
                        "shrink_zone" => new Designator_ZoneDelete_Shrink(),
                        "expand_home" => new Designator_AreaHomeExpand(),
                        "clear_home" => new Designator_AreaHomeClear(),
                        "build_roof" => new Designator_AreaBuildRoof(),
                        "remove_roof" => new Designator_AreaNoRoof(),
                        "ignore_roof" => new Designator_AreaIgnoreRoof(),
                        _ => new Designator_Cancel()
                    };

                    var valid = cells.Where(c => des.CanDesignateCell(c).Accepted).ToList();
                    if (valid.Count == 0)
                        return AgentHttpMcpServer.ErrorJson($"No valid cells for '{action}' in requested area.");

                    CoopPresenceManager.SetVirtualCursorMap(map.uniqueID, origin.x + 0.5f, origin.z + 0.5f, durationMs: 180, isLeftDown: true, isDragging: valid.Count > 1, dragStartX: origin.x + 0.5f, dragStartZ: origin.z + 0.5f, label: action);
                    des.DesignateMultiCell(valid);
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["action"] = action,
                        ["affectedCells"] = valid.Count
                    };
                }

                default:
                    return AgentHttpMcpServer.ErrorJson("Unknown build/zone action.");
            }
        }
        finally
        {
            // Never leave Designator_Build or draggers active on Mirror Client (prevents third-party cost-overlay OnGUI leaks).
            Find.DesignatorManager?.Deselect();
        }
    }

    public static JsonObject ManageBills(JsonObject args, AgentPolicy policy)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");
        var map = AgentPerception.ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");

        int workbenchId = AgentPerception.ReadEntityId(args, "workbenchId", "thingId");
        string action = AgentPerception.ReadString(args, "action", "list").ToLowerInvariant();
        if (action != "list" && !policy.TryAuthorizeAction("bill", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        var workbenchThing = EntityLookup.FindThingOnMap(map, workbenchId);
        if (workbenchThing != null && AgentPerception.IsThingFogged(map, workbenchThing))
            return AgentHttpMcpServer.ErrorJson($"Workbench {workbenchId} is in a fogged area.");

        if (workbenchThing is not IBillGiver giver || giver.BillStack == null)
            return AgentHttpMcpServer.ErrorJson($"Workbench {workbenchId} with BillStack not found.");

        var bills = giver.BillStack.Bills;
        switch (action)
        {
            case "list":
            {
                var billsArr = new JsonArray();
                for (int i = 0; i < bills.Count; i++)
                {
                    var b = bills[i];
                    var obj = new JsonObject
                    {
                        ["index"] = i,
                        ["recipe"] = b.recipe?.defName ?? string.Empty,
                        ["label"] = b.LabelCap,
                        ["suspended"] = b.suspended,
                        ["ingredientSearchRadius"] = Math.Round(b.ingredientSearchRadius, 1),
                        ["skillRange"] = new JsonArray(b.allowedSkillRange.min, b.allowedSkillRange.max)
                    };
                    if (b is Bill_Production bp)
                    {
                        obj["repeatMode"] = bp.repeatMode?.defName ?? string.Empty;
                        obj["repeatCount"] = bp.repeatCount;
                        obj["targetCount"] = bp.targetCount;
                        obj["pauseWhenSatisfied"] = bp.pauseWhenSatisfied;
                        obj["unpauseWhenYouHave"] = bp.unpauseWhenYouHave;
                    }
                    billsArr.Add(obj);
                }
                var recipesArr = new JsonArray();
                if (giver is Thing t && t.def.AllRecipes != null)
                {
                    for (int i = 0; i < t.def.AllRecipes.Count && recipesArr.Count < 60; i++)
                    {
                        var r = t.def.AllRecipes[i];
                        if (r.AvailableNow)
                            recipesArr.Add(new JsonObject { ["defName"] = r.defName, ["label"] = r.LabelCap.ToString() });
                    }
                }
                return new JsonObject { ["ok"] = true, ["workbenchId"] = workbenchId, ["bills"] = billsArr, ["availableRecipes"] = recipesArr };
            }

            case "add":
            {
                string recipeName = AgentPerception.ReadString(args, "recipeDefName");
                var recipe = (giver as Thing)?.def.AllRecipes?.FirstOrDefault(r =>
                    string.Equals(r.defName, recipeName, StringComparison.OrdinalIgnoreCase));
                if (recipe == null || !recipe.AvailableNow)
                    return AgentHttpMcpServer.ErrorJson($"Available recipe '{recipeName}' not found on workbench {workbenchId}.");

                var bill = recipe.MakeNewBill();
                ApplyBillProductionSettings(bill, args);
                giver.BillStack.AddBill(bill);
                return new JsonObject { ["ok"] = true, ["workbenchId"] = workbenchId, ["addedRecipe"] = recipe.defName, ["billCount"] = bills.Count };
            }

            case "configure":
            {
                int idx = AgentPerception.ReadInt(args, "billIndex", -1);
                if (idx < 0 || idx >= bills.Count)
                    return AgentHttpMcpServer.ErrorJson("Invalid billIndex.");
                var bill = bills[idx];
                ApplyBillProductionSettings(bill, args);

                string allowDef = AgentPerception.ReadString(args, "allowIngredientDef").Trim();
                if (!string.IsNullOrEmpty(allowDef))
                {
                    var td = DefDatabase<ThingDef>.GetNamedSilentFail(allowDef);
                    if (td == null) return AgentHttpMcpServer.ErrorJson($"Unknown ingredient ThingDef '{allowDef}'.");
                    bill.ingredientFilter?.SetAllow(td, true);
                }
                string disallowDef = AgentPerception.ReadString(args, "disallowIngredientDef").Trim();
                if (!string.IsNullOrEmpty(disallowDef))
                {
                    var td = DefDatabase<ThingDef>.GetNamedSilentFail(disallowDef);
                    if (td == null) return AgentHttpMcpServer.ErrorJson($"Unknown ingredient ThingDef '{disallowDef}'.");
                    bill.ingredientFilter?.SetAllow(td, false);
                }

                ColonyStateSync.NotifyBillStackMutated(giver.BillStack);
                return new JsonObject { ["ok"] = true, ["workbenchId"] = workbenchId, ["billIndex"] = idx, ["configured"] = bill.LabelCap };
            }

            case "reorder":
            {
                int idx = AgentPerception.ReadInt(args, "billIndex", -1);
                if (idx < 0 || idx >= bills.Count)
                    return AgentHttpMcpServer.ErrorJson("Invalid billIndex.");
                int offset = AgentPerception.ReadInt(args, "offset", -1);
                int clampedTarget = Math.Clamp(idx + offset, 0, bills.Count - 1);
                int effectiveOffset = clampedTarget - idx;
                if (effectiveOffset != 0)
                {
                    giver.BillStack.Reorder(bills[idx], effectiveOffset);
                    ColonyStateSync.NotifyBillStackMutated(giver.BillStack);
                }
                return new JsonObject
                {
                    ["ok"] = true,
                    ["workbenchId"] = workbenchId,
                    ["billIndex"] = idx,
                    ["newIndex"] = clampedTarget,
                    ["offset"] = effectiveOffset,
                    ["clamped"] = effectiveOffset != offset
                };
            }

            case "remove":
            {
                int idx = AgentPerception.ReadInt(args, "billIndex", -1);
                if (idx < 0 || idx >= bills.Count)
                    return AgentHttpMcpServer.ErrorJson("Invalid billIndex.");
                giver.BillStack.Delete(bills[idx]);
                ColonyStateSync.NotifyBillStackMutated(giver.BillStack);
                return new JsonObject { ["ok"] = true, ["workbenchId"] = workbenchId, ["billCount"] = bills.Count };
            }

            case "suspend":
            {
                int idx = AgentPerception.ReadInt(args, "billIndex", -1);
                if (idx < 0 || idx >= bills.Count)
                    return AgentHttpMcpServer.ErrorJson("Invalid billIndex.");
                bool suspended = AgentPerception.ReadBool(args, "suspended", true);
                bills[idx].suspended = suspended;
                ColonyStateSync.NotifyBillStackMutated(giver.BillStack);
                return new JsonObject { ["ok"] = true, ["workbenchId"] = workbenchId, ["billIndex"] = idx, ["suspended"] = suspended };
            }

            default:
                return AgentHttpMcpServer.ErrorJson("Unknown bill action. Use list, add, configure, reorder, remove, or suspend.");
        }
    }

    private static void ApplyBillProductionSettings(Bill bill, JsonObject args)
    {
        if (args.ContainsKey("ingredientRadius"))
            bill.ingredientSearchRadius = Mathf.Clamp(AgentPerception.ReadFloat(args, "ingredientRadius", bill.ingredientSearchRadius), 1f, 999f);
        if (args.ContainsKey("skillMin") || args.ContainsKey("skillMax"))
        {
            int min = Math.Clamp(AgentPerception.ReadInt(args, "skillMin", bill.allowedSkillRange.min), 0, 20);
            int max = Math.Clamp(AgentPerception.ReadInt(args, "skillMax", bill.allowedSkillRange.max), min, 20);
            bill.allowedSkillRange = new IntRange(min, max);
        }

        if (bill is Bill_Production bp)
        {
            if (args.ContainsKey("repeatMode") || args.ContainsKey("count"))
            {
                string mode = AgentPerception.ReadString(args, "repeatMode", bp.repeatMode?.defName ?? "RepeatCount").ToLowerInvariant();
                if (mode == "forever") bp.repeatMode = BillRepeatModeDefOf.Forever;
                else if (mode == "targetcount")
                {
                    bp.repeatMode = BillRepeatModeDefOf.TargetCount;
                    bp.targetCount = Math.Max(0, AgentPerception.ReadInt(args, "count", Math.Max(1, bp.targetCount)));
                }
                else
                {
                    bp.repeatMode = BillRepeatModeDefOf.RepeatCount;
                    bp.repeatCount = Math.Max(1, AgentPerception.ReadInt(args, "count", Math.Max(1, bp.repeatCount)));
                }
            }
            if (args.ContainsKey("pauseWhenSatisfied"))
                bp.pauseWhenSatisfied = AgentPerception.ReadBool(args, "pauseWhenSatisfied", bp.pauseWhenSatisfied);
            if (args.ContainsKey("unpauseWhenYouHave"))
                bp.unpauseWhenYouHave = Math.Clamp(AgentPerception.ReadInt(args, "unpauseWhenYouHave", bp.unpauseWhenYouHave), 0, 99999);
        }
    }

    public static JsonObject UseGizmo(JsonObject args, AgentPolicy policy)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return AgentHttpMcpServer.ErrorJson("No active game.");

        string action = AgentPerception.ReadString(args, "action", "list").ToLowerInvariant();
        if (action is not ("list" or "trigger" or "list_right_click" or "right_click" or "set_slider"))
            return AgentHttpMcpServer.ErrorJson("Unknown gizmo action.");
        int worldObjectId = AgentPerception.ReadInt(args, "worldObjectId", -1);
        int zoneId = AgentPerception.ReadInt(args, "zoneId", -1);
        int thingId = AgentPerception.ReadEntityId(args, "thingId", "pawnId");

        Map? map = null;
        ISelectable? selectableTarget = null;
        Thing? targetThing = null;
        WorldObject? targetWorldObj = null;

        if (worldObjectId > 0)
        {
            targetWorldObj = EntityLookup.FindUniqueWorldObject(worldObjectId);
            if (targetWorldObj == null)
                return AgentHttpMcpServer.ErrorJson($"WorldObject {worldObjectId} not found.");
            selectableTarget = targetWorldObj;
        }
        else
        {
            map = AgentPerception.ResolveMap(args);
            if (map == null)
                return AgentHttpMcpServer.ErrorJson("No active map.");
            AgentPerception.EnsureActiveCurrentMap(map);

            if (zoneId >= 0)
            {
                var zn = map.zoneManager?.AllZones?.FirstOrDefault(z => z != null && z.ID == zoneId);
                if (zn == null)
                    return AgentHttpMcpServer.ErrorJson($"Zone {zoneId} not found on map.");
                selectableTarget = zn;
            }
            else
            {
                targetThing = EntityLookup.FindThingOnMap(map, thingId);
                if (targetThing == null)
                    return AgentHttpMcpServer.ErrorJson($"Thing {thingId} not found on map.");
                if (AgentPerception.IsThingFogged(map, targetThing))
                    return AgentHttpMcpServer.ErrorJson($"Thing {thingId} is in an unexplored fogged area.");
                selectableTarget = targetThing;
            }
        }

        if (action != "list" && action != "list_right_click")
        {
            int? pawnFilter = targetThing is Pawn p ? p.thingIDNumber : null;
            if (!policy.TryAuthorizeAction("gizmo", pawnFilter, out string deny))
                return AgentHttpMcpServer.ErrorJson(deny);
        }

        var (commands, sliders) = CollectVisibleGizmos(selectableTarget, targetWorldObj != null, selectTemporarily: true);

        if (action == "list")
        {
            var arr = new JsonArray();
            for (int i = 0; i < commands.Count; i++)
            {
                var g = commands[i];
                bool invokable = IsDirectlyInvokableCommand(g);
                int rcCount = 0;
                try { foreach (var _ in g.RightClickFloatMenuOptions) rcCount++; } catch { }
                bool? isActive = g is Command_Toggle ct ? ct.isActive?.Invoke() : null;

                arr.Add(new JsonObject
                {
                    ["index"] = i,
                    ["type"] = g.GetType().Name,
                    ["gizmoType"] = g.GetType().FullName,
                    ["label"] = GetCommandDisplayLabel(g),
                    ["desc"] = GetCommandDisplayDesc(g),
                    ["disabled"] = g.Disabled,
                    ["disabledReason"] = g.disabledReason ?? string.Empty,
                    ["invokable"] = invokable,
                    ["isToggle"] = g is Command_Toggle,
                    ["isActive"] = isActive,
                    ["rightClickOptionCount"] = rcCount
                });
            }

            var slidersArr = new JsonArray();
            for (int i = 0; i < sliders.Count; i++)
                slidersArr.Add(DescribeGizmoSlider(i, sliders[i]));

            return new JsonObject
            {
                ["ok"] = true,
                ["thingId"] = thingId,
                ["zoneId"] = zoneId,
                ["worldObjectId"] = worldObjectId,
                ["gizmos"] = arr,
                ["sliders"] = slidersArr
            };
        }

        string label = AgentPerception.ReadString(args, "label").Trim();
        string gizmoType = AgentPerception.ReadString(args, "gizmoType").Trim();
        int idx = AgentPerception.ReadInt(args, "index", -1);
        if (action == "set_slider")
        {
            if (sliders.Count == 0)
                return AgentHttpMcpServer.ErrorJson("Target has no visible Gizmo_Slider controls.");
            int sIdx = SelectGizmoIndex(sliders, AgentPerception.ReadInt(args, "sliderIndex", idx), label, gizmoType);
            if (sIdx < 0)
                return AgentHttpMcpServer.ErrorJson("No unique matching slider. List sliders and specify sliderIndex or gizmoType.");
            var slider = sliders[sIdx];
            if (AgentPerception.GizmoSliderIsDraggableProp?.GetValue(slider) is false)
                return AgentHttpMcpServer.ErrorJson("Target Gizmo_Slider is not draggable.");

            SelectTargetForGizmo(selectableTarget, targetWorldObj != null);
            var range = AgentPerception.GizmoSliderDragRangeProp?.GetValue(slider) is FloatRange fr ? fr : FloatRange.ZeroToOne;
            float before = AgentPerception.GizmoSliderTargetProp?.GetValue(slider) as float? ?? 0f;
            float targetVal = Mathf.Clamp(AgentPerception.ReadFloat(args, "value", before), range.min, range.max);

            AgentPerception.GizmoSliderDraggingBarProp?.SetValue(slider, true);
            AgentPerception.GizmoSliderTargetProp?.SetValue(slider, targetVal);
            AgentPerception.GizmoSliderDraggingBarProp?.SetValue(slider, false);
            if (targetThing != null)
                NotifyHostThingMutated(targetThing, map);

            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "set_slider",
                ["sliderIndex"] = sIdx,
                ["beforeTarget"] = Math.Round(before, 4),
                ["afterTarget"] = Math.Round(AgentPerception.GizmoSliderTargetProp?.GetValue(slider) as float? ?? targetVal, 4),
                ["slider"] = DescribeGizmoSlider(sIdx, slider)
            };
        }

        int matchedIdx = SelectGizmoIndex(commands, idx, label, gizmoType);
        if (matchedIdx < 0)
            return AgentHttpMcpServer.ErrorJson("No unique matching gizmo. List gizmos and specify index or gizmoType.");
        var target = commands[matchedIdx];

        if (action is "list_right_click" or "right_click")
        {
            using var _ = new MirrorWorldViewScope(targetWorldObj != null);
            SelectTargetForGizmo(selectableTarget, targetWorldObj != null);
            var rcOpts = new List<FloatMenuOption>();
            foreach (var o in target.RightClickFloatMenuOptions)
            {
                if (o != null) rcOpts.Add(o);
            }

            var rcArr = new JsonArray();
            for (int i = 0; i < rcOpts.Count; i++)
            {
                rcArr.Add(new JsonObject
                {
                    ["index"] = i,
                    ["label"] = rcOpts[i].Label ?? string.Empty,
                    ["disabled"] = rcOpts[i].Disabled
                });
            }

            if (action == "list_right_click")
            {
                return new JsonObject
                {
                    ["ok"] = true,
                    ["gizmoLabel"] = GetCommandDisplayLabel(target),
                    ["options"] = rcArr
                };
            }

            int rcIdx = AgentPerception.ReadInt(args, "optionIndex", -1);
            string rcLabel = AgentPerception.ReadString(args, "optionLabel");
            var entries = rcOpts.Select(static o => (o.Label ?? string.Empty, o.Disabled)).ToList();
            int chosenRcIdx = SelectDialogOptionIndex(entries, rcIdx, rcLabel);
            if (chosenRcIdx < 0)
                return AgentHttpMcpServer.ErrorJson("Matching enabled right-click gizmo option not found.");

            var chosenOpt = rcOpts[chosenRcIdx];
            // Invoke Chosen() so Mirror Client RightClickGizmoOrigins relays via GizmoInvoke (34).
            chosenOpt.Chosen(colonistOrdering: false, null);
            if (targetThing != null)
                NotifyHostThingMutated(targetThing, map);

            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "right_click",
                ["gizmoLabel"] = GetCommandDisplayLabel(target),
                ["executedOption"] = chosenOpt.Label ?? string.Empty,
                ["relayed"] = MirrorWorldBootstrap.IsCurrentGameMirror
            };
        }

        if (target.Disabled)
            return AgentHttpMcpServer.ErrorJson($"Gizmo '{GetCommandDisplayLabel(target)}' is disabled ({target.disabledReason}).");

        if (!IsDirectlyInvokableCommand(target))
            return AgentHttpMcpServer.ErrorJson($"Gizmo '{GetCommandDisplayLabel(target)}' uses custom GUI sub-controls and has no direct ProcessInput action.");

        SelectTargetForGizmo(selectableTarget, targetWorldObj != null);
        if (targetThing != null && map != null)
            CoopPresenceManager.SetVirtualCursorMap(map.uniqueID, targetThing.Position.x + 0.5f, targetThing.Position.z + 0.5f, durationMs: 140, isLeftDown: true, label: GetCommandDisplayLabel(target));

        using (new MirrorWorldViewScope(targetWorldObj != null))
        {
            target.ProcessInput(new Event { type = EventType.MouseDown, button = 0 });
        }
        if (targetThing != null)
            NotifyHostThingMutated(targetThing, map);
        return new JsonObject
        {
            ["ok"] = true,
            ["thingId"] = thingId,
            ["zoneId"] = zoneId,
            ["worldObjectId"] = worldObjectId,
            ["triggered"] = GetCommandDisplayLabel(target),
            ["targetingActive"] = Find.Targeter?.IsTargeting == true,
            ["worldTargetingActive"] = Find.WorldTargeter?.IsTargeting == true,
            ["openPopups"] = AgentPerception.CaptureDialogs(blockingOnly: false),
            ["relayed"] = MirrorWorldBootstrap.IsCurrentGameMirror
        };
    }

    private static void SelectTargetForGizmo(ISelectable target, bool isWorldObject)
    {
        if (isWorldObject && target is WorldObject wo)
        {
            Find.WorldSelector?.ClearSelection();
            Find.WorldSelector?.Select(wo, playSound: false);
        }
        else
        {
            Find.Selector?.ClearSelection();
            Find.Selector?.Select(target, playSound: false, forceDesignatorDeselect: false);
        }
    }

    private static JsonObject DescribeGizmoSlider(int index, Gizmo_Slider gs)
    {
        var range = AgentPerception.GizmoSliderDragRangeProp?.GetValue(gs) is FloatRange fr ? fr : FloatRange.ZeroToOne;
        return new JsonObject
        {
            ["index"] = index,
            ["type"] = gs.GetType().Name,
            ["gizmoType"] = gs.GetType().FullName,
            ["title"] = AgentPerception.GizmoSliderTitleProp?.GetValue(gs) as string ?? string.Empty,
            ["barLabel"] = AgentPerception.GizmoSliderBarLabelProp?.GetValue(gs) as string ?? string.Empty,
            ["target"] = Math.Round(AgentPerception.GizmoSliderTargetProp?.GetValue(gs) as float? ?? 0f, 4),
            ["valuePct"] = Math.Round(AgentPerception.GizmoSliderValuePercentProp?.GetValue(gs) as float? ?? 0f, 4),
            ["min"] = Math.Round(range.min, 4),
            ["max"] = Math.Round(range.max, 4),
            ["draggable"] = AgentPerception.GizmoSliderIsDraggableProp?.GetValue(gs) is not false
        };
    }

    public static JsonObject ManageResearch(JsonObject args, AgentPolicy policy)
    {
        if (Current.ProgramState != ProgramState.Playing || Find.ResearchManager == null)
            return AgentHttpMcpServer.ErrorJson("No active game.");

        string action = AgentPerception.ReadString(args, "action", "list").ToLowerInvariant();
        if (action == "list")
        {
            var cur = Find.ResearchManager.GetProject();
            var avail = new JsonArray();
            foreach (var p in DefDatabase<ResearchProjectDef>.AllDefsListForReading)
            {
                if (!p.CanStartNow) continue;
                avail.Add(new JsonObject
                {
                    ["defName"] = p.defName,
                    ["label"] = p.LabelCap.ToString(),
                    ["cost"] = Math.Round(p.CostApparent, 1),
                    ["progressPct"] = Math.Round(p.ProgressPercent * 100f, 1)
                });
                if (avail.Count >= 60) break;
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["current"] = cur?.defName ?? string.Empty,
                ["available"] = avail
            };
        }

        if (!policy.TryAuthorizeAction("research", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        string defName = AgentPerception.ReadString(args, "projectDefName");
        var proj = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(defName);
        if (proj == null || !proj.CanStartNow)
            return AgentHttpMcpServer.ErrorJson($"Research project '{defName}' is not available to start.");

        Find.ResearchManager.SetCurrentProject(proj);
        return new JsonObject { ["ok"] = true, ["selected"] = proj.defName };
    }

    internal static bool ShouldClampAgentSpeedToNormal(
        int requestedSpeed,
        bool forcedNormalSpeed,
        bool colonistInActiveDanger,
        bool forceSpeedOverride)
    {
        return requestedSpeed > (int)TimeSpeed.Normal &&
               !forceSpeedOverride &&
               (forcedNormalSpeed || colonistInActiveDanger);
    }

    internal static bool TryResolveAvailableBuildDesignator(
        BuildableDef buildable,
        out Designator_Build? resolved,
        out string rejectReason)
    {
        resolved = null;
        rejectReason = string.Empty;

        if (DebugSettings.godMode)
            return true;

        var categories = DefDatabase<DesignationCategoryDef>.AllDefsListForReading;
        if (categories != null)
        {
            for (int i = 0; i < categories.Count; i++)
            {
                var cat = categories[i];
                if (cat == null || !cat.Visible)
                    continue;

                foreach (var entry in cat.ResolvedAllowedDesignators)
                {
                    var match = FindVisibleBuildDesignator(entry, buildable);
                    if (match != null)
                    {
                        resolved = match;
                        break;
                    }
                }
                if (resolved != null)
                    break;
            }
        }

        if (resolved == null)
        {
            rejectReason = $"Buildable '{buildable.defName}' is not available in the Architect menu (locked by tech level, research, or category prerequisites).";
            return false;
        }

        if (!resolved.Visible)
        {
            rejectReason = $"Buildable '{buildable.defName}' is locked (research, tech level, or prerequisites not satisfied).";
            return false;
        }

        if (resolved.Disabled)
        {
            rejectReason = string.IsNullOrWhiteSpace(resolved.disabledReason)
                ? $"Buildable '{buildable.defName}' is currently disabled."
                : resolved.disabledReason;
            return false;
        }

        return true;
    }

    private static Designator_Build? FindVisibleBuildDesignator(Designator? candidate, BuildableDef target)
    {
        if (candidate == null)
            return null;
        if (candidate is Designator_Build build && ReferenceEquals(build.PlacingDef, target))
            return build.Visible ? build : null;
        if (candidate is Designator_Dropdown dropdown)
        {
            foreach (var child in dropdown.Elements)
            {
                var match = FindVisibleBuildDesignator(child, target);
                if (match != null)
                    return match;
            }
        }
        return null;
    }

    private static JsonObject ListAvailableBuildables(JsonObject args)
    {
        string categoryFilter = AgentPerception.ReadString(args, "category").Trim();
        string query = AgentPerception.ReadString(args, "query").Trim();
        int limit = Math.Clamp(AgentPerception.ReadInt(args, "limit", 80), 1, 200);

        var items = new JsonArray();
        var seen = new HashSet<BuildableDef>();
        var categories = DefDatabase<DesignationCategoryDef>.AllDefsListForReading;
        if (categories != null)
        {
            for (int i = 0; i < categories.Count && items.Count < limit; i++)
            {
                var cat = categories[i];
                if (cat == null || (!DebugSettings.godMode && !cat.Visible))
                    continue;
                if (!string.IsNullOrEmpty(categoryFilter) &&
                    !string.Equals(cat.defName, categoryFilter, StringComparison.OrdinalIgnoreCase) &&
                    (cat.label == null || cat.label.IndexOf(categoryFilter, StringComparison.OrdinalIgnoreCase) < 0))
                    continue;

                foreach (var entry in cat.ResolvedAllowedDesignators)
                {
                    CollectAvailableBuildables(entry, cat, query, limit, seen, items);
                    if (items.Count >= limit)
                        break;
                }
            }
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "list_buildables",
            ["count"] = items.Count,
            ["buildables"] = items
        };
    }

    private static void CollectAvailableBuildables(
        Designator? candidate,
        DesignationCategoryDef cat,
        string query,
        int limit,
        HashSet<BuildableDef> seen,
        JsonArray items)
    {
        if (candidate == null || items.Count >= limit)
            return;
        if (candidate is Designator_Dropdown dropdown)
        {
            foreach (var child in dropdown.Elements)
            {
                CollectAvailableBuildables(child, cat, query, limit, seen, items);
                if (items.Count >= limit)
                    return;
            }
            return;
        }
        if (candidate is not Designator_Build build || build.PlacingDef == null)
            return;
        if (!DebugSettings.godMode && (!build.Visible || build.Disabled))
            return;
        var def = build.PlacingDef;
        if (!seen.Add(def))
            return;
        string label = def.LabelCap.ToString();
        if (!string.IsNullOrEmpty(query) &&
            def.defName.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 &&
            label.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
            return;

        var obj = new JsonObject
        {
            ["defName"] = def.defName,
            ["label"] = label,
            ["category"] = cat.defName,
            ["categoryLabel"] = cat.LabelCap.ToString(),
            ["madeFromStuff"] = def.MadeFromStuff,
            ["size"] = new JsonArray(def.Size.x, def.Size.z)
        };
        if (def.MadeFromStuff && build.StuffDef != null)
            obj["defaultStuff"] = build.StuffDef.defName;
        if (def is ThingDef td)
            obj["techLevel"] = td.techLevel.ToString();
        items.Add(obj);
    }

    public static JsonObject ControlTime(JsonObject args, AgentPolicy policy)
    {
        if (ColonyStateSync.ActiveTimeController is not { } manager)
            return AgentHttpMcpServer.ErrorJson("Game world is not ready for time control.");
        if (!policy.TryAuthorizeAction("time", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        int dismissedCount = 0;
        if (AgentPerception.ReadBool(args, "dismissBlockingDialogs", false))
            dismissedCount = DismissSafeBlockingDialogs();

        if (dismissedCount > 0 && manager != ColonyStateSync.ActiveTimeController)
            return AgentHttpMcpServer.ErrorJson("Game changed while dismissing dialogs.");
        bool forcedNormal = manager.slower?.ForcedNormalSpeed == true;
        bool inDanger = AgentPerception.HasAnyActiveColonistDanger();
        bool forceOverride = AgentPerception.ReadBool(args, "forceSpeed", false);
        bool clampedToNormal = false;
        string clampReason = string.Empty;

        string action = AgentPerception.ReadString(args, "action", "set_speed").ToLowerInvariant();
        if (action == "pause")
        {
            manager.CurTimeSpeed = TimeSpeed.Paused;
        }
        else
        {
            int speed = Math.Clamp(AgentPerception.ReadInt(args, "speed", 1), 0, 3);
            if (ShouldClampAgentSpeedToNormal(speed, forcedNormal, inDanger, forceOverride))
            {
                speed = (int)TimeSpeed.Normal;
                clampedToNormal = true;
                clampReason = forcedNormal ? "forced_normal_speed" : "colonist_under_attack";
            }
            manager.CurTimeSpeed = (TimeSpeed)speed;
        }

        if (RimCoopSession.IsHost)
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();

        return new JsonObject
        {
            ["ok"] = true,
            ["timeSpeed"] = manager.CurTimeSpeed.ToString(),
            ["forcedNormalSpeed"] = forcedNormal,
            ["underAttack"] = forcedNormal || inDanger,
            ["clampedToNormal"] = clampedToNormal,
            ["clampReason"] = clampReason,
            ["paused"] = manager.Paused,
            ["pausedReason"] = AgentPerception.ComputePausedReason(),
            ["blockingDialogs"] = AgentPerception.CaptureDialogs(blockingOnly: true),
            ["dismissedDialogs"] = dismissedCount,
            ["relayed"] = MirrorWorldBootstrap.IsCurrentGameMirror
        };
    }

    public static JsonObject ManageDialogs(JsonObject args, AgentPolicy policy)
    {
        if (Find.WindowStack == null)
            return AgentHttpMcpServer.ErrorJson("WindowStack is unavailable.");

        string action = AgentPerception.ReadString(args, "action", "list").ToLowerInvariant();
        if (action == "list")
        {
            bool blockingOnly = AgentPerception.ReadBool(args, "blockingOnly", false);
            var dialogs = AgentPerception.CaptureDialogs(blockingOnly);
            return new JsonObject
            {
                ["ok"] = true,
                ["paused"] = Find.TickManager?.Paused == true,
                ["pausedReason"] = AgentPerception.ComputePausedReason(),
                ["dialogs"] = dialogs
            };
        }

        if (action is "confirm" or "choose" or "adjust_transferable")
        {
            if (!policy.TryAuthorizeAction("dialog", null, out string actionDeny))
                return AgentHttpMcpServer.ErrorJson(actionDeny);
            return action switch
            {
                "confirm" => ConfirmDialog(args),
                "choose" => ChooseDialogOption(args),
                _ => AdjustTransferableDialog(args)
            };
        }

        if (action != "dismiss")
            return AgentHttpMcpServer.ErrorJson("Unknown dialog action. Use list, dismiss, confirm, choose, or adjust_transferable.");

        if (!policy.TryAuthorizeAction("dialog", null, out string deny))
            return AgentHttpMcpServer.ErrorJson(deny);

        int idx = AgentPerception.ReadInt(args, "index", -1);
        string typeName = AgentPerception.ReadString(args, "typeName").Trim();
        var closedTypes = new JsonArray();

        if (idx >= 0)
        {
            var windows = Find.WindowStack.Windows;
            if (idx >= windows.Count)
                return AgentHttpMcpServer.ErrorJson($"Dialog index {idx} is out of range.");
            var w = windows[idx];
            if (!AgentPerception.IsSafeToDismissDialog(w))
                return AgentHttpMcpServer.ErrorJson($"Dialog '{w.GetType().Name}' cannot be safely auto-dismissed.");
            closedTypes.Add(w.GetType().FullName ?? w.GetType().Name);
            w.Close(doCloseSound: false);
        }
        else if (!string.IsNullOrWhiteSpace(typeName))
        {
            var targets = Find.WindowStack.Windows
                .Where(w => w != null &&
                            (string.Equals(w.GetType().Name, typeName, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(w.GetType().FullName, typeName, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (targets.Count == 0)
                return AgentHttpMcpServer.ErrorJson($"No open dialog matching '{typeName}'.");
            foreach (var w in targets)
            {
                if (!AgentPerception.IsSafeToDismissDialog(w)) continue;
                closedTypes.Add(w.GetType().FullName ?? w.GetType().Name);
                w.Close(doCloseSound: false);
            }
        }
        else
        {
            var targets = Find.WindowStack.Windows
                .Where(static w => w != null && (w.forcePause || w is FloatMenu or Dialog_Slider) && AgentPerception.IsSafeToDismissDialog(w))
                .ToList();
            foreach (var w in targets)
            {
                closedTypes.Add(w.GetType().FullName ?? w.GetType().Name);
                w.Close(doCloseSound: false);
            }
        }

        if (RimCoopSession.IsHost)
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();

        return new JsonObject
        {
            ["ok"] = true,
            ["dismissedCount"] = closedTypes.Count,
            ["dismissed"] = closedTypes,
            ["paused"] = Find.TickManager?.Paused == true,
            ["pausedReason"] = AgentPerception.ComputePausedReason(),
            ["remainingBlockingDialogs"] = AgentPerception.CaptureDialogs(blockingOnly: true)
        };
    }

    private static Window? ResolveTargetDialog(JsonObject args, Func<Window, bool> defaultPredicate, out string error)
    {
        error = string.Empty;
        var windows = Find.WindowStack?.Windows;
        if (windows == null || windows.Count == 0)
        {
            error = "No open windows in WindowStack.";
            return null;
        }

        int idx = AgentPerception.ReadInt(args, "index", -1);
        if (idx >= 0)
        {
            if (idx >= windows.Count)
            {
                error = $"Dialog index {idx} is out of range.";
                return null;
            }
            return windows[idx];
        }

        string typeName = AgentPerception.ReadString(args, "typeName").Trim();
        if (!string.IsNullOrWhiteSpace(typeName))
        {
            for (int i = windows.Count - 1; i >= 0; i--)
            {
                var w = windows[i];
                if (w != null &&
                    (string.Equals(w.GetType().Name, typeName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(w.GetType().FullName, typeName, StringComparison.OrdinalIgnoreCase)))
                {
                    return w;
                }
            }
            error = $"No open dialog matching '{typeName}'.";
            return null;
        }

        for (int i = windows.Count - 1; i >= 0; i--)
        {
            var w = windows[i];
            if (w != null && w.forcePause && defaultPredicate(w))
                return w;
        }
        for (int i = windows.Count - 1; i >= 0; i--)
        {
            var w = windows[i];
            if (w != null && defaultPredicate(w))
                return w;
        }

        error = "No matching confirmable/selectable dialog is currently open.";
        return null;
    }

    private static JsonObject ConfirmDialog(JsonObject args)
    {
        var target = ResolveTargetDialog(
            args,
            static w => w is Dialog_GiveName or Dialog_MessageBox or Dialog_NodeTree or Dialog_Slider or Dialog_NamePawn or Dialog_GrowthMomentChoices or Dialog_BeginLordJob ||
                        AgentPerception.IsDialogRenameWindow(w) ||
                        AgentPerception.TryGetTransferableDialogInfo(w, out _, out _),
            out string resolveErr);
        if (target == null)
            return AgentHttpMcpServer.ErrorJson(resolveErr);

        string fullTypeName = target.GetType().FullName ?? target.GetType().Name;

        if (target is Dialog_GiveName gn)
        {
            string requestedFirst = AgentPerception.ReadString(args, "name").Trim();
            string requestedSecond = AgentPerception.ReadString(args, "secondName").Trim();
            string curFirst = AgentPerception.GiveNameCurNameField?.GetValue(gn) as string ?? string.Empty;
            bool useSecond = AgentPerception.GiveNameUseSecondField?.GetValue(gn) is true;
            string curSecond = useSecond ? (AgentPerception.GiveNameCurSecondField?.GetValue(gn) as string ?? string.Empty) : string.Empty;

            string first = !string.IsNullOrWhiteSpace(requestedFirst) ? requestedFirst : curFirst.Trim();
            string second = useSecond
                ? (!string.IsNullOrWhiteSpace(requestedSecond) ? requestedSecond : curSecond.Trim())
                : string.Empty;

            AgentPerception.GiveNameCurNameField?.SetValue(gn, first);
            if (useSecond)
                AgentPerception.GiveNameCurSecondField?.SetValue(gn, second);

            bool validFirst = AgentPerception.GiveNameIsValidMethod?.Invoke(gn, [first]) is true;
            bool validSecond = !useSecond || AgentPerception.GiveNameIsValidSecondMethod?.Invoke(gn, [second]) is true;
            if (!validFirst || !validSecond)
            {
                string invalidKey = AgentPerception.GiveNameInvalidMsgKeyField?.GetValue(gn) as string ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(invalidKey))
                    Messages.Message(invalidKey.Translate(), MessageTypeDefOf.RejectInput, historical: false);
                return AgentHttpMcpServer.ErrorJson($"Invalid name for '{target.GetType().Name}' (name='{first}', secondName='{second}').");
            }

            AgentPerception.GiveNameNamedMethod?.Invoke(gn, [first]);
            if (useSecond)
                AgentPerception.GiveNameNamedSecondMethod?.Invoke(gn, [second]);

            string gainedKey = AgentPerception.GiveNameGainedMsgKeyField?.GetValue(gn) as string ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(gainedKey))
            {
                TaggedString msg = useSecond ? gainedKey.Translate(first, second) : gainedKey.Translate(first);
                Messages.Message(msg, MessageTypeDefOf.TaskCompletion, historical: false);
            }

            Find.WindowStack?.TryRemove(gn, doCloseSound: false);
            if (RimCoopSession.IsHost)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();

            var res = new JsonObject
            {
                ["ok"] = true,
                ["action"] = "confirm",
                ["kind"] = "give_name",
                ["typeName"] = fullTypeName,
                ["name"] = first,
                ["paused"] = Find.TickManager?.Paused == true,
                ["pausedReason"] = AgentPerception.ComputePausedReason(),
                ["remainingBlockingDialogs"] = AgentPerception.CaptureDialogs(blockingOnly: true)
            };
            if (useSecond)
                res["secondName"] = second;
            return res;
        }

        if (target is Dialog_Slider sl)
        {
            int cur = AgentPerception.SliderCurValueField?.GetValue(sl) is int existing ? existing : sl.from;
            if (args.ContainsKey("value"))
            {
                int requested = AgentPerception.ReadInt(args, "value", cur);
                cur = Math.Clamp(requested, Math.Min(sl.from, sl.to), Math.Max(sl.from, sl.to));
                AgentPerception.SliderCurValueField?.SetValue(sl, cur);
            }
            var confirmAct = AgentPerception.SliderConfirmActionField?.GetValue(sl) as Action<int>;
            sl.Close(doCloseSound: false);
            confirmAct?.Invoke(cur);
            if (RimCoopSession.IsHost)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "confirm",
                ["kind"] = "slider",
                ["typeName"] = fullTypeName,
                ["value"] = cur,
                ["paused"] = Find.TickManager?.Paused == true,
                ["pausedReason"] = AgentPerception.ComputePausedReason(),
                ["remainingBlockingDialogs"] = AgentPerception.CaptureDialogs(blockingOnly: true)
            };
        }

        if (target is Dialog_NamePawn np)
        {
            var pawn = AgentPerception.NamePawnTargetField?.GetValue(np) as Pawn;
            string reqNick = AgentPerception.ReadString(args, "name");
            string reqFirst = AgentPerception.ReadString(args, "firstName");
            string reqLast = AgentPerception.ReadString(args, "lastName");
            string reqTitle = AgentPerception.ReadString(args, "title");

            if (AgentPerception.NamePawnNamesField?.GetValue(np) is IList nameContexts)
            {
                if (!string.IsNullOrEmpty(reqFirst)) SetNameContextField(nameContexts, "FirstName", reqFirst);
                if (!string.IsNullOrEmpty(reqLast)) SetNameContextField(nameContexts, "LastName", reqLast);
                if (!string.IsNullOrEmpty(reqTitle)) SetNameContextField(nameContexts, "BackstoryTitle", reqTitle);
            }
            if (!string.IsNullOrEmpty(reqNick))
                AgentPerception.NamePawnCurNickProp?.SetValue(np, reqNick);

            var built = AgentPerception.NamePawnBuildNameMethod?.Invoke(np, null) as Name;
            if (built == null || !built.IsValid)
                return AgentHttpMcpServer.ErrorJson("Built pawn name is invalid.");

            if (pawn != null)
            {
                pawn.Name = built;
                if (pawn.story != null)
                    pawn.story.Title = AgentPerception.NamePawnCurTitleProp?.GetValue(np) as string;
                pawn.babyNamingDeadline = -1;
            }
            Find.WindowStack?.TryRemove(np, doCloseSound: false);
            if (RimCoopSession.IsHost)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "confirm",
                ["kind"] = "name_pawn",
                ["typeName"] = fullTypeName,
                ["name"] = built.ToStringFull
            };
        }

        if (AgentPerception.IsDialogRenameWindow(target))
        {
            Type dlgType = target.GetType();
            var curNameField = AgentPerception.FindFieldInHierarchy(dlgType, "curName");
            var renamingField = AgentPerception.FindFieldInHierarchy(dlgType, "renaming");
            string prev = curNameField?.GetValue(target) as string ?? string.Empty;
            string req = AgentPerception.ReadString(args, "name");
            string next = !string.IsNullOrWhiteSpace(req) ? req.Trim() : prev;

            curNameField?.SetValue(target, next);
            var nameIsValid = AgentPerception.FindMethodInHierarchy(dlgType, "NameIsValid");
            if (nameIsValid != null && nameIsValid.Invoke(target, [next]) is AcceptanceReport report && !report.Accepted)
                return AgentHttpMcpServer.ErrorJson(report.Reason ?? "Invalid name.");

            if (renamingField?.GetValue(target) is IRenameable renameable)
                renameable.RenamableLabel = next;
            AgentPerception.FindMethodInHierarchy(dlgType, "OnRenamed")?.Invoke(target, [next]);
            Find.WindowStack?.TryRemove(target, doCloseSound: false);
            if (RimCoopSession.IsHost)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "confirm",
                ["kind"] = "rename",
                ["typeName"] = fullTypeName,
                ["name"] = next
            };
        }

        if (target is Dialog_GrowthMomentChoices gm)
        {
            var letter = AgentPerception.GrowthLetterField?.GetValue(gm) as ChoiceLetter_GrowthMoment;
            if (letter == null)
                return AgentHttpMcpServer.ErrorJson("Dialog_GrowthMomentChoices has no bound letter.");

            var chosenPassions = AgentPerception.GrowthChosenPassionsField?.GetValue(gm) as List<SkillDef> ?? new List<SkillDef>();
            if (args.TryGetPropertyValue("passionDefNames", out var pArrNode) && pArrNode is JsonArray pArr && letter.passionChoices != null)
            {
                chosenPassions.Clear();
                foreach (var item in pArr)
                {
                    string sName = item?.GetValue<string>() ?? string.Empty;
                    var match = letter.passionChoices.FirstOrDefault(s => string.Equals(s.defName, sName, StringComparison.OrdinalIgnoreCase));
                    if (match != null && chosenPassions.Count < letter.passionGainsCount)
                        chosenPassions.Add(match);
                }
            }
            while (letter.passionChoices != null && chosenPassions.Count < letter.passionGainsCount)
            {
                var next = letter.passionChoices.FirstOrDefault(s => s != null && !chosenPassions.Contains(s));
                if (next == null) break;
                chosenPassions.Add(next);
            }

            Trait? chosenTrait = AgentPerception.GrowthChosenTraitField?.GetValue(gm) as Trait;
            string reqTrait = AgentPerception.ReadString(args, "traitDefName").Trim();
            if (!string.IsNullOrEmpty(reqTrait) && letter.traitChoices != null)
            {
                if (string.Equals(reqTrait, "NoTrait", StringComparison.OrdinalIgnoreCase) && letter.noTraitOptionShown)
                    chosenTrait = ChoiceLetter_GrowthMoment.NoTrait;
                else
                    chosenTrait = letter.traitChoices.FirstOrDefault(t => t != null && string.Equals(t.def.defName, reqTrait, StringComparison.OrdinalIgnoreCase)) ?? chosenTrait;
            }
            if (chosenTrait == null && letter.traitChoices is { Count: > 0 })
                chosenTrait = letter.traitChoices[0];

            letter.MakeChoices(chosenPassions, chosenTrait);
            Find.WindowStack?.TryRemove(gm, doCloseSound: false);
            Find.LetterStack?.RemoveLetter(letter);
            if (RimCoopSession.IsHost)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "confirm",
                ["kind"] = "growth_moment",
                ["typeName"] = fullTypeName,
                ["chosenTrait"] = chosenTrait?.LabelCap ?? string.Empty
            };
        }

        if (AgentPerception.TryGetTransferableDialogInfo(target, out _, out var acceptMethod))
        {
            bool accepted = acceptMethod?.Invoke(target, null) is bool b && b;
            if (accepted && Find.WindowStack?.IsOpen(target) == true)
                target.Close(doCloseSound: false);
            if (RimCoopSession.IsHost)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return new JsonObject
            {
                ["ok"] = accepted,
                ["action"] = "confirm",
                ["kind"] = "transferable",
                ["typeName"] = fullTypeName,
                ["accepted"] = accepted,
                ["stillOpen"] = Find.WindowStack?.IsOpen(target) == true
            };
        }

        if (target is Dialog_BeginLordJob lordDlg)
        {
            AgentPerception.BeginLordJobStartMethod?.Invoke(lordDlg, null);
            if (Find.WindowStack?.IsOpen(lordDlg) == true)
                lordDlg.Close(doCloseSound: false);
            if (RimCoopSession.IsHost)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "confirm",
                ["kind"] = "ritual",
                ["typeName"] = fullTypeName,
                ["stillOpen"] = Find.WindowStack?.IsOpen(lordDlg) == true
            };
        }

        if (target is Dialog_MessageBox mb)
        {
            string label = (mb.buttonAText ?? "OK").StripTags().Trim();
            mb.buttonAAction?.Invoke();
            mb.Close(doCloseSound: false);
            if (RimCoopSession.IsHost)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "confirm",
                ["kind"] = "message_box",
                ["typeName"] = fullTypeName,
                ["chosenLabel"] = label,
                ["paused"] = Find.TickManager?.Paused == true,
                ["pausedReason"] = AgentPerception.ComputePausedReason(),
                ["remainingBlockingDialogs"] = AgentPerception.CaptureDialogs(blockingOnly: true)
            };
        }

        if (target is Dialog_NodeTree nt)
        {
            var node = AgentPerception.NodeTreeCurNodeField?.GetValue(nt) as DiaNode;
            var enabledIndices = new List<int>();
            if (node?.options != null)
            {
                for (int i = 0; i < node.options.Count; i++)
                {
                    if (node.options[i] != null && !node.options[i].disabled)
                        enabledIndices.Add(i);
                }
            }
            if (enabledIndices.Count != 1)
                return AgentHttpMcpServer.ErrorJson($"Dialog_NodeTree has {enabledIndices.Count} enabled options; use action='choose' with optionIndex or optionLabel.");

            var opt = node!.options[enabledIndices[0]];
            string label = AgentPerception.ReadDiaOptionText(opt);
            if (opt.dialog == null)
                opt.dialog = nt;
            AgentPerception.DiaOptionActivateMethod?.Invoke(opt, null);
            if (RimCoopSession.IsHost)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "confirm",
                ["kind"] = "node_tree",
                ["typeName"] = fullTypeName,
                ["chosenIndex"] = enabledIndices[0],
                ["chosenLabel"] = label,
                ["dialogStillOpen"] = Find.WindowStack?.IsOpen(nt) == true,
                ["paused"] = Find.TickManager?.Paused == true,
                ["pausedReason"] = AgentPerception.ComputePausedReason(),
                ["remainingBlockingDialogs"] = AgentPerception.CaptureDialogs(blockingOnly: true)
            };
        }

        return AgentHttpMcpServer.ErrorJson($"Dialog '{target.GetType().Name}' does not support confirm.");
    }

    private static JsonObject ChooseDialogOption(JsonObject args)
    {
        var target = ResolveTargetDialog(
            args,
            static w => w is Dialog_NodeTree or Dialog_MessageBox or FloatMenu,
            out string resolveErr);
        if (target == null)
            return AgentHttpMcpServer.ErrorJson(resolveErr);

        string fullTypeName = target.GetType().FullName ?? target.GetType().Name;
        int optionIndex = AgentPerception.ReadInt(args, "optionIndex", -1);
        string optionLabel = AgentPerception.ReadString(args, "optionLabel").Trim();

        if (target is FloatMenu fm)
        {
            var opts = AgentPerception.FloatMenuOptionsField?.GetValue(fm) as List<FloatMenuOption>;
            if (opts == null || opts.Count == 0)
                return AgentHttpMcpServer.ErrorJson("FloatMenu has no options.");

            var entries = new List<(string Text, bool Disabled)>(opts.Count);
            for (int i = 0; i < opts.Count; i++)
            {
                var o = opts[i];
                entries.Add(o != null ? (o.Label ?? string.Empty, o.Disabled) : (string.Empty, true));
            }

            int chosenIdx = SelectDialogOptionIndex(entries, optionIndex, optionLabel);
            if (chosenIdx < 0)
                return AgentHttpMcpServer.ErrorJson($"No enabled FloatMenu option matched optionIndex={optionIndex}, optionLabel='{optionLabel}'.");

            var opt = opts[chosenIdx];
            string chosenText = opt.Label ?? string.Empty;
            opt.Chosen(colonistOrdering: false, fm);
            fm.Close(doCloseSound: false);
            if (RimCoopSession.IsHost)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();

            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "choose",
                ["kind"] = "float_menu",
                ["typeName"] = fullTypeName,
                ["chosenIndex"] = chosenIdx,
                ["chosenLabel"] = chosenText,
                ["targetingActive"] = Find.Targeter?.IsTargeting == true
            };
        }

        if (target is Dialog_NodeTree nt)
        {
            var node = AgentPerception.NodeTreeCurNodeField?.GetValue(nt) as DiaNode;
            var options = node?.options;
            if (options == null || options.Count == 0)
                return AgentHttpMcpServer.ErrorJson("Dialog_NodeTree has no options on current node.");

            var entries = new List<(string Text, bool Disabled)>(options.Count);
            for (int i = 0; i < options.Count; i++)
            {
                var o = options[i];
                entries.Add(o != null ? (AgentPerception.ReadDiaOptionText(o), o.disabled) : (string.Empty, true));
            }

            int chosenIdx = SelectDialogOptionIndex(entries, optionIndex, optionLabel);
            if (chosenIdx < 0)
                return AgentHttpMcpServer.ErrorJson($"No enabled option matched optionIndex={optionIndex}, optionLabel='{optionLabel}'.");

            var opt = options[chosenIdx];
            if (opt == null || opt.disabled)
                return AgentHttpMcpServer.ErrorJson($"Option {chosenIdx} is disabled ({opt?.disabledReason ?? "unavailable"}).");

            string chosenText = entries[chosenIdx].Text;
            if (opt.dialog == null)
                opt.dialog = nt;
            AgentPerception.DiaOptionActivateMethod?.Invoke(opt, null);
            if (RimCoopSession.IsHost)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();

            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "choose",
                ["kind"] = "node_tree",
                ["typeName"] = fullTypeName,
                ["chosenIndex"] = chosenIdx,
                ["chosenLabel"] = chosenText,
                ["dialogStillOpen"] = Find.WindowStack?.IsOpen(nt) == true,
                ["paused"] = Find.TickManager?.Paused == true,
                ["pausedReason"] = AgentPerception.ComputePausedReason(),
                ["remainingBlockingDialogs"] = AgentPerception.CaptureDialogs(blockingOnly: true)
            };
        }

        if (target is Dialog_MessageBox mb)
        {
            var buttons = new List<(string Slot, string Text, Action? Callback, bool Close)>(3);
            if (!string.IsNullOrWhiteSpace(mb.buttonAText))
                buttons.Add(("A", mb.buttonAText.StripTags().Trim(), mb.buttonAAction, true));
            if (!string.IsNullOrWhiteSpace(mb.buttonBText))
                buttons.Add(("B", mb.buttonBText.StripTags().Trim(), mb.buttonBAction, true));
            if (!string.IsNullOrWhiteSpace(mb.buttonCText))
                buttons.Add(("C", mb.buttonCText.StripTags().Trim(), mb.buttonCAction, mb.buttonCClose));

            var entries = buttons.Select(static b => (b.Text, false)).ToList();
            int chosenIdx = SelectDialogOptionIndex(entries, optionIndex, optionLabel);
            if (chosenIdx < 0)
                return AgentHttpMcpServer.ErrorJson($"No message box button matched optionIndex={optionIndex}, optionLabel='{optionLabel}'.");

            var chosen = buttons[chosenIdx];
            chosen.Callback?.Invoke();
            if (chosen.Close)
                mb.Close(doCloseSound: false);
            if (RimCoopSession.IsHost)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();

            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "choose",
                ["kind"] = "message_box",
                ["typeName"] = fullTypeName,
                ["chosenIndex"] = chosenIdx,
                ["chosenSlot"] = chosen.Slot,
                ["chosenLabel"] = chosen.Text,
                ["paused"] = Find.TickManager?.Paused == true,
                ["pausedReason"] = AgentPerception.ComputePausedReason(),
                ["remainingBlockingDialogs"] = AgentPerception.CaptureDialogs(blockingOnly: true)
            };
        }

        return AgentHttpMcpServer.ErrorJson($"Dialog '{target.GetType().Name}' does not support choose.");
    }

    private static JsonObject AdjustTransferableDialog(JsonObject args)
    {
        var target = ResolveTargetDialog(
            args,
            static w => AgentPerception.TryGetTransferableDialogInfo(w, out _, out _),
            out string resolveErr);
        if (target == null || !AgentPerception.TryGetTransferableDialogInfo(target, out var list, out _))
            return AgentHttpMcpServer.ErrorJson(string.IsNullOrEmpty(resolveErr) ? "No open Transferable dialog found." : resolveErr);
        if (list == null)
            return AgentHttpMcpServer.ErrorJson("Transferable list is empty.");

        int itemIdx = AgentPerception.ReadInt(args, "itemIndex", -1);
        string query = AgentPerception.ReadString(args, "itemQuery").Trim();
        int count = AgentPerception.ReadInt(args, "count", 0);

        TransferableOneWay? match = null;
        if (itemIdx >= 0 && itemIdx < list.Count)
        {
            match = list[itemIdx];
        }
        else if (!string.IsNullOrEmpty(query))
        {
            match = list.FirstOrDefault(t => t != null &&
                (string.Equals(t.ThingDef?.defName, query, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(t.LabelCap.ToString(), query, StringComparison.OrdinalIgnoreCase)))
                ?? list.FirstOrDefault(t => t != null &&
                ((t.ThingDef?.defName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                 t.LabelCap.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        if (match == null)
            return AgentHttpMcpServer.ErrorJson($"Transferable matching itemIndex={itemIdx}, itemQuery='{query}' not found.");

        int clamped = Math.Clamp(count, match.GetMinimumToTransfer(), match.GetMaximumToTransfer());
        match.AdjustTo(clamped);
        if (target is Dialog_FormCaravan fc)
            AgentPerception.FormCaravanNotifyChangedMethod?.Invoke(fc, null);

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "adjust_transferable",
            ["dialogType"] = target.GetType().Name,
            ["label"] = match.LabelCap.ToString(),
            ["countToTransfer"] = match.CountToTransfer,
            ["maxCount"] = match.GetMaximumToTransfer()
        };
    }

    private static void SetNameContextField(IList nameContexts, string textboxName, string newValue)
    {
        for (int i = 0; i < nameContexts.Count; i++)
        {
            var ctxObj = nameContexts[i];
            if (ctxObj == null) continue;
            var t = ctxObj.GetType();
            string? boxName = t.GetField("textboxName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(ctxObj) as string;
            if (string.Equals(boxName, textboxName, StringComparison.Ordinal))
            {
                t.GetField("current", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(ctxObj, newValue);
                return;
            }
        }
    }

    /// <summary>Resolve one enabled option without redirecting a stale or ambiguous choice.</summary>
    public static int SelectDialogOptionIndex(
        IReadOnlyList<(string Text, bool Disabled)> options,
        int optionIndex,
        string optionLabel) =>
        SelectUniqueLabel(options.Count, optionIndex, optionLabel, false,
            i => (options[i].Text, string.Empty, options[i].Disabled));

    private static int DismissSafeBlockingDialogs()
    {
        var windows = Find.WindowStack?.Windows;
        if (windows == null) return 0;
        var targets = windows.Where(static w => w != null && w.forcePause && AgentPerception.IsSafeToDismissDialog(w)).ToList();
        for (int i = 0; i < targets.Count; i++)
            targets[i].Close(doCloseSound: false);
        return targets.Count;
    }

    internal static bool TrySetPawnDraftedViaPlayerPath(Pawn pawn, bool targetDraft, out string error)
    {
        error = string.Empty;
        if (pawn.drafter == null)
        {
            error = "Pawn cannot be drafted.";
            return false;
        }
        if (pawn.Drafted == targetDraft)
            return true;

        var (commands, _) = CollectVisibleGizmos(pawn, isWorldObject: false, selectTemporarily: false);
        var draftToggle = commands
            .OfType<Command_Toggle>()
            .FirstOrDefault(g => !g.Disabled && g.hotKey == KeyBindingDefOf.Command_ColonistDraft);

        if (draftToggle != null)
        {
            Find.Selector?.ClearSelection();
            Find.Selector?.Select(pawn, playSound: false, forceDesignatorDeselect: false);
            using (new MirrorWorldViewScope(wantWorldView: false))
            {
                draftToggle.ProcessInput(new Event { type = EventType.MouseDown, button = 0 });
            }
            return true;
        }

        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            error = "Draft gizmo is currently unavailable for this pawn.";
            return false;
        }

        pawn.drafter.Drafted = targetDraft;
        return true;
    }

    internal readonly struct MirrorWorldViewScope : IDisposable
    {
        private readonly WorldRenderer? _renderer;
        private readonly WorldRenderMode _previousMode;
        private readonly bool _changed;

        public MirrorWorldViewScope(bool wantWorldView)
        {
            _renderer = null;
            _previousMode = WorldRenderMode.None;
            _changed = false;
            if (!MirrorWorldBootstrap.IsCurrentGameMirror)
                return;
            var renderer = Find.World?.renderer;
            if (renderer == null)
                return;
            var targetMode = wantWorldView ? WorldRenderMode.Planet : WorldRenderMode.None;
            if (renderer.wantedMode == targetMode)
                return;
            _renderer = renderer;
            _previousMode = renderer.wantedMode;
            renderer.wantedMode = targetMode;
            _changed = true;
        }

        public void Dispose()
        {
            if (_changed && _renderer != null)
                _renderer.wantedMode = _previousMode;
        }
    }

    internal static void NotifyHostThingMutated(Thing thing, Map? map)
    {
        if (!RimCoopSession.IsHost || thing == null || map == null || !thing.Spawned)
            return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, map);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    internal static int SelectGizmoIndex(IReadOnlyList<Gizmo> gizmos, int index, string label, string typeName)
    {
        bool byType = !string.IsNullOrEmpty(typeName);
        return SelectUniqueLabel(gizmos.Count, index, label, byType, i =>
        {
            var gizmo = gizmos[i];
            if (byType && gizmo.GetType().FullName != typeName) return null;
            if (gizmo is Command command)
                return (GetCommandDisplayLabel(command), command.defaultLabel ?? string.Empty, command.Disabled);
            string title = AgentPerception.GizmoSliderTitleProp?.GetValue(gizmo) as string ?? string.Empty;
            return (title, string.Empty, gizmo.Disabled);
        });
    }

    internal static int SelectGizmoMatchIndex(
        IReadOnlyList<(string Label, string DefaultLabel, bool Disabled)> gizmos, string query) =>
        SelectUniqueLabel(gizmos.Count, -1, query, false, i => gizmos[i]);

    private static int SelectUniqueLabel(int count, int index, string query, bool byType,
        Func<int, (string Label, string DefaultLabel, bool Disabled)?> candidate)
    {
        string q = query?.Trim() ?? string.Empty;
        if (index < -1 || index >= count || (index < 0 && !byType && q.Length == 0)) return -1;

        int Score(string? text)
        {
            if (q.Length == 0) return 3;
            if (string.IsNullOrWhiteSpace(text)) return 0;
            text = text.Trim();
            if (text.Equals(q, StringComparison.OrdinalIgnoreCase)) return 3;
            if (text.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 2;
            return text.Contains(q, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        }

        int best = 0, result = -1;
        int end = index >= 0 ? index + 1 : count;
        for (int i = Math.Max(0, index); i < end; i++)
        {
            if (candidate(i) is not { } item) continue;
            int score = Math.Max(Score(item.Label), Score(item.DefaultLabel));
            if (index >= 0) return score == 3 && !item.Disabled ? i : -1;
            if (score == 0 || score < best) continue;
            // A disabled exact match still outranks an unrelated enabled prefix.
            result = score == best || item.Disabled ? -1 : i;
            best = score;
        }
        return result;
    }

    internal static bool IsDevOnlyGizmo(Command cmd)
    {
        string label = cmd.defaultLabel ?? string.Empty;
        return label.StartsWith("DEV:", StringComparison.OrdinalIgnoreCase) ||
               label.StartsWith("Debug:", StringComparison.OrdinalIgnoreCase);
    }

    internal static (List<Command> Commands, List<Gizmo_Slider> Sliders) CollectVisibleGizmos(
        ISelectable target,
        bool isWorldObject,
        bool selectTemporarily)
    {
        var commands = new List<Command>(16);
        var sliders = new List<Gizmo_Slider>(4);

        var selector = Find.Selector;
        var worldSelector = Find.WorldSelector;
        List<object>? priorSelection = null;
        List<WorldObject>? priorWorldSelection = null;
        bool swappedSelection = false;
        bool swappedWorldSelection = false;
        if (isWorldObject && target is WorldObject targetWo && selectTemporarily && worldSelector != null &&
            !ReferenceEquals(worldSelector.SingleSelectedObject, targetWo))
        {
            priorWorldSelection = new List<WorldObject>(worldSelector.SelectedObjects);
            worldSelector.ClearSelection();
            worldSelector.Select(targetWo, playSound: false);
            swappedWorldSelection = true;
        }
        else if (!isWorldObject && selectTemporarily && selector != null && !ReferenceEquals(selector.SingleSelectedObject, target))
        {
            priorSelection = new List<object>(selector.SelectedObjectsListForReading);
            selector.ClearSelection();
            selector.Select(target, playSound: false, forceDesignatorDeselect: false);
            swappedSelection = true;
        }

        try
        {
            IEnumerable<Gizmo>? raw = target is WorldObject wo ? wo.GetGizmos() : target.GetGizmos();
            if (raw == null) return (commands, sliders);
            foreach (var current in raw)
            {
                if (current is Command cmd && cmd.Visible && !IsDevOnlyGizmo(cmd))
                    commands.Add(cmd);
                else if (current is Gizmo_Slider gs && gs.Visible)
                    sliders.Add(gs);
            }
        }
        finally
        {
            if (swappedWorldSelection && worldSelector != null && priorWorldSelection != null)
            {
                worldSelector.ClearSelection();
                for (int i = 0; i < priorWorldSelection.Count; i++)
                {
                    if (RemoteActionContext.IsSelectionObjectAlive(priorWorldSelection[i]))
                        worldSelector.Select(priorWorldSelection[i], playSound: false);
                }
            }
            if (swappedSelection && selector != null && priorSelection != null)
            {
                selector.ClearSelection();
                for (int i = 0; i < priorSelection.Count; i++)
                {
                    if (RemoteActionContext.IsSelectionObjectAlive(priorSelection[i]))
                        selector.Select(priorSelection[i], playSound: false, forceDesignatorDeselect: false);
                }
            }
        }

        return (commands, sliders);
    }

    public static string GetCommandDisplayLabel(Command cmd)
    {
        string? raw = cmd.Label;
        if (!string.IsNullOrWhiteSpace(raw))
            return raw.CapitalizeFirst();
        if (!string.IsNullOrWhiteSpace(cmd.defaultLabel))
            return cmd.defaultLabel.CapitalizeFirst();
        if (cmd is Command_VerbTarget vt)
        {
            string? equip = vt.verb?.EquipmentSource?.LabelCap.ToString();
            if (!string.IsNullOrWhiteSpace(equip))
                return equip;
            string? verbLabel = vt.verb?.verbProps?.label;
            if (!string.IsNullOrWhiteSpace(verbLabel))
                return verbLabel.CapitalizeFirst();
        }
        return cmd.GetType().Name;
    }

    public static string GetCommandDisplayDesc(Command cmd)
    {
        string? raw = cmd.Desc;
        if (string.IsNullOrWhiteSpace(raw))
            raw = cmd.defaultDesc;
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        string trimmed = raw.Trim();
        return trimmed.Length > 360 ? trimmed.Substring(0, 360) + "..." : trimmed;
    }

    public static bool IsDirectlyInvokableCommand(Command cmd)
    {
        if (cmd is Command_Action ca && ca.action == null)
        {
            var processInput = cmd.GetType().GetMethod(nameof(Gizmo.ProcessInput), new[] { typeof(Event) });
            if (processInput?.DeclaringType == typeof(Command_Action))
                return false;
        }
        if (cmd is Command_Toggle ct && ct.toggleAction == null)
        {
            var processInput = cmd.GetType().GetMethod(nameof(Gizmo.ProcessInput), new[] { typeof(Event) });
            if (processInput?.DeclaringType == typeof(Command_Toggle))
                return false;
        }
        return true;
    }

    private static readonly FieldInfo? PlacingRotField =
        typeof(Designator_Place).GetField("placingRot", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    private static void SetDesignatorRotation(Designator_Place des, Rot4 rot)
    {
        PlacingRotField?.SetValue(des, rot);
    }
}
