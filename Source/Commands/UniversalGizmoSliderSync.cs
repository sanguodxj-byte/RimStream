using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using UnityEngine;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Universal synchronizer for all <see cref="Gizmo_Slider"/> subclasses
/// (e.g., <c>Gizmo_SetFuelLevel</c>, <c>GeneGizmo_Resource</c>, <c>GeneGizmo_ResourceHemogen</c>,
/// <c>ActivityGizmo</c>, <c>VEF.Buildings.Gizmo_SetSecondaryFuelLevel</c>,
/// <c>Vehicles.Gizmo_RefuelableFuelTravel</c>, and custom third-party resource/fuel sliders).
/// Coalesces live bar dragging so network state actions fire once upon release or discrete click.
/// </summary>
public static class UniversalGizmoSliderSync
{
    private sealed class DragBaseline
    {
        public float InitialTarget;
    }

    private readonly record struct SliderGuiState(
        bool Active,
        bool IsClient,
        float BaselineTarget);

    private static readonly PropertyInfo? TargetProp =
        typeof(Gizmo_Slider).GetProperty("Target", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly PropertyInfo? TitleProp =
        typeof(Gizmo_Slider).GetProperty("Title", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly PropertyInfo? DragRangeProp =
        typeof(Gizmo_Slider).GetProperty("DragRange", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly PropertyInfo? DraggingBarProp =
        typeof(Gizmo_Slider).GetProperty("DraggingBar", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly ConditionalWeakTable<Gizmo_Slider, DragBaseline> ActiveDrags = new();
    private static readonly Dictionary<Type, FieldInfo[]> SliderOwnerFieldsCache = new();
    private static readonly Dictionary<Type, MethodInfo?> SliderToggleAutoRefuelCache = new();

    [ThreadStatic]
    private static int _onGuiDepth;

    private static bool _patched;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        var prefix = new HarmonyMethod(typeof(UniversalGizmoSliderSync), nameof(GizmoSlider_GizmoOnGUI_Prefix));
        var postfix = new HarmonyMethod(typeof(UniversalGizmoSliderSync), nameof(GizmoSlider_GizmoOnGUI_Postfix));
        var finalizer = new HarmonyMethod(typeof(UniversalGizmoSliderSync), nameof(GizmoSlider_GizmoOnGUI_Finalizer));
        var dragPrefix = new HarmonyMethod(typeof(UniversalGizmoSliderSync), nameof(GizmoSlider_DraggingBar_Set_Prefix));
        var dragPostfix = new HarmonyMethod(typeof(UniversalGizmoSliderSync), nameof(GizmoSlider_DraggingBar_Set_Postfix));
        var targetPrefix = new HarmonyMethod(typeof(UniversalGizmoSliderSync), nameof(GizmoSlider_Target_Set_Prefix));
        var targetPostfix = new HarmonyMethod(typeof(UniversalGizmoSliderSync), nameof(GizmoSlider_Target_Set_Postfix));
        var togglePrefix = new HarmonyMethod(typeof(UniversalGizmoSliderSync), nameof(GizmoSlider_ToggleAutoRefuel_Prefix));
        var patchedMethods = new HashSet<MethodInfo>();
        var patchedDragSetters = new HashSet<MethodInfo>();
        var patchedTargetSetters = new HashSet<MethodInfo>();
        var patchedToggleMethods = new HashSet<MethodInfo>();

        void TryPatchType(Type type)
        {
            var m = AccessTools.DeclaredMethod(
                type,
                nameof(Gizmo_Slider.GizmoOnGUI),
                new[] { typeof(Vector2), typeof(float), typeof(GizmoRenderParms) });
            if (m != null && !m.IsAbstract && patchedMethods.Add(m))
            {
                try
                {
                    harmony.Patch(m, prefix: prefix, postfix: postfix, finalizer: finalizer);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimStream.Commands] Skip Gizmo_Slider patch {type.FullName}: {ex.Message}");
                }
            }

            var dragSetter = AccessTools.DeclaredPropertySetter(type, "DraggingBar");
            if (dragSetter != null && !dragSetter.IsAbstract && patchedDragSetters.Add(dragSetter))
            {
                try
                {
                    harmony.Patch(dragSetter, prefix: dragPrefix, postfix: dragPostfix);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimStream.Commands] Skip Gizmo_Slider.DraggingBar setter patch {type.FullName}: {ex.Message}");
                }
            }

            var targetSetter = AccessTools.DeclaredPropertySetter(type, "Target");
            if (targetSetter != null && !targetSetter.IsAbstract && patchedTargetSetters.Add(targetSetter))
            {
                try
                {
                    harmony.Patch(targetSetter, prefix: targetPrefix, postfix: targetPostfix);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimStream.Commands] Skip Gizmo_Slider.Target setter patch {type.FullName}: {ex.Message}");
                }
            }

            var toggleAutoRefuel = AccessTools.DeclaredMethod(type, "ToggleAutoRefuel", Type.EmptyTypes);
            if (toggleAutoRefuel != null && !toggleAutoRefuel.IsAbstract && !toggleAutoRefuel.IsStatic &&
                patchedToggleMethods.Add(toggleAutoRefuel))
            {
                SliderToggleAutoRefuelCache[type] = toggleAutoRefuel;
                try
                {
                    harmony.Patch(toggleAutoRefuel, prefix: togglePrefix);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimStream.Commands] Skip Gizmo_Slider.ToggleAutoRefuel patch {type.FullName}: {ex.Message}");
                }
            }
        }

