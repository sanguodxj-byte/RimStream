using RimBridgeServer.Sdk;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimUiAutomation.BridgeTools;

public sealed partial class RimUiTools
{
    [Tool("rimui/list_selected_gizmos_detailed",
        Description = "Enumerate all Gizmos on currently selected objects with rich metadata: index, type, label, disabled, disabledReason, isToggle, isActive, isSlider, rightClickOptionCount.",
        ResultDescription = "{ ok, selectedCount, count, gizmos }")]
    public Task<object> ListSelectedGizmosDetailed(IRimBridgeContext ctx, CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            bool onWorld = WorldRendererUtility.WorldRendered;
            int selCount = onWorld
                ? (Find.WorldSelector?.SelectedObjects?.Count ?? 0)
                : (Find.Selector?.SelectedObjects?.Count ?? 0);
            if (selCount == 0)
                return new { ok = true, worldRendered = onWorld, selectedCount = 0, count = 0, gizmos = Array.Empty<object>() };

            var gizmos = CollectSelectedGizmos();
            var list = new List<object>(gizmos.Count);
            for (int i = 0; i < gizmos.Count; i++)
            {
                var g = gizmos[i];
                int rcCount = 0;
                try
                {
                    foreach (var _ in g.RightClickFloatMenuOptions) rcCount++;
                }
                catch { }

                string label = g is Command cmd ? cmd.LabelCap.ToString() : g is Gizmo_Slider gs ? (RimUiReflection.GizmoSliderTitle?.GetValue(gs) as string ?? gs.GetType().Name) : g.GetType().Name;
                string desc = g is Command cmd2 ? (cmd2.Desc ?? "") : "";
                bool? isActive = g is Command_Toggle toggle ? toggle.isActive?.Invoke() : null;

                list.Add(new
                {
                    index = i,
                    type = g.GetType().Name,
                    fullType = g.GetType().FullName,
                    label,
                    desc,
                    disabled = g.Disabled,
                    disabledReason = g.disabledReason ?? "",
                    isToggle = g is Command_Toggle,
                    isActive,
                    isSlider = g is Gizmo_Slider,
                    rightClickOptionCount = rcCount,
                    groupKey = g is Command cmd3 ? cmd3.groupKey : 0
                });
            }

            return new { ok = true, worldRendered = onWorld, selectedCount = selCount, count = list.Count, gizmos = list };
        }, cancellationToken);

    [Tool("rimui/right_click_gizmo",
        Description = "Inspect a gizmo's RightClickFloatMenuOptions, open them as a real FloatMenu on Find.WindowStack, or execute optionIndex directly.",
        ResultDescription = "{ ok, gizmoLabel, optionCount, options, executedOption }")]
    public Task<object> RightClickGizmo(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Zero-based gizmo index from rimui/list_selected_gizmos_detailed (-1 to match by label).", Required = false)]
        int gizmoIndex = -1,
        [ToolParameter(Description = "Optional gizmo label substring.", Required = false)]
        string? gizmoLabel = null,
        [ToolParameter(Description = "Option index to execute (-1 to only list/open FloatMenu).", Required = false)]
        int optionIndex = -1,
        [ToolParameter(Description = "If true and optionIndex < 0, pushes a real FloatMenu onto Find.WindowStack.", Required = false)]
        bool openFloatMenu = false,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var gizmos = CollectSelectedGizmos();
            Gizmo? target = ResolveGizmo(gizmos, gizmoIndex, gizmoLabel);
            if (target == null)
                return new { ok = false, error = "Matching gizmo not found." };

            var opts = new List<FloatMenuOption>();
            foreach (var o in target.RightClickFloatMenuOptions)
            {
                if (o != null) opts.Add(o);
            }

            string resolvedLabel = target is Command c ? c.LabelCap.ToString() : target.GetType().Name;
            var described = opts.Select((o, idx) => new
            {
                index = idx,
                label = o.Label,
                disabled = o.Disabled
            }).ToArray();

            if (optionIndex >= 0)
            {
                if (optionIndex >= opts.Count)
                    return new { ok = false, error = $"optionIndex {optionIndex} out of range (0..{opts.Count - 1}).", gizmoLabel = resolvedLabel, options = described };
                var opt = opts[optionIndex];
                if (opt.Disabled)
                    return new { ok = false, error = $"Option '{opt.Label}' is disabled.", gizmoLabel = resolvedLabel, options = described };
                opt.action?.Invoke();
                return new { ok = true, gizmoLabel = resolvedLabel, optionCount = opts.Count, options = described, executedOption = opt.Label };
            }

            if (openFloatMenu)
            {
                if (opts.Count == 0)
                    return new { ok = false, error = "Gizmo has no RightClickFloatMenuOptions to open.", gizmoLabel = resolvedLabel };
                Find.WindowStack?.Add(new FloatMenu(opts));
                return new { ok = true, gizmoLabel = resolvedLabel, optionCount = opts.Count, options = described, openedFloatMenu = true };
            }

            return (object)new { ok = true, gizmoLabel = resolvedLabel, optionCount = opts.Count, options = described, executedOption = (string?)null };
        }, cancellationToken);

    [Tool("rimui/inspect_targeter",
        Description = "Inspect active map Find.Targeter and world Find.WorldTargeter states (whether targeting is active, source/caster/tile mode).",
        ResultDescription = "{ mapTargeting, worldTargeting }")]
    public Task<object> InspectTargeter(IRimBridgeContext ctx, CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var mapT = Find.MapUI?.targeter;
            var worldT = Find.World?.UI?.targeter;

            object mapState = mapT == null
                ? new { active = false }
                : new
                {
                    active = mapT.IsTargeting,
                    hasSource = mapT.targetingSource != null,
                    sourceType = mapT.targetingSource?.GetType().Name ?? "",
                    hasActionDelegate = RimUiReflection.TargeterAction?.GetValue(mapT) != null,
                    casterPawnId = (RimUiReflection.TargeterCaster?.GetValue(mapT) as Pawn)?.thingIDNumber ?? -1
                };

            object worldState = worldT == null
                ? new { active = false }
                : new
                {
                    active = worldT.IsTargeting,
                    canTargetTiles = RimUiReflection.WorldTargeterCanTargetTiles?.GetValue(worldT) as bool? ?? false
                };

            return new { mapTargeting = mapState, worldTargeting = worldState };
        }, cancellationToken);

    [Tool("rimui/confirm_targeter",
        Description = "Confirm an active map Find.Targeter at cell (x, z) or on thingId, or cancel it (StopTargeting). Properly validates Targeter params & custom validator.",
        ResultDescription = "{ ok, action, cell, thingId, stillTargeting }")]
    public Task<object> ConfirmTargeter(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Target cell X.", Required = false)] int x = -1,
        [ToolParameter(Description = "Target cell Z.", Required = false)] int z = -1,
        [ToolParameter(Description = "Optional Thing ID to target instead of raw cell.", Required = false)] int thingId = -1,
        [ToolParameter(Description = "Cancel targeting instead of confirming.", Required = false)] bool cancel = false,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var targeter = Find.MapUI?.targeter;
            if (targeter == null || !targeter.IsTargeting)
                return new { ok = false, error = "Find.Targeter is not active." };

            if (cancel)
            {
                targeter.StopTargeting();
                return new { ok = true, action = "cancel", stillTargeting = targeter.IsTargeting };
            }

            var map = Find.CurrentMap;
            if (map == null) return new { ok = false, error = "Find.CurrentMap is null." };

            LocalTargetInfo lti;
            if (thingId > 0)
            {
                var thing = FindThingOnMap(map, thingId);
                if (thing == null) return new { ok = false, error = $"Thing {thingId} not found on current map." };
                lti = new LocalTargetInfo(thing);
            }
            else
            {
                var cell = new IntVec3(x, 0, z);
                if (!cell.InBounds(map)) return new { ok = false, error = $"Cell ({x},{z}) is out of bounds." };
                var pawn = map.thingGrid?.ThingAt<Pawn>(cell);
                lti = pawn != null ? new LocalTargetInfo(pawn) : new LocalTargetInfo(cell);
                bool isMeleeSrc = targeter.targetingSource is Verb_MeleeAttack ||
                                  (targeter.targetingSource is Verb mv ? mv.verbProps?.IsMeleeAttack == true : targeter.targetingSource?.IsMeleeAttack == true);
                if (!lti.HasThing && isMeleeSrc && targeter.targetingSource is { } meleeSrc && map.thingGrid != null)
                {
                    var thingsAt = map.thingGrid.ThingsListAt(cell);
                    for (int i = 0; i < thingsAt.Count; i++)
                    {
                        var cand = thingsAt[i];
                        if (cand == null || cand.Destroyed || !cand.Spawned || cand == meleeSrc.Caster)
                            continue;
                        if (cand.def?.category is not (ThingCategory.Pawn or ThingCategory.Building or ThingCategory.Item or ThingCategory.Plant))
                            continue;
                        var candLti = new LocalTargetInfo(cand);
                        if (meleeSrc.ValidateTarget(candLti))
                        {
                            lti = candLti;
                            break;
                        }
                    }
                }
            }

            bool requireMeleeThing = targeter.targetingSource is Verb_MeleeAttack ||
                                     (targeter.targetingSource is Verb mv2 ? mv2.verbProps?.IsMeleeAttack == true : targeter.targetingSource?.IsMeleeAttack == true);
            if (requireMeleeThing && !lti.HasThing)
                return new { ok = false, error = "Melee targetingSource requires a valid spawned Thing target.", cell = lti.Cell.ToString() };

            if (RimUiReflection.TargeterParams?.GetValue(targeter) is TargetingParameters tp && !tp.CanTarget(lti.ToTargetInfo(map)))
                return new { ok = false, error = "TargetingParameters rejected the target.", cell = lti.Cell.ToString() };

            if (RimUiReflection.TargeterValidator?.GetValue(targeter) is Func<LocalTargetInfo, bool> validator && !validator(lti))
                return new { ok = false, error = "Custom targetValidator rejected the target.", cell = lti.Cell.ToString() };

            if (targeter.targetingSource != null)
            {
                var src = targeter.targetingSource;
                if (!src.ValidateTarget(lti))
                    return new { ok = false, error = "ITargetingSource.ValidateTarget rejected the target." };
                src.OrderForceTarget(lti);
                targeter.StopTargeting();
            }
            else if (RimUiReflection.TargeterAction?.GetValue(targeter) is Action<LocalTargetInfo> act)
            {
                targeter.StopTargeting();
                act(lti);
            }
            else
            {
                return new { ok = false, error = "Targeter has neither targetingSource nor action delegate." };
            }

            PulseAutoCoopCursorMap(
                map.uniqueID,
                lti.HasThing ? lti.Thing.DrawPos.x : lti.Cell.x + 0.5f,
                lti.HasThing ? lti.Thing.DrawPos.z : lti.Cell.z + 0.5f,
                lti.HasThing ? lti.Thing.LabelShortCap : null);
            return new
            {
                ok = true,
                action = "confirm",
                cell = new { x = lti.Cell.x, z = lti.Cell.z },
                thingId = lti.HasThing ? lti.Thing.thingIDNumber : -1,
                stillTargeting = targeter.IsTargeting
            };
        }, cancellationToken);

    [Tool("rimui/confirm_world_targeter",
        Description = "Confirm an active Find.WorldTargeter on tileId/layerId or worldObjectId, or cancel it (StopTargeting).",
        ResultDescription = "{ ok, action, tileId, layerId, worldObjectId, accepted, stillTargeting }")]
    public Task<object> ConfirmWorldTargeter(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Planet tile ID (-1 if targeting worldObjectId or cancelling).", Required = false)] int tileId = -1,
        [ToolParameter(Description = "Planet layer ID (default 0).", Required = false)] int layerId = 0,
        [ToolParameter(Description = "Optional WorldObject ID to target.", Required = false)] int worldObjectId = -1,
        [ToolParameter(Description = "Cancel targeting instead of confirming.", Required = false)] bool cancel = false,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var wt = Find.World?.UI?.targeter;
            if (wt == null || !wt.IsTargeting)
                return new { ok = false, error = "Find.WorldTargeter is not active." };

            if (cancel)
            {
                wt.StopTargeting();
                return new { ok = true, action = "cancel", stillTargeting = wt.IsTargeting };
            }

            GlobalTargetInfo gti;
            if (worldObjectId > 0)
            {
                var wo = Find.WorldObjects?.AllWorldObjects?.FirstOrDefault(w => w.ID == worldObjectId);
                if (wo == null) return new { ok = false, error = $"WorldObject {worldObjectId} not found." };
                gti = new GlobalTargetInfo(wo);
            }
            else if (tileId >= 0)
            {
                gti = new GlobalTargetInfo(new PlanetTile(tileId, layerId));
            }
            else
            {
                return new { ok = false, error = "Specify tileId >= 0 or worldObjectId > 0." };
            }

            if (RimUiReflection.WorldTargeterCanSelectTarget?.GetValue(wt) is Func<GlobalTargetInfo, bool> canSel && !canSel(gti))
                return new { ok = false, error = "WorldTargeter canSelectTarget rejected target." };

            var act = RimUiReflection.WorldTargeterAction?.GetValue(wt) as Func<GlobalTargetInfo, bool>;
            bool accepted = act != null && act(gti);
            if (accepted) wt.StopTargeting();

            return new
            {
                ok = accepted,
                action = "confirm",
                tileId = gti.Tile.Valid ? gti.Tile.tileId : -1,
                layerId,
                worldObjectId = gti.HasWorldObject ? gti.WorldObject.ID : -1,
                accepted,
                stillTargeting = wt.IsTargeting
            };
        }, cancellationToken);

    private static List<Gizmo> CollectSelectedGizmos()
    {
        var result = new List<Gizmo>();
        if (WorldRendererUtility.WorldRendered)
        {
            var worldSel = Find.WorldSelector?.SelectedObjects;
            if (worldSel != null)
            {
                for (int i = 0; i < worldSel.Count; i++)
                {
                    var wo = worldSel[i];
                    if (wo == null) continue;
                    foreach (var g in wo.GetGizmos())
                    {
                        if (g != null) result.Add(g);
                    }
                }
            }
            return result;
        }

        var selected = Find.Selector?.SelectedObjects;
        if (selected == null) return result;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i] is ISelectable sel)
            {
                foreach (var g in sel.GetGizmos())
                {
                    if (g != null) result.Add(g);
                }
            }
        }
        return result;
    }

    private static Gizmo? ResolveGizmo(List<Gizmo> gizmos, int index, string? label)
    {
        if (index >= 0 && index < gizmos.Count) return gizmos[index];
        if (!string.IsNullOrWhiteSpace(label))
        {
            for (int i = 0; i < gizmos.Count; i++)
            {
                string l = gizmos[i] is Command c ? c.LabelCap.ToString() : gizmos[i].GetType().Name;
                if (l.Contains(label, StringComparison.OrdinalIgnoreCase))
                    return gizmos[i];
            }
        }
        return null;
    }
}
