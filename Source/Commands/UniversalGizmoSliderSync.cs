using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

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
        float BaselineTarget,
        bool HasHeaderBool = false,
        bool BaselineHeaderBool = false,
        bool AppliedTempPrediction = false);

    private static readonly PropertyInfo? TargetProp =
        typeof(Gizmo_Slider).GetProperty("Target", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly PropertyInfo? TitleProp =
        typeof(Gizmo_Slider).GetProperty("Title", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly PropertyInfo? DragRangeProp =
        typeof(Gizmo_Slider).GetProperty("DragRange", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly PropertyInfo? DraggingBarProp =
        typeof(Gizmo_Slider).GetProperty("DraggingBar", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? GeneGizmoGeneField =
        typeof(GeneGizmo_Resource).GetField("gene", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ActivityGizmoThingField =
        typeof(ActivityGizmo).GetField("thing", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PsychicGizmoTrackerField =
        typeof(PsychicEntropyGizmo).GetField("tracker", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? MechCarrierGizmoCarrierField =
        typeof(MechCarrierGizmo).GetField("carrier", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? MechCarrierGizmoDraggingField =
        typeof(MechCarrierGizmo).GetField("draggingBar", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly Dictionary<CompMechCarrier, int> ControlDrags = new(ReferenceEqualityComparer.Instance);

    internal static void ResetControlDrags() => ControlDrags.Clear();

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
        var togglePostfix = new HarmonyMethod(typeof(UniversalGizmoSliderSync), nameof(GizmoSlider_ToggleAutoRefuel_Postfix));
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
                    Log.Warning($"[RimCoop.Commands] Skip Gizmo_Slider patch {type.FullName}: {ex.Message}");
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
                    Log.Warning($"[RimCoop.Commands] Skip Gizmo_Slider.DraggingBar setter patch {type.FullName}: {ex.Message}");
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
                    Log.Warning($"[RimCoop.Commands] Skip Gizmo_Slider.Target setter patch {type.FullName}: {ex.Message}");
                }
            }

            var toggleAutoRefuel = AccessTools.DeclaredMethod(type, "ToggleAutoRefuel", Type.EmptyTypes);
            if (toggleAutoRefuel != null && !toggleAutoRefuel.IsAbstract && !toggleAutoRefuel.IsStatic &&
                patchedToggleMethods.Add(toggleAutoRefuel))
            {
                SliderToggleAutoRefuelCache[type] = toggleAutoRefuel;
                try
                {
                    harmony.Patch(toggleAutoRefuel, prefix: togglePrefix, postfix: togglePostfix);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimCoop.Commands] Skip Gizmo_Slider.ToggleAutoRefuel patch {type.FullName}: {ex.Message}");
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
        if (!interactive)
        {
            if (isClient && !CoopPresenceManager.IsLocalSpectator && ev?.type == EventType.Repaint &&
                TryGetTarget(__instance, out float repaintBase))
            {
                Thing? owner = TryExtractSliderOwnerThing(__instance) ?? Find.Selector?.SingleSelectedThing;
                int mapId = (owner?.Map ?? Find.CurrentMap)?.uniqueID ?? -1;
                if (owner != null && mapId >= 0 &&
                    Task3Session.TryGetPredictedColonyActionValue(
                        mapId, ColonyStateActionKind.UniversalGizmoSlider, owner.thingIDNumber, __instance.GetType().Name, out int predBits))
                {
                    float predTarget = ClampToSliderRange(__instance, BitConverter.Int32BitsToSingle(predBits));
                    if (!float.IsNaN(predTarget) && !float.IsInfinity(predTarget) && Math.Abs(predTarget - repaintBase) > 1e-5f)
                    {
                        bool setOk = false;
                        MirrorSyncRuntime.RunAsRemoteApply(() => setOk = TrySetTarget(__instance, predTarget));
                        if (setOk)
                            __state = new SliderGuiState(false, true, repaintBase, AppliedTempPrediction: true);
                    }
                }
            }
            return;
        }

        if (!TryGetTarget(__instance, out float curTarget))
            return;

        bool hasHeader = TryReadSliderHeaderToggle(__instance, out bool headerVal);
        float baseline = wasDragging && dragBaseline != null ? dragBaseline.InitialTarget : curTarget;
        __state = new SliderGuiState(true, isClient, baseline, hasHeader, headerVal);
    }

    private static void GizmoSlider_GizmoOnGUI_Postfix(Gizmo_Slider __instance, SliderGuiState __state)
    {
        if (_onGuiDepth != 1 || !__state.Active || __instance == null || MirrorSyncRuntime.IsApplyingRemote)
            return;

        if (__state.HasHeaderBool &&
            TryReadSliderHeaderToggle(__instance, out bool afterHeaderVal) &&
            afterHeaderVal != __state.BaselineHeaderBool)
        {
            if (__state.IsClient && CoopPresenceManager.IsLocalSpectator)
            {
                RestoreSliderHeaderToggle(__instance, __state.BaselineHeaderBool);
            }
            else if (__state.IsClient && !EmitSliderHeaderToggleChange(__instance, __state.IsClient, afterHeaderVal))
            {
                RestoreSliderHeaderToggle(__instance, __state.BaselineHeaderBool);
                NotifySendFailed();
            }
            else if (!__state.IsClient)
            {
                EmitSliderHeaderToggleChange(__instance, isClient: false, afterHeaderVal);
            }
        }

        if (__state.IsClient && CoopPresenceManager.IsLocalSpectator)
        {
            ActiveDrags.Remove(__instance);
            if (TryGetTarget(__instance, out float specAfter) &&
                !float.IsNaN(specAfter) && !float.IsInfinity(specAfter) &&
                Math.Abs(specAfter - __state.BaselineTarget) > 1e-5f)
            {
                MirrorSyncRuntime.RunAsRemoteApply(() => TrySetTarget(__instance, __state.BaselineTarget));
            }
            return;
        }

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

        CommitSliderChangeOrRollback(__instance, __state.IsClient, afterTarget, __state.BaselineTarget);
    }

    private static Exception? GizmoSlider_GizmoOnGUI_Finalizer(Gizmo_Slider? __instance, SliderGuiState __state, Exception? __exception)
    {
        if (__state.AppliedTempPrediction && __instance != null)
        {
            MirrorSyncRuntime.RunAsRemoteApply(() => TrySetTarget(__instance, __state.BaselineTarget));
        }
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

        if (isClient && CoopPresenceManager.IsLocalSpectator)
        {
            MirrorSyncRuntime.RunAsRemoteApply(() => TrySetTarget(__instance, baseline.InitialTarget));
            return;
        }

        CommitSliderChangeOrRollback(__instance, isClient, afterTarget, baseline.InitialTarget);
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

        if (__state.IsClient && CoopPresenceManager.IsLocalSpectator)
        {
            MirrorSyncRuntime.RunAsRemoteApply(() => TrySetTarget(__instance, __state.BaselineTarget));
            return;
        }

        CommitSliderChangeOrRollback(__instance, __state.IsClient, afterTarget, __state.BaselineTarget);
    }

    private static bool GizmoSlider_ToggleAutoRefuel_Prefix(Gizmo_Slider __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote || __instance == null)
            return true;
        if (CoopPresenceManager.IsLocalSpectator)
            return false;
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

    private static void GizmoSlider_ToggleAutoRefuel_Postfix(Gizmo_Slider __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !ColonyStateSync.CanBroadcastFromHost || __instance == null)
            return;

        Thing? owner = TryExtractSliderOwnerThing(__instance);
        if (owner == null)
        {
            var map = Find.CurrentMap;
            int[] sel = CaptureSelectedThingIds();
            if (map != null && sel.Length > 0)
                owner = ColonyStateSync.FindThingOnMap(map, sel[0]);
        }
        if (owner == null || !owner.Spawned || owner.Map == null)
            return;

        if (owner is not Pawn)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(owner, owner.Map);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    private static bool TryReadSliderHeaderToggle(Gizmo_Slider slider, out bool value)
    {
        value = false;
        if (slider is GeneGizmo_ResourceHemogen &&
            GeneGizmoGeneField?.GetValue(slider) is Gene_Hemogen hemogen)
        {
            value = hemogen.hemogenPacksAllowed;
            return true;
        }
        if (slider is ActivityGizmo &&
            ActivityGizmoThingField?.GetValue(slider) is ThingWithComps actThing &&
            actThing.TryGetComp<CompActivity>() is CompActivity compAct)
        {
            value = compAct.suppressionEnabled;
            return true;
        }
        return false;
    }

    internal static void RestoreSliderHeaderToggle(Gizmo_Slider slider, bool priorValue)
    {
        if (slider is GeneGizmo_ResourceHemogen &&
            GeneGizmoGeneField?.GetValue(slider) is Gene_Hemogen hemogen)
        {
            hemogen.hemogenPacksAllowed = priorValue;
            return;
        }
        if (slider is ActivityGizmo &&
            ActivityGizmoThingField?.GetValue(slider) is ThingWithComps actThing &&
            actThing.TryGetComp<CompActivity>() is CompActivity compAct)
        {
            compAct.suppressionEnabled = priorValue;
        }
    }

    private static bool EmitSliderHeaderToggleChange(Gizmo_Slider slider, bool isClient, bool newValue)
    {
        if (slider is GeneGizmo_ResourceHemogen &&
            GeneGizmoGeneField?.GetValue(slider) is Gene_Hemogen { pawn: not null } hemogen)
        {
            return ColonyStateSync.EmitStateAction(
                isClient,
                hemogen.pawn.MapHeld?.uniqueID ?? -1,
                ColonyStateActionKind.PawnMedicalCareUpdate,
                hemogen.pawn.thingIDNumber,
                newValue ? 1 : 0,
                "hemogenPacksAllowed");
        }

        if (slider is ActivityGizmo &&
            ActivityGizmoThingField?.GetValue(slider) is ThingWithComps actThing &&
            actThing.MapHeld != null)
        {
            return ColonyStateSync.EmitStateAction(
                isClient,
                actThing.MapHeld.uniqueID,
                ColonyStateActionKind.PawnMedicalCareUpdate,
                actThing.thingIDNumber,
                newValue ? 1 : 0,
                "activitySuppression");
        }
        return false;
    }

    // Direct controls outside Gizmo_Slider share the existing grid hook. Keep the
    // original field keys so peers using the current protocol can still apply them.
    internal readonly record struct ControlSnapshot(object Owner, int Value);

    internal static List<ControlSnapshot>? CaptureControls(IList<Gizmo> grid, EventType? input)
    {
        bool click = input is EventType.MouseDown or EventType.MouseUp or EventType.Used;
        if (!click && input != EventType.MouseDrag && ControlDrags.Count == 0) return null;
        if (input == EventType.MouseDown) ResetControlDrags();

        List<ControlSnapshot>? captured = null;
        for (int i = 0; i < grid.Count; i++)
        {
            ControlSnapshot snapshot;
            if (click && grid[i] is PsychicEntropyGizmo psychic &&
                PsychicGizmoTrackerField?.GetValue(psychic) is Pawn_PsychicEntropyTracker { Pawn: not null } tracker)
                snapshot = new(tracker, tracker.limitEntropyAmount ? 1 : 0);
            else if (grid[i] is MechCarrierGizmo mech &&
                     MechCarrierGizmoCarrierField?.GetValue(mech) is CompMechCarrier { parent: not null } carrier)
                snapshot = new(carrier, ControlDrags.GetValueOrDefault(carrier, carrier.maxToFill));
            else continue;

            captured ??= new(2);
            bool duplicate = false;
            foreach (var prior in captured)
                if (ReferenceEquals(prior.Owner, snapshot.Owner)) { duplicate = true; break; }
            if (!duplicate) captured.Add(snapshot);
        }
        return captured;
    }

    internal static void CommitControls(List<ControlSnapshot> controls, bool isClient)
    {
        bool spectator = isClient && CoopPresenceManager.IsLocalSpectator;
        bool sendFailed = false;
        foreach (var (owner, before) in controls)
        {
            Thing target;
            string field;
            int after;
            if (owner is Pawn_PsychicEntropyTracker { Pawn: { } pawn } tracker)
            {
                if (spectator) { tracker.limitEntropyAmount = before != 0; continue; }
                target = pawn;
                field = "limitEntropyAmount";
                after = tracker.limitEntropyAmount ? 1 : 0;
            }
            else if (owner is CompMechCarrier { parent: { } parent } carrier)
            {
                if (!spectator && MechCarrierGizmoDraggingField?.GetValue(null) is true)
                {
                    ControlDrags.TryAdd(carrier, before);
                    continue;
                }
                ControlDrags.Remove(carrier);
                if (spectator) { carrier.maxToFill = before; continue; }
                target = parent;
                field = "mechCarrierMaxToFill";
                after = carrier.maxToFill;
            }
            else continue;
            if (before == after) continue;
            bool sent = ColonyStateSync.EmitStateAction(isClient, target.MapHeld?.uniqueID ?? -1,
                ColonyStateActionKind.PawnMedicalCareUpdate, target.thingIDNumber, after, field);
            if (sent || !isClient) continue;
            if (owner is Pawn_PsychicEntropyTracker failedTracker)
                failedTracker.limitEntropyAmount = before != 0;
            else if (owner is CompMechCarrier failedCarrier)
                failedCarrier.maxToFill = before;
            sendFailed = true;
        }
        if (sendFailed) NotifySendFailed();
    }

    [RimCoopSync(RelayMode.HostAndBroadcast)]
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
        if (RimCoopSession.IsHost && owner is not Pawn)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(owner, owner.Map);
    }

    private static void NotifySendFailed()
    {
        if (CoopPresenceManager.IsLocalSpectator || LanguageDatabase.activeLanguage == null) return;
        MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
            Messages.Message("RimCoop_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false));
    }

    private static void CommitSliderChangeOrRollback(Gizmo_Slider slider, bool isClient, float afterTarget, float baselineTarget)
    {
        if (EmitSliderChange(slider, isClient, afterTarget) || !isClient) return;
        MirrorSyncRuntime.RunAsRemoteApply(() => TrySetTarget(slider, baselineTarget));
        NotifySendFailed();
    }

    private static bool EmitSliderChange(Gizmo_Slider slider, bool isClient, float afterTarget)
    {
        Thing? explicitOwner = TryExtractSliderOwnerThing(slider);
        var map = explicitOwner?.Map ?? Find.CurrentMap;
        if (map == null) return false;
        int[] selectedIds = CaptureSelectedThingIds();
        if (selectedIds.Length == 0 && explicitOwner != null && explicitOwner.Spawned)
            selectedIds = new[] { explicitOwner.thingIDNumber };
        else if (explicitOwner != null && explicitOwner.Spawned && Array.IndexOf(selectedIds, explicitOwner.thingIDNumber) < 0)
            selectedIds = new[] { explicitOwner.thingIDNumber };
        if (selectedIds.Length == 0) return false;
        string typeName = slider.GetType().FullName ?? slider.GetType().Name;
        string title = GetTitle(slider);
        string payload = EncodeSliderPayload(typeName, title, slider.Order, afterTarget, selectedIds);
        int targetBits = BitConverter.SingleToInt32Bits(afterTarget);
        string shortName = slider.GetType().Name;

        if (isClient)
        {
            if (CoopPresenceManager.IsLocalSpectator) return false;
            if (!ColonyStateSync.SendClientStateAction(
                    map.uniqueID,
                    ColonyStateActionKind.UniversalGizmoSlider,
                    selectedIds[0],
                    targetBits,
                    shortName,
                    payload))
            {
                return false;
            }
            for (int i = 0; i < selectedIds.Length; i++)
                MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(selectedIds[i], 350);
            return true;
        }
        if (ColonyStateSync.CanBroadcastFromHost)
        {
            return ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
                RimCoopSession.HostEpoch,
                map.uniqueID,
                0,
                ColonyStateActionKind.UniversalGizmoSlider,
                selectedIds[0],
                targetBits,
                shortName,
                payload)) >= 0;
        }
        return false;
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
            Log.Warning($"[RimCoop.Commands] Failed to set Gizmo_Slider.Target on {slider.GetType().FullName}: {ex.Message}");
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
