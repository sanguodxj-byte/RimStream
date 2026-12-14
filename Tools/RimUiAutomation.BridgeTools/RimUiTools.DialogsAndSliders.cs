using System.Collections;
using System.Reflection;
using RimBridgeServer.Sdk;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimUiAutomation.BridgeTools;

public sealed partial class RimUiTools
{
    [Tool("rimui/inspect_slider_dialog",
        Description = "Inspect an open Dialog_Slider (from, to, curValue, roundTo, rendered label).",
        ResultDescription = "{ open, from, to, curValue, roundTo, label }")]
    public Task<object> InspectSliderDialog(IRimBridgeContext ctx, CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var dlg = FindOpenWindow<Dialog_Slider>();
            if (dlg == null) return new { open = false };

            int cur = RimUiReflection.SliderCurValue?.GetValue(dlg) is int cv ? cv : dlg.from;
            string label = dlg.textGetter != null ? dlg.textGetter(cur) : cur.ToString();
            return new
            {
                open = true,
                from = dlg.from,
                to = dlg.to,
                curValue = cur,
                roundTo = dlg.roundTo,
                label
            };
        }, cancellationToken);

    [Tool("rimui/interact_slider_dialog",
        Description = "Interact with an open Dialog_Slider: adjust curValue and choose action = 'confirm' | 'cancel' | 'preview'. Confirm closes the dialog and triggers confirmAction(value).",
        ResultDescription = "{ ok, action, from, to, curValue, label, stillOpen }")]
    public Task<object> InteractSliderDialog(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Target integer value (clamped to [from, to]). Omit or pass int.MinValue to keep current.", Required = false)]
        int value = int.MinValue,
        [ToolParameter(Description = "Action: 'confirm' (default), 'cancel', or 'preview'.", Required = false)]
        string action = "confirm",
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var dlg = FindOpenWindow<Dialog_Slider>();
            if (dlg == null) return new { ok = false, error = "No Dialog_Slider is open." };

            int cur = RimUiReflection.SliderCurValue?.GetValue(dlg) is int existing ? existing : dlg.from;
            if (value != int.MinValue)
            {
                cur = Math.Clamp(value, Math.Min(dlg.from, dlg.to), Math.Max(dlg.from, dlg.to));
                RimUiReflection.SliderCurValue?.SetValue(dlg, cur);
            }

            string label = dlg.textGetter != null ? dlg.textGetter(cur) : cur.ToString();
            string mode = action?.Trim().ToLowerInvariant() ?? "confirm";

            switch (mode)
            {
                case "preview":
                    return new { ok = true, action = "preview", from = dlg.from, to = dlg.to, curValue = cur, label, stillOpen = true };
                case "cancel":
                    dlg.Close(doCloseSound: false);
                    return new { ok = true, action = "cancel", from = dlg.from, to = dlg.to, curValue = cur, label, stillOpen = Find.WindowStack?.IsOpen(dlg) ?? false };
                case "confirm":
                {
                    var confirm = RimUiReflection.SliderConfirmAction?.GetValue(dlg) as Action<int>;
                    dlg.Close(doCloseSound: false);
                    confirm?.Invoke(cur);
                    return new { ok = true, action = "confirm", from = dlg.from, to = dlg.to, curValue = cur, label, stillOpen = Find.WindowStack?.IsOpen(dlg) ?? false };
                }
                default:
                    return new { ok = false, error = $"Unknown action '{action}'. Use confirm|cancel|preview." };
            }
        }, cancellationToken);

    [Tool("rimui/interact_rename_dialog",
        Description = "Inspect, confirm, or cancel an open Dialog_Rename<T> subclass (Zone/Area/BuildingStorage/Policy/Bill) or Dialog_NamePawn.",
        ResultDescription = "{ ok, dialogType, action, previousName, newName, accepted, reason, stillOpen }")]
    public Task<object> InteractRenameDialog(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "New name/nickname to apply on confirm.", Required = false)]
        string? newName = null,
        [ToolParameter(Description = "Optional first name (Dialog_NamePawn NameTriple only).", Required = false)]
        string? firstName = null,
        [ToolParameter(Description = "Optional last name (Dialog_NamePawn NameTriple only).", Required = false)]
        string? lastName = null,
        [ToolParameter(Description = "Optional backstory title (Dialog_NamePawn only).", Required = false)]
        string? title = null,
        [ToolParameter(Description = "Action: 'inspect' | 'confirm' (default) | 'cancel'.", Required = false)]
        string action = "confirm",
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            string mode = action?.Trim().ToLowerInvariant() ?? "confirm";

            // 1. Dialog_NamePawn
            var namePawn = FindOpenWindow<Dialog_NamePawn>();
            if (namePawn != null)
            {
                var pawn = RimUiReflection.NamePawnTarget?.GetValue(namePawn) as Pawn;
                string prevNick = RimUiReflection.NamePawnCurNick?.GetValue(namePawn) as string ?? "";
                if (mode == "inspect")
                {
                    return (object)new
                    {
                        ok = true,
                        dialogType = nameof(Dialog_NamePawn),
                        action = "inspect",
                        previousName = prevNick,
                        pawnId = pawn?.thingIDNumber ?? -1,
                        stillOpen = true
                    };
                }
                if (mode == "cancel")
                {
                    namePawn.Close(doCloseSound: false);
                    return new { ok = true, dialogType = nameof(Dialog_NamePawn), action = "cancel", previousName = prevNick, stillOpen = Find.WindowStack?.IsOpen(namePawn) ?? false };
                }

                if (RimUiReflection.NamePawnNames?.GetValue(namePawn) is IList nameContexts)
                {
                    SetNameContextField(nameContexts, "FirstName", firstName);
                    SetNameContextField(nameContexts, "LastName", lastName);
                    SetNameContextField(nameContexts, "BackstoryTitle", title);
                }
                if (newName != null)
                    RimUiReflection.NamePawnCurNick?.SetValue(namePawn, newName);

                var built = RimUiReflection.NamePawnBuildName?.Invoke(namePawn, null) as Name;
                if (built == null || !built.IsValid)
                    return new { ok = false, dialogType = nameof(Dialog_NamePawn), action = "confirm", previousName = prevNick, newName, accepted = false, reason = "Built name is invalid." };

                if (pawn != null)
                {
                    pawn.Name = built;
                    if (pawn.story != null)
                        pawn.story.Title = RimUiReflection.NamePawnCurTitle?.GetValue(namePawn) as string;
                    pawn.babyNamingDeadline = -1;
                }
                Find.WindowStack?.TryRemove(namePawn, doCloseSound: false);
                return new
                {
                    ok = true,
                    dialogType = nameof(Dialog_NamePawn),
                    action = "confirm",
                    previousName = prevNick,
                    newName = built.ToStringFull,
                    accepted = true,
                    reason = "",
                    stillOpen = Find.WindowStack?.IsOpen(namePawn) ?? false
                };
            }

            // 2. Dialog_Rename<T>
            Window? renameDlg = null;
            var windows = Find.WindowStack?.Windows;
            if (windows != null)
            {
                for (int i = windows.Count - 1; i >= 0; i--)
                {
                    if (windows[i] != null && RimUiReflection.IsDialogRename(windows[i]))
                    {
                        renameDlg = windows[i];
                        break;
                    }
                }
            }
            if (renameDlg == null)
                return new { ok = false, error = "No Dialog_Rename<T> or Dialog_NamePawn is open." };

            Type dlgType = renameDlg.GetType();
            var curNameField = RimUiReflection.FindFieldInHierarchy(dlgType, "curName");
            var renamingField = RimUiReflection.FindFieldInHierarchy(dlgType, "renaming");
            string prev = curNameField?.GetValue(renameDlg) as string ?? "";

            if (mode == "inspect")
                return (object)new { ok = true, dialogType = dlgType.Name, action = "inspect", previousName = prev, stillOpen = true };

            if (mode == "cancel")
            {
                renameDlg.Close(doCloseSound: false);
                return new { ok = true, dialogType = dlgType.Name, action = "cancel", previousName = prev, stillOpen = Find.WindowStack?.IsOpen(renameDlg) ?? false };
            }

            string targetName = newName ?? prev;
            curNameField?.SetValue(renameDlg, targetName);

            var nameIsValid = RimUiReflection.FindMethodInHierarchy(dlgType, "NameIsValid");
            if (nameIsValid != null && nameIsValid.Invoke(renameDlg, [targetName]) is AcceptanceReport report && !report.Accepted)
            {
                return new
                {
                    ok = false,
                    dialogType = dlgType.Name,
                    action = "confirm",
                    previousName = prev,
                    newName = targetName,
                    accepted = false,
                    reason = report.Reason ?? "Invalid name",
                    stillOpen = true
                };
            }

            if (renamingField?.GetValue(renameDlg) is IRenameable renameable)
                renameable.RenamableLabel = targetName;

            RimUiReflection.FindMethodInHierarchy(dlgType, "OnRenamed")?.Invoke(renameDlg, [targetName]);
            Find.WindowStack?.TryRemove(renameDlg, doCloseSound: false);
            return new
            {
                ok = true,
                dialogType = dlgType.Name,
                action = "confirm",
                previousName = prev,
                newName = targetName,
                accepted = true,
                reason = "",
                stillOpen = Find.WindowStack?.IsOpen(renameDlg) ?? false
            };
        }, cancellationToken);

    [Tool("rimui/list_and_drag_gizmo_slider",
        Description = "List all Gizmo_Slider bars on currently selected objects (refuel/psyfocus/recharge/custom mod sliders) and optionally drag one to targetPercent.",
        ResultDescription = "{ ok, count, sliders, dragged }")]
    public Task<object> ListAndDragGizmoSlider(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Zero-based slider index to drag (-1 to list only).", Required = false)]
        int sliderIndex = -1,
        [ToolParameter(Description = "Optional Title substring to match slider when sliderIndex < 0.", Required = false)]
        string? title = null,
        [ToolParameter(Description = "Target normalized slider value to drag to (clamped to DragRange).", Required = false)]
        float targetPercent = -1f,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var sliders = CollectSelectedSliders();
            var described = new List<object>(sliders.Count);
            for (int i = 0; i < sliders.Count; i++)
                described.Add(DescribeGizmoSlider(i, sliders[i]));

            if (sliderIndex < 0 && string.IsNullOrWhiteSpace(title))
                return (object)new { ok = true, count = described.Count, sliders = described, dragged = false };

            Gizmo_Slider? target = null;
            int resolvedIdx = -1;
            if (sliderIndex >= 0 && sliderIndex < sliders.Count)
            {
                target = sliders[sliderIndex];
                resolvedIdx = sliderIndex;
            }
            else if (!string.IsNullOrWhiteSpace(title))
            {
                for (int i = 0; i < sliders.Count; i++)
                {
                    string t = RimUiReflection.GizmoSliderTitle?.GetValue(sliders[i]) as string ?? "";
                    if (t.Contains(title, StringComparison.OrdinalIgnoreCase))
                    {
                        target = sliders[i];
                        resolvedIdx = i;
                        break;
                    }
                }
            }

            if (target == null)
                return new { ok = false, error = "Matching Gizmo_Slider not found.", count = described.Count, sliders = described };

            bool draggable = RimUiReflection.GizmoSliderIsDraggable?.GetValue(target) as bool? ?? true;
            if (!draggable)
                return new { ok = false, error = "Target Gizmo_Slider IsDraggable is false.", count = described.Count, sliders = described };

            var range = RimUiReflection.GizmoSliderDragRange?.GetValue(target) is FloatRange fr ? fr : FloatRange.ZeroToOne;
            float before = RimUiReflection.GizmoSliderTarget?.GetValue(target) as float? ?? 0f;
            float clamped = Mathf.Clamp(targetPercent, range.min, range.max);

            RimUiReflection.GizmoSliderDraggingBar?.SetValue(target, true);
            RimUiReflection.GizmoSliderTarget?.SetValue(target, clamped);
            RimUiReflection.GizmoSliderDraggingBar?.SetValue(target, false);

            float after = RimUiReflection.GizmoSliderTarget?.GetValue(target) as float? ?? clamped;
            return new
            {
                ok = true,
                count = described.Count,
                dragged = true,
                sliderIndex = resolvedIdx,
                beforeTarget = before,
                afterTarget = after,
                afterSnapshot = DescribeGizmoSlider(resolvedIdx, target)
            };
        }, cancellationToken);

    private static List<Gizmo_Slider> CollectSelectedSliders()
    {
        var result = new List<Gizmo_Slider>();
        var selected = Find.Selector?.SelectedObjects;
        if (selected == null) return result;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i] is ISelectable sel)
            {
                foreach (var g in sel.GetGizmos())
                {
                    if (g is Gizmo_Slider gs) result.Add(gs);
                }
            }
        }
        return result;
    }

    private static object DescribeGizmoSlider(int index, Gizmo_Slider gs)
    {
        var range = RimUiReflection.GizmoSliderDragRange?.GetValue(gs) is FloatRange fr ? fr : FloatRange.ZeroToOne;
        return new
        {
            index,
            type = gs.GetType().Name,
            title = RimUiReflection.GizmoSliderTitle?.GetValue(gs) as string ?? "",
            barLabel = RimUiReflection.GizmoSliderBarLabel?.GetValue(gs) as string ?? "",
            target = RimUiReflection.GizmoSliderTarget?.GetValue(gs) as float? ?? 0f,
            valuePercent = RimUiReflection.GizmoSliderValuePercent?.GetValue(gs) as float? ?? 0f,
            min = range.min,
            max = range.max,
            isDraggable = RimUiReflection.GizmoSliderIsDraggable?.GetValue(gs) as bool? ?? false
        };
    }

    private static void SetNameContextField(IList nameContexts, string textboxName, string? newValue)
    {
        if (newValue == null) return;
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
}
