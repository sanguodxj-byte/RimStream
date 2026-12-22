using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimCoop.Mirror;
using RimWorld;
using Verse;

namespace RimCoop.Core;

public static class MirrorDesignatorGuard
{
    private static readonly FieldInfo? Selected = AccessTools.Field(typeof(DesignatorManager), "selectedDesignator");
    private static readonly FieldInfo? Style = AccessTools.Field(typeof(DesignatorManager), "selectedStyle");
    private static Designator? failedGui;
    private static Designator? failedMapMesh;
    private static bool warned;
    public static int Repairs { get; private set; }
    public static int Trips { get; private set; }
    public static int Resets { get; private set; }

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(Designator_Build), "DrawPlaceMouseAttachments"),
            transpiler: new HarmonyMethod(typeof(MirrorDesignatorGuard), nameof(RepairCostText)) { priority = Priority.Last });
        harmony.Patch(AccessTools.Method(typeof(DesignatorManager), nameof(DesignatorManager.DesignationManagerOnGUI)),
            finalizer: new HarmonyMethod(typeof(MirrorDesignatorGuard), nameof(FinishGui)) { priority = Priority.Last });
        harmony.Patch(AccessTools.Method(typeof(DesignatorManager), nameof(DesignatorManager.ProcessInputEvents)),
            finalizer: new HarmonyMethod(typeof(MirrorDesignatorGuard), nameof(FinishInputEvents)) { priority = Priority.Last });
        var drawMapMesh = AccessTools.Method(typeof(MapDrawer), nameof(MapDrawer.DrawMapMesh));
        if (drawMapMesh != null)
        {
            harmony.Patch(drawMapMesh,
                finalizer: new HarmonyMethod(typeof(MirrorDesignatorGuard), nameof(FinishMapMesh)) { priority = Priority.Last });
        }
    }

    // Some cost overlays use a positional local from a previous engine version.
    // Validate the stack contract of an injected string formatter, without relying
    // on assembly names, local numbers, or a particular material type.
    internal static IEnumerable<CodeInstruction> RepairCostText(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = instructions.ToList();
        var locals = original.GetMethodBody()?.LocalVariables;
        if (locals == null) return code;
        var count = AccessTools.Method(typeof(ResourceCounter), nameof(ResourceCounter.GetCount), [typeof(ThingDef)]);
        for (int i = 2; i + 6 < code.Count; i++)
        {
            if (!code[i].Calls(count) || !code[i+1].IsStloc() || !code[i+2].IsLdloc() ||
                !code[i+3].IsLdloc() || code[i+4].opcode != OpCodes.Call ||
                code[i+4].operand is not MethodInfo { IsStatic: true } format || format.ReturnType != typeof(string) ||
                format.GetParameters() is not [{ ParameterType: var text }, { ParameterType: var number }] ||
                text != typeof(string) || number != typeof(int) || !code[i+5].IsStloc() || !code[i+6].IsLdloc()) continue;
            int bad = Local(code[i+2]), temp = Local(code[i+1]);
            if (bad < 0 || bad >= locals.Count || locals[bad].LocalType == typeof(string) ||
                bad != Local(code[i+5]) || temp < 0 || temp != Local(code[i+3]) || temp != Local(code[i+6])) continue;
            for (int j = i - 1; j > 0 && j >= i - 14; j--)
            {
                if (!code[j].IsStloc()) continue;
                int dest = Local(code[j]);
                if (dest >= 0 && dest < locals.Count && locals[dest].LocalType == typeof(string) &&
                    code[j-1].operand is MethodInfo { Name: nameof(int.ToString), DeclaringType: var type } && type == typeof(int))
                {
                    Redirect(code[i+2], CodeInstruction.LoadLocal(dest));
                    Redirect(code[i+5], CodeInstruction.StoreLocal(dest));
                    Repairs++;
                }
                break;
            }
        }
        return code;

        static int Local(CodeInstruction op) =>
            op.opcode == OpCodes.Ldloc_0 || op.opcode == OpCodes.Stloc_0 ? 0 :
            op.opcode == OpCodes.Ldloc_1 || op.opcode == OpCodes.Stloc_1 ? 1 :
            op.opcode == OpCodes.Ldloc_2 || op.opcode == OpCodes.Stloc_2 ? 2 :
            op.opcode == OpCodes.Ldloc_3 || op.opcode == OpCodes.Stloc_3 ? 3 :
            op.operand is LocalVariableInfo local ? local.LocalIndex :
            op.operand is int or byte or short ? Convert.ToInt32(op.operand) : -1;
        static void Redirect(CodeInstruction op, CodeInstruction replacement)
        {
            op.opcode = replacement.opcode;
            op.operand = replacement.operand;
        }
    }

    private static Exception? FinishGui(DesignatorManager __instance, Exception? __exception)
    {
        Commands.UniversalIntentPatches.FlushPendingDirectDesignations();
        if (__exception == null) { failedGui = null; return null; }
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || __instance.SelectedDesignator is not { } tool) return __exception;
        if (!ShouldTrip(tool, __exception)) return null;
        Trips++;
        Deselect(__instance);
        if (!warned)
        {
            warned = true;
            Log.Warning($"[RimCoop.Mirror] Cancelled failing designator {tool.GetType().Name} ({__exception.GetType().Name}).");
        }
        return null;
    }

    private static Exception? FinishMapMesh(Exception? __exception)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror) return __exception;
        if (__exception == null) { failedMapMesh = null; return null; }
        if (Find.DesignatorManager is not { SelectedDesignator: { } tool } manager) return __exception;
        if (!ShouldTripMapMesh(tool, __exception)) return null;
        Trips++;
        Deselect(manager);
        Log.WarningOnce(
            $"[RimCoop.Mirror] Cancelled designator {tool.GetType().Name} after map-overlay draw fault ({__exception.GetType().Name}).",
            unchecked(7841450 ^ tool.GetType().GetHashCode()));
        return null;
    }

    private static Exception? FinishInputEvents(Exception? __exception)
    {
        Commands.UniversalIntentPatches.FlushPendingDirectDesignations();
        return __exception;
    }

    internal static bool ShouldTrip(Designator tool, Exception error)
    {
        bool trip = error is OutOfMemoryException || ReferenceEquals(tool, failedGui);
        failedGui = trip ? null : tool;
        return trip;
    }

    internal static bool ShouldTripMapMesh(Designator tool, Exception error)
    {
        bool trip = error is OutOfMemoryException || ReferenceEquals(tool, failedMapMesh);
        failedMapMesh = trip ? null : tool;
        return trip;
    }

    internal static void Deselect(DesignatorManager manager)
    {
        try { manager.Deselect(); }
        catch { Selected?.SetValue(manager, null); }
        Style?.SetValue(manager, null);
        if (manager.Dragger?.Dragging == true) manager.Dragger.EndDrag();
    }

    internal static void Reset()
    {
        failedGui = null;
        failedMapMesh = null;
        warned = false;
        Resets++;
        Commands.UniversalIntentPatches.ClearMirrorSelection();
        if (Current.Game == null || Find.UIRoot is not UIRoot_Play play) return;
        var ui = play.mapUI;
        if (ui?.designatorManager != null) Deselect(ui.designatorManager);
        try { ui?.targeter?.StopTargeting(); } catch { }
        try { ui?.selector?.ClearSelection(); } catch { }
        try { Find.WorldTargeter?.StopTargeting(); } catch { }
        try { Find.WorldSelector?.ClearSelection(); } catch { }
    }
}
