using System.Collections;
using System.Reflection;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI.Group;

namespace RimUiAutomation.BridgeTools;

public static class RimUiReflection
{
    private const BindingFlags InstAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // Dialog_Slider
    public static readonly FieldInfo? SliderConfirmAction = typeof(Dialog_Slider).GetField("confirmAction", InstAny);
    public static readonly FieldInfo? SliderCurValue = typeof(Dialog_Slider).GetField("curValue", InstAny);

    // Dialog_NamePawn
    public static readonly FieldInfo? NamePawnTarget = typeof(Dialog_NamePawn).GetField("pawn", InstAny);
    public static readonly FieldInfo? NamePawnNames = typeof(Dialog_NamePawn).GetField("names", InstAny);
    public static readonly PropertyInfo? NamePawnCurNick = typeof(Dialog_NamePawn).GetProperty("CurPawnNick", InstAny);
    public static readonly PropertyInfo? NamePawnCurTitle = typeof(Dialog_NamePawn).GetProperty("CurPawnTitle", InstAny);
    public static readonly MethodInfo? NamePawnBuildName = typeof(Dialog_NamePawn).GetMethod("BuildName", InstAny);

    // Dialog_NodeTree / DiaOption
    public static readonly FieldInfo? NodeTreeTitle = typeof(Dialog_NodeTree).GetField("title", InstAny);
    public static readonly FieldInfo? NodeTreeCurNode = typeof(Dialog_NodeTree).GetField("curNode", InstAny);
    public static readonly PropertyInfo? NodeTreeInteractiveNow = typeof(Dialog_NodeTree).GetProperty("InteractiveNow", InstAny);
    public static readonly MethodInfo? DiaOptionActivate = typeof(DiaOption).GetMethod("Activate", InstAny);
    public static readonly FieldInfo? DiaOptionText = typeof(DiaOption).GetField("text", InstAny);

    // Dialog_MessageBox
    public static readonly PropertyInfo? MessageBoxDelayExpired = typeof(Dialog_MessageBox).GetProperty("InteractionDelayExpired", InstAny);

    // Dialog_AutoSlaughter
    public static readonly FieldInfo? AutoSlaughterConfigsOrdered = typeof(Dialog_AutoSlaughter).GetField("configsOrdered", InstAny);

    // Transferable dialogs
    public static readonly FieldInfo? FormCaravanTransferables = typeof(Dialog_FormCaravan).GetField("transferables", InstAny);
    public static readonly FieldInfo? FormCaravanReform = typeof(Dialog_FormCaravan).GetField("reform", InstAny);
    public static readonly MethodInfo? FormCaravanTrySend = typeof(Dialog_FormCaravan).GetMethod("TryFormAndSendCaravan", InstAny);
    public static readonly MethodInfo? FormCaravanTryReform = typeof(Dialog_FormCaravan).GetMethod("TryReformCaravan", InstAny);
    public static readonly MethodInfo? FormCaravanNotifyTransferablesChanged = typeof(Dialog_FormCaravan).GetMethod("Notify_TransferablesChanged", InstAny);
    public static readonly MethodInfo? FormCaravanNotifyChoseRoute = typeof(Dialog_FormCaravan).GetMethod("Notify_ChoseRoute", InstAny);
    public static readonly FieldInfo? RoutePlannerCurrentDialog = typeof(WorldRoutePlanner).GetField("currentFormCaravanDialog", InstAny);
    public static readonly FieldInfo? RoutePlannerWaypoints = typeof(WorldRoutePlanner).GetField("waypoints", InstAny);
    public static readonly FieldInfo? SplitCaravanTransferables = typeof(Dialog_SplitCaravan).GetField("transferables", InstAny);
    public static readonly MethodInfo? SplitCaravanTrySplit = typeof(Dialog_SplitCaravan).GetMethod("TrySplitCaravan", InstAny);
    public static readonly FieldInfo? LoadTransportersTransferables = typeof(Dialog_LoadTransporters).GetField("transferables", InstAny);
    public static readonly MethodInfo? LoadTransportersTryAccept = typeof(Dialog_LoadTransporters).GetMethod("TryAccept", InstAny);
    public static readonly FieldInfo? EnterPortalTransferables = typeof(Dialog_EnterPortal).GetField("transferables", InstAny);
    public static readonly MethodInfo? EnterPortalTryAccept = typeof(Dialog_EnterPortal).GetMethod("TryAccept", InstAny);

