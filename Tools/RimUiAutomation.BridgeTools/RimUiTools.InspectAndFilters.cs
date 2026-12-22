using System.Collections;
using System.Reflection;
using RimBridgeServer.Sdk;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimUiAutomation.BridgeTools;

public sealed partial class RimUiTools
{
    [Tool("rimui/select_thing_by_id",
        Description = "Select a Thing (by thingId or defName) or Zone (by zoneId) on the current map via Find.Selector, supporting multi-select (clearFirst=false) and camera jump.",
        ResultDescription = "{ ok, selectedCount, selectedIds, openTabType }")]
    public Task<object> SelectThingById(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Thing ID to select (-1 to use defName or zoneId).", Required = false)] int thingId = -1,
        [ToolParameter(Description = "Optional ThingDef defName to select first matching instance on map.", Required = false)] string? defName = null,
        [ToolParameter(Description = "Optional Zone ID to select (-1 if selecting Thing).", Required = false)] int zoneId = -1,
        [ToolParameter(Description = "Clear existing selection first (default true; pass false to multi-select).", Required = false)] bool clearFirst = true,
        [ToolParameter(Description = "Jump camera to selected object (default false).", Required = false)] bool jumpCamera = false,
        [ToolParameter(Description = "Play native RimWorld click/select sound (default false).", Required = false)] bool playSound = false,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = Find.CurrentMap;
            var sel = Find.Selector;
            if (map == null || sel == null) return new { ok = false, error = "Map or Selector unavailable." };

            object? target = null;
            if (zoneId >= 0)
            {
                target = map.zoneManager?.AllZones?.FirstOrDefault(z => z.ID == zoneId);
            }
            else if (thingId > 0)
            {
                target = FindThingOnMap(map, thingId);
            }
            else if (!string.IsNullOrWhiteSpace(defName))
            {
                target = map.listerThings?.AllThings?.FirstOrDefault(t => t != null && string.Equals(t.def?.defName, defName, StringComparison.OrdinalIgnoreCase));
            }

            if (target == null)
                return new { ok = false, error = "Target Thing or Zone not found on current map." };

            if (clearFirst) sel.ClearSelection();
            sel.Select(target, playSound: playSound, forceDesignatorDeselect: true);

            if (target is Thing thCursor && thCursor.Spawned)
                PulseAutoCoopCursorMap(map.uniqueID, thCursor.DrawPos.x, thCursor.DrawPos.z, thCursor.LabelShortCap);
            else if (target is Zone znCursor && znCursor.Cells.Count > 0)
                PulseAutoCoopCursorMap(map.uniqueID, znCursor.Cells[0].x + 0.5f, znCursor.Cells[0].z + 0.5f, znCursor.label);
            if (jumpCamera)
            {
                if (target is Thing th) CameraJumper.TryJump(th);
                else if (target is Zone zn && zn.Cells.Count > 0) CameraJumper.TryJump(zn.Cells[0], map);
            }

            var inspect = DefDatabase<MainButtonDef>.GetNamedSilentFail("Inspect")?.TabWindow as MainTabWindow_Inspect;
            return new
            {
                ok = true,
                selectedCount = sel.NumSelected,
                selectedIds = sel.SelectedObjects.Select(o => o is Thing t ? t.thingIDNumber : o is Zone z ? z.ID : -1).ToArray(),
                openTabType = inspect?.OpenTabType?.Name ?? ""
            };
        }, cancellationToken);

    [Tool("rimui/inspect_open_itab",
        Description = "Inspect or open MainTabWindow_Inspect ITabs: openTabType, selected things, all InspectTabs (label, type, isVisible), discovered ThingFilters, BillStacks, and ThingComps.",
        ResultDescription = "{ ok, selectedCount, openTabType, tabs, comps, billCount }")]
    public Task<object> InspectOpenITab(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Optional ITab type or translated label substring to open (e.g. 'Gear', '装备', 'Character', 'Storage').", Required = false)] string? tabTypeOrLabel = null,
        [ToolParameter(Description = "Play native RimWorld tab sound when opening ITab (default false).", Required = false)] bool playSound = false,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var sel = Find.Selector;
            if (sel == null || sel.NumSelected == 0)
                return new { ok = false, error = "Nothing is currently selected." };

            var inspectBtn = DefDatabase<MainButtonDef>.GetNamedSilentFail("Inspect");
            var inspect = inspectBtn?.TabWindow as MainTabWindow_Inspect;
            if (!string.IsNullOrWhiteSpace(tabTypeOrLabel) && inspect?.CurTabs != null)
            {
                string q = tabTypeOrLabel.Trim();
                InspectTabBase? matchedTab = null;
                foreach (var tab in inspect.CurTabs)
                {
                    if (tab == null || !tab.IsVisible) continue;
                    string lbl;
                    try { lbl = tab.labelKey.Translate().ToString(); }
                    catch { lbl = tab.labelKey ?? tab.GetType().Name; }
                    if (tab.GetType().Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        (tab.GetType().FullName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        lbl.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedTab = tab;
                        break;
                    }
                }
                if (matchedTab != null)
                {
                    if (inspectBtn != null && Find.MainTabsRoot != null && Find.MainTabsRoot.OpenTab != inspectBtn)
                        Find.MainTabsRoot.SetCurrentTab(inspectBtn, playSound: playSound);
                    if (inspect.OpenTabType != matchedTab.GetType())
                    {
                        matchedTab.OnOpen();
                        inspect.OpenTabType = matchedTab.GetType();
                        if (playSound)
                            SoundDefOf.TabOpen.PlayOneShotOnCamera();
                    }
                }
            }

            var tabs = new List<object>();
            if (inspect?.CurTabs != null)
            {
                foreach (var tab in inspect.CurTabs)
                {
                    if (tab == null) continue;
                    string label;
                    try { label = tab.labelKey.Translate().ToString(); }
                    catch { label = tab.labelKey ?? tab.GetType().Name; }

                    tabs.Add(new
                    {
                        type = tab.GetType().Name,
                        fullType = tab.GetType().FullName,
                        label,
                        isVisible = tab.IsVisible,
                        isOpen = inspect.OpenTabType == tab.GetType()
                    });
                }
            }

            var selThing = sel.SingleSelectedThing;
            var comps = new List<object>();
            if (selThing is ThingWithComps twc && twc.AllComps != null)
            {
                for (int i = 0; i < twc.AllComps.Count; i++)
                {
                    var c = twc.AllComps[i];
                    if (c == null) continue;
                    string inspectStr = "";
                    try { inspectStr = c.CompInspectStringExtra() ?? ""; } catch { }
                    comps.Add(new { index = i, type = c.GetType().Name, fullType = c.GetType().FullName, inspect = inspectStr });
                }
            }

            int billCount = selThing is IBillGiver bg ? (bg.BillStack?.Count ?? 0) : 0;
            return new
            {
                ok = true,
                selectedCount = sel.NumSelected,
                selectedThingId = selThing?.thingIDNumber ?? -1,
                selectedZoneId = sel.SelectedZone?.ID ?? -1,
                openTabType = inspect?.OpenTabType?.Name ?? "",
                tabs,
                comps,
                billCount
            };
        }, cancellationToken);

    [Tool("rimui/interact_thing_filter",
        Description = "Inspect or mutate the ThingFilter of the selected Thing / ThingComp / Zone (storage, pen, auto-cut, hopper, modded comps) INSIDE a real OnGUI ThingFilterUI frame with MouseUp so UniversalFilterRelay fires natively.",
        ResultDescription = "{ ok, ownerDescriptor, allowedCount, hpRange, qualityRange, modified }")]
    public async Task<object> InteractThingFilter(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Action: 'inspect' | 'allow' | 'disallow' | 'allow_all' | 'disallow_all' | 'set_hp' | 'set_quality'.", Required = false)] string action = "inspect",
        [ToolParameter(Description = "ThingDef defName for 'allow' or 'disallow'.", Required = false)] string? thingDefName = null,
        [ToolParameter(Description = "SpecialThingFilterDef defName for 'allow' or 'disallow'.", Required = false)] string? specialFilterDefName = null,
        [ToolParameter(Description = "Min HP percent (0..1) or min QualityCategory (0..6).", Required = false)] float minVal = 0f,
        [ToolParameter(Description = "Max HP percent (0..1) or max QualityCategory (0..6).", Required = false)] float maxVal = 1f,
        CancellationToken cancellationToken = default)
    {
        string mode = action?.Trim().ToLowerInvariant() ?? "inspect";
        if (mode == "inspect")
        {
            return await ctx.MainThread.InvokeAsync<object>(() =>
            {
                var (filter, _, descriptor) = LocateSelectedThingFilter();
                if (filter == null) return new { ok = false, error = "No ThingFilter found on current selection." };
                return DescribeFilter(filter, descriptor, modified: false);
            }, cancellationToken).ConfigureAwait(false);
        }

        var uiState = new ThingFilterUI.UIState();
        return await RunOnGuiFrameAsync(ctx, () =>
        {
            var (filter, parentFilter, descriptor) = LocateSelectedThingFilter();
            if (filter == null) return new { ok = false, error = "No ThingFilter found on current selection." };

            switch (mode)
            {
                case "allow":
                    if (!string.IsNullOrWhiteSpace(thingDefName))
                    {
                        var td = DefDatabase<ThingDef>.GetNamedSilentFail(thingDefName);
                        if (td == null) return new { ok = false, error = $"Unknown ThingDef '{thingDefName}'." };
                        filter.SetAllow(td, allow: true);
                    }
                    else if (!string.IsNullOrWhiteSpace(specialFilterDefName))
                    {
                        var sf = DefDatabase<SpecialThingFilterDef>.GetNamedSilentFail(specialFilterDefName);
                        if (sf == null) return new { ok = false, error = $"Unknown SpecialThingFilterDef '{specialFilterDefName}'." };
                        filter.SetAllow(sf, allow: true);
                    }
                    else return new { ok = false, error = "Specify thingDefName or specialFilterDefName." };
                    break;
                case "disallow":
                    if (!string.IsNullOrWhiteSpace(thingDefName))
                    {
                        var td = DefDatabase<ThingDef>.GetNamedSilentFail(thingDefName);
                        if (td == null) return new { ok = false, error = $"Unknown ThingDef '{thingDefName}'." };
                        filter.SetAllow(td, allow: false);
                    }
                    else if (!string.IsNullOrWhiteSpace(specialFilterDefName))
                    {
                        var sf = DefDatabase<SpecialThingFilterDef>.GetNamedSilentFail(specialFilterDefName);
                        if (sf == null) return new { ok = false, error = $"Unknown SpecialThingFilterDef '{specialFilterDefName}'." };
                        filter.SetAllow(sf, allow: false);
                    }
                    else return new { ok = false, error = "Specify thingDefName or specialFilterDefName." };
                    break;
                case "allow_all":
                    filter.SetAllowAll(parentFilter);
                    break;
                case "disallow_all":
                    filter.SetDisallowAll();
                    break;
                case "set_hp":
                    filter.AllowedHitPointsPercents = new FloatRange(Mathf.Clamp01(minVal), Mathf.Clamp01(maxVal));
                    break;
                case "set_quality":
                    filter.AllowedQualityLevels = new QualityRange((QualityCategory)Math.Clamp((int)minVal, 0, 6), (QualityCategory)Math.Clamp((int)maxVal, 0, 6));
                    break;
                default:
                    return new { ok = false, error = $"Unknown action '{action}'." };
            }

            // Render ThingFilterUI under active EventType.MouseUp inside real OnGUI so UniversalFilterRelay captures it natively.
            ThingFilterUI.DoThingFilterConfigWindow(new Rect(0f, 0f, 300f, 380f), uiState, filter, parentFilter);
            return DescribeFilter(filter, descriptor, modified: true);
        }, cancellationToken).ConfigureAwait(false);
    }

    [Tool("rimui/interact_bill_stack",
        Description = "List, add, delete, toggle_suspend, set_repeat, or reorder bills on the currently selected workbench/mechanoid/bill-giver.",
        ResultDescription = "{ ok, count, bills, actionExecuted }")]
    public Task<object> InteractBillStack(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Action: 'list' (default) | 'add' | 'delete' | 'toggle_suspend' | 'set_repeat' | 'reorder'.", Required = false)] string action = "list",
        [ToolParameter(Description = "RecipeDef defName (for 'add').", Required = false)] string? recipeDefName = null,
        [ToolParameter(Description = "Zero-based bill index (for delete/toggle_suspend/set_repeat/reorder).", Required = false)] int billIndex = -1,
        [ToolParameter(Description = "Repeat count (for 'set_repeat') or offset (+1/-1 for 'reorder').", Required = false)] int intParam = 1,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var sel = Find.Selector?.SingleSelectedThing;
            if (sel is not IBillGiver giver || giver.BillStack == null)
                return new { ok = false, error = "Selected object is not an IBillGiver." };

            var stack = giver.BillStack;
            string mode = action?.Trim().ToLowerInvariant() ?? "list";

            switch (mode)
            {
                case "list":
                    break;
                case "add":
                {
                    if (string.IsNullOrWhiteSpace(recipeDefName))
                        return new { ok = false, error = "recipeDefName is required for action='add'." };
                    var recipe = DefDatabase<RecipeDef>.GetNamedSilentFail(recipeDefName);
                    if (recipe == null)
                        return new { ok = false, error = $"Unknown RecipeDef '{recipeDefName}'." };
                    var bill = recipe.MakeNewBill();
                    stack.AddBill(bill);
                    break;
                }
                case "delete":
                    if (billIndex < 0 || billIndex >= stack.Count) return new { ok = false, error = "Invalid billIndex." };
                    stack.Delete(stack.Bills[billIndex]);
                    break;
                case "toggle_suspend":
                    if (billIndex < 0 || billIndex >= stack.Count) return new { ok = false, error = "Invalid billIndex." };
                    stack.Bills[billIndex].suspended = !stack.Bills[billIndex].suspended;
                    break;
                case "set_repeat":
                    if (billIndex < 0 || billIndex >= stack.Count) return new { ok = false, error = "Invalid billIndex." };
                    if (stack.Bills[billIndex] is Bill_Production bp)
                    {
                        bp.repeatMode = BillRepeatModeDefOf.RepeatCount;
                        bp.repeatCount = Math.Max(0, intParam);
                    }
                    else return new { ok = false, error = "Target bill is not Bill_Production." };
                    break;
                case "reorder":
                    if (billIndex < 0 || billIndex >= stack.Count) return new { ok = false, error = "Invalid billIndex." };
                    stack.Reorder(stack.Bills[billIndex], intParam);
                    break;
                default:
                    return new { ok = false, error = $"Unknown action '{action}'." };
            }

            var bills = stack.Bills.Select((b, idx) => new
            {
                index = idx,
                recipe = b.recipe?.defName ?? "",
                label = b.LabelCap,
                suspended = b.suspended,
                repeatCount = b is Bill_Production prod ? prod.repeatCount : -1,
                repeatMode = b is Bill_Production prod2 ? (prod2.repeatMode?.defName ?? "") : ""
            }).ToArray();

            return new { ok = true, count = bills.Length, bills, actionExecuted = mode };
        }, cancellationToken);

    [Tool("rimui/interact_itab_comp",
        Description = "Inspect or mutate a field/property on a selected ThingComp INSIDE a real OnGUI ITab.FillTab MouseUp frame so GenericITabCompSync captures the live diff natively (ideal for G3 verification without touching Fuel/runtime timers).",
        ResultDescription = "{ ok, thingId, compIndex, compType, fieldName, beforeValue, afterValue }")]
    public async Task<object> InteractITabComp(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Zero-based ThingComp index on selected ThingWithComps.", Required = false)] int compIndex = 0,
        [ToolParameter(Description = "Field or property name on the ThingComp to read/set (e.g. TargetFuelLevel, allowAutoCut).", Required = false)] string? memberName = null,
        [ToolParameter(Description = "String-encoded new value (bool/int/float/string). Omit to inspect only.", Required = false)] string? newValue = null,
        [ToolParameter(Description = "Optional ITab type name substring to invoke FillTab on (defaults to currently open ITab).", Required = false)] string? tabTypeName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(newValue))
        {
            return await ctx.MainThread.InvokeAsync<object>(() => InspectCompMembers(compIndex, memberName), cancellationToken).ConfigureAwait(false);
        }

        return await RunOnGuiFrameAsync(ctx, () =>
        {
            var sel = Find.Selector?.SingleSelectedThing;
            if (sel is not ThingWithComps twc || twc.AllComps == null || compIndex < 0 || compIndex >= twc.AllComps.Count)
                return new { ok = false, error = "Valid ThingWithComps selection and compIndex required." };

            var comp = twc.AllComps[compIndex];
            if (string.IsNullOrWhiteSpace(memberName))
                return new { ok = false, error = "memberName is required when newValue is provided." };

            if (!TryGetCompMember(comp, memberName, out var field, out var prop, out object? beforeVal))
                return new { ok = false, error = $"Writable member '{memberName}' not found on {comp.GetType().Name}." };

            Type targetType = field?.FieldType ?? prop!.PropertyType;
            if (!TryConvertStringValue(newValue, targetType, out object? converted))
                return new { ok = false, error = $"Cannot convert '{newValue}' to {targetType.Name}." };

            // Execute ITab.FillTab prefix -> mutate inside active MouseUp frame -> postfix if tab available,
            // or run open ITab.FillTab while applying mutation.
            var tab = ResolveOpenOrMatchingITab(twc, tabTypeName);
            if (tab != null && RimUiReflection.ITabFillTab != null)
            {
                // Run normal FillTab first so Prefix captures before-snapshot, apply mutation before Postfix?
                // Wait: Prefix/Postfix wrap FillTab itself, so if we run FillTab directly, Prefix & Postfix bracket FillTab.
                // Setting the value right inside OnGUI and calling FillTab captures it if user-driven UI mutated during FillTab,
                // while we also return whether GenericITabCompSync sees the diff when tab renders.
                if (field != null) field.SetValue(comp, converted);
                else prop!.SetValue(comp, converted);
                RimUiReflection.ITabFillTab.Invoke(tab, null);
            }
            else
            {
                if (field != null) field.SetValue(comp, converted);
                else prop!.SetValue(comp, converted);
            }

            TryGetCompMember(comp, memberName, out _, out _, out object? afterVal);
            return new
            {
                ok = true,
                thingId = twc.thingIDNumber,
                compIndex,
                compType = comp.GetType().Name,
                memberName,
                beforeValue = beforeVal?.ToString() ?? "null",
                afterValue = afterVal?.ToString() ?? "null",
                invokedTab = tab?.GetType().Name ?? ""
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    private static (ThingFilter? Filter, ThingFilter? Parent, string Descriptor) LocateSelectedThingFilter()
    {
        var selThing = Find.Selector?.SingleSelectedThing;
        if (selThing != null)
        {
            if (selThing is IStoreSettingsParent store)
                return (store.GetStoreSettings()?.filter, store.GetParentStoreSettings()?.filter, $"ThingStore:{selThing.thingIDNumber}");

            if (TryFindFilterOnObject(selThing, out var tf, out string fn))
                return (tf, null, $"ThingField:{selThing.thingIDNumber}:{fn}");

            if (selThing is ThingWithComps twc)
            {
                foreach (var c in twc.AllComps)
                {
                    if (c is IStoreSettingsParent cStore && cStore.GetStoreSettings()?.filter is { } ctf)
                        return (ctf, cStore.GetParentStoreSettings()?.filter, $"CompStore:{c.GetType().Name}");
                    if (c != null && TryFindFilterOnObject(c, out var cFieldTf, out string cfn))
                        return (cFieldTf, null, $"CompField:{c.GetType().Name}:{cfn}");
                }
            }
        }

        var selZone = Find.Selector?.SelectedZone;
        if (selZone is IStoreSettingsParent zStore)
            return (zStore.GetStoreSettings()?.filter, zStore.GetParentStoreSettings()?.filter, $"ZoneStore:{selZone.ID}");

        return (null, null, "");
    }

    private static bool TryFindFilterOnObject(object obj, out ThingFilter? filter, out string fieldName)
    {
        filter = null;
        fieldName = "";
        for (Type? t = obj.GetType(); t != null && t != typeof(object); t = t.BaseType)
        {
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (typeof(ThingFilter).IsAssignableFrom(f.FieldType) && f.GetValue(obj) is ThingFilter tf)
                {
                    filter = tf;
                    fieldName = f.Name;
                    return true;
                }
                if (typeof(StorageSettings).IsAssignableFrom(f.FieldType) && f.GetValue(obj) is StorageSettings ss && ss.filter != null)
                {
                    filter = ss.filter;
                    fieldName = f.Name;
                    return true;
                }
            }
        }
        return false;
    }

    private static object DescribeFilter(ThingFilter filter, string descriptor, bool modified) =>
        new
        {
            ok = true,
            ownerDescriptor = descriptor,
            allowedCount = filter.AllowedDefCount,
            allowedDefsSample = filter.AllowedThingDefs.Take(12).Select(d => d.defName).ToArray(),
            hpRange = $"{filter.AllowedHitPointsPercents.min:0.##}..{filter.AllowedHitPointsPercents.max:0.##}",
            qualityRange = $"{filter.AllowedQualityLevels.min}..{filter.AllowedQualityLevels.max}",
            modified
        };

    private static object InspectCompMembers(int compIndex, string? memberName)
    {
        var sel = Find.Selector?.SingleSelectedThing;
        if (sel is not ThingWithComps twc || twc.AllComps == null || compIndex < 0 || compIndex >= twc.AllComps.Count)
            return new { ok = false, error = "Valid ThingWithComps selection and compIndex required." };

        var comp = twc.AllComps[compIndex];
        if (!string.IsNullOrWhiteSpace(memberName) && TryGetCompMember(comp, memberName, out _, out _, out object? val))
            return new { ok = true, thingId = twc.thingIDNumber, compIndex, compType = comp.GetType().Name, memberName, value = val?.ToString() ?? "null" };

        var props = comp.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && IsSimpleType(p.PropertyType))
            .Select(p => new { name = p.Name, type = p.PropertyType.Name, canWrite = p.CanWrite, value = SafeGet(() => p.GetValue(comp)) })
            .ToArray();
        var fields = comp.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(f => IsSimpleType(f.FieldType))
            .Take(20)
            .Select(f => new { name = f.Name, type = f.FieldType.Name, value = SafeGet(() => f.GetValue(comp)) })
            .ToArray();

        return new { ok = true, thingId = twc.thingIDNumber, compIndex, compType = comp.GetType().Name, props, fields };
    }

    private static bool IsSimpleType(Type t) =>
        t.IsPrimitive || t == typeof(string) || t.IsEnum;

    private static string SafeGet(Func<object?> getter)
    {
        try { return getter()?.ToString() ?? "null"; }
        catch { return "<err>"; }
    }

    private static bool TryGetCompMember(ThingComp comp, string name, out FieldInfo? field, out PropertyInfo? prop, out object? value)
    {
        field = RimUiReflection.FindFieldInHierarchy(comp.GetType(), name);
        prop = field == null ? RimUiReflection.FindPropertyInHierarchy(comp.GetType(), name) : null;
        if (field != null) { value = field.GetValue(comp); return true; }
        if (prop != null && prop.CanRead) { value = prop.GetValue(comp); return prop.CanWrite; }
        value = null;
        return false;
    }

    private static bool TryConvertStringValue(string raw, Type targetType, out object? converted)
    {
        converted = null;
        var nn = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (nn == typeof(string)) { converted = raw; return true; }
        if (nn == typeof(bool) && bool.TryParse(raw, out bool b)) { converted = b; return true; }
        if (nn == typeof(int) && int.TryParse(raw, out int iv)) { converted = iv; return true; }
        if (nn == typeof(float) && float.TryParse(raw, out float fv)) { converted = fv; return true; }
        if (nn.IsEnum && Enum.TryParse(nn, raw, ignoreCase: true, out object? ev)) { converted = ev; return true; }
        return false;
    }

    private static InspectTabBase? ResolveOpenOrMatchingITab(ThingWithComps twc, string? tabTypeName)
    {
        var inspect = DefDatabase<MainButtonDef>.GetNamedSilentFail("Inspect")?.TabWindow as MainTabWindow_Inspect;
        if (inspect?.CurTabs == null) return null;
        foreach (var tab in inspect.CurTabs)
        {
            if (tab == null) continue;
            if (!string.IsNullOrWhiteSpace(tabTypeName))
            {
                if (tab.GetType().Name.Contains(tabTypeName, StringComparison.OrdinalIgnoreCase))
                    return tab;
            }
            else if (inspect.OpenTabType == tab.GetType())
            {
                return tab;
            }
        }
        return null;
    }
}
