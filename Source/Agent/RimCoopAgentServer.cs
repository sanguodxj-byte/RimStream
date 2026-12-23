using System.Text.Json.Nodes;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimCoop.UI;
using RimWorld;
using Verse;

namespace RimCoop.Agent;

/// <summary>
/// Native RimCoop localhost Agent API facade (HTTP JSON + MCP Streamable HTTP).
/// Zero dependency on GABS or RimBridgeServer; disabled by default unless enabled in settings or CLI.
/// </summary>
public static class RimCoopAgentServer
{
    public const int DefaultPort = 27481;

    private static readonly object LifecycleGate = new();
    private static readonly AgentPolicy PolicyInstance = new();
    private static readonly AgentEventStream EventStream = new();

    private static AgentHttpMcpServer? _server;
    private static bool _eventsWired;
    private static long _lastScanMs;
    private static readonly HashSet<int> SeenLetterIds = new();
    private static readonly HashSet<int> DownedPawnIds = new();
    private static readonly HashSet<int> DeadPawnIds = new();
    private static bool _lastWorldReady;

    static RimCoopAgentServer()
    {
        PolicyInstance.SetRemoteSpectatorCheck(
            static () => MirrorWorldBootstrap.IsCurrentGameMirror && CoopPresenceManager.IsLocalSpectator);
    }

    public static AgentPolicy Policy => PolicyInstance;
    public static AgentEventStream Events => EventStream;
    public static bool IsRunning => _server?.IsRunning == true;
    public static int BoundPort => _server?.BoundPort ?? 0;

    public static void ConfigureFromStartup()
    {
        bool testMode = GenCommandLine.CommandLineArgPassed("rimcoop-agent-test");
        string cliMode = GenCommandLine.TryGetCommandLineArg("rimcoop-agent-mode", out string rawMode)
            ? rawMode
            : RimCoopMod.Settings.AgentCompanionMode;
        if (!AgentPolicy.TryParseMode(cliMode, out var mode))
            mode = AgentCompanionMode.CoopPlayer;

        PolicyInstance.Reset(mode, testMode);
        if (!testMode)
            RimCoopMod.SyncPolicyFromSettings();
        string token = GenCommandLine.TryGetCommandLineArg("rimcoop-agent-token", out string cliToken)
            ? cliToken
            : RimCoopMod.Settings.AgentAuthToken;

        int port = 0;
        if (GenCommandLine.TryGetCommandLineArg("rimcoop-agent-port", out string cliPortStr) &&
            int.TryParse(cliPortStr, out int cliPort) && cliPort >= 1024 && cliPort <= 65535)
        {
            port = cliPort;
        }
        else if (RimCoopMod.Settings.EnableAgentApi)
        {
            port = Math.Clamp(RimCoopMod.Settings.AgentPort, 1024, 65535);
        }

        if (port > 0)
            Start(port, token, testMode);
    }

    public static void ApplySettings()
    {
        if (GenCommandLine.TryGetCommandLineArg("rimcoop-agent-port", out _))
            return;

        RimCoopMod.SyncPolicyFromSettings();
        if (AgentPolicy.TryParseMode(RimCoopMod.Settings.AgentCompanionMode, out var mode))
            PolicyInstance.TryUpdate(new JsonObject { ["mode"] = AgentPolicy.FormatMode(mode) }, out _);
        if (RimCoopMod.Settings.EnableAgentApi)
        {
            int targetPort = Math.Clamp(RimCoopMod.Settings.AgentPort, 1024, 65535);
            if (!IsRunning || BoundPort != targetPort)
                Start(targetPort, RimCoopMod.Settings.AgentAuthToken, PolicyInstance.TestDiagnosticsEnabled);
        }
        else if (IsRunning)
        {
            Stop();
        }
    }

    public static void Start(int port, string? bearerToken = null, bool testDiagnostics = false)
    {
        lock (LifecycleGate)
        {
            PolicyInstance.SetTestDiagnosticsEnabled(testDiagnostics);
            WireSessionEventsLocked();

            _server?.Dispose();
            var server = new AgentHttpMcpServer(() => PolicyInstance.TestDiagnosticsEnabled);
            RegisterAllTools(server);
            try
            {
                server.Start(port, bearerToken);
                _server = server;
                Log.Message($"[RimCoop.Agent] Listening on http://127.0.0.1:{server.BoundPort} (HTTP JSON + MCP /mcp, mode={PolicyInstance.CaptureSnapshot().Mode}, testMode={testDiagnostics}).");
            }
            catch (Exception ex)
            {
                server.Dispose();
                Log.Warning($"[RimCoop.Agent] Failed to start on 127.0.0.1:{port}: {ex.Message}");
            }
        }
    }

    public static void Stop()
    {
        lock (LifecycleGate)
        {
            if (_server != null)
            {
                int oldPort = _server.BoundPort;
                _server.Dispose();
                _server = null;
                Log.Message($"[RimCoop.Agent] Stopped (port {oldPort}).");
            }
        }
    }

    internal static void PumpOnMainThread()
    {
        var server = _server;
        if (server == null || !server.IsRunning)
            return;

        server.PumpMainThread(8);

        long nowMs = Environment.TickCount64;
        if (nowMs - _lastScanMs >= 500)
        {
            _lastScanMs = nowMs;
            SampleWorldEvents();
        }
    }

