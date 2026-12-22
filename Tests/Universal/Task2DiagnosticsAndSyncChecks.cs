using RimCoop.Commands;
using RimCoop.Net;
using RimCoop.Sync;

internal static class Task2DiagnosticsAndSyncChecks
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Task2 P1 check failed: " + reason);
    }

    internal static void Run(Action<string, Action> run)
    {
        run("T204_ModOperationTracer_CorrelatesLifecycle_PinpointsFiveFailureModes_RedactsSecretsAndXml_ZeroCostWhenOff", VerifyModOperationTracer);
        run("T205_DeclarativeHudAndStaticSync_TwoImplementationsAndSubclasses_SingleExec_SpectatorDeny_LocalIsolation_AndReset", VerifyDeclarativeHudAndStaticSync);
    }

    private static void VerifyModOperationTracer()
    {
        var tracer = ModOperationTracer.Shared;
        tracer.Enabled = false;
        tracer.Reset();

        // 0. Disabled mode: 0 records, 0 allocations/logs
        long idWhenOff = tracer.BeginOperation("off:1", "SomeMod", "BtnA", "Thing_10", "api_key=SECRET12345");
        tracer.RecordClientSendResult("off:1", true);
        Check(idWhenOff == 0 && tracer.Count == 0, "disabled ModOperationTracer must retain 0 entries");

        tracer.Enabled = true;
        try
        {
            // 1. Normal end-to-end operation + XML & credential redaction check
            tracer.BeginOperation("op:normal", "TechMod", "Command_ToggleShield", "Thing_Turret_42", "<savegame><fullWorldXml>...</fullWorldXml></savegame>");
            tracer.RecordClientSendResult("op:normal", sent: true);
            tracer.RecordHostRuling("op:normal", accepted: true);
            tracer.RecordHostBroadcast("op:normal", deliveredPeers: 2);
            tracer.RecordClientApplyResult("op:normal", applied: true);

            var normal = tracer.FindByKey("op:normal");
            Check(normal != null &&
                  normal.Outcome == ModOpOutcome.Completed &&
                  normal.LastSuccessfulStage == ModOpStage.ClientApplied &&
                  normal.BroadcastDeliveredPeers == 2 &&
                  !normal.PayloadSummary.Contains("fullWorldXml", StringComparison.Ordinal),
                "normal op must reach ClientApplied and redact raw XML payload");

            // Secret redaction check
            tracer.BeginOperation("op:secret", "TalkMod", "SaveEndpoint", "GlobalSettings", "Bearer sk-live-999999-apikey=abc");
            var secretRec = tracer.FindByKey("op:secret");
            Check(secretRec != null &&
                  secretRec.PayloadSummary.StartsWith("<redacted-secret", StringComparison.Ordinal) &&
                  !secretRec.PayloadSummary.Contains("sk-live", StringComparison.Ordinal),
                "credentials/tokens must never be stored in trace records");

            // 2. Spectator denial
            tracer.RecordSpectatorDenied("op:spectator", "FactionMod", "Btn_Rename", "Faction_3");
            var spec = tracer.FindByKey("op:spectator");
            Check(spec != null && spec.Outcome == ModOpOutcome.DeniedSpectator && spec.LastSuccessfulStage == ModOpStage.Captured,
                "spectator denial must pinpoint Captured as last stage and DeniedSpectator reason");

            // 3. Other-mod Harmony prefix cancellation
            tracer.BeginOperation("op:prefix_cancel", "CombatMod", "Gizmo_Fire", "Pawn_8");
            tracer.RecordCancelledByOtherPrefix("op:prefix_cancel", "OtherGuardMod.Prefix");
            var cancelled = tracer.FindByKey("op:prefix_cancel");
            Check(cancelled != null &&
                  cancelled.Outcome == ModOpOutcome.CancelledByOtherPrefix &&
                  cancelled.LastSuccessfulStage == ModOpStage.Captured &&
                  cancelled.FailureReason.Contains("OtherGuardMod.Prefix", StringComparison.Ordinal),
                "other-prefix cancel must pinpoint exact cancelling prefix");

            // 4. Client send failure
            tracer.BeginOperation("op:send_fail", "FactoryMod", "Slider_Rate", "Thing_77");
            tracer.RecordClientSendResult("op:send_fail", sent: false, failureReason: "OutboundQueueFull");
            var sendFail = tracer.FindByKey("op:send_fail");
            Check(sendFail != null &&
                  sendFail.Outcome == ModOpOutcome.ClientSendFailed &&
                  sendFail.LastSuccessfulStage == ModOpStage.Captured &&
                  sendFail.FailureReason == "OutboundQueueFull",
                "send failure must pinpoint Captured as last ok stage and OutboundQueueFull");

            // 5. Client apply failure after host accepted & broadcast
            tracer.BeginOperation("op:apply_fail", "BioMod", "Btn_Inject", "Pawn_19");
            tracer.RecordClientSendResult("op:apply_fail", sent: true);
            tracer.RecordHostRuling("op:apply_fail", accepted: true);
            tracer.RecordHostBroadcast("op:apply_fail", deliveredPeers: 1);
            tracer.RecordClientApplyResult("op:apply_fail", applied: false, failureReason: "TargetDespawnedOnClient");
            var applyFail = tracer.FindByKey("op:apply_fail");
            Check(applyFail != null &&
                  applyFail.Outcome == ModOpOutcome.ClientApplyFailed &&
                  applyFail.LastSuccessfulStage == ModOpStage.HostBroadcast &&
                  applyFail.FailureReason == "TargetDespawnedOnClient",
                "client apply failure must pinpoint HostBroadcast as last ok stage and TargetDespawnedOnClient");

            string report = tracer.ExportReport();
            Check(report.Contains("op:apply_fail", StringComparison.Ordinal) &&
                  !report.Contains("sk-live", StringComparison.Ordinal) &&
                  !report.Contains("fullWorldXml", StringComparison.Ordinal),
                "exported report must include structured stages while excluding secrets and raw XML");

            // Bounded capacity check (MaxRetainedRecords = 256)
            for (int i = 0; i < 300; i++)
                tracer.BeginOperation($"op:ring:{i}", "BulkMod", "Click", $"T_{i}");
            Check(tracer.Count == ModOperationTracer.MaxRetainedRecords,
                $"ring buffer must stay capped at {ModOperationTracer.MaxRetainedRecords}, got {tracer.Count}");
        }
        finally
        {
            tracer.Enabled = false;
            tracer.Reset();
        }
    }

    // Implementation A + Derived Subclass A2
    private class AlphaStandaloneHud
    {
        public static bool LocalShowCompactGrid = true;
        public static int SharedGlobalAlertTier = 1;
        public static int HostActionExecutions;
        public static string LastExecutedHudSubtype = string.Empty;
        public static string LastExecutedArg = string.Empty;
    }

    private sealed class DerivedAlphaTacticalHud : AlphaStandaloneHud { }

    // Implementation B + Derived Subclass B2
    private class BetaLogisticsOverlay
    {
        public static float LocalOpacity = 0.85f;
        public static string SharedDispatchPolicy { get; set; } = "Balanced";
        public static int HostDispatchTriggers;
        public static Type? LastTriggeredSubtype;
    }

    private sealed class DerivedBetaOrbitalOverlay : BetaLogisticsOverlay { }

    private static void VerifyDeclarativeHudAndStaticSync()
    {
        ModOperationTracer.Shared.Enabled = true;
        try
        {
            AlphaStandaloneHud.LocalShowCompactGrid = true;
            AlphaStandaloneHud.SharedGlobalAlertTier = 1;
            AlphaStandaloneHud.HostActionExecutions = 0;
            BetaLogisticsOverlay.LocalOpacity = 0.85f;
            BetaLogisticsOverlay.SharedDispatchPolicy = "Balanced";
            BetaLogisticsOverlay.HostDispatchTriggers = 0;
            DeclarativeHudAndStaticSync.ClearRegistrationsForTests();

            // Register two distinct HUD/static implementations (field + property + local prefs + base HUD actions)
            DeclarativeHudAndStaticSync.RegisterLocalDisplayPreference(
                "alpha.local.compact_grid",
                typeof(AlphaStandaloneHud),
                static () => AlphaStandaloneHud.LocalShowCompactGrid,
                static v => AlphaStandaloneHud.LocalShowCompactGrid = v);
            DeclarativeHudAndStaticSync.RegisterSharedStaticMember(
                "alpha.shared.alert_tier",
                typeof(AlphaStandaloneHud),
                nameof(AlphaStandaloneHud.SharedGlobalAlertTier));
            DeclarativeHudAndStaticSync.RegisterHostHudAction(
                "alpha.hud.trigger_siren",
                typeof(AlphaStandaloneHud),
                static (_, subtype, arg) =>
                {
                    AlphaStandaloneHud.HostActionExecutions++;
                    AlphaStandaloneHud.LastExecutedHudSubtype = subtype.Name;
                    AlphaStandaloneHud.LastExecutedArg = arg;
                });

            DeclarativeHudAndStaticSync.RegisterLocalDisplayPreference(
                "beta.local.opacity",
                typeof(BetaLogisticsOverlay),
                static () => BetaLogisticsOverlay.LocalOpacity,
                static v => BetaLogisticsOverlay.LocalOpacity = v);
            DeclarativeHudAndStaticSync.RegisterSharedStaticMember(
                "beta.shared.dispatch_policy",
                typeof(BetaLogisticsOverlay),
                nameof(BetaLogisticsOverlay.SharedDispatchPolicy));
            DeclarativeHudAndStaticSync.RegisterHostHudAction(
                "beta.hud.launch_shuttle",
                typeof(BetaLogisticsOverlay),
                static (_, subtype, _) =>
                {
                    BetaLogisticsOverlay.HostDispatchTriggers++;
                    BetaLogisticsOverlay.LastTriggeredSubtype = subtype;
                });

            int networkPacketsSent = 0;
            DeclarativeHudAndStaticSync.TestIsClientOverride = () => true;
            DeclarativeHudAndStaticSync.TestIsSpectatorOverride = () => false;
            DeclarativeHudAndStaticSync.TestHostCanPeerControlOverride = _ => true;
            DeclarativeHudAndStaticSync.TestBroadcastToClientsOverride = (ch, data) =>
            {
                DeclarativeHudAndStaticSync.HandleStaticBroadcastOnClient(new CustomModSyncPayload(500, 1, ch, data));
            };
            DeclarativeHudAndStaticSync.TestSendToHostOverride = (ch, data) =>
            {
                networkPacketsSent++;
                if (ch == DeclarativeHudAndStaticSync.ChannelStaticSetReq)
                    DeclarativeHudAndStaticSync.HandleStaticSetOnHost(2, new CustomModSyncPayload(500, networkPacketsSent, ch, data));
                else if (ch == DeclarativeHudAndStaticSync.ChannelHudActionReq)
                    DeclarativeHudAndStaticSync.HandleHudActionOnHost(2, new CustomModSyncPayload(500, networkPacketsSent, ch, data));
                return true;
            };

            // 1. Local display preferences never emit network packets and never overwrite remote peers
            Check(DeclarativeHudAndStaticSync.TrySetLocalPreference("alpha.local.compact_grid", false) &&
                  DeclarativeHudAndStaticSync.TrySetLocalPreference("beta.local.opacity", 0.40f),
                "local preferences must update locally");
            Check(!AlphaStandaloneHud.LocalShowCompactGrid && Math.Abs(BetaLogisticsOverlay.LocalOpacity - 0.40f) < 0.001f && networkPacketsSent == 0,
                "local preference updates must emit 0 network packets");

            // 2. Authorized client mutates shared static field & property -> Host applies & broadcasts -> converges cleanly
            Check(DeclarativeHudAndStaticSync.TryRequestSharedStaticChange("alpha.shared.alert_tier", 4) &&
                  DeclarativeHudAndStaticSync.TryRequestSharedStaticChange("beta.shared.dispatch_policy", "PriorityExpress"),
                "authorized client shared static updates must succeed");
            Check(AlphaStandaloneHud.SharedGlobalAlertTier == 4 && BetaLogisticsOverlay.SharedDispatchPolicy == "PriorityExpress",
                "shared static field (Alpha) and static property (Beta) must converge to authoritative values");

            // 3. Derived HUD subclasses invoke Host action -> executes EXACTLY ONCE on Host
            var derivedAlpha = new DerivedAlphaTacticalHud();
            var derivedBeta = new DerivedBetaOrbitalOverlay();
            Check(DeclarativeHudAndStaticSync.TryInvokeHudAction("alpha.hud.trigger_siren", derivedAlpha, "sector-7") &&
                  DeclarativeHudAndStaticSync.TryInvokeHudAction("beta.hud.launch_shuttle", derivedBeta, "pad-2"),
                "derived HUD subclasses must match registered base HUD bindings");
            Check(AlphaStandaloneHud.HostActionExecutions == 1 &&
                  AlphaStandaloneHud.LastExecutedHudSubtype == nameof(DerivedAlphaTacticalHud) &&
                  AlphaStandaloneHud.LastExecutedArg == "sector-7" &&
                  BetaLogisticsOverlay.HostDispatchTriggers == 1 &&
                  BetaLogisticsOverlay.LastTriggeredSubtype == typeof(DerivedBetaOrbitalOverlay),
                "shared HUD actions must execute exactly once on Host with exact derived subtype metadata");

            // 4. Spectator rejection (both client gate and host gate) -> 0 executions, 0 static state mutations
            DeclarativeHudAndStaticSync.TestIsSpectatorOverride = () => true;
            Check(!DeclarativeHudAndStaticSync.TryRequestSharedStaticChange("alpha.shared.alert_tier", 99) &&
                  !DeclarativeHudAndStaticSync.TryInvokeHudAction("alpha.hud.trigger_siren", derivedAlpha, "unauthorized"),
                "spectator client must be blocked before sending");
            Check(AlphaStandaloneHud.SharedGlobalAlertTier == 4 && AlphaStandaloneHud.HostActionExecutions == 1,
                "spectator attempt must leave shared static state and execution counter untouched");

            // Host-side spectator check even if raw packet forged
            DeclarativeHudAndStaticSync.TestHostCanPeerControlOverride = _ => false;
            DeclarativeHudAndStaticSync.TestIsSpectatorOverride = () => false;
            _ = DeclarativeHudAndStaticSync.TryRequestSharedStaticChange("beta.shared.dispatch_policy", "ForgedPolicy");
            _ = DeclarativeHudAndStaticSync.TryInvokeHudAction("beta.hud.launch_shuttle", derivedBeta, "forged");
            Check(BetaLogisticsOverlay.SharedDispatchPolicy == "PriorityExpress" && BetaLogisticsOverlay.HostDispatchTriggers == 1,
                "Host permission check must reject unauthorized peer static/HUD packets");

            // 5. Save switch / reconnect cleanup restores shared static fields to initial baselines while keeping local UI prefs intact
            MirrorSyncRuntime.ResetAll();
            Check(AlphaStandaloneHud.SharedGlobalAlertTier == 1 && BetaLogisticsOverlay.SharedDispatchPolicy == "Balanced",
                "ResetAll/ResetSessionState must restore shared static fields & properties to clean baselines without residue");
            Check(!AlphaStandaloneHud.LocalShowCompactGrid && Math.Abs(BetaLogisticsOverlay.LocalOpacity - 0.40f) < 0.001f,
                "local UI preferences must not be clobbered by shared session state reset");
        }
        finally
        {
            DeclarativeHudAndStaticSync.TestIsClientOverride = null;
            DeclarativeHudAndStaticSync.TestIsSpectatorOverride = null;
            DeclarativeHudAndStaticSync.TestHostCanPeerControlOverride = null;
            DeclarativeHudAndStaticSync.TestSendToHostOverride = null;
            DeclarativeHudAndStaticSync.TestBroadcastToClientsOverride = null;
            DeclarativeHudAndStaticSync.ClearRegistrationsForTests();
            ModOperationTracer.Shared.Enabled = false;
            ModOperationTracer.Shared.Reset();
        }
    }
}
