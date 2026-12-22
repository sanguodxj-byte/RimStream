using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using RimCoop.Agent;
using RimCoop.Commands;
using RimWorld;
using RimWorld.Planet;
using Verse;
using static OfflineSession;

internal static class AgentServerChecks
{
    public static void Run(Action<string, Action> runTest)
    {
        runTest("AgentPolicy_Guardrails_And_ScopeEnforcement", () =>
        {
            var policy = new AgentPolicy();
            policy.Reset(AgentCompanionMode.CoopPlayer, testDiagnostics: false);

            Assert(policy.TryAuthorizeAction("pawn", 101, out _), "CoopPlayer should allow pawn actions");
            Assert(policy.TryAuthorizeAction("dialog", null, out _), "CoopPlayer should allow dismissing blocking info dialogs");
            Assert(policy.TryAuthorizeAction("build", null, out _), "CoopPlayer should allow build by default");
            Assert(policy.TryAuthorizeAction("storage", null, out _), "CoopPlayer should allow storage config under allowBuild");
            Assert(policy.TryAuthorizeAction("target", 101, out _), "CoopPlayer should allow target confirmation under allowGizmos");
            Assert(policy.TryAuthorizeAction("care", 101, out _), "CoopPlayer should allow medical/prisoner care by default");
            Assert(policy.TryAuthorizeAction("quest", null, out _), "CoopPlayer should allow quests/letters by default");
            Assert(policy.TryAuthorizeAction("trade", null, out _), "CoopPlayer should allow trading by default");
            Assert(policy.TryAuthorizeAction("caravan", null, out _), "CoopPlayer should allow caravans by default");
            Assert(!policy.TryAuthorizeAction("time", null, out string timeErr) && timeErr.Contains("time"),
                "Companion mode should deny time control by default");

            // Restrict pawn scope & newly added categories
            Assert(policy.TryUpdate(new JsonObject
            {
                ["allowedPawnIds"] = new JsonArray(101, 202),
                ["allowDeconstruct"] = false,
                ["allowGizmos"] = false,
                ["allowMedicalAndCare"] = false,
                ["allowQuests"] = false,
                ["allowTrade"] = false,
                ["allowCaravan"] = false
            }, out _), "Policy update should succeed");
            Assert(policy.TryAuthorizeAction("pawn", 101, out _), "Assigned pawn 101 should be allowed");
            Assert(!policy.TryAuthorizeAction("pawn", 999, out string scopeErr) && scopeErr.Contains("999"),
                "Unassigned pawn 999 must be rejected");
            Assert(!policy.TryAuthorizeAction("deconstruct", null, out _), "Disabled deconstruct must be rejected");
            Assert(!policy.TryAuthorizeAction("target", 101, out _), "Disabled allowGizmos must also reject target confirmation");
            Assert(!policy.TryAuthorizeAction("care", 101, out _), "Disabled allowMedicalAndCare must reject care actions");
            Assert(!policy.TryAuthorizeAction("quest", null, out _), "Disabled allowQuests must reject quest actions");
            Assert(!policy.TryAuthorizeAction("trade", null, out _), "Disabled allowTrade must reject trade actions");
            Assert(!policy.TryAuthorizeAction("caravan", null, out _), "Disabled allowCaravan must reject caravan actions");

            // Re-enable gizmos and verify pawn scope also applies to targeter caster pawnId
            Assert(policy.TryUpdate(new JsonObject { ["allowGizmos"] = true }, out _), "Re-enable gizmos");
            Assert(policy.TryAuthorizeAction("target", 101, out _), "Targeter caster 101 within allowedPawnIds must pass");
            Assert(!policy.TryAuthorizeAction("target", 999, out _), "Targeter caster 999 outside allowedPawnIds must be denied");

            // Spectator advisor mode denies all gameplay mutations while preserving session auth separately
            Assert(policy.TryUpdate(new JsonObject { ["mode"] = "spectator_advisor" }, out _), "Switch to advisor mode");
            Assert(!policy.TryAuthorizeAction("pawn", 101, out string advErr) && advErr.Contains("spectator_advisor"),
                "Advisor mode must reject pawn mutations");
            Assert(!policy.TryAuthorizeAction("dialog", null, out _), "Advisor mode must reject dialog dismissal");
            Assert(!policy.TryAuthorizeAction("build", null, out _), "Advisor mode must reject build");
            Assert(!policy.TryAuthorizeAction("trade", null, out _), "Advisor mode must reject trade");
            Assert(!policy.TryAuthorizeAction("caravan", null, out _), "Advisor mode must reject caravan");
            Assert(!policy.TryAuthorizeAction("quest", null, out _), "Advisor mode must reject quest");

            // Unknown mode rejected cleanly
            Assert(!policy.TryUpdate(new JsonObject { ["mode"] = "god_mode" }, out _), "Invalid mode must fail");
            Assert(!policy.TestDiagnosticsEnabled, "TestDiagnosticsEnabled must remain false unless enabled at startup");
        });

        runTest("AgentPerception_ReflectionBindings_FogGuard_And_MultiEntityIds", () =>
        {
            var missing = AgentPerception.VerifyReflectionBindings();
            Assert(missing.Count == 0, $"Missing RimWorld 1.7 reflection bindings in AgentPerception: {string.Join(", ", missing)}");

            Assert(AgentPerception.ShouldIncludeCellInPlayerScan(isFogged: false), "Unfogged cells must be included in player scan");
            Assert(!AgentPerception.ShouldIncludeCellInPlayerScan(isFogged: true), "Fogged cells must be excluded from player scan");

            var multiArgs = new JsonObject
            {
                ["pawnIds"] = new JsonArray(785, 789, 785, -3),
                ["pawnId"] = 33455
            };
            int[] parsedIds = AgentPerception.ReadEntityIds(multiArgs, "pawnIds", "pawnId", "thingId");
            Assert(parsedIds.Length == 3 && parsedIds[0] == 785 && parsedIds[1] == 789 && parsedIds[2] == 33455,
                $"ReadEntityIds must deduplicate positive IDs and append single primary fallback, got [{string.Join(",", parsedIds)}]");

            var singleFallback = new JsonObject { ["thingId"] = 50610 };
            int[] singleIds = AgentPerception.ReadEntityIds(singleFallback, "pawnIds", "pawnId", "thingId");
            Assert(singleIds.Length == 1 && singleIds[0] == 50610, "ReadEntityIds must fall back to alias key when array is omitted");
        });

        runTest("AgentHelpers_GizmoMatchPriority_And_EntityIdAliases", () =>
        {
            var gizmos = new (string Label, string DefaultLabel, bool Disabled)[]
            {
                ("取出", "Extract", false),
                ("征召狩猎", "Draft hunt", false),
                ("征召", "Draft", false),
                ("禁用征召", "Disabled", true)
            };

            Assert(AgentGameplayActions.SelectGizmoMatchIndex(gizmos, "征召") == 2,
                "Exact match '征召' must win over earlier prefix/substring '征召狩猎'");
            Assert(AgentGameplayActions.SelectGizmoMatchIndex(gizmos, "征召狩") == 1,
                "Prefix match '征召狩' must match '征召狩猎'");
            Assert(AgentGameplayActions.SelectGizmoMatchIndex(gizmos, "狩猎") == 1,
                "Substring match '狩猎' must match '征召狩猎'");
            Assert(AgentGameplayActions.SelectGizmoMatchIndex(gizmos, "禁用征召") == -1,
                "Disabled gizmo must not match");

            var onlyAlias = new JsonObject { ["thingId"] = 843 };
            Assert(AgentPerception.ReadEntityId(onlyAlias, "pawnId", "thingId") == 843,
                "ReadEntityId must fall back to alias key");
            var bothKeys = new JsonObject { ["pawnId"] = 847, ["thingId"] = 843 };
            Assert(AgentPerception.ReadEntityId(bothKeys, "pawnId", "thingId") == 847,
                "ReadEntityId must prefer primary key over alias");

            // Custom-GUI-only Command_Action (like AnimalTab's Command_HandlerSettings) has action == null
            // and does not override ProcessInput; calling ProcessInput directly throws NRE in Verse.
            var nullActionCmd = new Verse.Command_Action { defaultLabel = "Trainer: Any", action = null };
            Assert(!AgentGameplayActions.IsDirectlyInvokableCommand(nullActionCmd),
                "Command_Action with null action and non-overridden ProcessInput must not be directly invokable");
            var validActionCmd = new Verse.Command_Action { defaultLabel = "Allow", action = static () => { } };
            Assert(AgentGameplayActions.IsDirectlyInvokableCommand(validActionCmd),
                "Command_Action with non-null action must be directly invokable");
            var nullLabelCmd = new Verse.Command_VerbTarget();
            Assert(AgentGameplayActions.GetCommandDisplayLabel(nullLabelCmd) == nameof(Verse.Command_VerbTarget),
                "GetCommandDisplayLabel must handle null Label/defaultLabel without throwing NRE");

            var dialogOptions = new (string Text, bool Disabled)[]
            {
                ("接受任务并出发", false),
                ("接受", false),
                ("已锁定选项", true)
            };
            Assert(AgentGameplayActions.SelectDialogOptionIndex(dialogOptions, 0, "") == 0,
                "Explicit enabled optionIndex must select directly");
            Assert(AgentGameplayActions.SelectDialogOptionIndex(dialogOptions, 2, "") == -1,
                "Disabled explicit optionIndex must be rejected");
            Assert(AgentGameplayActions.SelectDialogOptionIndex(dialogOptions, -1, "接受") == 1,
                "Exact label match must beat earlier prefix match");
            Assert(AgentGameplayActions.SelectDialogOptionIndex(dialogOptions, -1, "任务") == 0,
                "Substring match must resolve enabled dialog option");
            Assert(AgentGameplayActions.SelectDialogOptionIndex(dialogOptions, -1, "已锁定") == -1,
                "Disabled dialog option must not match by label");
        });

        runTest("AgentGizmos_RejectAmbiguousAndDisabledMatches", () =>
        {
            Assert(AgentGameplayActions.SelectGizmoMatchIndex(
                [("Settle outpost", "", false), ("Settle", "", true)], "Settle") == -1,
                "disabled exact command must not redirect to a different action");
            Assert(AgentGameplayActions.SelectGizmoMatchIndex(
                [("Launch A", "", false), ("Launch B", "", false)], "Launch") == -1,
                "equally good partial matches must not use enumeration order");
            Assert(AgentGameplayActions.SelectDialogOptionIndex(
                [("Choose", false), ("Choose", false)], -1, "Choose") == -1,
                "right click labels must be unique");
        });

        runTest("AgentGizmos_DisambiguateByTypeAndValidateIndex", () =>
        {
            Gizmo[] commands = [
                new Command_Action { defaultLabel = "Settle" },
                new Command_Settle { defaultLabel = "Settle" }
            ];
            string type = typeof(Command_Settle).FullName!;
            Assert(AgentGameplayActions.SelectGizmoIndex(commands, -1, "Settle", "") == -1,
                "duplicate exact labels must require disambiguation");
            Assert(AgentGameplayActions.SelectGizmoIndex(commands, -1, "", type) == 1 &&
                AgentGameplayActions.SelectGizmoIndex(commands, -1, "Settle", type) == 1,
                "exact type must distinguish a command without relying on its translated label");
            Array.Reverse(commands);
            Assert(AgentGameplayActions.SelectGizmoIndex(commands, 1, "Settle", type) == -1 &&
                AgentGameplayActions.SelectGizmoIndex(commands, 0, "Settle another site", type) == -1 &&
                AgentGameplayActions.SelectGizmoIndex(commands, 9, "Settle", type) == -1,
                "a stale index or changed type must not invoke a different action");
            Gizmo[] sliders = [new FakeSelectionGatedSlider { TitleText = "Fuel limit" },
                new FakeSelectionGatedSlider { TitleText = "Fuel" }];
            Assert(AgentGameplayActions.SelectGizmoIndex(sliders, -1, "Fuel", "") == 1,
                "an exact slider title must win over the earlier prefix");
        });

        runTest("TimeControl_HostWorldTransitionAndMaplessCaravan", () => WithHost(f =>
        {
            int previousThread = Read<int>(typeof(UnityData), "mainThreadId");
            try
            {
                Set(typeof(UnityData), "mainThreadId", Environment.CurrentManagedThreadId);
                var manager = Current.Game.tickManager = new TickManager();
                byte[] Request(TimeControlAction action) => ColonyStateProtocol.EncodeTimeControl(
                    new TimeControlPayload(f.Host.HostEpoch, 1, action, (byte)TimeSpeed.Fast));
                ColonyStateSync.HandleTimeControlOnHost(1, Request(TimeControlAction.SetSpeed));
                Assert(manager.CurTimeSpeed == TimeSpeed.Normal, "request during reload changed speed");
                Current.Game.World = Bare<World>();
                ColonyStateSync.HandleTimeControlOnHost(1, Request(TimeControlAction.TogglePaused));
                Assert(manager.CurTimeSpeed == TimeSpeed.Normal, "incomplete world toggled pause");
                Current.Game.World.components = [];
                Current.Game.World.UI = Bare<WorldInterface>();
                Current.Game.World.UI.tilePicker = Bare<TilePicker>();
                Current.Game.Maps.Clear();
                Current.Game.currentMapIndex = -1;
                // The native setter initializes Waylith gravship materials. Exercise the
                // readiness boundary without requiring a renderer in the offline suite.
                Assert(ColonyStateSync.ActiveTimeController == manager, "a ready caravan-only world was rejected");
                Current.ProgramState = ProgramState.MapInitializing;
                Assert(ColonyStateSync.ActiveTimeController == null, "map loading allowed time control");
            }
            finally { Set(typeof(UnityData), "mainThreadId", previousThread); }
        }));

        runTest("AgentTimeControl_RejectsIncompleteWorld", () => WithHost(_ =>
        {
            var policy = new AgentPolicy();
            policy.Reset(AgentCompanionMode.CoopPlayer, testDiagnostics: true);
            Current.Game.tickManager = new TickManager();
            Assert(AgentGameplayActions.ControlTime(new JsonObject(), policy)["ok"]?.GetValue<bool>() == false,
                "missing world must return an error");
            Current.Game = null;
            Assert(AgentGameplayActions.ControlTime(new JsonObject(), policy)["ok"]?.GetValue<bool>() == false,
                "missing game must return an error");
        }));

        runTest("AgentCatalog_FullPlayerCoverage_31NormalTools_And_32WithDiagnostics", () =>
        {
            bool testMode = false;
            using var server = new AgentHttpMcpServer(() => testMode);
            RimCoopAgentServer.RegisterAllTools(server);

            var normalTools = server.GetVisibleTools();
            Assert(normalTools.Single(t => t.Name == "use_gizmo").InputSchema["properties"]?["gizmoType"] != null,
                "the exact gizmo type filter must be discoverable");
            Assert(normalTools.Count == 31, $"Expected 31 normal gameplay/companion tools, got {normalTools.Count}");

            string[] requiredPlayerTools =
            [
                "get_session_status", "host_start", "join_room", "stop_session", "manage_save", "manage_peer",
                "get_colony_brief", "poll_events", "get_presence", "get_pawn_detail", "scan_map",
                "get_chat", "send_chat", "ping_map", "control_cursor",
                "pawn_action", "work_and_policy", "build_and_zone", "manage_bills", "use_gizmo",
                "select_target", "manage_research", "quests_and_letters", "manage_storage_and_building",
                "manage_pawn_care", "world_and_trade", "control_time", "manage_dialogs",
                "manage_mod_content", "get_policy", "set_policy"
            ];
            var names = normalTools.Select(static t => t.Name).ToHashSet(StringComparer.Ordinal);
            foreach (string req in requiredPlayerTools)
            {
                Assert(names.Contains(req), $"Missing expected player tool '{req}'");
            }
            Assert(!names.Contains("get_diagnostics"), "get_diagnostics must stay hidden when testMode=false");
            Assert(!names.Contains("test_fault_harness"), "test_fault_harness must stay hidden when testMode=false");

            foreach (var tool in normalTools)
            {
                Assert(!string.IsNullOrWhiteSpace(tool.Description), $"Tool '{tool.Name}' has empty description");
                Assert(tool.InputSchema["type"]?.GetValue<string>() == "object", $"Tool '{tool.Name}' schema must be type=object");
                Assert(tool.InputSchema["properties"] is JsonObject, $"Tool '{tool.Name}' schema must have properties object");
            }

            testMode = true;
            var testTools = server.GetVisibleTools();
            Assert(testTools.Count == normalTools.Count + 2 &&
                   testTools.Any(static t => t.Name == "get_diagnostics") &&
                   testTools.Any(static t => t.Name == "test_fault_harness"),
                $"testMode=true must expose get_diagnostics and test_fault_harness (got {testTools.Count} tools)");
            foreach (var tool in testTools)
            {
                Assert(!string.IsNullOrWhiteSpace(tool.Description), $"Tool '{tool.Name}' has empty description");
                Assert(tool.InputSchema["type"]?.GetValue<string>() == "object", $"Tool '{tool.Name}' schema must be type=object");
                Assert(tool.InputSchema["properties"] is JsonObject, $"Tool '{tool.Name}' schema must have properties object");
            }
        });

        runTest("AgentTestHarness_StrictTestModeIsolation_And_EnrichedDiagnostics", () =>
        {
            var normalPolicy = new AgentPolicy();
            normalPolicy.Reset(AgentCompanionMode.CoopPlayer, testDiagnostics: false);
            var denied = AgentTestHarness.Handle(new JsonObject { ["action"] = "status" }, normalPolicy);
            Assert(denied["ok"]?.GetValue<bool>() == false,
                "AgentTestHarness must hard-reject all calls when TestDiagnosticsEnabled=false");

            var testPolicy = new AgentPolicy();
            testPolicy.Reset(AgentCompanionMode.CoopPlayer, testDiagnostics: true);
            var previousManifest = Read<RimCoop.Net.ModManifest?>(Session, "_cachedLocalManifest");
            try
            {
                // No game mod loader exists in the standalone diagnostics runner.
                Set(Session, "_cachedLocalManifest", Mods);
                var configured = AgentTestHarness.Handle(
                    new JsonObject { ["action"] = "configure", ["simulatedRttMs"] = 150, ["enableOperationTracer"] = true },
                    testPolicy);
                Assert(configured["ok"]?.GetValue<bool>() == true &&
                       configured["simulatedRttMs"]?.GetValue<int>() == 150 &&
                       configured["enableOperationTracer"]?.GetValue<bool>() == true,
                    "configure must apply simulatedRttMs=150 and enableOperationTracer=true in test mode");

                var sideEffectCheck = AgentTestHarness.Handle(
                    new JsonObject { ["action"] = "inject_feature_fault", ["mode"] = "side_effect_guard" },
                    testPolicy);
                Assert(sideEffectCheck["ok"]?.GetValue<bool>() == true &&
                       sideEffectCheck["executions"]?.GetValue<int>() == 1 &&
                       sideEffectCheck["replayedOnSecondCallAfterCooldown"]?.GetValue<bool>() == false,
                    "MayHaveExecuted fault must never auto-replay side-effecting operations after cooldown");

                var diag = AgentPerception.GetSyncDiagnostics(new JsonObject { ["includeTraces"] = true });
                Assert(diag["ok"]?.GetValue<bool>() == true &&
                       diag["relay"] is JsonObject &&
                       diag["integrity"] is JsonObject &&
                       diag["replay"] is JsonObject &&
                       diag["task3"] is JsonObject &&
                       diag["tracer"] is JsonObject &&
                       diag["modCompat"] is JsonObject,
                    "get_diagnostics must expose relay, integrity, replay, task3, tracer, and modCompat telemetry blocks");
            }
            finally
            {
                Set(Session, "_cachedLocalManifest", previousManifest);
                AgentTestHarness.Handle(
                    new JsonObject
                    {
                        ["action"] = "reset",
                        ["resetFaultRegistry"] = true,
                        ["resetTracer"] = true,
                        ["restoreDefaultSettings"] = true
                    },
                    testPolicy);
                RimCoop.Commands.ModOperationTracer.Shared.Enabled = false;
            }
        });

        runTest("AgentModIntegration_ActionRouting_And_PolicyGuardrails", () =>
        {
            Assert(AgentModIntegration.IsReadOnlyAction("overview"), "overview must be read-only");
            Assert(AgentModIntegration.IsReadOnlyAction("isekai_inspect"), "isekai_inspect must be read-only");
            Assert(AgentModIntegration.IsReadOnlyAction("mana_inspect"), "mana_inspect must be read-only");
            Assert(AgentModIntegration.IsReadOnlyAction("education_inspect"), "education_inspect must be read-only");
            Assert(AgentModIntegration.IsReadOnlyAction("hotel_inspect"), "hotel_inspect must be read-only");
            Assert(AgentModIntegration.IsReadOnlyAction("inspect_ui"), "inspect_ui must be read-only");
            Assert(!AgentModIntegration.IsReadOnlyAction("isekai_allocate_stat"), "isekai_allocate_stat must require write auth");
            Assert(!AgentModIntegration.IsReadOnlyAction("mana_learn_node"), "mana_learn_node must require write auth");

            Assert(AgentModIntegration.GetPolicyCategoryForAction("isekai_allocate_stat") == "pawn", "Pawn progression must map to 'pawn'");
            Assert(AgentModIntegration.GetPolicyCategoryForAction("isekai_socket_rune") == "gizmo", "Rune station actions must map to 'gizmo'");
            Assert(AgentModIntegration.GetPolicyCategoryForAction("education_create_class") == "work", "Education classes must map to 'work'");
            Assert(AgentModIntegration.GetPolicyCategoryForAction("hotel_assign_staff") == "work", "Hotel staff must map to 'work'");

            var policy = new AgentPolicy();
            policy.Reset(AgentCompanionMode.CoopPlayer, testDiagnostics: false);
            Assert(policy.TryUpdate(new JsonObject
            {
                ["allowedPawnIds"] = new JsonArray(101),
                ["allowGizmos"] = false,
                ["allowWorkAndPolicy"] = false
            }, out _), "Policy update must succeed");

            // Unassigned pawn 999 rejected before touching game state
            var unassignedRes = AgentModIntegration.HandleManageModContent(
                new JsonObject { ["action"] = "isekai_allocate_stat", ["pawnId"] = 999, ["stat"] = "Vitality" },
                policy);
            Assert(unassignedRes["ok"]?.GetValue<bool>() == false &&
                   (unassignedRes["error"]?.GetValue<string>() ?? "").Contains("999"),
                "Unassigned pawn must be denied on manage_mod_content");

            // Disabled allowGizmos denies rune/forge actions
            var gizmoDenied = AgentModIntegration.HandleManageModContent(
                new JsonObject { ["action"] = "isekai_socket_rune", ["pawnId"] = 101, ["runeDefName"] = "Isekai_Rune_Sharpness" },
                policy);
            Assert(gizmoDenied["ok"]?.GetValue<bool>() == false &&
                   (gizmoDenied["error"]?.GetValue<string>() ?? "").Contains("gizmo"),
                "Disabled allowGizmos must deny rune station actions");

            // Disabled allowWorkAndPolicy denies hotel/education actions
            var workDenied = AgentModIntegration.HandleManageModContent(
                new JsonObject { ["action"] = "hotel_assign_staff", ["pawnId"] = 101, ["role"] = "receptionist" },
                policy);
            Assert(workDenied["ok"]?.GetValue<bool>() == false &&
                   (workDenied["error"]?.GetValue<string>() ?? "").Contains("work"),
                "Disabled allowWorkAndPolicy must deny hotel staff assignment");

            // #199-L1: hotel_configure must validate pricingStrategy BEFORE calling SetClosed (zero partial-mutation desync)
            const System.Reflection.BindingFlags staticAll = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            var modType = typeof(AgentModIntegration);
            var typesResolvedField = modType.GetField("_resolved", staticAll)!;
            var hotelMapCompField = modType.GetField("_hotelMapCompType", staticAll)!;
            var hotelPricingField = modType.GetField("_hotelPricingEnum", staticAll)!;
            var doHotelConfigure = modType.GetMethod("DoHotelConfigure", staticAll)!;
            var validateWritePreconditions = modType.GetMethod("ValidateWritePreconditions", staticAll)!;

            var prevResolved = typesResolvedField.GetValue(null);
            var prevCompType = hotelMapCompField.GetValue(null);
            var prevPricingEnum = hotelPricingField.GetValue(null);
            try
            {
                typesResolvedField.SetValue(null, true);
                hotelMapCompField.SetValue(null, typeof(FakeHotelMapComponent));
                hotelPricingField.SetValue(null, typeof(FakeHotelPricingStrategy));

                var map = (Map)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Map));
                map.uniqueID = 420;
                var fakeHotel = new FakeHotelMapComponent(map) { Closed = true, pricingStrategy = FakeHotelPricingStrategy.Balanced };
                map.components = new List<MapComponent> { fakeHotel };

                var badArgs = new JsonObject
                {
                    ["action"] = "hotel_configure",
                    ["closed"] = false,
                    ["pricingStrategy"] = "Luxury",
                    ["bookingFee"] = 15,
                    ["bookingFeeAuto"] = false
                };

                // Client ValidateWritePreconditions must fail before relay
                var preArgs = new object?[] { map, "hotel_configure", badArgs, 0, string.Empty };
                bool preOk = (bool)validateWritePreconditions.Invoke(null, preArgs)!;
                string preErr = (string)preArgs[4]!;
                Assert(!preOk && preErr.Contains("Budget") && preErr.Contains("Balanced") && preErr.Contains("Premium"),
                    $"ValidateWritePreconditions must reject invalid pricingStrategy with dynamic enum names; got ok={preOk}, err='{preErr}'");

                // Host DoHotelConfigure must NOT call SetClosed before rejecting invalid pricingStrategy
                var badRes = (JsonObject)doHotelConfigure.Invoke(null, new object[] { map, badArgs })!;
                Assert(badRes["ok"]?.GetValue<bool>() == false &&
                       (badRes["error"]?.GetValue<string>() ?? "").Contains("Premium"),
                    "DoHotelConfigure must reject invalid pricingStrategy with dynamic enum names");
                Assert(fakeHotel.Closed && fakeHotel.SetClosedCalls == 0,
                    $"DoHotelConfigure must not partially mutate closed state before pricingStrategy validation; closed={fakeHotel.Closed}, calls={fakeHotel.SetClosedCalls}");

                // Schema must advertise Budget | Balanced | Premium (not Luxury/Gouging)
                var schemaServer = new AgentHttpMcpServer(() => false);
                RimCoopAgentServer.RegisterAllTools(schemaServer);
                var modTool = schemaServer.GetVisibleTools().First(t => t.Name == "manage_mod_content");
                string pricingDesc = modTool.InputSchema["properties"]?["pricingStrategy"]?["description"]?.GetValue<string>() ?? "";
                Assert(pricingDesc.Contains("Premium") && !pricingDesc.Contains("Luxury") && !pricingDesc.Contains("Gouging"),
                    $"manage_mod_content pricingStrategy schema must reflect actual enum values; got '{pricingDesc}'");
            }
            finally
            {
                typesResolvedField.SetValue(null, prevResolved);
                hotelMapCompField.SetValue(null, prevCompType);
                hotelPricingField.SetValue(null, prevPricingEnum);
            }

            // Spectator advisor denies write actions while read-only actions only fail on missing active game
            Assert(policy.TryUpdate(new JsonObject { ["mode"] = "spectator_advisor" }, out _), "Switch to spectator_advisor");
            var specWrite = AgentModIntegration.HandleManageModContent(
                new JsonObject { ["action"] = "mana_attune", ["pawnId"] = 101, ["affinity"] = "Fire" },
                policy);
            Assert(specWrite["ok"]?.GetValue<bool>() == false &&
                   (specWrite["error"]?.GetValue<string>() ?? "").Contains("spectator_advisor"),
                "spectator_advisor must deny mod mutations");

            var specRead = AgentModIntegration.HandleManageModContent(
                new JsonObject { ["action"] = "overview" },
                policy);
            Assert(specRead["ok"]?.GetValue<bool>() == false &&
                   (specRead["error"]?.GetValue<string>() ?? "") == "No active game.",
                "spectator_advisor must permit read-only overview past policy gate");
        });

        runTest("AgentEventStream_RingBuffer_Cursor_And_TypeFilter", () =>
        {
            var stream = new AgentEventStream(capacity: 32);
            for (int i = 1; i <= 40; i++)
                stream.Publish(i % 2 == 0 ? "chat" : "ping", $"ev-{i}", gameTick: i * 10);

            var all = stream.Poll(sinceSeq: 0, limit: 100);
            Assert(all["latestSeq"]!.GetValue<long>() == 40, "Latest seq must be 40");
            Assert(all["oldestAvailableSeq"]!.GetValue<long>() == 9, "Oldest retained seq must be 9 (capacity 32)");
            Assert(all["events"]!.AsArray().Count == 32, "Ring buffer must cap at 32 entries");

            var filtered = stream.Poll(sinceSeq: 35, limit: 10, typeFilter: "chat");
            var arr = filtered["events"]!.AsArray();
            Assert(arr.Count == 3, $"Expected 3 chat events after seq 35 (36,38,40), got {arr.Count}");
            Assert(arr[0]!["seq"]!.GetValue<long>() == 36 && arr[2]!["seq"]!.GetValue<long>() == 40, "Cursor/filter seq mismatch");
        });

        runTest("AgentHttpMcpServer_DualProtocol_Auth_MainThreadPump_And_TestModeGate", () =>
        {
            bool testMode = false;
            using var server = new AgentHttpMcpServer(() => testMode);
            server.RegisterTool(new AgentToolDefinition
            {
                Name = "echo_read",
                Description = "Read-only echo tool",
                ReadOnly = true,
                RequiresTestMode = false,
                InputSchema = new JsonObject { ["type"] = "object" },
                Handler = args => new JsonObject
                {
                    ["ok"] = true,
                    ["msg"] = args["msg"]?.GetValue<string>() ?? "empty"
                }
            });
            server.RegisterTool(new AgentToolDefinition
            {
                Name = "mutate_write",
                Description = "Write tool requiring POST",
                ReadOnly = false,
                RequiresTestMode = false,
                InputSchema = new JsonObject { ["type"] = "object" },
                Handler = args => new JsonObject
                {
                    ["ok"] = true,
                    ["delta"] = args["delta"]?.GetValue<int>() ?? 0
                }
            });
            server.RegisterTool(new AgentToolDefinition
            {
                Name = "get_diagnostics",
                Description = "Test-only diagnostics",
                ReadOnly = true,
                RequiresTestMode = true,
                InputSchema = new JsonObject { ["type"] = "object" },
                Handler = _ => new JsonObject { ["ok"] = true, ["diag"] = "ok" }
            });

            server.Start(port: 0, bearerToken: "secret-coop-token");
            Assert(server.BoundPort > 0, "Ephemeral port must be bound");

            // Background pump simulating Root_Update_Prefix main-thread draining
            using var pumpCts = new CancellationTokenSource();
            var pumpTask = Task.Run(async () =>
            {
                while (!pumpCts.IsCancellationRequested)
                {
                    server.PumpMainThread(8);
                    await Task.Delay(5);
                }
            });

            try
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };

                // 1. Missing token -> 401
                var unauth = http.GetAsync("/health").GetAwaiter().GetResult();
                Assert(unauth.StatusCode == HttpStatusCode.Unauthorized, "Missing Bearer token must return 401");

                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "secret-coop-token");

                // 2. GET /health -> 200
                var healthJson = JsonNode.Parse(http.GetStringAsync("/health").GetAwaiter().GetResult())!.AsObject();
                Assert(healthJson["ok"]!.GetValue<bool>() && healthJson["toolCount"]!.GetValue<int>() == 2,
                    "Health must report ok=true and hide test-only tools when testMode=false");

                // 3. Test-only tool hidden when testMode=false -> 404
                var hiddenResp = http.GetAsync("/api/get_diagnostics").GetAwaiter().GetResult();
                Assert(hiddenResp.StatusCode == HttpStatusCode.NotFound, "Test-only tool must be 404 when testMode=false");

                // 4. GET read-only tool with query params
                var echoJson = JsonNode.Parse(http.GetStringAsync("/api/echo_read?msg=hello_coop").GetAwaiter().GetResult())!.AsObject();
                Assert(echoJson["msg"]!.GetValue<string>() == "hello_coop", "GET /api/echo_read query mismatch");

                // 5. GET on write tool -> 405
                var methodResp = http.GetAsync("/api/mutate_write").GetAwaiter().GetResult();
                Assert(methodResp.StatusCode == HttpStatusCode.MethodNotAllowed, "GET on write tool must return 405");

                // 6. POST on write tool -> 200
                var postResp = http.PostAsync("/api/mutate_write",
                    new StringContent("{\"delta\":42}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
                Assert(postResp.StatusCode == HttpStatusCode.OK, "POST /api/mutate_write must succeed");
                var postJson = JsonNode.Parse(postResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
                Assert(postJson["delta"]!.GetValue<int>() == 42, "POST payload mismatch");

                // 7. MCP Streamable HTTP JSON-RPC 2.0 round-trip: initialize -> initialized -> ping -> tools/list -> tools/call
                JsonObject CallMcp(string body)
                {
                    var r = http.PostAsync("/mcp", new StringContent(body, Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
                    Assert(r.StatusCode == HttpStatusCode.OK, $"MCP HTTP failed: {r.StatusCode}");
                    return JsonNode.Parse(r.Content.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
                }

                var init = CallMcp("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}");
                Assert(init["result"]!["serverInfo"]!["name"]!.GetValue<string>() == "RimCoop", "MCP serverInfo mismatch");

                var notifResp = http.PostAsync("/mcp",
                    new StringContent("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
                Assert(notifResp.StatusCode == HttpStatusCode.Accepted, "MCP notification must return 202");

                var list1 = CallMcp("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}");
                Assert(list1["result"]!["tools"]!.AsArray().Count == 2, "MCP tools/list must hide test-only tools");

                testMode = true;
                var list2 = CallMcp("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/list\"}");
                Assert(list2["result"]!["tools"]!.AsArray().Count == 3, "MCP tools/list must expose get_diagnostics when testMode=true");

                var call = CallMcp("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"echo_read\",\"arguments\":{\"msg\":\"mcp_ok\"}}}");
                Assert(call["result"]!["isError"]!.GetValue<bool>() == false, "MCP tools/call isError must be false");
                string text = call["result"]!["content"]![0]!["text"]!.GetValue<string>();
                var inner = JsonNode.Parse(text)!.AsObject();
                Assert(inner["msg"]!.GetValue<string>() == "mcp_ok", "MCP tools/call payload mismatch");
            }
            finally
            {
                pumpCts.Cancel();
                try { pumpTask.Wait(1000); } catch { }
            }
        });

        runTest("AgentPerception_SelectRecentDiagnosticErrors_ReturnsNewestTailWithFullStack", () =>
        {
            var longStack = "Error: " + new string('X', 2000);
            var entries = new[]
            {
                (1, "old-0"),
                (2, "old-1"),
                (1, "mid-2"),
                (3, longStack)
            };
            var selected = AgentPerception.SelectRecentDiagnosticErrors(entries, maxErrors: 2, maxTextLength: 1600);
            Assert(selected.Count == 2, $"Expected 2 newest errors, got {selected.Count}");
            Assert(selected[0].Text == "mid-2", $"Expected mid-2 first in tail, got {selected[0].Text}");
            Assert(selected[1].Repeats == 3 && selected[1].Text.Length == 1600,
                $"Expected repeats=3 and clipped len=1600, got repeats={selected[1].Repeats} len={selected[1].Text.Length}");
        });
    }

    private enum FakeHotelPricingStrategy
    {
        Budget,
        Balanced,
        Premium
    }

    private sealed class FakeHotelMapComponent(Map map) : MapComponent(map)
    {
        public bool Closed;
        public int SetClosedCalls;
        public FakeHotelPricingStrategy pricingStrategy;
        public bool bookingFeeAuto = true;
        public float bookingFee = 20f;

        public void SetClosed(bool value)
        {
            SetClosedCalls++;
            Closed = value;
        }
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }
}