    private static void WireSessionEventsLocked()
    {
        if (_eventsWired) return;
        _eventsWired = true;

        CoopPresenceManager.ChatReceived += msg =>
        {
            EventStream.Publish("chat", $"{msg.SenderName}: {msg.Text}", CurrentTick(), new JsonObject
            {
                ["chatSeq"] = msg.Sequence,
                ["senderPeerId"] = msg.SenderPeerId,
                ["senderName"] = msg.SenderName,
                ["text"] = msg.Text
            });
        };

        CoopPresenceManager.PingReceived += pg =>
        {
            string summary = string.IsNullOrWhiteSpace(pg.Label)
                ? $"{pg.SenderName} pinged ({(int)pg.PosX}, {(int)pg.PosZ})."
                : $"{pg.SenderName} pinged ({(int)pg.PosX}, {(int)pg.PosZ}): {pg.Label}";
            EventStream.Publish("ping", summary, CurrentTick(), new JsonObject
            {
                ["senderPeerId"] = pg.SenderPeerId,
                ["senderName"] = pg.SenderName,
                ["mapId"] = pg.MapId,
                ["x"] = (int)pg.PosX,
                ["z"] = (int)pg.PosZ,
                ["label"] = pg.Label
            });
        };

        RimCoopSession.HostPeerAuthenticated += peer =>
        {
            EventStream.Publish("peer_joined", $"Peer #{peer.PeerId} ({peer.PlayerName}) joined.", CurrentTick(), new JsonObject
            {
                ["peerId"] = peer.PeerId,
                ["name"] = peer.PlayerName
            });
        };

        RimCoopSession.HostPeerDisconnected += peerId =>
        {
            EventStream.Publish("peer_left", $"Peer #{peerId} disconnected.", CurrentTick(), new JsonObject
            {
                ["peerId"] = peerId
            });
        };

        RimCoopSession.ClientAuthenticated += welcome =>
        {
            EventStream.Publish("connected", $"Connected to host as peer #{welcome.AssignedPeerId}.", CurrentTick(), new JsonObject
            {
                ["peerId"] = welcome.AssignedPeerId,
                ["epoch"] = welcome.HostEpoch
            });
        };

        RimCoopSession.ClientDisconnected += gen =>
        {
            EventStream.Publish("disconnected", "Disconnected from host.", CurrentTick(), new JsonObject
            {
                ["generation"] = gen
            });
        };
    }

    private static void SampleWorldEvents()
    {
        if (!PlayDataLoader.Loaded) return;

        bool worldReady = AgentPerception.IsWorldPlayable();
        if (worldReady != _lastWorldReady)
        {
            _lastWorldReady = worldReady;
            if (worldReady)
            {
                EventStream.Publish("world_ready", "Colony world is loaded and ready.", CurrentTick());
            }
            else
            {
                SeenLetterIds.Clear();
                DownedPawnIds.Clear();
                DeadPawnIds.Clear();
            }
        }

        if (!worldReady) return;

        var letters = Find.LetterStack?.LettersListForReading;
        if (letters != null)
        {
            for (int i = 0; i < letters.Count; i++)
            {
                var l = letters[i];
                if (l != null && SeenLetterIds.Add(l.ID))
                {
                    EventStream.Publish("letter", l.Label.ToString(), CurrentTick(), new JsonObject
                    {
                        ["letterId"] = l.ID,
                        ["def"] = l.def?.defName ?? string.Empty,
                        ["label"] = l.Label.ToString()
                    });
                }
            }
        }

        var map = AgentPerception.ResolveMap(null);
        var colonists = map?.mapPawns?.FreeColonists;
        if (colonists != null)
        {
            for (int i = 0; i < colonists.Count; i++)
            {
                var p = colonists[i];
                if (p == null) continue;
                if (p.Dead)
                {
                    if (DeadPawnIds.Add(p.thingIDNumber))
                        EventStream.Publish("pawn_dead", $"{p.LabelShortCap} died.", CurrentTick(), new JsonObject { ["pawnId"] = p.thingIDNumber, ["name"] = p.LabelShortCap });
                }
                else if (p.Downed)
                {
                    if (DownedPawnIds.Add(p.thingIDNumber))
                        EventStream.Publish("pawn_downed", $"{p.LabelShortCap} is downed.", CurrentTick(), new JsonObject { ["pawnId"] = p.thingIDNumber, ["name"] = p.LabelShortCap, ["x"] = p.Position.x, ["z"] = p.Position.z });
                }
                else if (DownedPawnIds.Remove(p.thingIDNumber))
                {
                    EventStream.Publish("pawn_recovered", $"{p.LabelShortCap} recovered from downed state.", CurrentTick(), new JsonObject { ["pawnId"] = p.thingIDNumber, ["name"] = p.LabelShortCap });
                }
            }
        }
    }

    private static int CurrentTick() => Current.Game != null ? (Find.TickManager?.TicksGame ?? 0) : 0;