    // Ritual dialogs
    public static readonly FieldInfo? BeginRitualAssignments = typeof(Dialog_BeginRitual).GetField("assignments", InstAny);
    public static readonly FieldInfo? BeginRitualOrganizer = typeof(Dialog_BeginRitual).GetField("organizer", InstAny);
    public static readonly FieldInfo? BeginPsychicRitualAssignments = typeof(Dialog_BeginPsychicRitual).GetField("assignments", InstAny);
    public static readonly MethodInfo? BeginLordJobStart = typeof(Dialog_BeginLordJob).GetMethod("Start", InstAny);

    // Gizmo_Slider
    public static readonly PropertyInfo? GizmoSliderTarget = typeof(Gizmo_Slider).GetProperty("Target", InstAny);
    public static readonly PropertyInfo? GizmoSliderValuePercent = typeof(Gizmo_Slider).GetProperty("ValuePercent", InstAny);
    public static readonly PropertyInfo? GizmoSliderDragRange = typeof(Gizmo_Slider).GetProperty("DragRange", InstAny);
    public static readonly PropertyInfo? GizmoSliderIsDraggable = typeof(Gizmo_Slider).GetProperty("IsDraggable", InstAny);
    public static readonly PropertyInfo? GizmoSliderBarLabel = typeof(Gizmo_Slider).GetProperty("BarLabel", InstAny);
    public static readonly PropertyInfo? GizmoSliderTitle = typeof(Gizmo_Slider).GetProperty("Title", InstAny);
    public static readonly PropertyInfo? GizmoSliderDraggingBar = typeof(Gizmo_Slider).GetProperty("DraggingBar", InstAny);

    // Targeter / WorldTargeter
    public static readonly FieldInfo? TargeterAction = typeof(Targeter).GetField("action", InstAny);
    public static readonly FieldInfo? TargeterCaster = typeof(Targeter).GetField("caster", InstAny);
    public static readonly FieldInfo? TargeterParams = typeof(Targeter).GetField("targetParams", InstAny);
    public static readonly FieldInfo? TargeterValidator = typeof(Targeter).GetField("targetValidator", InstAny);
    public static readonly FieldInfo? WorldTargeterAction = typeof(WorldTargeter).GetField("action", InstAny);
    public static readonly FieldInfo? WorldTargeterCanTargetTiles = typeof(WorldTargeter).GetField("canTargetTiles", InstAny);
    public static readonly FieldInfo? WorldTargeterCanSelectTarget = typeof(WorldTargeter).GetField("canSelectTarget", InstAny);

    // Inspect / FloatMenu / ITab
    public static readonly FieldInfo? InspectOpenTabType = typeof(MainTabWindow_Inspect).GetField("openTabType", InstAny);
    public static readonly FieldInfo? FloatMenuOptions = typeof(FloatMenu).GetField("options", InstAny);
    public static readonly MethodInfo? ITabFillTab = typeof(ITab).GetMethod("FillTab", InstAny);

