using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop.Commands;


/// <summary>
/// ColonyStateSync core state ownership, reflection caches, entity lookup helpers, and ResetSessionState lifecycle.
/// </summary>
public static partial class ColonyStateSync
{
    internal static readonly FieldInfo? DialogBillConfigBillField =
        typeof(Dialog_BillConfig).GetField("bill", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? WorkSettingsPawnField =
        typeof(Pawn_WorkSettings).GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? GuestTrackerPawnField =
        typeof(Pawn_GuestTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogNodeTreeCurNodeField =
        typeof(Dialog_NodeTree).GetField("curNode", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DiaOptionTextField =
        typeof(DiaOption).GetField("text", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PassingShipLoadIdField =
        typeof(PassingShip).GetField("loadID", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? ApparelTrackerPawnField =
        typeof(Pawn_ApparelTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? EquipmentTrackerPawnField =
        typeof(Pawn_EquipmentTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly PropertyInfo? ITabBillsSelTableProp =
        typeof(ITab_Bills).GetProperty("SelTable", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? XenogermTargetPawnField =
        typeof(Xenogerm).GetField("targetPawn", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? XenogermSendImplantationLetterMethod =
        typeof(Xenogerm).GetMethod("SendImplantationLetter", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(Pawn) }, null);
    private static readonly FieldInfo? FloatMenuOptionsField =
        typeof(FloatMenu).GetField("options", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly ConditionalWeakTable<Window, StrongBox<int>> ChoiceLetterDialogs = new();
    private static readonly ConditionalWeakTable<DiaOption, StrongBox<bool>> WrappedChoiceOptions = new();
    private static readonly Dictionary<int, List<System.WeakReference<Window>>> OpenChoiceLetterWindowsById = new();

    [ThreadStatic] private static int _storageSettingsSuppressDepth;
    [ThreadStatic] private static HashSet<StorageSettings>? _deferredStorageSettings;
    [ThreadStatic] private static bool _suppressBillStackMutation;
    [ThreadStatic] private static (Xenogerm Xenogerm, Pawn Target)? _activeXenogermConfirm;
    [ThreadStatic] private static Pawn? _activeVisitorTabPawn;
    [ThreadStatic] private static BillDropdownTarget? _activeBillDropdownTarget;

    internal sealed record BillDropdownTarget(int MapId, int GiverThingId);
    private static readonly DropdownOptionTagTable<BillDropdownTarget> BillDropdownTargetsByOption = new();

    private static bool _patched;
    private static int _broadcastCounter;

    // ---- Harmony Hooks: Item 10 (ChoiceLetter Dialogs) ----

    public static void ClearTrackedChoiceLetterWindows()
    {
        OpenChoiceLetterWindowsById.Clear();
    }

    public static void TrackOpenChoiceLetterWindow(int letterId, Window? window)
    {
        if (window == null) return;
        if (!OpenChoiceLetterWindowsById.TryGetValue(letterId, out var list))
        {
            list = new List<System.WeakReference<Window>>(2);
            OpenChoiceLetterWindowsById[letterId] = list;
        }
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (!list[i].TryGetTarget(out var existing))
            {
                list.RemoveAt(i);
            }
            else if (ReferenceEquals(existing, window))
            {
                return;
            }
        }
        list.Add(new System.WeakReference<Window>(window));
    }

    private static readonly FieldInfo? DialogGrowthMomentLetterField =
        typeof(Dialog_GrowthMomentChoices).GetField("letter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly MethodInfo? GenSceneGoToMainMenuMethod =
        AccessTools.Method(typeof(GenScene), nameof(GenScene.GoToMainMenu));
    private static readonly MethodInfo? BabyBirthRenameMethod =
        AccessTools.Method(typeof(ChoiceLetter_BabyBirth), "Rename");

    public static int CloseOpenChoiceLetterWindows(int letterId)
    {
        int closed = 0;
        var ws = Find.WindowStack;
        if (OpenChoiceLetterWindowsById.TryGetValue(letterId, out var list))
        {
            OpenChoiceLetterWindowsById.Remove(letterId);
            if (ws != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].TryGetTarget(out var win) && win != null && ws.IsOpen(win))
                    {
                        if (ws.TryRemove(win, doCloseSound: false))
                            closed++;
                    }
                }
            }
        }

        if (ws?.Windows != null)
        {
            var snapshot = ws.Windows;
            for (int i = snapshot.Count - 1; i >= 0; i--)
            {
                var win = snapshot[i];
                if (win == null) continue;
                bool match = (ChoiceLetterDialogs.TryGetValue(win, out var idBox) && idBox.Value == letterId) ||
                             (FindChoiceLetterField(win) is ChoiceLetter cl && cl.ID == letterId) ||
                             (win is Dialog_GrowthMomentChoices gd &&
                              DialogGrowthMomentLetterField?.GetValue(gd) is ChoiceLetter_GrowthMoment gl &&
                              gl.ID == letterId);
                if (match && ws.TryRemove(win, doCloseSound: false))
                {
                    closed++;
                }
            }
        }
        return closed;
    }

    internal static readonly FieldInfo? CompFlickableWantSwitchOnField =
        typeof(CompFlickable).GetField("wantSwitchOn", BindingFlags.Instance | BindingFlags.NonPublic);

    // ---- Harmony Hooks: Item 14 (5 Official DLCs) ----

    internal const string GrowthMomentNoTraitToken = "__NO_TRAIT__";

    // ---- Helpers ----

    private static ITrader? ResolveTrader(int mapId, TradeTraderKind kind, int traderId)
    {
        switch (kind)
        {
            case TradeTraderKind.Pawn:
                return FindPawn(mapId, traderId);
            case TradeTraderKind.PassingShip:
            {
                var map = FindMap(mapId);
                var ships = map?.passingShipManager?.passingShips;
                if (ships != null)
                {
                    for (int i = 0; i < ships.Count; i++)
                        if (GetPassingShipLoadId(ships[i]) == traderId && ships[i] is ITrader t) return t;
                }
                return null;
            }
            case TradeTraderKind.Settlement:
            {
                var settlements = Find.WorldObjects?.Settlements;
                if (settlements != null)
                {
                    for (int i = 0; i < settlements.Count; i++)
                        if (settlements[i].ID == traderId) return settlements[i];
                }
                return null;
            }
            default:
                return null;
        }
    }

    private static int GetPassingShipLoadId(PassingShip ship)
    {
        return PassingShipLoadIdField?.GetValue(ship) is int id ? id : -1;
    }

    internal static bool CanPlayerOrderPawn(Pawn? pawn)
    {
        if (pawn == null) return false;
        var playerFaction = Faction.OfPlayerSilentFail;
        return playerFaction != null &&
               (pawn.Faction == playerFaction || pawn.HostFaction == playerFaction);
    }

    internal static int OverviewTabHandledSelfTendPawnId { get; private set; }
    internal static int OverviewTabHandledMedCarePawnId { get; private set; }

    internal static void ClearOverviewTabHandledFlags()
    {
        OverviewTabHandledSelfTendPawnId = 0;
        OverviewTabHandledMedCarePawnId = 0;
    }

    internal static Map? FindMap(int mapId) => EntityLookup.FindMap(mapId);

    internal static Thing? FindThingOnMap(Map map, int thingId) => EntityLookup.FindThingOnMap(map, thingId);

    internal static Pawn? FindPawn(int mapId, int pawnId) => EntityLookup.FindPawnEverywhere(mapId, pawnId);

    /// <summary>
    /// Resets transient session, UI window tracking, and thread-local batching state on session close or client disconnect/reconnect.
    /// Does NOT clear _patched because Harmony patches are installed once per process lifetime.
    /// </summary>
    public static void ResetSessionState()
    {
        OpenChoiceLetterWindowsById.Clear();
        ClearOverviewTabHandledFlags();
        ResetTradeSession();
        _deferredStorageSettings?.Clear();
        _storageSettingsSuppressDepth = 0;
        _suppressBillStackMutation = false;
        _activeXenogermConfirm = null;
        _activeVisitorTabPawn = null;
        _broadcastCounter = 0;
    }
}
