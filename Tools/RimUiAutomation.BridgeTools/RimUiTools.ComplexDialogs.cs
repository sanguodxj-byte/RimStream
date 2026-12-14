using RimBridgeServer.Sdk;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;

namespace RimUiAutomation.BridgeTools;

public sealed partial class RimUiTools
{
    [Tool("rimui/interact_transferable_dialog",
        Description = "Inspect, adjust TransferableOneWay quantities, accept, or cancel an open Dialog_FormCaravan / Dialog_SplitCaravan / Dialog_LoadTransporters / Dialog_EnterPortal.",
        ResultDescription = "{ ok, dialogType, action, transferableCount, items, accepted, stillOpen }")]
    public Task<object> InteractTransferableDialog(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Action: 'inspect' (default) | 'adjust' | 'accept' | 'cancel'.", Required = false)] string action = "inspect",
        [ToolParameter(Description = "Zero-based transferable index for 'adjust'.", Required = false)] int index = -1,
        [ToolParameter(Description = "Optional ThingDef defName or Label substring to match transferable when index < 0.", Required = false)] string? thingDefName = null,
        [ToolParameter(Description = "Target CountToTransfer for 'adjust'.", Required = false)] int count = 0,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            if (!TryFindOpenTransferableDialog(out var dlg, out var list, out var acceptMethod))
                return new { ok = false, error = "No Transferable dialog (FormCaravan/SplitCaravan/LoadTransporters/EnterPortal) is open." };

            string mode = action?.Trim().ToLowerInvariant() ?? "inspect";
            string dType = dlg!.GetType().Name;

            if (mode == "cancel")
            {
                dlg.Close(doCloseSound: false);
                return new { ok = true, dialogType = dType, action = "cancel", stillOpen = Find.WindowStack?.IsOpen(dlg) ?? false };
            }

            if (mode == "adjust")
            {
                if (list == null) return new { ok = false, error = "transferables list is null." };
                TransferableOneWay? match = null;
                if (index >= 0 && index < list.Count)
                {
                    match = list[index];
                }
                else if (!string.IsNullOrWhiteSpace(thingDefName))
                {
                    match = list.FirstOrDefault(t =>
                        t != null &&
                        ((t.ThingDef?.defName?.Equals(thingDefName, StringComparison.OrdinalIgnoreCase) ?? false) ||
                         (t.LabelCap.ToString().Contains(thingDefName, StringComparison.OrdinalIgnoreCase))));
                }
                if (match == null)
                    return new { ok = false, error = "Matching TransferableOneWay not found." };

                int clamped = Math.Clamp(count, match.GetMinimumToTransfer(), match.GetMaximumToTransfer());
                match.AdjustTo(clamped);
                if (dlg is Dialog_FormCaravan fcChanged)
                    RimUiReflection.FormCaravanNotifyTransferablesChanged?.Invoke(fcChanged, null);
            }

            if (mode == "accept")
            {
                bool ok = acceptMethod?.Invoke(dlg, null) is bool b && b;
                if (ok && (Find.WindowStack?.IsOpen(dlg) ?? false))
                    dlg.Close(doCloseSound: false);
                return new
                {
                    ok,
                    dialogType = dType,
                    action = "accept",
                    accepted = ok,
                    stillOpen = Find.WindowStack?.IsOpen(dlg) ?? false
                };
            }

            var items = (list ?? []).Select((t, idx) => new
            {
                index = idx,
                def = t.ThingDef?.defName ?? "",
                label = t.LabelCap.ToString(),
                countToTransfer = t.CountToTransfer,
                maxCount = t.GetMaximumToTransfer(),
                stackCount = t.things?.Count ?? 0,
                isPawn = t.AnyThing is Pawn
            }).ToArray();

            return new
            {
                ok = true,
                dialogType = dType,
                action = mode,
                transferableCount = items.Length,
                items = items.Take(40).ToArray(),
                stillOpen = true
            };
        }, cancellationToken);

    [Tool("rimui/interact_ritual_dialog",
        Description = "Inspect, confirm ('start'), or cancel an open Dialog_BeginRitual / Dialog_BeginGravshipLaunch / Dialog_BeginPsychicRitual.",
        ResultDescription = "{ ok, dialogType, action, roleSummary, started, stillOpen }")]
    public Task<object> InteractRitualDialog(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Action: 'inspect' (default) | 'start' | 'cancel'.", Required = false)] string action = "inspect",
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var lordJobDlg = FindOpenWindow<Dialog_BeginLordJob>();
            if (lordJobDlg == null)
                return new { ok = false, error = "No Dialog_BeginLordJob / Dialog_BeginRitual / Dialog_BeginPsychicRitual is open." };

            string dType = lordJobDlg.GetType().Name;
            string mode = action?.Trim().ToLowerInvariant() ?? "inspect";

            object roleSummary = lordJobDlg switch
            {
                Dialog_BeginRitual r when RimUiReflection.BeginRitualAssignments?.GetValue(r) is RitualRoleAssignments ra => new
                {
                    kind = "Ritual",
                    participants = ra.Participants.Select(p => p.thingIDNumber).ToArray(),
                    spectators = ra.SpectatorsForReading.Select(p => p.thingIDNumber).ToArray()
                },
                Dialog_BeginPsychicRitual pr when RimUiReflection.BeginPsychicRitualAssignments?.GetValue(pr) is PsychicRitualRoleAssignments pra => new
                {
                    kind = "PsychicRitual",
                    target = pra.Target.ToString(),
                    assignedPawns = pra.RoleAssignments.SelectMany(kv => kv.Value ?? []).Select(p => p.thingIDNumber).ToArray()
                },
                _ => new { kind = dType }
            };

            if (mode == "cancel")
            {
                lordJobDlg.Close(doCloseSound: false);
                return new { ok = true, dialogType = dType, action = "cancel", roleSummary, started = false, stillOpen = Find.WindowStack?.IsOpen(lordJobDlg) ?? false };
            }

            if (mode == "start")
            {
                RimUiReflection.BeginLordJobStart?.Invoke(lordJobDlg, null);
                if (Find.WindowStack?.IsOpen(lordJobDlg) ?? false)
                    lordJobDlg.Close(doCloseSound: false);
                return new { ok = true, dialogType = dType, action = "start", roleSummary, started = true, stillOpen = Find.WindowStack?.IsOpen(lordJobDlg) ?? false };
            }

            return (object)new { ok = true, dialogType = dType, action = "inspect", roleSummary, started = false, stillOpen = true };
        }, cancellationToken);

    private static bool TryFindOpenTransferableDialog(
        out Window? dialog,
        out List<TransferableOneWay>? transferables,
        out System.Reflection.MethodInfo? acceptMethod)
    {
        dialog = null;
        transferables = null;
        acceptMethod = null;

        var ws = Find.WindowStack?.Windows;
        if (ws == null) return false;

        for (int i = ws.Count - 1; i >= 0; i--)
        {
            var w = ws[i];
            if (w is Dialog_FormCaravan fc)
            {
                dialog = fc;
                transferables = RimUiReflection.FormCaravanTransferables?.GetValue(fc) as List<TransferableOneWay>;
                bool isReform = RimUiReflection.FormCaravanReform?.GetValue(fc) is true;
                acceptMethod = isReform ? RimUiReflection.FormCaravanTryReform : RimUiReflection.FormCaravanTrySend;
                return true;
            }
            if (w is Dialog_SplitCaravan sc)
            {
                dialog = sc;
                transferables = RimUiReflection.SplitCaravanTransferables?.GetValue(sc) as List<TransferableOneWay>;
                acceptMethod = RimUiReflection.SplitCaravanTrySplit;
                return true;
            }
            if (w is Dialog_LoadTransporters lt)
            {
                dialog = lt;
                transferables = RimUiReflection.LoadTransportersTransferables?.GetValue(lt) as List<TransferableOneWay>;
                acceptMethod = RimUiReflection.LoadTransportersTryAccept;
                return true;
            }
            if (w is Dialog_EnterPortal ep)
            {
                dialog = ep;
                transferables = RimUiReflection.EnterPortalTransferables?.GetValue(ep) as List<TransferableOneWay>;
                acceptMethod = RimUiReflection.EnterPortalTryAccept;
                return true;
            }
        }
        return false;
    }
}