    public static IReadOnlyList<string> VerifyCoreBindings()
    {
        var missing = new List<string>();
        void Check(string name, MemberInfo? m)
        {
            if (m == null) missing.Add(name);
        }

        Check("Dialog_Slider.confirmAction", SliderConfirmAction);
        Check("Dialog_Slider.curValue", SliderCurValue);
        Check("Dialog_NamePawn.pawn", NamePawnTarget);
        Check("Dialog_NamePawn.names", NamePawnNames);
        Check("Dialog_NamePawn.CurPawnNick", NamePawnCurNick);
        Check("Dialog_NamePawn.CurPawnTitle", NamePawnCurTitle);
        Check("Dialog_NamePawn.BuildName", NamePawnBuildName);
        Check("Dialog_NodeTree.title", NodeTreeTitle);
        Check("Dialog_NodeTree.curNode", NodeTreeCurNode);
        Check("Dialog_NodeTree.InteractiveNow", NodeTreeInteractiveNow);
        Check("DiaOption.Activate", DiaOptionActivate);
        Check("DiaOption.text", DiaOptionText);
        Check("Dialog_MessageBox.InteractionDelayExpired", MessageBoxDelayExpired);
        Check("Dialog_AutoSlaughter.configsOrdered", AutoSlaughterConfigsOrdered);
        Check("Dialog_FormCaravan.transferables", FormCaravanTransferables);
        Check("Dialog_FormCaravan.reform", FormCaravanReform);
        Check("Dialog_FormCaravan.TryFormAndSendCaravan", FormCaravanTrySend);
        Check("Dialog_FormCaravan.TryReformCaravan", FormCaravanTryReform);
        Check("Dialog_FormCaravan.Notify_TransferablesChanged", FormCaravanNotifyTransferablesChanged);
        Check("Dialog_FormCaravan.Notify_ChoseRoute", FormCaravanNotifyChoseRoute);
        Check("WorldRoutePlanner.currentFormCaravanDialog", RoutePlannerCurrentDialog);
        Check("WorldRoutePlanner.waypoints", RoutePlannerWaypoints);
        Check("Dialog_SplitCaravan.transferables", SplitCaravanTransferables);
        Check("Dialog_SplitCaravan.TrySplitCaravan", SplitCaravanTrySplit);
        Check("Dialog_LoadTransporters.transferables", LoadTransportersTransferables);
        Check("Dialog_LoadTransporters.TryAccept", LoadTransportersTryAccept);
        Check("Dialog_EnterPortal.transferables", EnterPortalTransferables);
        Check("Dialog_EnterPortal.TryAccept", EnterPortalTryAccept);
        Check("Dialog_BeginRitual.assignments", BeginRitualAssignments);
        Check("Dialog_BeginRitual.organizer", BeginRitualOrganizer);
        Check("Dialog_BeginPsychicRitual.assignments", BeginPsychicRitualAssignments);
        Check("Dialog_BeginLordJob.Start", BeginLordJobStart);
        Check("Gizmo_Slider.Target", GizmoSliderTarget);
        Check("Gizmo_Slider.ValuePercent", GizmoSliderValuePercent);
        Check("Gizmo_Slider.DragRange", GizmoSliderDragRange);
        Check("Gizmo_Slider.IsDraggable", GizmoSliderIsDraggable);
        Check("Gizmo_Slider.BarLabel", GizmoSliderBarLabel);
        Check("Gizmo_Slider.Title", GizmoSliderTitle);
        Check("Gizmo_Slider.DraggingBar", GizmoSliderDraggingBar);
        Check("Targeter.action", TargeterAction);
        Check("Targeter.caster", TargeterCaster);
        Check("Targeter.targetParams", TargeterParams);
        Check("Targeter.targetValidator", TargeterValidator);
        Check("WorldTargeter.action", WorldTargeterAction);
        Check("WorldTargeter.canTargetTiles", WorldTargeterCanTargetTiles);
        Check("WorldTargeter.canSelectTarget", WorldTargeterCanSelectTarget);
        Check("MainTabWindow_Inspect.openTabType", InspectOpenTabType);
        Check("FloatMenu.options", FloatMenuOptions);
        Check("ITab.FillTab", ITabFillTab);

        return missing;
    }

    public static FieldInfo? FindFieldInHierarchy(Type type, string fieldName)
    {
        for (Type? t = type; t != null && t != typeof(object); t = t.BaseType)
        {
            var f = t.GetField(fieldName, InstAny | BindingFlags.DeclaredOnly);
            if (f != null) return f;
        }
        return null;
    }

    public static PropertyInfo? FindPropertyInHierarchy(Type type, string propName)
    {
        for (Type? t = type; t != null && t != typeof(object); t = t.BaseType)
        {
            var p = t.GetProperty(propName, InstAny | BindingFlags.DeclaredOnly);
            if (p != null) return p;
        }
        return null;
    }

    public static MethodInfo? FindMethodInHierarchy(Type type, string methodName)
    {
        for (Type? t = type; t != null && t != typeof(object); t = t.BaseType)
        {
            var m = t.GetMethod(methodName, InstAny | BindingFlags.DeclaredOnly);
            if (m != null) return m;
        }
        return null;
    }

    public static bool IsDialogRename(Window win)
    {
        for (Type? t = win.GetType(); t != null && t != typeof(object); t = t.BaseType)
        {
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dialog_Rename<>))
                return true;
        }
        return false;
    }
}