    internal static void RegisterAllTools(AgentHttpMcpServer server)
    {
        // --- Session ---
        server.RegisterTool(new AgentToolDefinition
        {
            Name = "get_session_status",
            Description = "Read current RimCoop multiplayer session status, role, latency, mirror readiness, online player roster, pending join approvals, and active companion policy.",
            ReadOnly = true,
            RequiresTestMode = false,
            InputSchema = EmptySchema(),
            Handler = _ => AgentPerception.GetSessionStatus(PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "host_start",
            Description = "Start hosting a RimCoop multiplayer room on the specified port.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["port"] = IntProp("TCP port (1024-65535, default from settings)"),
                ["loopbackOnly"] = BoolProp("Bind 127.0.0.1 only"),
                ["autoApproveJoin"] = BoolProp("Automatically approve verified players"),
                ["playerName"] = StrProp("Optional display name override")
            }),
            Handler = args => AgentGameplayActions.HostStart(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "join_room",
            Description = "Connect as a RimCoop client to a host address and port.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["host"] = StrProp("Host IP or hostname"),
                ["port"] = IntProp("Host TCP port (default 27480)"),
                ["playerName"] = StrProp("Optional display name override")
            }, "host"),
            Handler = args => AgentGameplayActions.JoinRoom(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "stop_session",
            Description = "Stop hosting or disconnect from the active RimCoop room.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = EmptySchema(),
            Handler = _ => AgentGameplayActions.StopSession(PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "manage_save",
            Description = "List, load, or save colonies inside the active RimWorld save folder (Host/standalone only for load/save).",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("list | load | save"),
                ["saveName"] = StrProp("Save file name without .rws extension (for load/save)"),
                ["limit"] = IntProp("Max saves to list (1-200)")
            }, "action"),
            Handler = args => AgentGameplayActions.ManageSave(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "manage_peer",
            Description = "Host-only room management: approve_all, approve_peer, set_spectator, or kick.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("approve_all | approve_peer | set_spectator | kick"),
                ["peerId"] = IntProp("Target peer ID"),
                ["spectator"] = BoolProp("True for spectator mode, false for full control")
            }, "action"),
            Handler = args => AgentGameplayActions.ManagePeer(args, PolicyInstance)
        });

        // --- Perception & Events ---
        server.RegisterTool(new AgentToolDefinition
        {
            Name = "get_colony_brief",
            Description = "Compact, fog-of-war-safe colony snapshot: time, weather, colonists, controlled non-colonist units (mechs/ghouls/animals), prisoners, key resources, visible threats, active Targeter/Trade/Popups, recent letters, and recent chat.",
            ReadOnly = true,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject { ["mapId"] = IntProp("Optional map uniqueID") }),
            Handler = args => AgentPerception.GetColonyBrief(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "poll_events",
            Description = "Incremental multiplayer and colony event stream since a sequence cursor (chat, pings, letters, pawn_downed/dead, peer join/leave, world_ready).",
            ReadOnly = true,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["sinceSeq"] = IntProp("Return events with seq > sinceSeq"),
                ["limit"] = IntProp("Max events to return (1-200)"),
                ["types"] = StrProp("Optional comma-separated event type filter")
            }),
            Handler = args => EventStream.Poll(
                AgentPerception.ReadLong(args, "sinceSeq", 0),
                AgentPerception.ReadInt(args, "limit", 50),
                AgentPerception.ReadString(args, "types"))
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "get_presence",
            Description = "Read online teammates' camera positions, remote cursors, selected targets, and active map pings.",
            ReadOnly = true,
            RequiresTestMode = false,
            InputSchema = EmptySchema(),
            Handler = _ => AgentPerception.GetPresence()
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "get_pawn_detail",
            Description = "Inspect detailed skills, work priorities, policies (apparel/food/drug/reading), medCare, equipment, apparel, inventory, hediffs, medical bills, and prisoner status for a visible pawn.",
            ReadOnly = true,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["pawnId"] = IntProp("Pawn thingIDNumber (alias: thingId)"),
                ["thingId"] = IntProp("Optional alias for pawnId"),
                ["mapId"] = IntProp("Optional map uniqueID")
            }),
            Handler = args => AgentPerception.GetPawnDetail(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "scan_map",
            Description = "Bounded, fog-of-war-safe local map scan around (x, z) within radius (1-30) returning terrain summary (including fogged count), pawns, buildings, items, plants, and zones.",
            ReadOnly = true,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["x"] = IntProp("Center cell X"),
                ["z"] = IntProp("Center cell Z"),
                ["radius"] = IntProp("Scan radius (1-30, default 12)"),
                ["filter"] = StrProp("all | pawns | hostiles | buildings | items | plants"),
                ["maxItems"] = IntProp("Max items per category (1-200)")
            }),
            Handler = AgentPerception.ScanMap
        });

        // --- Companion Social & Presence ---
        server.RegisterTool(new AgentToolDefinition
        {
            Name = "get_chat",
            Description = "Read multiplayer chat messages incrementally using sinceSeq.",
            ReadOnly = true,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["sinceSeq"] = IntProp("Return chat messages with seq > sinceSeq"),
                ["limit"] = IntProp("Max messages (1-128)")
            }),
            Handler = AgentGameplayActions.GetChat
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "send_chat",
            Description = "Send a multiplayer chat message to all players in the active RimCoop room.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject { ["text"] = StrProp("UTF-8 chat message text") }, "text"),
            Handler = AgentGameplayActions.SendChat
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "ping_map",
            Description = "Send a teammate-visible map ping marker at cell (x, z) with an optional label.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["x"] = IntProp("Target cell X"),
                ["z"] = IntProp("Target cell Z"),
                ["label"] = StrProp("Optional short ping label (max 48 chars)"),
                ["moveCursor"] = BoolProp("Also move virtual cursor to the pinged cell (default true)")
            }, "x", "z"),
            Handler = AgentGameplayActions.PingMap
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "control_cursor",
            Description = "Move/click/clear teammate-visible AI virtual cursor or pan the local camera.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("move | click | clear | pan_camera"),
                ["x"] = IntProp("Cell X"),
                ["z"] = IntProp("Cell Z"),
                ["label"] = StrProp("Optional cursor action label"),
                ["rightClick"] = BoolProp("Right-click ripple for click action"),
                ["durationMs"] = IntProp("Easing duration in ms (0-2000)")
            }, "action"),
            Handler = AgentGameplayActions.ControlCursor
        });

        // --- Gameplay Actions (Legitimate Player Paths) ---
        server.RegisterTool(new AgentToolDefinition
        {
            Name = "pawn_action",
            Description = "Control one or more player pawns (colonists, mechs, ghouls, animals) via legitimate player paths: draft, undraft, move, list_float_menu, execute_float_menu (via FloatMenuOption.Chosen relay), drop_item, or consume_item.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["pawnId"] = IntProp("Primary player pawn thingIDNumber (alias: thingId)"),
                ["thingId"] = IntProp("Optional alias for pawnId"),
                ["pawnIds"] = IntArrayProp("Optional squad array of player pawn thingIDNumbers"),
                ["action"] = StrProp("draft | undraft | move | list_float_menu | execute_float_menu | drop_item | consume_item"),
                ["x"] = IntProp("Target cell X"),
                ["z"] = IntProp("Target cell Z"),
                ["queue"] = BoolProp("Queue movement order (Shift+Right-Click equivalent)"),
                ["targetThingId"] = IntProp("Optional target thingIDNumber for float menu or drop/consume item"),
                ["itemDefName"] = StrProp("Optional ThingDef defName or label for drop_item / consume_item"),
                ["optionIndex"] = IntProp("Float menu option index to execute"),
                ["optionLabel"] = StrProp("Float menu option label match (exact > prefix > substring)")
            }, "action"),
            Handler = args => AgentGameplayActions.PawnAction(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "work_and_policy",
            Description = "List available colony policies/areas or adjust a colonist's work priority (single or batch), hourly timetable, allowed area, and apparel/food/drug/reading policies.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("Optional: set (default) | list_policies"),
                ["pawnId"] = IntProp("Player pawn thingIDNumber (alias: thingId)"),
                ["thingId"] = IntProp("Optional alias for pawnId"),
                ["workType"] = StrProp("WorkTypeDef defName (e.g. Construction, Cooking, Doctor)"),
                ["priority"] = IntProp("Work priority (0-4)"),
                ["workEdits"] = StrProp("Batch comma-separated edits e.g. 'Doctor:1,Construction:2,Hauling:3'"),
                ["timeAssignment"] = StrProp("TimeAssignmentDef defName (Anything, Work, Joy, Sleep, Meditate)"),
                ["hourStart"] = IntProp("Start hour 0-23"),
                ["hourEnd"] = IntProp("End hour 0-23"),
                ["areaLabel"] = StrProp("Allowed area label or 'Unrestricted'"),
                ["apparelPolicy"] = StrProp("ApparelPolicy label"),
                ["foodPolicy"] = StrProp("FoodPolicy label"),
                ["drugPolicy"] = StrProp("DrugPolicy label"),
                ["readingPolicy"] = StrProp("ReadingPolicy label")
            }),
            Handler = args => AgentGameplayActions.WorkAndPolicy(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "build_and_zone",
            Description = "List unlocked Architect buildables, check placement, place blueprints (enforcing Architect visibility & tech/research locks), unforbid/forbid items, designate deconstruct/uninstall/cancel/mine/haul/cut_plants/harvest/hunt/tame/slaughter/strip/claim/open/smooth_surface/plan, create/expand/shrink/delete stockpile & growing zones, manage home/roof areas, or set_plant crop on growing zones & hydroponics.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("list_buildables | check_place | place_blueprint | unforbid | forbid | deconstruct | uninstall | cancel | mine | haul | cut_plants | harvest | hunt | tame | slaughter | strip | claim | open | smooth_surface | plan | remove_plan | create_stockpile | create_growing_zone | shrink_zone | delete_zone | expand_home | clear_home | build_roof | remove_roof | ignore_roof | set_plant"),
                ["category"] = StrProp("Optional DesignationCategoryDef filter for list_buildables"),
                ["query"] = StrProp("Optional defName/label substring filter for list_buildables"),
                ["limit"] = IntProp("Max results for list_buildables (1-200, default 80)"),
                ["defName"] = StrProp("BuildableDef defName for check_place / place_blueprint (or plant ThingDef alias for set_plant)"),
                ["plantDefName"] = StrProp("Plant ThingDef defName for set_plant (e.g. Plant_Rice, Plant_Healroot, Plant_Corn)"),
                ["stuffDefName"] = StrProp("Optional stuff ThingDef defName (e.g. WoodLog, Steel)"),
                ["zoneId"] = IntProp("Optional Zone ID for set_plant or expanding an existing zone"),
                ["thingId"] = IntProp("Optional Building_PlantGrower thingIDNumber for set_plant"),
                ["x"] = IntProp("Origin cell X"),
                ["z"] = IntProp("Origin cell Z"),
                ["width"] = IntProp("Rect width (1-40, default 1)"),
                ["height"] = IntProp("Rect height (1-40, default 1)"),
                ["rotation"] = IntProp("Rotation 0-3 (North/East/South/West)")
            }, "action"),
            Handler = args => AgentGameplayActions.BuildAndZone(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "manage_bills",
            Description = "List, add, configure (repeatMode, skillMin/Max, ingredientRadius, ingredient filter), reorder, remove, or suspend production bills on a workbench.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["workbenchId"] = IntProp("Workbench thingIDNumber (alias: thingId)"),
                ["thingId"] = IntProp("Optional alias for workbenchId"),
                ["action"] = StrProp("list | add | configure | reorder | remove | suspend"),
                ["recipeDefName"] = StrProp("RecipeDef defName for add"),
                ["repeatMode"] = StrProp("RepeatCount | TargetCount | Forever"),
                ["count"] = IntProp("Repeat or target count"),
                ["billIndex"] = IntProp("Bill index for configure / reorder / remove / suspend"),
                ["offset"] = IntProp("Reorder offset (-1 up, +1 down)"),
                ["pauseWhenSatisfied"] = BoolProp("Pause when targetCount is reached"),
                ["unpauseWhenYouHave"] = IntProp("Unpause threshold when paused"),
                ["skillMin"] = IntProp("Minimum crafter skill 0-20"),
                ["skillMax"] = IntProp("Maximum crafter skill 0-20"),
                ["ingredientRadius"] = NumProp("Ingredient search radius (1-999)"),
                ["allowIngredientDef"] = StrProp("ThingDef defName to allow in bill ingredientFilter"),
                ["disallowIngredientDef"] = StrProp("ThingDef defName to disallow in bill ingredientFilter"),
                ["suspended"] = BoolProp("Suspended state for suspend action")
            }, "action"),
            Handler = args => AgentGameplayActions.ManageBills(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "use_gizmo",
            Description = "List or trigger visible non-debug gizmos, right-click gizmo sub-menus, or adjust Gizmo_Slider bars on a Thing, Pawn, Zone, or WorldObject.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["thingId"] = IntProp("Target thingIDNumber (alias: pawnId)"),
                ["pawnId"] = IntProp("Optional alias for thingId"),
                ["zoneId"] = IntProp("Optional Zone ID on current map"),
                ["worldObjectId"] = IntProp("Optional WorldObject ID (e.g. Caravan)"),
                ["action"] = StrProp("list | trigger | list_right_click | right_click | set_slider"),
                ["index"] = IntProp("Gizmo index (or slider index)"),
                ["sliderIndex"] = IntProp("Explicit Gizmo_Slider index for set_slider"),
                ["label"] = StrProp("Unique gizmo or slider label, exact then prefix then substring. With an index the label must match exactly."),
                ["gizmoType"] = StrProp("Exact full type name from list. Use to distinguish commands or sliders with similar labels."),
                ["optionIndex"] = IntProp("Right-click option index for right_click"),
                ["optionLabel"] = StrProp("Right-click option label match for right_click"),
                ["value"] = NumProp("Target slider value for set_slider")
            }, "action"),
            Handler = args => AgentGameplayActions.UseGizmo(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "select_target",
            Description = "Inspect, confirm, or cancel an active map Find.Targeter (weapons, abilities, psycasts, jump packs, forced mortar target) or Find.WorldTargeter (drop pods, farskip, world launches) after use_gizmo or float menu.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("inspect | confirm | cancel"),
                ["thingId"] = IntProp("Target Thing ID on current map (alias: targetThingId)"),
                ["targetThingId"] = IntProp("Optional alias for thingId"),
                ["x"] = IntProp("Target cell X on current map"),
                ["z"] = IntProp("Target cell Z on current map"),
                ["world"] = BoolProp("Force WorldTargeter when true"),
                ["tileId"] = IntProp("Target Planet tile ID for WorldTargeter"),
                ["layerId"] = IntProp("Planet layer ID (default 0)"),
                ["worldObjectId"] = IntProp("Target WorldObject ID for WorldTargeter")
            }, "action"),
            Handler = args => AgentAdvancedActions.SelectTarget(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "manage_research",
            Description = "List available research projects or select the active research project.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("list | select"),
                ["projectDefName"] = StrProp("ResearchProjectDef defName for select")
            }, "action"),
            Handler = args => AgentGameplayActions.ManageResearch(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "quests_and_letters",
            Description = "List, open, or dismiss Letters in LetterStack, and list, accept (with reward branch choiceIndex), or dismiss Quests.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("list_letters | open_letter | dismiss_letter | list_quests | accept_quest | dismiss_quest"),
                ["letterId"] = IntProp("Letter ID for open_letter / dismiss_letter"),
                ["questId"] = IntProp("Quest ID for accept_quest / dismiss_quest"),
                ["state"] = StrProp("Quest filter for list_quests: active | available | all"),
                ["choiceIndex"] = IntProp("0-based reward choice branch for accept_quest"),
                ["accepterPawnId"] = IntProp("Optional accepter colonist thingIDNumber (alias: pawnId)"),
                ["pawnId"] = IntProp("Optional alias for accepterPawnId"),
                ["limit"] = IntProp("Max quests to list (1-100)")
            }, "action"),
            Handler = args => AgentAdvancedActions.QuestsAndLetters(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "manage_storage_and_building",
            Description = "Inspect or configure stockpile/shelf/fridge StorageSettings (priority, ThingFilter allow/disallow by category/def/special/HP/quality) and building ownership (CompAssignableToPawn) or Bed prisoner/medical modes.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("inspect | set_priority | allow_all | disallow_all | set_category | set_def | set_special | set_hp_range | set_quality_range | assign_owner | unassign_owner | set_bed_mode"),
                ["zoneId"] = IntProp("Target Zone ID (e.g. Zone_Stockpile)"),
                ["thingId"] = IntProp("Target Building thingIDNumber (e.g. shelf, fridge, bed, throne)"),
                ["priority"] = StrProp("StoragePriority: Low | Normal | Preferred | Important | Critical"),
                ["categoryDefName"] = StrProp("ThingCategoryDef defName for set_category"),
                ["thingDefName"] = StrProp("ThingDef defName for set_def"),
                ["specialFilterDefName"] = StrProp("SpecialThingFilterDef defName for set_special (e.g. AllowFresh, AllowRotten)"),
                ["allow"] = BoolProp("True to allow, false to disallow"),
                ["minHp"] = NumProp("Min HP ratio 0.0 - 1.0 for set_hp_range"),
                ["maxHp"] = NumProp("Max HP ratio 0.0 - 1.0 for set_hp_range"),
                ["minQuality"] = StrProp("Min QualityCategory (Awful..Legendary) for set_quality_range"),
                ["maxQuality"] = StrProp("Max QualityCategory (Awful..Legendary) for set_quality_range"),
                ["pawnId"] = IntProp("Colonist thingIDNumber for assign_owner / unassign_owner"),
                ["forPrisoners"] = BoolProp("Set Bed prisoner mode for set_bed_mode (true => Prisoner, false => Colonist)"),
                ["forOwnerType"] = StrProp("Optional BedOwnerType for set_bed_mode: Colonist | Prisoner | Slave (takes precedence over forPrisoners)"),
                ["medical"] = BoolProp("Set Bed medical mode for set_bed_mode")
            }, "action"),
            Handler = args => AgentAdvancedActions.ManageStorageAndBuilding(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "manage_pawn_care",
            Description = "Configure prisoner/slave interaction mode (Recruit/ReduceResistance/Release/Execute), medical care category & self-tend, medical surgery bills (install prosthetics, operations), and tamed animal master/training.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("inspect | set_prisoner_mode | set_medical_care | list_surgeries | add_surgery | remove_surgery | suspend_surgery | set_animal"),
                ["pawnId"] = IntProp("Target pawn thingIDNumber (alias: thingId)"),
                ["thingId"] = IntProp("Optional alias for pawnId"),
                ["interactionMode"] = StrProp("PrisonerInteractionModeDef defName (e.g. AttemptRecruiting, ReduceResistance, Release, Execution, Enslave, Convert)"),
                ["enabled"] = BoolProp("For non-exclusive prisoner interactions"),
                ["medCare"] = StrProp("NoCare | NoMeds | HerbalOrWorse | NormalOrWorse | Best"),
                ["selfTend"] = BoolProp("Allow colonist self-tend"),
                ["hostilityResponse"] = StrProp("Ignore | Attack | Flee"),
                ["recipeDefName"] = StrProp("Medical surgery RecipeDef defName for add_surgery"),
                ["bodyPart"] = StrProp("Optional body part defName or label for add_surgery"),
                ["billIndex"] = IntProp("Surgery bill index for remove_surgery / suspend_surgery"),
                ["suspended"] = BoolProp("Suspended flag for suspend_surgery"),
                ["masterPawnId"] = IntProp("Master colonist thingIDNumber for set_animal (-1 to clear)"),
                ["followDrafted"] = BoolProp("Animal follows master when drafted"),
                ["followFieldwork"] = BoolProp("Animal follows master during fieldwork"),
                ["trainableDefName"] = StrProp("TrainableDef defName (Obedience, Release, Haul, Rescue)"),
                ["wanted"] = BoolProp("Wanted training state")
            }, "action"),
            Handler = args => AgentAdvancedActions.ManagePawnCare(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "world_and_trade",
            Description = "Inspect world map caravans/sites/orbital ships, form/reform/split/move/pause caravans, hail orbital traders via CommsConsole, and inspect/adjust/accept/cancel active TradeSession deals.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("world_summary | inspect_tile | open_form_caravan | reform_caravan | caravan_move | caravan_orders | caravan_pause | split_caravan | hail_trader | trade_inspect | trade_adjust | trade_reset | trade_accept | trade_cancel"),
                ["tileId"] = IntProp("World tile ID for inspect_tile (defaults to active map or caravan tile)"),
                ["radius"] = IntProp("Neighbor hop radius (0-2, default 1) for inspect_tile"),
                ["autoSelectTravelSupplies"] = BoolProp("For open_form_caravan: whether to auto-select travel food/medicine (default true, vanilla checkbox)"),
                ["caravanId"] = IntProp("Player Caravan WorldObject ID (alias: worldObjectId)"),
                ["worldObjectId"] = IntProp("Optional alias for caravanId"),
                ["destTileId"] = IntProp("Destination Planet tile ID"),
                ["destWorldObjectId"] = IntProp("Destination WorldObject ID"),
                ["layerId"] = IntProp("Planet layer ID (default 0)"),
                ["pawnIds"] = IntArrayProp("Colonist/animal IDs to include in open_form_caravan / reform_caravan"),
                ["sendImmediately"] = BoolProp("Attempt immediate caravan send after configuring"),
                ["optionIndex"] = IntProp("Caravan world arrival menu option index"),
                ["optionLabel"] = StrProp("Caravan world arrival menu option label"),
                ["paused"] = BoolProp("Pause state for caravan_pause"),
                ["negotiatorPawnId"] = IntProp("Negotiator colonist ID for hail_trader"),
                ["shipName"] = StrProp("Optional orbital ship name filter for hail_trader"),
                ["filter"] = StrProp("Trade list filter: all | trader | colony | changed"),
                ["query"] = StrProp("Tradeable defName or label search query"),
                ["index"] = IntProp("Tradeable index for trade_adjust"),
                ["countToTransfer"] = IntProp("Count for trade_adjust (>0 buy from trader, <0 sell to trader, 0 clear)"),
                ["maxResults"] = IntProp("Max trade items to return (1-200)")
            }, "action"),
            Handler = args => AgentAdvancedActions.WorldAndTrade(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "control_time",
            Description = "Pause or set game time speed, reporting pausedReason and blocking dialogs (optionally dismissing safe blocking info dialogs).",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("pause | set_speed"),
                ["speed"] = IntProp("Time speed 0-3 (clamped to 1 while forcedNormalSpeed or colonists are under attack unless forceSpeed=true)"),
                ["forceSpeed"] = BoolProp("Optional explicit override to bypass combat/forcedNormalSpeed clamping (default false)"),
                ["dismissBlockingDialogs"] = BoolProp("If true, close safe forcePause info dialogs before changing speed")
            }, "action"),
            Handler = args => AgentGameplayActions.ControlTime(args, PolicyInstance)
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "manage_dialogs",
            Description = "List, dismiss, confirm, choose options, or adjust_transferable quantities across all RimWorld dialogs & popups (Dialog_GiveName, Dialog_NodeTree, Dialog_MessageBox, FloatMenu, Dialog_Slider, Dialog_NamePawn, Dialog_Rename, Dialog_GrowthMomentChoices, Dialog_FormCaravan/SplitCaravan/LoadTransporters/EnterPortal, Dialog_BeginRitual/PsychicRitual/GravshipLaunch).",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("list | dismiss | confirm | choose | adjust_transferable"),
                ["blockingOnly"] = BoolProp("For list: only return forcePause dialogs"),
                ["index"] = IntProp("Optional WindowStack index of target dialog"),
                ["typeName"] = StrProp("Optional dialog type name (short or full) to target"),
                ["name"] = StrProp("For confirm on Dialog_GiveName / Dialog_NamePawn / Dialog_Rename: new name"),
                ["secondName"] = StrProp("For confirm on Dialog_GiveName with useSecondName: secondary name"),
                ["firstName"] = StrProp("For confirm on Dialog_NamePawn: first name"),
                ["lastName"] = StrProp("For confirm on Dialog_NamePawn: last name"),
                ["title"] = StrProp("For confirm on Dialog_NamePawn: backstory title"),
                ["value"] = IntProp("For confirm on Dialog_Slider: slider integer value"),
                ["passionDefNames"] = StrArrayProp("For confirm on Dialog_GrowthMomentChoices: SkillDef defNames"),
                ["traitDefName"] = StrProp("For confirm on Dialog_GrowthMomentChoices: TraitDef defName or 'NoTrait'"),
                ["optionIndex"] = IntProp("For choose: 0-based option index in FloatMenu, Dialog_NodeTree, or Dialog_MessageBox"),
                ["optionLabel"] = StrProp("For choose: option text match (exact > prefix > substring)"),
                ["itemIndex"] = IntProp("For adjust_transferable: 0-based transferable index"),
                ["itemQuery"] = StrProp("For adjust_transferable: ThingDef defName or label substring"),
                ["count"] = IntProp("For adjust_transferable: target count to transfer")
            }, "action"),
            Handler = args => AgentGameplayActions.ManageDialogs(args, PolicyInstance)
        });

        // --- Mod Content & Custom Mod UI Integration ---
        server.RegisterTool(new AgentToolDefinition
        {
            Name = "manage_mod_content",
            Description = "Inspect and legitimately operate loaded content mod progression systems and custom mod UIs across Host and Mirror Client: overview, isekai_inspect, isekai_allocate_stat, isekai_auto_distribute, isekai_unlock_passive, isekai_set_title, isekai_socket_rune, isekai_remove_rune, isekai_refine_item, isekai_repair_item, mana_inspect, mana_attune, mana_learn_node, mana_inscribe_spellforge, mana_delete_spellforge, education_inspect, education_create_class, education_suspend_class, education_remove_class, hotel_inspect, hotel_assign_staff, hotel_unassign_staff, hotel_configure, or inspect_ui.",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("overview | isekai_inspect | isekai_allocate_stat | isekai_auto_distribute | isekai_unlock_passive | isekai_set_title | isekai_socket_rune | isekai_remove_rune | isekai_refine_item | isekai_repair_item | mana_inspect | mana_attune | mana_learn_node | mana_inscribe_spellforge | mana_delete_spellforge | education_inspect | education_create_class | education_suspend_class | education_remove_class | hotel_inspect | hotel_assign_staff | hotel_unassign_staff | hotel_configure | inspect_ui"),
                ["mapId"] = IntProp("Optional map uniqueID"),
                ["pawnId"] = IntProp("Target player colonist thingIDNumber"),
                ["thingId"] = IntProp("Target Thing ID for inspect_ui or equipment"),
                ["itemId"] = IntProp("Target weapon/apparel Thing ID for Isekai forge/rune actions"),
                ["slot"] = StrProp("Equipment slot fallback when itemId omitted: weapon | apparel"),
                ["stat"] = StrProp("Isekai stat: Strength | Dexterity | Vitality | Intelligence | Wisdom | Charisma"),
                ["amount"] = IntProp("Stat points to allocate (default 1)"),
                ["allocations"] = new JsonObject { ["type"] = "object", ["description"] = "Batch Isekai stat allocation map, e.g. {\"Vitality\":5,\"Strength\":5}" },
                ["nodeId"] = StrProp("PassiveTree nodeId or MagicTree node id"),
                ["nodeIds"] = StrArrayProp("Ordered list of PassiveTree nodeIds to unlock"),
                ["unlockChainTo"] = StrProp("Target PassiveTree nodeId to auto-resolve and unlock shortest path"),
                ["titleDefName"] = StrProp("Earned IsekaiTitleDef defName to activate (or empty to clear)"),
                ["runeItemId"] = IntProp("Owned Isekai_Rune_* item Thing ID on map"),
                ["runeDefName"] = StrProp("Owned Isekai_Rune_* ThingDef defName or substring on map"),
                ["slotIndex"] = IntProp("0-based rune slot index for isekai_remove_rune"),
                ["crafterPawnId"] = IntProp("Optional crafter colonist ID for isekai_refine_item"),
                ["affinity"] = StrProp("Mana Odyssey affinity key (e.g. Fire, Water, Wind, Light) or 'slot_offer'"),
                ["offerIndex"] = IntProp("0-based index in SlotOffer when affinity='slot_offer'"),
                ["tree"] = StrProp("Mana Odyssey MagicTree key (affinity or 'Mana')"),
                ["spellDefName"] = StrProp("Mana Odyssey SpellDef defName to learn or delete from Spellforge"),
                ["tier"] = IntProp("Spellforge tier (0-6)"),
                ["speed"] = IntProp("Spellforge speed dial (-2..2)"),
                ["words"] = StrArrayProp("Optional 3-word naming list for Spellforge"),
                ["links"] = new JsonObject { ["type"] = "array", ["description"] = "1..3 Spellforge links [{affinity, form, look, focus, n, rider, style}]", ["items"] = new JsonObject { ["type"] = "object" } },
                ["teacherPawnId"] = IntProp("Teacher colonist ID for education_create_class"),
                ["studentPawnIds"] = IntArrayProp("Student colonist IDs for education_create_class"),
                ["subjectType"] = StrProp("proficiency | skill | daycare"),
                ["proficiencyTierDefName"] = StrProp("Target ProficiencyTierDef defName (e.g. PE_SpeakingTier, PE_LowTechTier)"),
                ["skillDefName"] = StrProp("Target SkillDef defName when subjectType='skill'"),
                ["classroomId"] = IntProp("Optional Classroom ID"),
                ["className"] = StrProp("StudyGroup class name"),
                ["classIndex"] = IntProp("0-based StudyGroup index"),
                ["startHour"] = IntProp("Class start hour (0-23)"),
                ["endHour"] = IntProp("Class end hour (0-23)"),
                ["semesterGoal"] = IntProp("Class semester XP goal"),
                ["suspended"] = BoolProp("Suspend or resume StudyGroup"),
                ["role"] = StrProp("Hotel staff role: receptionist | waiter | cashier | bartender | bouncer | all"),
                ["closed"] = BoolProp("Set hotel closed (true) or open (false)"),
                ["pricingStrategy"] = StrProp("Hotel pricing strategy: Budget | Balanced | Premium"),
                ["bookingFee"] = NumProp("Hotel booking fee"),
                ["bookingFeeAuto"] = BoolProp("Enable automatic hotel booking fee")
            }, "action"),
            Handler = args => AgentModIntegration.HandleManageModContent(args, PolicyInstance)
        });

        // --- Companion Guardrails ---
        server.RegisterTool(new AgentToolDefinition
        {
            Name = "get_policy",
            Description = "Inspect current companion safety policy (mode, assigned pawns, allowed action categories).",
            ReadOnly = true,
            RequiresTestMode = false,
            InputSchema = EmptySchema(),
            Handler = _ => new JsonObject { ["ok"] = true, ["policy"] = PolicyInstance.CaptureSnapshot().ToJson() }
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "set_policy",
            Description = "Update companion safety policy (switch between coop_player and spectator_advisor, restrict allowedPawnIds or action categories).",
            ReadOnly = false,
            RequiresTestMode = false,
            InputSchema = Schema(new JsonObject
            {
                ["mode"] = StrProp("coop_player | spectator_advisor"),
                ["allowedPawnIds"] = IntArrayProp("Optional restricted pawn IDs assigned to this companion"),
                ["allowBuild"] = BoolProp("Allow placing blueprints, zones, and storage filters"),
                ["allowDeconstruct"] = BoolProp("Allow deconstruct, cancel, and zone deletion"),
                ["allowWorkAndPolicy"] = BoolProp("Allow editing work priorities, schedule, policies, and allowed area"),
                ["allowBills"] = BoolProp("Allow editing workbench bills"),
                ["allowGizmos"] = BoolProp("Allow triggering gizmos and confirming targeters"),
                ["allowResearch"] = BoolProp("Allow changing research project"),
                ["allowMedicalAndCare"] = BoolProp("Allow prisoner interactions, medical surgeries, and animal training"),
                ["allowQuests"] = BoolProp("Allow accepting quests and dismissing letters"),
                ["allowTrade"] = BoolProp("Allow executing trade deals"),
                ["allowCaravan"] = BoolProp("Allow forming and ordering world caravans"),
                ["allowTimeControl"] = BoolProp("Allow pausing or changing time speed"),
                ["allowSessionControl"] = BoolProp("Allow host/join/stop/peer management")
            }),
            Handler = args =>
            {
                if (!PolicyInstance.TryUpdate(args, out string err))
                    return AgentHttpMcpServer.ErrorJson(err);
                return new JsonObject { ["ok"] = true, ["policy"] = PolicyInstance.CaptureSnapshot().ToJson() };
            }
        });

        // --- Test-Only Diagnostics & Controlled Fault Harness (Hidden unless -rimcoop-agent-test is passed) ---
        server.RegisterTool(new AgentToolDefinition
        {
            Name = "get_diagnostics",
            Description = "Read-only sync health, relay audit, T2/T3/T4 consistency/replay/prediction/fault telemetry, and recent Verse error counts (available only when launched with -rimcoop-agent-test).",
            ReadOnly = true,
            RequiresTestMode = true,
            InputSchema = Schema(new JsonObject
            {
                ["maxErrors"] = IntProp("Max newest errors to return (1-100, default 20)"),
                ["maxTextLength"] = IntProp("Max chars per error entry (120-4000, default 1600)"),
                ["includeTraces"] = BoolProp("Include recent sanitized ModOperationTracer records when true")
            }),
            Handler = AgentPerception.GetSyncDiagnostics
        });

        server.RegisterTool(new AgentToolDefinition
        {
            Name = "test_fault_harness",
            Description = "Strictly isolated test-only fault/drift/RTT simulation harness (available ONLY when launched with -rimcoop-agent-test; zero exposure in normal gameplay).",
            ReadOnly = false,
            RequiresTestMode = true,
            InputSchema = Schema(new JsonObject
            {
                ["action"] = StrProp("status | reset | configure | inject_client_drift | inject_feature_fault | clear_feature_fault | drop_client_socket | slider_candidates | suppress_inspect | notify_host_refresh | gas_probe"),
                ["driftKind"] = StrProp("For inject_client_drift (Mirror Client only): pawn_inventory | pawn_health | comp_value | comp_ref | missing_thing"),
                ["thingId"] = IntProp("Optional target Thing ID for inject_client_drift / suppress_inspect / notify_host_refresh"),
                ["durationMs"] = IntProp("Optional suppression window in ms for suppress_inspect (default 350)"),
                ["centerX"] = IntProp("Optional X coordinate for gas_probe (default 128)"),
                ["centerZ"] = IntProp("Optional Z coordinate for gas_probe (default 128)"),
                ["pawnId"] = IntProp("Optional target Pawn ID alias for inject_client_drift"),
                ["mapId"] = IntProp("Optional target Map ID"),
                ["clearSelection"] = BoolProp("Clear local selector before injecting client drift (default true)"),
                ["mode"] = StrProp("For inject_feature_fault: component_ongui | component_update | side_effect_guard"),
                ["targetTypeName"] = StrProp("Optional component full type name for inject_feature_fault / clear_feature_fault"),
                ["throwCount"] = IntProp("Number of consecutive exceptions to inject (1-20, default 3)"),
                ["persistent"] = BoolProp("Keep throwing until clear_feature_fault when true (default false)"),
                ["simulatedRttMs"] = IntProp("For configure: simulated client RTT in ms (0-1000, 0 disables)"),
                ["enableActionPrediction"] = BoolProp("For configure: toggle EnableActionPrediction"),
                ["enableFeatureFaultIsolation"] = BoolProp("For configure: toggle EnableFeatureFaultIsolation"),
                ["enableOperationTracer"] = BoolProp("For configure: toggle ModOperationTracer.Shared.Enabled"),
                ["clearTracer"] = BoolProp("Clear ModOperationTracer ring buffer"),
                ["resetFaultRegistry"] = BoolProp("For reset: also clear FeatureFaultRegistry"),
                ["resetRegistry"] = BoolProp("For clear_feature_fault: also clear FeatureFaultRegistry"),
                ["resetTracer"] = BoolProp("For reset: also clear ModOperationTracer"),
                ["restoreDefaultSettings"] = BoolProp("For reset: restore EnableActionPrediction & EnableFeatureFaultIsolation to true"),
                ["limit"] = IntProp("Max candidates for slider_candidates (1-64, default 16)")
            }, "action"),
            Handler = args => AgentTestHarness.Handle(args, PolicyInstance)
        });
    }

    private static JsonObject EmptySchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject()
    };

    private static JsonObject Schema(JsonObject properties, params string[] required)
    {
        var obj = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (required.Length > 0)
        {
            var reqArr = new JsonArray();
            for (int i = 0; i < required.Length; i++)
                reqArr.Add(required[i]);
            obj["required"] = reqArr;
        }
        return obj;
    }

    private static JsonObject StrProp(string desc) => new() { ["type"] = "string", ["description"] = desc };
    private static JsonObject IntProp(string desc) => new() { ["type"] = "integer", ["description"] = desc };
    private static JsonObject NumProp(string desc) => new() { ["type"] = "number", ["description"] = desc };
    private static JsonObject BoolProp(string desc) => new() { ["type"] = "boolean", ["description"] = desc };
    private static JsonObject IntArrayProp(string desc) => new()
    {
        ["type"] = "array",
        ["description"] = desc,
        ["items"] = new JsonObject { ["type"] = "integer" }
    };
    private static JsonObject StrArrayProp(string desc) => new()
    {
        ["type"] = "array",
        ["description"] = desc,
        ["items"] = new JsonObject { ["type"] = "string" }
    };
}
