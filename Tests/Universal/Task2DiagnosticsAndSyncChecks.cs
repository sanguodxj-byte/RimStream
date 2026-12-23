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
}