        TryPatchType(typeof(Gizmo_Slider));
        foreach (var subType in typeof(Gizmo_Slider).AllSubclasses())
        {
            TryPatchType(subType);
        }
    }

    public static string EncodeSliderPayload(
        string gizmoTypeFullName,
        string title,
        float order,
        float targetValue,
        int[] selectedThingIds)
    {
        if (string.IsNullOrWhiteSpace(gizmoTypeFullName))
            throw new ArgumentException("Gizmo type name required.", nameof(gizmoTypeFullName));
        if (float.IsNaN(order) || float.IsInfinity(order))
            throw new ArgumentOutOfRangeException(nameof(order));
        if (float.IsNaN(targetValue) || float.IsInfinity(targetValue))
            throw new ArgumentOutOfRangeException(nameof(targetValue));
        ArgumentNullException.ThrowIfNull(selectedThingIds);
        if (selectedThingIds.Length == 0 || selectedThingIds.Length > UniversalIntentProtocol.MaxSelectedIds)
            throw new ArgumentOutOfRangeException(nameof(selectedThingIds));

        string safeTitle = (title ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');
        int orderBits = BitConverter.SingleToInt32Bits(order);
        int targetBits = BitConverter.SingleToInt32Bits(targetValue);
        string idsCsv = string.Join(",", selectedThingIds);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{gizmoTypeFullName.Trim()}\n{safeTitle}\n{orderBits}\n{targetBits}\n{idsCsv}");
    }

    public static bool TryDecodeSliderPayload(
        string payload,
        out string gizmoTypeFullName,
        out string title,
        out float order,
        out float targetValue,
        out int[] selectedThingIds)
    {
        gizmoTypeFullName = string.Empty;
        title = string.Empty;
        order = 0f;
        targetValue = 0f;
        selectedThingIds = Array.Empty<int>();

        if (string.IsNullOrEmpty(payload)) return false;
        string[] lines = payload.Split('\n');
        if (lines.Length != 5) return false;

        gizmoTypeFullName = lines[0].Trim();
        if (string.IsNullOrEmpty(gizmoTypeFullName)) return false;
        title = lines[1];

        if (!int.TryParse(lines[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int orderBits))
            return false;
        if (!int.TryParse(lines[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetBits))
            return false;

        order = BitConverter.Int32BitsToSingle(orderBits);
        targetValue = BitConverter.Int32BitsToSingle(targetBits);
        if (float.IsNaN(order) || float.IsInfinity(order) ||
            float.IsNaN(targetValue) || float.IsInfinity(targetValue))
            return false;

        string[] rawIds = lines[4].Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (rawIds.Length == 0 || rawIds.Length > UniversalIntentProtocol.MaxSelectedIds)
            return false;

        var ids = new int[rawIds.Length];
        for (int i = 0; i < rawIds.Length; i++)
        {
            if (!int.TryParse(rawIds[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id < 0)
                return false;
            ids[i] = id;
        }

        selectedThingIds = ids;
        return true;
    }

    internal static bool TryApplyAction(in ColonyStateActionPayload act, bool isHost)
    {
        if (act.Kind != ColonyStateActionKind.UniversalGizmoSlider) return false;
        if (act.MapId < 0) return false;
        if (!TryDecodeSliderPayload(
                act.XmlPayload,
                out string gizmoTypeName,
                out string title,
                out float order,
                out float targetValue,
                out int[] selectedIds))
            return false;

        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null) return false;

        bool appliedAny = false;
        for (int i = 0; i < selectedIds.Length; i++)
        {
            var thing = ColonyStateSync.FindThingOnMap(map, selectedIds[i]);
            if (thing == null || !thing.Spawned) continue;

            using var ctx = RemoteActionContext.Enter(map, new object[] { thing });
            var slider = FindMatchingSlider(thing, gizmoTypeName, title, order);
            if (slider == null || slider.Disabled) continue;

            float clamped = ClampToSliderRange(slider, targetValue);
            if (!TrySetTarget(slider, clamped)) continue;

            appliedAny = true;
            if (isHost && thing is not Pawn)
            {
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, map);
            }
        }

        return appliedAny;
    }

    private static void GizmoSlider_GizmoOnGUI_Prefix(Gizmo_Slider __instance, out SliderGuiState __state)
    {
        _onGuiDepth++;
        __state = default;
        if (_onGuiDepth != 1 || __instance == null || MirrorSyncRuntime.IsApplyingRemote)
            return;

        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost) return;
        if (isClient && !MirrorWorldBootstrap.IsMirrorWorldReady) return;

        bool wasDragging = ActiveDrags.TryGetValue(__instance, out var dragBaseline);
        var ev = Event.current;
        bool interactive = wasDragging || IsDraggingBar(__instance) ||
            (ev != null && ev.type is EventType.MouseDown
                or EventType.MouseUp
                or EventType.MouseDrag
                or EventType.KeyDown
                or EventType.KeyUp
                or EventType.Used);
        if (!interactive) return;

        if (!TryGetTarget(__instance, out float curTarget))
            return;

        float baseline = wasDragging && dragBaseline != null ? dragBaseline.InitialTarget : curTarget;
        __state = new SliderGuiState(true, isClient, baseline);
    }

    private static void GizmoSlider_GizmoOnGUI_Postfix(Gizmo_Slider __instance, SliderGuiState __state)
    {
        if (_onGuiDepth != 1 || !__state.Active || __instance == null || MirrorSyncRuntime.IsApplyingRemote)
            return;

        if (IsDraggingBar(__instance))
        {
            if (!ActiveDrags.TryGetValue(__instance, out _))
            {
                ActiveDrags.Add(__instance, new DragBaseline { InitialTarget = __state.BaselineTarget });
            }
            return;
        }

        ActiveDrags.Remove(__instance);

        if (!TryGetTarget(__instance, out float afterTarget))
            return;
        if (float.IsNaN(afterTarget) || float.IsInfinity(afterTarget))
            return;
        if (Math.Abs(afterTarget - __state.BaselineTarget) <= 1e-5f)
            return;

        EmitSliderChange(__instance, __state.IsClient, afterTarget);
    }

    private static Exception? GizmoSlider_GizmoOnGUI_Finalizer(Exception? __exception)
    {
        _onGuiDepth = Math.Max(0, _onGuiDepth - 1);
        return __exception;
    }

    private static bool IsInsideActiveGizmoOnGui()
    {
        if (_onGuiDepth <= 0) return false;
        if (Event.current == null)
        {
            _onGuiDepth = 0;
            return false;
        }
        return true;
    }

    private static void GizmoSlider_DraggingBar_Set_Prefix(Gizmo_Slider __instance, bool __0)
    {
        if (IsInsideActiveGizmoOnGui() || __instance == null || MirrorSyncRuntime.IsApplyingRemote)
            return;
        if (!__0) return;

        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost) return;
        if (isClient && !MirrorWorldBootstrap.IsMirrorWorldReady) return;

        if (TryGetTarget(__instance, out float curTarget))
        {
            ActiveDrags.Remove(__instance);
            ActiveDrags.Add(__instance, new DragBaseline { InitialTarget = curTarget });
        }
    }

    private static void GizmoSlider_DraggingBar_Set_Postfix(Gizmo_Slider __instance, bool __0)
    {
        if (IsInsideActiveGizmoOnGui() || __instance == null || MirrorSyncRuntime.IsApplyingRemote)
            return;
        if (__0) return;

        if (!ActiveDrags.TryGetValue(__instance, out var baseline))
            return;
        ActiveDrags.Remove(__instance);

        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost) return;
        if (isClient && !MirrorWorldBootstrap.IsMirrorWorldReady) return;

        if (!TryGetTarget(__instance, out float afterTarget))
            return;
        if (float.IsNaN(afterTarget) || float.IsInfinity(afterTarget))
            return;
        if (Math.Abs(afterTarget - baseline.InitialTarget) <= 1e-5f)
            return;

        EmitSliderChange(__instance, isClient, afterTarget);
    }

    private static void GizmoSlider_Target_Set_Prefix(Gizmo_Slider __instance, out SliderGuiState __state)
    {
        __state = default;
        if (IsInsideActiveGizmoOnGui() || __instance == null || MirrorSyncRuntime.IsApplyingRemote)
            return;
        if (ActiveDrags.TryGetValue(__instance, out _))
            return;

        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost) return;
        if (isClient && !MirrorWorldBootstrap.IsMirrorWorldReady) return;

        if (TryGetTarget(__instance, out float curTarget))
            __state = new SliderGuiState(true, isClient, curTarget);
    }

    private static void GizmoSlider_Target_Set_Postfix(Gizmo_Slider __instance, SliderGuiState __state)
    {
        if (!__state.Active || IsInsideActiveGizmoOnGui() || __instance == null || MirrorSyncRuntime.IsApplyingRemote)
            return;
        if (ActiveDrags.TryGetValue(__instance, out _))
            return;

        if (!TryGetTarget(__instance, out float afterTarget))
            return;
        if (float.IsNaN(afterTarget) || float.IsInfinity(afterTarget))
            return;
        if (Math.Abs(afterTarget - __state.BaselineTarget) <= 1e-5f)
            return;

        EmitSliderChange(__instance, __state.IsClient, afterTarget);
    }

    private static bool GizmoSlider_ToggleAutoRefuel_Prefix(Gizmo_Slider __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote || __instance == null)
            return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady)
            return false;

        Thing? owner = TryExtractSliderOwnerThing(__instance);
        if (owner == null)
        {
            var map = Find.CurrentMap;
            int[] sel = CaptureSelectedThingIds();
            if (map != null && sel.Length > 0)
                owner = ColonyStateSync.FindThingOnMap(map, sel[0]);
        }
        if (owner == null || !owner.Spawned || owner.Map == null)
            return false;

        ExecuteSliderToggleAutoRefuel(
            owner,
            __instance.GetType().FullName ?? __instance.GetType().Name,
            GetTitle(__instance),
            __instance.Order);
        return false;
    }

    [RimStreamSync(RelayMode.HostAndBroadcast)]
    public static void ExecuteSliderToggleAutoRefuel(Thing owner, string gizmoTypeFullName, string title, float order)
    {
        if (owner == null || !owner.Spawned || owner.Map == null)
            return;
        using var ctx = RemoteActionContext.Enter(owner.Map, new object[] { owner });
        var slider = FindMatchingSlider(owner, gizmoTypeFullName, title, order);
        if (slider == null) return;

        var sType = slider.GetType();
        if (!SliderToggleAutoRefuelCache.TryGetValue(sType, out var toggle))
        {
            toggle = AccessTools.Method(sType, "ToggleAutoRefuel", Type.EmptyTypes);
            SliderToggleAutoRefuelCache[sType] = toggle;
        }
        if (toggle == null) return;

        toggle.Invoke(slider, Array.Empty<object>());
        if (RimStreamSession.IsHost && owner is not Pawn)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(owner, owner.Map);
    }

    private static void EmitSliderChange(Gizmo_Slider slider, bool isClient, float afterTarget)
    {
        Thing? explicitOwner = TryExtractSliderOwnerThing(slider);
        var map = explicitOwner?.Map ?? Find.CurrentMap;
        if (map == null) return;
        int[] selectedIds = CaptureSelectedThingIds();
        if (selectedIds.Length == 0 && explicitOwner != null && explicitOwner.Spawned)
            selectedIds = new[] { explicitOwner.thingIDNumber };
        else if (explicitOwner != null && explicitOwner.Spawned && Array.IndexOf(selectedIds, explicitOwner.thingIDNumber) < 0)
            selectedIds = new[] { explicitOwner.thingIDNumber };
        if (selectedIds.Length == 0) return;
        string typeName = slider.GetType().FullName ?? slider.GetType().Name;
        string title = GetTitle(slider);
        string payload = EncodeSliderPayload(typeName, title, slider.Order, afterTarget, selectedIds);
        int targetBits = BitConverter.SingleToInt32Bits(afterTarget);
        string shortName = slider.GetType().Name;

        if (isClient)
        {
            for (int i = 0; i < selectedIds.Length; i++)
                MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(selectedIds[i], 350);

            ColonyStateSync.SendClientStateAction(
                map.uniqueID,
                ColonyStateActionKind.UniversalGizmoSlider,
                selectedIds[0],
                targetBits,
                shortName,
                payload);
        }
        else if (ColonyStateSync.CanBroadcastFromHost)
        {
            ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
                RimStreamSession.HostEpoch,
                map.uniqueID,
                0,
                ColonyStateActionKind.UniversalGizmoSlider,
                selectedIds[0],
                targetBits,
                shortName,
                payload));
        }
    }

    private static Gizmo_Slider? FindMatchingSlider(Thing thing, string gizmoTypeName, string title, float order)
    {
        Gizmo_Slider? bestMatch = null;
        float bestScore = float.PositiveInfinity;

        foreach (var gizmo in thing.GetGizmos())
        {
            if (gizmo is not Gizmo_Slider slider) continue;
            if (!string.Equals(slider.GetType().FullName, gizmoTypeName, StringComparison.Ordinal))
                continue;

            bool titleMatches = string.Equals(GetTitle(slider), title, StringComparison.Ordinal);
            float orderDelta = Math.Abs(slider.Order - order);
            float score = (titleMatches ? 0f : 100f) + orderDelta;
            if (score < bestScore)
            {
                bestScore = score;
                bestMatch = slider;
            }
        }

        return bestMatch;
    }

    private static float ClampToSliderRange(Gizmo_Slider slider, float desired)
    {
        try
        {
            if (DragRangeProp?.GetValue(slider) is FloatRange range && range.max >= range.min)
                return Mathf.Clamp(desired, range.min, range.max);
        }
        catch { }
        return desired;
    }

    private static bool TryGetTarget(Gizmo_Slider slider, out float value)
    {
        value = 0f;
        try
        {
            if (TargetProp?.GetValue(slider) is float f)
            {
                value = f;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static bool TrySetTarget(Gizmo_Slider slider, float value)
    {
        try
        {
            if (TargetProp?.CanWrite == true)
            {
                TargetProp.SetValue(slider, value);
                return true;
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Commands] Failed to set Gizmo_Slider.Target on {slider.GetType().FullName}: {ex.Message}");
        }
        return false;
    }

    private static bool IsDraggingBar(Gizmo_Slider slider)
    {
        try
        {
            return DraggingBarProp?.GetValue(slider) is true;
        }
        catch
        {
            return false;
        }
    }

    private static string GetTitle(Gizmo_Slider slider)
    {
        try
        {
            return (TitleProp?.GetValue(slider) as string ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static Thing? TryExtractSliderOwnerThing(Gizmo_Slider? slider)
    {
        if (slider == null) return null;
        var type = slider.GetType();
        if (!SliderOwnerFieldsCache.TryGetValue(type, out var fields))
        {
            var list = new List<FieldInfo>();
            for (Type? t = type; t != null && t != typeof(Gizmo_Slider) && t != typeof(object); t = t.BaseType)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < declared.Length; i++)
                {
                    var ft = declared[i].FieldType;
                    if (typeof(Thing).IsAssignableFrom(ft) || typeof(ThingComp).IsAssignableFrom(ft))
                        list.Add(declared[i]);
                }
            }
            fields = list.ToArray();
            SliderOwnerFieldsCache[type] = fields;
        }

        for (int i = 0; i < fields.Length; i++)
        {
            object? v = fields[i].GetValue(slider);
            if (v is Thing th) return th;
            if (v is ThingComp tc && tc.parent != null) return tc.parent;
        }
        return null;
    }

    private static int[] CaptureSelectedThingIds() => EntityLookup.CaptureSelectedThingIds();
}
