using System.Reflection;
using System.Reflection.Emit;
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

namespace RimCoop.Commands;

/// <summary>
/// Mirror-client Harmony interception for M4 Phase-2 universal intent funnels:
/// FloatMenuInvoke (33), GizmoInvoke (34) including Targeter, and DesignatorInvoke (35).
/// Strictly gated on MirrorWorldBootstrap.IsCurrentGameMirror so single-player and host games are untouched.
/// </summary>
public static class UniversalIntentPatches
{
    private sealed class FloatMenuOrigin
    {
        public int MapId;
        public int CellX;
        public int CellZ;
        public int[] PawnIds = Array.Empty<int>();
        public int OptionIndex;
        public long OptionKey;
        public int TargetThingId = -1;
        public float ClickX = float.NaN;
        public float ClickZ = float.NaN;
        public string CanonicalLabel = string.Empty;
    }

    private sealed class RightClickGizmoOrigin
    {
        public int MapId;
        public int[] SelectedThingIds = Array.Empty<int>();
        public int SelectedZoneId = -1;
        public string GizmoTypeName = string.Empty;
        public string GizmoLabel = string.Empty;
        public float GizmoOrder;
        public long CommandKey;
        public int OptionIndex;
        public long OptionKey;
    }

    private sealed class PendingTargetedGizmo
    {
        public int MapId;
        public int[] SelectedThingIds = Array.Empty<int>();
        public int SelectedZoneId = -1;
        public string GizmoTypeName = string.Empty;
        public string GizmoLabel = string.Empty;
        public float GizmoOrder;
        public long CommandKey;
    }

    private static readonly ConditionalWeakTable<FloatMenuOption, FloatMenuOrigin> FloatMenuOrigins = new();
    private static readonly ConditionalWeakTable<FloatMenuOption, RightClickGizmoOrigin> RightClickGizmoOrigins = new();
    private static readonly FieldInfo? DesignatorBuildEntDefField = AccessTools.Field(typeof(Designator_Build), "entDef");
    private static readonly FieldInfo? DesignatorBuildStuffDefField = AccessTools.Field(typeof(Designator_Build), "stuffDef");
    private static readonly FieldInfo? DesignatorBuildResetStuffField = AccessTools.Field(typeof(Designator_Build), "resetStuffAfterDeselect");
    private static readonly FieldInfo? DesignatorBuildWriteStuffField = AccessTools.Field(typeof(Designator_Build), "writeStuff");
    private static readonly FieldInfo? DesignatorPlaceRotField = AccessTools.Field(typeof(Designator_Place), "placingRot");
    [ThreadStatic] private static (Designator_Build? Owner, BuildableDef? Def) _forwardedBuild;

    internal readonly struct DesignatorStateSnapshot
    {
        public bool Saved { get; init; }
        public bool IsBuild { get; init; }
        public (Designator_Build? Owner, BuildableDef? Def) PreviousBuild { get; init; }
        public BuildableDef? EntDef { get; init; }
        public ThingDef? StuffDef { get; init; }
        public ThingDef? ResetStuff { get; init; }
        public bool WriteStuff { get; init; }
        public Precept_Building? SourcePrecept { get; init; }
        public ThingStyleDef? StyleDef { get; init; }
        public bool StyleOverridden { get; init; }
        public ColorInt? GlowerColorOverride { get; init; }
        public bool IsPlace { get; init; }
        public Rot4 PlacingRot { get; init; }
    }
    private static readonly List<Func<Command, bool>> LocalOnlyGizmoPredicates = new();
    private static readonly List<Func<FloatMenuOption, bool>> LocalOnlyFloatMenuPredicates = new();
    private static readonly List<Func<Designator, bool>> LocalOnlyDesignatorPredicates = new();
    private static readonly Dictionary<Type, bool> ColorRelayDesignatorTypeCache = new();
    private static readonly Dictionary<Type, bool> ClientLocalReadOnlyDesignatorCache = new();
    private static readonly Dictionary<Type, bool> ClientMouseOnlyDesignatorCache = new();
    private static readonly Dictionary<Type, bool> ClientMouseOnlySingleCellDesignatorCache = new();
    private static readonly Dictionary<Type, bool> UnimplementedCellDesignatorCache = new();
    private static readonly Dictionary<Type, FieldInfo[]> CustomAreaFieldCache = new();
    private static readonly Dictionary<Type, FieldInfo[]> CustomDefFieldCache = new();
    internal const string CustomDesignatorDefFieldPrefix = "$f:";
    private readonly record struct PendingDirectDesignation(int MapId, string DesignatorTypeName, string ColorDefName, int TargetThingId, GridCell Cell);
    private static readonly List<PendingDirectDesignation> PendingDirectDesignations = new();
    private static readonly FieldInfo? EyedropModeField = AccessTools.Field(typeof(DesignatorWithEyedropper), "eyedropMode");
    internal static Action<DesignatorInvokePayload>? TestDesignatorSendOverride;
    private static PendingTargetedGizmo? _pendingTargetedGizmo;
    private static int _localReplayDepth;
    private static int _blueprintExpandDepth;
    private static int _colorRelayCaptureDepth;
    private static int _lastGizmoFrame = -1;

    private sealed class LocalReplayScope : IDisposable
    {
        private bool _disposed;
        public LocalReplayScope() => _localReplayDepth++;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _localReplayDepth = Math.Max(0, _localReplayDepth - 1);
        }
    }

    internal static IDisposable EnterLocalGizmoReplay() => new LocalReplayScope();
    private static string _lastGizmoKey = string.Empty;
    private static readonly MethodInfo OrderVerbForceTarget = AccessTools.Method(typeof(Targeter), "OrderVerbForceTarget");
    private static readonly MethodInfo InvokeTargetAction = AccessTools.Method(typeof(Action<LocalTargetInfo>), "Invoke");
    private static readonly Action<Targeter> RunOrderVerbForceTarget =
        AccessTools.MethodDelegate<Action<Targeter>>(OrderVerbForceTarget);
    private static readonly Func<Targeter, bool, LocalTargetInfo> TargetUnderMouse =
        AccessTools.MethodDelegate<Func<Targeter, bool, LocalTargetInfo>>(AccessTools.Method(typeof(Targeter), "CurrentTargetUnderMouse"));

    /// <summary>
    /// Registers a predicate identifying third-party Gizmos that open pure client-side custom windows
    /// (not FloatMenu or Dialog_Slider) so they run locally on the client and submit via CustomModSync.
    /// </summary>
    internal static void RegisterLocalOnlyGizmoPredicate(Func<Command, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (!LocalOnlyGizmoPredicates.Contains(predicate))
            LocalOnlyGizmoPredicates.Add(predicate);
    }

    public static bool ShouldAllowLocalOnlyGizmo(Command cmd)
    {
        for (int i = 0; i < LocalOnlyGizmoPredicates.Count; i++)
        {
            if (LocalOnlyGizmoPredicates[i](cmd)) return true;
        }
        return false;
    }

    /// <summary>
    /// FIX-C12 / PLAY-01 / PLAY-10: Identifies vanilla/DLC gizmos whose ProcessInput opens a pure client-side
    /// targeting/setup/plant-picker UI (Command_Ability, Command_Ritual, Command_SetPlantToGrow including
    /// third-party plant browsers like Nice Plants Menu / Dubs Mint Menus) or selects a local Designator cursor
    /// (BuildCopyCommandUtility.BuildCopyCommand / BuildCommand) whose subsequent action submits
    /// authoritative mutations via UniversalActionRelay / DesignatorInvoke / Dedicated relays.
    /// </summary>
    private static string TranslateOrKey(string key) =>
        LanguageDatabase.activeLanguage != null ? (string)key.Translate() : key;

    public static bool IsDirectLocalClientCommand(Command? cmd)
    {
        return cmd is Command_Ability or Command_Ritual or Command_SetPlantToGrow or Command_SelectStorage ||
               IsBuildCopyCommand(cmd) ||
               IsStorageClipboardCommand(cmd) ||
               IsLocalOnlyVisualOverlayToggle(cmd) ||
               IsLocalOnlyReverseDesignationCommand(cmd) ||
               IsLocalOnlyDlcInspectOrSelectionCommand(cmd);
    }

    internal static bool IsLocalOnlyVisualOverlayToggle(Command? cmd)
    {
        if (cmd is not Command_Toggle ct || ct.toggleAction == null)
            return false;
        var dt = ct.toggleAction.Method.DeclaringType;
        return IsTypeOrNestedIn(dt, typeof(CompSubstructureFootprint)) ||
               IsTypeOrNestedIn(dt, typeof(CompToggleDrawAffectedMeditationFoci));
    }

    internal static bool IsLocalOnlyReverseDesignationCommand(Command? cmd)
    {
        if (cmd is not Command_Action { action: { Target: { } target, Method.DeclaringType: { } dt } })
            return false;
        if (!IsTypeOrNestedIn(dt, typeof(Designator)))
            return false;
        var fields = target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        for (int i = 0; i < fields.Length; i++)
        {
            if (typeof(Designator).IsAssignableFrom(fields[i].FieldType) &&
                fields[i].GetValue(target) is Designator capturedDes)
            {
                return IsClientLocalReadOnlyDesignator(capturedDes);
            }
        }
        return false;
    }

    private static readonly Dictionary<MethodInfo, bool> PureLocalCommandActionCache = new();

    internal static bool IsPureLocalCommandAction(Action? action)
    {
        if (action == null)
            return false;
        var root = action.Method;
        if (root == null)
            return false;

        lock (PureLocalCommandActionCache)
        {
            if (PureLocalCommandActionCache.TryGetValue(root, out bool cached))
                return cached;
        }

        bool isPureLocal = ClassifyPureLocalCommandActionMethod(root);
        lock (PureLocalCommandActionCache)
        {
            PureLocalCommandActionCache[root] = isPureLocal;
        }
        return isPureLocal;
    }

    private static bool ClassifyPureLocalCommandActionMethod(MethodInfo root)
    {
        var rootOwner = root.DeclaringType;
        if (rootOwner == null) return false;
        while (rootOwner.DeclaringType != null)
            rootOwner = rootOwner.DeclaringType;

        bool hasLocalSink = false;
        var visited = new HashSet<MethodBase>();
        var queue = new Queue<(MethodInfo Method, int Depth)>();
        visited.Add(root);
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            var (method, depth) = queue.Dequeue();
            if (method.GetMethodBody() == null)
                return false;

            List<CodeInstruction> instructions;
            try { instructions = PatchProcessor.GetCurrentInstructions(method); }
            catch { return false; }

            for (int i = 0; i < instructions.Count; i++)
            {
                var instr = instructions[i];
                if (instr.opcode == OpCodes.Calli ||
                    instr.opcode == OpCodes.Stelem || instr.opcode == OpCodes.Stelem_I ||
                    instr.opcode == OpCodes.Stelem_I1 || instr.opcode == OpCodes.Stelem_I2 ||
                    instr.opcode == OpCodes.Stelem_I4 || instr.opcode == OpCodes.Stelem_I8 ||
                    instr.opcode == OpCodes.Stelem_R4 || instr.opcode == OpCodes.Stelem_R8 ||
                    instr.opcode == OpCodes.Stelem_Ref ||
                    instr.opcode == OpCodes.Stind_I || instr.opcode == OpCodes.Stind_I1 ||
                    instr.opcode == OpCodes.Stind_I2 || instr.opcode == OpCodes.Stind_I4 ||
                    instr.opcode == OpCodes.Stind_I8 || instr.opcode == OpCodes.Stind_R4 ||
                    instr.opcode == OpCodes.Stind_R8 || instr.opcode == OpCodes.Stind_Ref ||
                    instr.opcode == OpCodes.Stobj)
                {
                    return false;
                }

                if (instr.opcode == OpCodes.Stfld || instr.opcode == OpCodes.Stsfld)
                {
                    // Fail-closed: only allow field writes to value types or compiler-generated closure classes.
                    if (instr.operand is not FieldInfo sf ||
                        instr.opcode == OpCodes.Stsfld ||
                        sf.DeclaringType == null)
                    {
                        return false;
                    }
                    bool allowed = sf.DeclaringType.IsValueType ||
                                   (sf.DeclaringType == method.DeclaringType &&
                                    sf.DeclaringType.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false));
                    if (!allowed)
                        return false;
                    continue;
                }

                if (instr.opcode == OpCodes.Newobj)
                {
                    if (instr.operand is not ConstructorInfo ctor || ctor.DeclaringType == null)
                        return false;
                    var ct = ctor.DeclaringType;
                    if (ct == typeof(GlobalTargetInfo) || ct == typeof(TargetInfo) || ct == typeof(LookTargets) ||
                        ct == typeof(IntVec3) || ct == typeof(Vector2) || ct == typeof(Vector3) || ct == typeof(Rect) ||
                        (ct.IsGenericType && ct.GetGenericTypeDefinition() == typeof(List<>)))
                    {
                        continue;
                    }
                    return false;
                }

                if (instr.opcode != OpCodes.Call && instr.opcode != OpCodes.Callvirt)
                    continue;
                if (instr.operand is not MethodBase callee || callee.DeclaringType == null)
                    return false;

                var decl = callee.DeclaringType;
                string name = callee.Name;

                if (decl == typeof(Selector) && name is nameof(Selector.Select) or nameof(Selector.Deselect) or nameof(Selector.ClearSelection))
                {
                    hasLocalSink = true;
                    continue;
                }
                if (decl == typeof(WorldSelector) && name is nameof(WorldSelector.Select) or nameof(WorldSelector.Deselect) or nameof(WorldSelector.ClearSelection))
                {
                    hasLocalSink = true;
                    continue;
                }
                if (decl == typeof(CameraJumper) && name is nameof(CameraJumper.TryJump) or nameof(CameraJumper.TryJumpAndSelect) or nameof(CameraJumper.TryHideWorld) or nameof(CameraJumper.TryShowWorld))
                {
                    hasLocalSink = true;
                    continue;
                }
                if (decl == typeof(Game) && name == "set_CurrentMap")
                {
                    hasLocalSink = true;
                    continue;
                }
                if (decl == typeof(CameraDriver) && name == nameof(CameraDriver.JumpToCurrentMapLoc))
                {
                    hasLocalSink = true;
                    continue;
                }
                if (decl == typeof(InspectPaneUtility) && name == nameof(InspectPaneUtility.OpenTab))
                {
                    hasLocalSink = true;
                    continue;
                }
                if (decl == typeof(MainTabsRoot) && name is nameof(MainTabsRoot.SetCurrentTab) or nameof(MainTabsRoot.EscapeCurrentTab) or nameof(MainTabsRoot.ToggleTab))
                {
                    hasLocalSink = true;
                    continue;
                }
                if (decl == typeof(GUIUtility) && name == "set_systemCopyBuffer")
                {
                    hasLocalSink = true;
                    continue;
                }
                if (decl == typeof(MainTabWindow_Quests) && name == nameof(MainTabWindow_Quests.Select))
                {
                    hasLocalSink = true;
                    continue;
                }

                // Pure read-only getters, sound-on-camera, value conversions, and collection iteration
                if (decl == typeof(Verse.Sound.SoundStarter) && name == nameof(Verse.Sound.SoundStarter.PlayOneShotOnCamera))
                    continue;
                if (decl == typeof(GlobalTargetInfo) || decl == typeof(TargetInfo) || decl == typeof(LookTargets))
                    continue;
                if (decl == typeof(Selector) && name is nameof(Selector.IsSelected) ||
                    decl == typeof(WorldSelector) && name is nameof(WorldSelector.IsSelected))
                    continue;
                if (name.StartsWith("get_", StringComparison.Ordinal) ||
                    name is "op_Implicit" or "op_Equality" or "op_Inequality" or "Equals" or "GetTypeFromHandle" or "GetEnumerator" or "MoveNext" or "Dispose" or "FirstOrDefault" or "Contains")
                {
                    continue;
                }

                // Recurse into small private/internal/static helpers declared on the same outer type or same assembly
                if (depth < 2 && callee is MethodInfo mi &&
                    (IsTypeOrNestedIn(decl, rootOwner) || (decl.Assembly == rootOwner.Assembly && (!mi.IsVirtual || mi.IsFinal))) &&
                    visited.Add(mi))
                {
                    queue.Enqueue((mi, depth + 1));
                    continue;
                }

                // Any other call could mutate simulation state -> fail closed.
                return false;
            }
        }

        return hasLocalSink;
    }

    internal static bool IsLocalOnlyDlcInspectOrSelectionCommand(Command? cmd)
    {
        if (cmd is not Command_Action ca || ca.action == null)
            return false;
        var dt = ca.action.Method.DeclaringType;
        if (IsTypeOrNestedIn(dt, typeof(Pawn_MechanitorTracker)) ||
            IsTypeOrNestedIn(dt, typeof(GeneSetHolderBase)))
            return true;
        if (IsTypeOrNestedIn(dt, typeof(Building_GrowthVat)))
            return string.Equals(ca.defaultLabel, TranslateOrKey("InspectGenes") + "...", StringComparison.Ordinal);
        if (IsTypeOrNestedIn(dt, typeof(CompPilotConsole)))
            return string.Equals(ca.defaultLabel, TranslateOrKey("ViewRange"), StringComparison.Ordinal);
        if (IsTypeOrNestedIn(dt, typeof(StorageGroupUtility)))
            return string.Equals(ca.defaultLabel, TranslateOrKey("SelectAllLinked"), StringComparison.Ordinal);
        if (IsTypeOrNestedIn(dt, typeof(MechanitorUtility)))
            return string.Equals(ca.defaultLabel, TranslateOrKey("CommandSelectOverseer"), StringComparison.Ordinal);
        if (IsTypeOrNestedIn(dt, typeof(CompTransporter)))
            return ca.action.Method.Name is "SelectAllInGroup" or "SelectPreviousInGroup" or "SelectNextInGroup";
        if (IsTypeOrNestedIn(dt, typeof(HediffWithParents)))
            return string.Equals(ca.defaultLabel, TranslateOrKey("InspectBabyGenes") + "...", StringComparison.Ordinal);
        if (IsTypeOrNestedIn(dt, typeof(QuestUtility)))
            return string.Equals(ca.defaultLabel, TranslateOrKey("CommandSelectMonumentMarker"), StringComparison.Ordinal) ||
                   string.Equals(ca.defaultDesc, TranslateOrKey("CommandOpenLinkedQuestDesc"), StringComparison.Ordinal);
        if (IsTypeOrNestedIn(dt, typeof(AnomalyUtility)))
            return string.Equals(ca.defaultLabel, TranslateOrKey("EntityCodex") + "...", StringComparison.Ordinal);
        if (IsTypeOrNestedIn(dt, typeof(CompShipPart)))
            return string.Equals(ca.defaultLabel, TranslateOrKey("CommandShipLaunchReport"), StringComparison.Ordinal);
        if (IsTypeOrNestedIn(dt, typeof(Pawn_RoyaltyTracker)))
            return string.Equals(ca.defaultLabel, TranslateOrKey("ChooseRoyalPermit"), StringComparison.Ordinal);
        if (IsTypeOrNestedIn(dt, typeof(PocketMapExit)))
            return string.Equals(ca.defaultLabel, TranslateOrKey("CommandViewSurface"), StringComparison.Ordinal);
        if (IsTypeOrNestedIn(dt, typeof(Pawn_ConnectionsTracker)))
            return string.Equals(ca.defaultLabel, TranslateOrKey("CommandSelectConnectedTree"), StringComparison.Ordinal);

        return IsPureLocalCommandAction(ca.action);
    }

    public static bool IsBuildCopyCommand(Command? cmd)
    {
        if (cmd is not Command_Action ca || ca.action == null)
            return false;
        return IsTypeOrNestedIn(ca.action.Method.DeclaringType, typeof(BuildCopyCommandUtility));
    }

    private static Texture2D? _copySettingsTex;
    private static bool _copySettingsTexResolved;

    private static Texture2D? GetCopySettingsTexture()
    {
        if (!_copySettingsTexResolved && UnityData.IsInMainThread)
        {
            _copySettingsTexResolved = true;
            _copySettingsTex = ContentFinder<Texture2D>.Get("UI/Commands/CopySettings", reportFailure: false);
        }
        return _copySettingsTex;
    }

    internal static bool IsNonCoreCopySettingsCommand(Command? cmd, Texture? copySettingsTexOverride = null)
    {
        if (cmd is not Command_Action ca || ca.action == null || ca.icon == null)
            return false;
        if (!ThingScribeSerializer.IsNonCoreModType(ca.action.Method.DeclaringType))
            return false;
        Texture? copyTex = copySettingsTexOverride ?? GetCopySettingsTexture();
        return copyTex != null && ReferenceEquals(ca.icon, copyTex);
    }

    public static bool IsStorageClipboardCommand(Command? cmd)
    {
        if (cmd is not Command_Action ca || ca.action == null)
            return false;
        return IsTypeOrNestedIn(ca.action.Method.DeclaringType, typeof(StorageSettingsClipboard));
    }

    internal static bool IsLocalWorldGizmo(Command? cmd)
    {
        if (cmd == null) return false;
        if (IsDirectLocalClientCommand(cmd)) return true;

        // Caravan pause toggle mutates Caravan_PathFollower.Paused (already registered in UniversalActionRelay).
        if (cmd is Command_Toggle toggle && toggle.toggleAction != null &&
            IsTypeOrNestedIn(toggle.toggleAction.Method.DeclaringType, typeof(Caravan)))
        {
            return true;
        }

        if (cmd is Command_Action ca && ca.action != null)
        {
            var dt = ca.action.Method.DeclaringType;
            // Pure UI / camera / local-dialog / local-WorldTargeter world gizmos
            if (IsTypeOrNestedIn(dt, typeof(WorldGizmoUtility)) ||
                IsTypeOrNestedIn(dt, typeof(WorldGrid)) ||
                IsTypeOrNestedIn(dt, typeof(PlanetLayer)) ||
                IsTypeOrNestedIn(dt, typeof(FormCaravanComp)) ||
                IsTypeOrNestedIn(dt, typeof(RoutePlannerWaypoint)) ||
                IsTypeOrNestedIn(dt, typeof(RoyalTitlePermitWorker_CallShuttle)))
            {
                return true;
            }
            // Caravan Split dialog (Dialog_SplitCaravan has dedicated SplitCaravan relay on submit)
            if (ca.hotKey == KeyBindingDefOf.Misc5 && IsTypeOrNestedIn(dt, typeof(Caravan)))
                return true;
            // Odyssey Passenger Shuttle Caravan "Launch group" gizmo (CaravanShuttleUtility.LaunchShuttle is registered in UniversalActionRelay)
            if (IsTypeOrNestedIn(dt, typeof(Caravan)) &&
                string.Equals(ca.defaultLabel, TranslateOrKey("CommandLaunchGroup"), StringComparison.Ordinal))
                return true;
            // MapParent "Zoom in" / ShowMap button (pure local camera/map switch)
            if (ca.hotKey == KeyBindingDefOf.Misc1 && IsTypeOrNestedIn(dt, typeof(MapParent)))
                return true;
            // Settlement read-only "Show what will buy / sellable items" info dialog
            if (IsTypeOrNestedIn(dt, typeof(Settlement)) &&
                string.Equals(ca.defaultLabel, TranslateOrKey("CommandShowSellableItems"), StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static int[] CaptureSelectedWorldObjectIds()
    {
        var selected = Find.WorldSelector?.SelectedObjects;
        if (selected == null || selected.Count == 0) return Array.Empty<int>();
        var ids = new List<int>(Math.Min(selected.Count, UniversalIntentProtocol.MaxSelectedIds));
        for (int i = 0; i < selected.Count && ids.Count < UniversalIntentProtocol.MaxSelectedIds; i++)
        {
            var wo = selected[i];
            if (wo != null && wo.ID >= 0)
                ids.Add(wo.ID);
        }
        return ids.ToArray();
    }

    private static bool SelectedWorldObjectsContainCommand(Command cmd)
    {
        var selected = Find.WorldSelector?.SelectedObjects;
        if (selected == null || selected.Count == 0) return false;
        long key = IntentIdentity.CommandKey(cmd);
        string typeName = cmd.GetType().FullName ?? cmd.GetType().Name;
        string label = cmd.Label ?? cmd.defaultLabel ?? string.Empty;
        for (int i = 0; i < selected.Count; i++)
        {
            var wo = selected[i];
            if (wo == null) continue;
            foreach (var g in wo.GetGizmos())
            {
                if (g is not Command c) continue;
                if (ReferenceEquals(c, cmd)) return true;
                if ((c.GetType().FullName ?? c.GetType().Name) == typeName &&
                    ((key != 0 && IntentIdentity.CommandKey(c) == key) ||
                     (string.Equals(c.Label ?? c.defaultLabel ?? string.Empty, label, StringComparison.Ordinal) &&
                      Math.Abs(c.Order - cmd.Order) <= 0.01f)))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool SelectedWorldTileContainsCommand(PlanetTile tile, Command cmd)
    {
        if (!tile.Valid || Current.Game?.World?.grid == null) return false;
        Tile? worldTile;
        try { worldTile = tile.Tile; }
        catch { return false; }
        if (worldTile == null) return false;

        long key = IntentIdentity.CommandKey(cmd);
        string typeName = cmd.GetType().FullName ?? cmd.GetType().Name;
        string label = cmd.Label ?? cmd.defaultLabel ?? string.Empty;
        foreach (var g in worldTile.GetGizmos())
        {
            if (g is not Command c) continue;
            if (ReferenceEquals(c, cmd)) return true;
            if ((c.GetType().FullName ?? c.GetType().Name) == typeName &&
                ((key != 0 && IntentIdentity.CommandKey(c) == key) ||
                 (string.Equals(c.Label ?? c.defaultLabel ?? string.Empty, label, StringComparison.Ordinal) &&
                  Math.Abs(c.Order - cmd.Order) <= 0.01f)))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsTypeOrNestedIn(Type? candidate, Type target)
    {
        for (Type? t = candidate; t != null; t = t.DeclaringType)
        {
            if (t == target)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Registers a predicate identifying third-party FloatMenuOptions that run pure client-side UI
    /// (e.g., opening a local dialogue window) so they run locally on the client without FloatMenuInvoke (33).
    /// </summary>
    internal static void RegisterLocalOnlyFloatMenuPredicate(Func<FloatMenuOption, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (!LocalOnlyFloatMenuPredicates.Contains(predicate))
            LocalOnlyFloatMenuPredicates.Add(predicate);
    }

    public static bool ShouldAllowLocalOnlyFloatMenu(FloatMenuOption option)
    {
        for (int i = 0; i < LocalOnlyFloatMenuPredicates.Count; i++)
        {
            if (LocalOnlyFloatMenuPredicates[i](option)) return true;
        }
        return false;
    }

    internal static void RegisterLocalOnlyDesignatorPredicate(Func<Designator, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (!LocalOnlyDesignatorPredicates.Contains(predicate))
            LocalOnlyDesignatorPredicates.Add(predicate);
    }

    public static void ApplyAll(Harmony harmony)
    {
        // 1. FloatMenuMakerMap.GetOptions & FloatMenuMakerWorld.ChoicesAtFor -> tag generated options
        var getOptions = AccessTools.Method(typeof(FloatMenuMakerMap), nameof(FloatMenuMakerMap.GetOptions));
        if (getOptions != null)
        {
            harmony.Patch(
                getOptions,
                postfix: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(FloatMenuMakerMap_GetOptions_Postfix)));
        }

        var worldChoicesMouse = AccessTools.Method(
            typeof(FloatMenuMakerWorld),
            nameof(FloatMenuMakerWorld.ChoicesAtFor),
            new[] { typeof(Vector2), typeof(Caravan) });
        if (worldChoicesMouse != null)
        {
            harmony.Patch(
                worldChoicesMouse,
                postfix: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(FloatMenuMakerWorld_ChoicesAtFor_Mouse_Postfix)));
        }

        var worldChoicesTile = AccessTools.Method(
            typeof(FloatMenuMakerWorld),
            nameof(FloatMenuMakerWorld.ChoicesAtFor),
            new[] { typeof(PlanetTile), typeof(Caravan) });
        if (worldChoicesTile != null)
        {
            harmony.Patch(
                worldChoicesTile,
                postfix: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(FloatMenuMakerWorld_ChoicesAtFor_Tile_Postfix)));
        }

        // 1b. T6-12a: Guard mirror-client FloatMenuOptionProvider_Trade option generation so missing
        // mindState/trader/Lord context during arrive/leave/disband/reconnect restricts only the trade
        // action instead of faulting FloatMenuMakerMap.GetProviderOptions.
        var tradeOptionsFor = AccessTools.Method(
            typeof(FloatMenuOptionProvider_Trade),
            "GetOptionsFor",
            new[] { typeof(Pawn), typeof(FloatMenuContext) });
        if (tradeOptionsFor != null)
        {
            harmony.Patch(
                tradeOptionsFor,
                prefix: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(FloatMenuOptionProvider_Trade_GetOptionsFor_Prefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(FloatMenuOptionProvider_Trade_GetOptionsFor_Finalizer)) { priority = Priority.Last });
        }

        var getProviderOptions = AccessTools.Method(
            typeof(FloatMenuMakerMap),
            "GetProviderOptions",
            new[] { typeof(FloatMenuContext), typeof(List<FloatMenuOption>) });
        if (getProviderOptions != null)
        {
            harmony.Patch(
                getProviderOptions,
                finalizer: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(FloatMenuMakerMap_GetProviderOptions_Finalizer)) { priority = Priority.Last });
        }

        // 2. FloatMenuOption.Chosen -> unified single patch site for mirror-client FloatMenuInvoke (33)
        // AND GenericITabCompSync ITab dropdown diff capture (eliminating duplicate FloatMenuOption.Chosen patch).
        // ARCH-U18a: Priority.First ensures RimCoop's mirror-client funnel preempts third-party Prefixes.
        var chosen = AccessTools.Method(typeof(FloatMenuOption), nameof(FloatMenuOption.Chosen));
        if (chosen != null)
        {
            harmony.Patch(
                chosen,
                prefix: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(FloatMenuOption_Chosen_Prefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(FloatMenuOption_Chosen_Postfix)));
        }

        // 3. WindowStack.Add & WorldTargeter.BeginTargeting -> Host capture for remote prompts
        // (CameraJumper.TryShowWorld is consolidated inside RemotePromptBridge.ApplyHostIsolationPatches)
        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterAddPrefix("UniversalIntentPatches.PromptIntercept", WindowStack_Add_Prefix);
        WindowLifecycleHub.RegisterAddPostfix("UniversalIntentPatches.WrappedFloatMenu", WindowStack_Add_WrappedFloatMenu_Postfix);

        var worldBeginTargeting = AccessTools.Method(typeof(WorldTargeter), nameof(WorldTargeter.BeginTargeting));
        if (worldBeginTargeting != null)
        {
            harmony.Patch(
                worldBeginTargeting,
                prefix: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(WorldTargeter_BeginTargeting_Prefix)));
        }

        // 4. Command.ProcessInput & RightClickFloatMenuOptions (+ concrete non-Designator Command subclasses)
        // ARCH-U18a: Priority.First preempts third-party UI/command-bar Prefixes on mirror client
        var cmdPrefix = new HarmonyMethod(typeof(UniversalIntentPatches), nameof(Command_ProcessInput_Prefix)) { priority = Priority.First };
        var cmdFinalizer = new HarmonyMethod(typeof(UniversalIntentPatches), nameof(Command_ProcessInput_Finalizer)) { priority = Priority.Last };
        var rcPostfix = new HarmonyMethod(typeof(UniversalIntentPatches), nameof(Gizmo_RightClickFloatMenuOptions_Postfix));
        var patchedCmdMethods = new HashSet<MethodInfo>();
        var patchedRcGetters = new HashSet<MethodInfo>();
        void PatchCommandType(Type cmdType)
        {
            if (typeof(Designator).IsAssignableFrom(cmdType)) return;
            if (typeof(Command).IsAssignableFrom(cmdType))
            {
                var m = AccessTools.DeclaredMethod(cmdType, nameof(Command.ProcessInput), new[] { typeof(Event) });
                if (m != null && !m.IsAbstract && patchedCmdMethods.Add(m))
                {
                    try
                    {
                        harmony.Patch(m, prefix: cmdPrefix, finalizer: cmdFinalizer);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[RimCoop.Commands] Skip command patch {cmdType.FullName}.ProcessInput: {ex.Message}");
                    }
                }
            }

            var rcGetter = AccessTools.DeclaredPropertyGetter(cmdType, nameof(Gizmo.RightClickFloatMenuOptions));
            if (rcGetter != null && !rcGetter.IsAbstract && patchedRcGetters.Add(rcGetter))
            {
                try
                {
                    harmony.Patch(rcGetter, postfix: rcPostfix);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimCoop.Commands] Skip gizmo right-click patch {cmdType.FullName}: {ex.Message}");
                }
            }
        }

        PatchCommandType(typeof(Gizmo));
        PatchCommandType(typeof(Command));
        foreach (var subType in typeof(Command).AllSubclasses())
        {
            PatchCommandType(subType);
        }

        // Both target contracts converge in ProcessInputEvents after native validation.
        harmony.Patch(AccessTools.Method(typeof(Targeter), nameof(Targeter.ProcessInputEvents)),
            transpiler: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(Targeter_InterceptConfirmation)));
        harmony.Patch(AccessTools.Method(typeof(Targeter), nameof(Targeter.StopTargeting)),
            postfix: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(Targeter_ClearPendingConfirmation)));

        // 5. Designator.DesignateSingleCell / DesignateMultiCell / DesignateThing (+ all concrete subclass overrides) -> generic DesignatorInvoke (35)
        // ARCH-U18a: Priority.First preempts third-party Designator Prefixes (e.g. Replace Stuff) on mirror client.
        // A skipped prefix can leave its paired postfix with an empty __state. A later
        // postfix may read PlacingDef before our final restore. Keep that read scoped
        // to the exact build tool being forwarded, even for nested designations.
        harmony.Patch(AccessTools.PropertyGetter(typeof(Designator_Build), nameof(Designator_Build.PlacingDef)),
            postfix: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(Build_PlacingDef_Postfix)));
        var singlePrefix = new HarmonyMethod(typeof(UniversalIntentPatches), nameof(Designator_DesignateSingleCell_Prefix)) { priority = Priority.First };
        var multiPrefix = new HarmonyMethod(typeof(UniversalIntentPatches), nameof(Designator_DesignateMultiCell_Prefix)) { priority = Priority.First };
        var thingPrefix = new HarmonyMethod(typeof(UniversalIntentPatches), nameof(Designator_DesignateThing_Prefix)) { priority = Priority.First };
        var restorePostfix = new HarmonyMethod(typeof(UniversalIntentPatches), nameof(Designator_RestoreState_Postfix)) { priority = Priority.Last };
        var patchedDesMethods = new HashSet<MethodInfo>();

        void PatchDesignatorType(Type desType)
        {
            void SafePatch(MethodInfo? m, HarmonyMethod prefix, HarmonyMethod postfix)
            {
                if (m == null || m.IsAbstract || !patchedDesMethods.Add(m)) return;
                try
                {
                    if (typeof(Designator_Build).IsAssignableFrom(m.DeclaringType))
                        harmony.Patch(m, prefix: prefix, finalizer: postfix);
                    else
                        harmony.Patch(m, prefix: prefix, postfix: postfix);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimCoop.Commands] Skip designator patch {desType.FullName}.{m.Name}: {ex.Message}");
                }
            }

            SafePatch(AccessTools.DeclaredMethod(desType, nameof(Designator.DesignateSingleCell), new[] { typeof(IntVec3) }), singlePrefix, restorePostfix);
            SafePatch(AccessTools.DeclaredMethod(desType, nameof(Designator.DesignateMultiCell), new[] { typeof(IEnumerable<IntVec3>) }), multiPrefix, restorePostfix);
            SafePatch(AccessTools.DeclaredMethod(desType, nameof(Designator.DesignateThing), new[] { typeof(Thing) }), thingPrefix, restorePostfix);
        }

        PatchDesignatorType(typeof(Designator));
        foreach (var subType in typeof(Designator).AllSubclasses())
        {
            PatchDesignatorType(subType);
        }

        // 6. M3: Intercept direct DesignationManager.AddDesignation / RemoveDesignation calls made on Mirror Clients by
        // non-standard mod designators/draggers/gizmos that bypass DesignateSingleCell/DesignateMultiCell (e.g. StripMine).
        var addDes = AccessTools.DeclaredMethod(typeof(DesignationManager), nameof(DesignationManager.AddDesignation), new[] { typeof(Designation) });
        if (addDes != null)
        {
            harmony.Patch(
                addDes,
                prefix: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(DesignationManager_AddDesignation_Prefix)) { priority = Priority.First });
        }
        var remDes = AccessTools.DeclaredMethod(typeof(DesignationManager), nameof(DesignationManager.RemoveDesignation), new[] { typeof(Designation) });
        if (remDes != null)
        {
            harmony.Patch(
                remDes,
                prefix: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(DesignationManager_RemoveDesignation_Prefix)) { priority = Priority.First });
        }
    }

    internal static int ResolveExplicitFloatMenuTargetThingId(FloatMenuOption? opt)
    {
        if (opt == null || opt.isGoto)
            return -1;
        if (opt.revalidateClickTarget is { Spawned: true } rct)
            return rct.thingIDNumber;
        if (opt.iconThing is Pawn { Spawned: true } iconPawn)
            return iconPawn.thingIDNumber;
        return -1;
    }

    internal static string LastClientFloatMenuDiagnostic { get; private set; } = string.Empty;
    internal static int LastClientTradeGuardSkipCount { get; private set; }

    internal static void ResetFloatMenuDiagnosticsForTest()
    {
        LastClientFloatMenuDiagnostic = string.Empty;
        LastClientTradeGuardSkipCount = 0;
    }

    internal static bool HasCompleteFloatMenuTradeContext(
        Pawn? clickedPawn,
        IReadOnlyList<Pawn>? selectedPawns,
        out string missingReason)
    {
        if (clickedPawn == null)
        {
            missingReason = "missing_target_pawn";
            return false;
        }
        if (clickedPawn.mindState == null)
        {
            missingReason = "missing_mindState";
            return false;
        }
        if (clickedPawn.trader == null)
        {
            missingReason = "missing_trader";
            return false;
        }
        if (selectedPawns != null && selectedPawns.Count > 0)
        {
            bool hasAnyValidSelector = false;
            for (int i = 0; i < selectedPawns.Count; i++)
            {
                var p = selectedPawns[i];
                if (p != null && p.Faction != null)
                {
                    hasAnyValidSelector = true;
                    break;
                }
            }
            if (!hasAnyValidSelector)
            {
                missingReason = "missing_selector_faction";
                return false;
            }
        }
        missingReason = string.Empty;
        return true;
    }

    internal static string DescribeFloatMenuDiagnosticContext(IReadOnlyList<Pawn>? selectedPawns, Thing? target)
    {
        var selectedParts = selectedPawns is { Count: > 0 }
            ? string.Join(",", selectedPawns.Take(4).Select(p =>
            {
                if (p == null) return "null";
                int? social = null;
                try { social = p.skills?.GetSkill(SkillDefOf.Social)?.Level; } catch { /* partial mirror state */ }
                return $"{p.thingIDNumber}(social={social?.ToString() ?? "na"})";
            }))
            : "none";

        if (target is Pawn tp)
        {
            string traderKind = "none";
            try { traderKind = tp.trader?.traderKind?.defName ?? "none"; } catch { }
            bool hasMindState = false;
            try { hasMindState = tp.mindState != null; } catch { }
            string lordInfo = "none";
            try
            {
                var lord = tp.Map != null ? Verse.AI.Group.LordUtility.GetLord(tp) : null;
                if (lord != null)
                    lordInfo = $"{lord.loadID}:{lord.LordJob?.GetType().Name ?? "null"}";
            }
            catch { }
            return $"selected=[{selectedParts}] target={tp.thingIDNumber} trader={traderKind} mindState={hasMindState} lord={lordInfo}";
        }

        return $"selected=[{selectedParts}] target={(target?.thingIDNumber.ToString() ?? "none")}";
    }

    private static bool FloatMenuOptionProvider_Trade_GetOptionsFor_Prefix(
        Pawn? clickedPawn,
        FloatMenuContext? context,
        ref IEnumerable<FloatMenuOption> __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;
        if (HasCompleteFloatMenuTradeContext(clickedPawn, context?.allSelectedPawns, out string missing))
            return true;

        LastClientTradeGuardSkipCount++;
        LastClientFloatMenuDiagnostic =
            $"trade_skip:{missing} {DescribeFloatMenuDiagnosticContext(context?.allSelectedPawns, clickedPawn)}";
        __result = Array.Empty<FloatMenuOption>();
        return false;
    }

    private static Exception? FloatMenuOptionProvider_Trade_GetOptionsFor_Finalizer(
        Pawn? clickedPawn,
        FloatMenuContext? context,
        Exception? __exception)
    {
        if (__exception == null || !MirrorWorldBootstrap.IsCurrentGameMirror)
            return __exception;
        if (__exception is NullReferenceException)
        {
            LastClientTradeGuardSkipCount++;
            LastClientFloatMenuDiagnostic =
                $"trade_nre {DescribeFloatMenuDiagnosticContext(context?.allSelectedPawns, clickedPawn)}";
            SyncFaultTracker.RecordRecoverable(
                SyncFaultCategory.AuthoritativeExecution,
                "UniversalIntentPatches.FloatMenuTradeProvider",
                __exception);
            return null;
        }
        return __exception;
    }

    private static Exception? FloatMenuMakerMap_GetProviderOptions_Finalizer(
        FloatMenuContext? context,
        Exception? __exception)
    {
        if (__exception == null || !MirrorWorldBootstrap.IsCurrentGameMirror)
            return __exception;
        if (__exception is NullReferenceException)
        {
            LastClientFloatMenuDiagnostic =
                $"provider_nre {DescribeFloatMenuDiagnosticContext(context?.allSelectedPawns, null)}";
            SyncFaultTracker.RecordRecoverable(
                SyncFaultCategory.AuthoritativeExecution,
                "UniversalIntentPatches.FloatMenuProviderOptions",
                __exception);
            return null;
        }
        return __exception;
    }

    private static void FloatMenuMakerMap_GetOptions_Postfix(
        List<Pawn> selectedPawns,
        Vector3 clickPos,
        List<FloatMenuOption> __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || __result == null || __result.Count == 0) return;
        var map = Find.CurrentMap;
        if (map == null || selectedPawns == null || selectedPawns.Count == 0) return;

        var cell = IntVec3.FromVector3(clickPos);
        Thing? targetForDiag = null;
        for (int i = 0; i < __result.Count; i++)
        {
            if (__result[i]?.revalidateClickTarget != null)
            {
                targetForDiag = __result[i].revalidateClickTarget;
                break;
            }
        }
        LastClientFloatMenuDiagnostic = DescribeFloatMenuDiagnosticContext(selectedPawns, targetForDiag);
        int count = Math.Min(selectedPawns.Count, UniversalIntentProtocol.MaxSelectedIds);
        int[] pawnIds = new int[count];
        int valid = 0;
        for (int i = 0; i < count; i++)
        {
            if (selectedPawns[i] != null)
                pawnIds[valid++] = selectedPawns[i].thingIDNumber;
        }
        if (valid == 0) return;
        if (valid != pawnIds.Length) Array.Resize(ref pawnIds, valid);

        for (int i = 0; i < __result.Count; i++)
        {
            var opt = __result[i];
            if (opt == null) continue;
            int targetThingId = ResolveExplicitFloatMenuTargetThingId(opt);
            FloatMenuOrigins.Remove(opt);
            FloatMenuOrigins.Add(opt, new FloatMenuOrigin
            {
                MapId = map.uniqueID,
                CellX = cell.x,
                CellZ = cell.z,
                PawnIds = pawnIds,
                OptionIndex = i,
                OptionKey = IntentIdentity.OptionKey(opt),
                TargetThingId = targetThingId,
                ClickX = clickPos.x,
                ClickZ = clickPos.z,
                CanonicalLabel = opt.Label ?? string.Empty
            });
        }
    }

    private static void FloatMenuMakerWorld_ChoicesAtFor_Mouse_Postfix(
        Vector2 mousePos,
        Caravan? caravan,
        List<FloatMenuOption>? __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || RemotePromptBridge.IsCapturingHostPrompt ||
            caravan == null || caravan.ID < 0 || __result == null || __result.Count == 0)
        {
            return;
        }

        List<WorldObject>? underMouse = null;
        try { underMouse = GenWorldUI.WorldObjectsUnderMouse(mousePos); }
        catch { /* headless / partial UI guard */ }

        WorldObject? fallbackWo = null;
        if (underMouse is { Count: > 0 })
        {
            for (int i = 0; i < underMouse.Count; i++)
            {
                var candidate = underMouse[i];
                if (candidate != null && !ReferenceEquals(candidate, caravan))
                {
                    fallbackWo = candidate;
                    break;
                }
            }
            fallbackWo ??= underMouse[0];
        }

        PlanetTile fallbackTile = fallbackWo != null && fallbackWo.Tile.Valid
            ? fallbackWo.Tile
            : PlanetTile.Invalid;
        if (!fallbackTile.Valid)
        {
            try { fallbackTile = GenWorld.MouseTile(); }
            catch { fallbackTile = caravan.Tile; }
        }

        TagWorldFloatMenuOptions(caravan, fallbackTile, fallbackWo?.ID ?? -1, __result, mousePos.x, mousePos.y);
    }

    private static void FloatMenuMakerWorld_ChoicesAtFor_Tile_Postfix(
        PlanetTile tile,
        Caravan? caravan,
        List<FloatMenuOption>? __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || RemotePromptBridge.IsCapturingHostPrompt ||
            caravan == null || caravan.ID < 0 || __result == null || __result.Count == 0)
        {
            return;
        }

        int fallbackWoId = -1;
        var allWo = Find.WorldObjects?.AllWorldObjects;
        if (tile.Valid && allWo != null)
        {
            for (int i = 0; i < allWo.Count; i++)
            {
                var wo = allWo[i];
                if (wo != null && wo.Tile == tile && !ReferenceEquals(wo, caravan) && wo.ID >= 0)
                {
                    fallbackWoId = wo.ID;
                    break;
                }
            }
        }

        TagWorldFloatMenuOptions(caravan, tile, fallbackWoId, __result, float.NaN, float.NaN);
    }

    internal static void TagWorldFloatMenuOptionsForTest(
        Caravan caravan,
        PlanetTile tile,
        int fallbackWorldObjectId,
        List<FloatMenuOption> options) =>
        TagWorldFloatMenuOptions(caravan, tile, fallbackWorldObjectId, options, float.NaN, float.NaN);

    private static void TagWorldFloatMenuOptions(
        Caravan caravan,
        PlanetTile fallbackTile,
        int fallbackWorldObjectId,
        List<FloatMenuOption> options,
        float clickX,
        float clickZ)
    {
        int[] caravanIds = new[] { caravan.ID };
        for (int i = 0; i < options.Count; i++)
        {
            var opt = options[i];
            if (opt == null) continue;

            var targetWo = opt.revalidateWorldClickTarget;
            int targetWoId = targetWo is { ID: >= 0 } ? targetWo.ID : fallbackWorldObjectId;
            PlanetTile effectiveTile = targetWo != null && targetWo.Tile.Valid ? targetWo.Tile : fallbackTile;
            int tileId = effectiveTile.Valid ? effectiveTile.tileId : -1;
            int layerId = 0;
            if (effectiveTile.Valid && Current.Game?.World?.grid != null)
            {
                try { layerId = effectiveTile.Layer?.LayerID ?? 0; }
                catch { layerId = 0; }
            }

            FloatMenuOrigins.Remove(opt);
            FloatMenuOrigins.Add(opt, new FloatMenuOrigin
            {
                MapId = -1,
                CellX = tileId,
                CellZ = layerId,
                PawnIds = caravanIds,
                OptionIndex = i,
                OptionKey = IntentIdentity.OptionKey(opt),
                TargetThingId = targetWoId,
                ClickX = clickX,
                ClickZ = clickZ,
                CanonicalLabel = opt.Label ?? string.Empty
            });
        }
    }

    private static readonly Dictionary<Type, FieldInfo[]> WrappedOptionInspectFieldsCache = new();
    private static readonly object WrappedOptionFieldsLock = new();

    private static FieldInfo[] GetWrappedOptionInspectFields(Type type)
    {
        lock (WrappedOptionFieldsLock)
        {
            if (WrappedOptionInspectFieldsCache.TryGetValue(type, out var cached))
                return cached;
        }

        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var list = new List<FieldInfo>(4);
        for (Type? cur = type; cur != null && cur != typeof(FloatMenuOption) && cur != typeof(object); cur = cur.BaseType)
        {
            var fields = cur.GetFields(Flags);
            for (int i = 0; i < fields.Length; i++)
            {
                var ft = fields[i].FieldType;
                if (ft.IsPrimitive || ft.IsEnum || ft == typeof(string) || typeof(Delegate).IsAssignableFrom(ft))
                    continue;
                list.Add(fields[i]);
            }
        }

        var arr = list.Count == 0 ? Array.Empty<FieldInfo>() : list.ToArray();
        lock (WrappedOptionFieldsLock)
        {
            WrappedOptionInspectFieldsCache[type] = arr;
        }
        return arr;
    }

    /// <summary>
    /// Unwraps third-party map right-click <see cref="FloatMenuOption"/> wrappers (such as Achtung's
    /// <c>MultiActions.GetOption</c> / <c>ForcedMultiFloatMenuOption</c>) whose instance or closure fields
    /// hold inner <see cref="FloatMenuOption"/>s previously produced by <see cref="FloatMenuMakerMap.GetOptions"/>.
    /// Preserves the inner canonical option label (without multi-colonist count suffixes) and merges all
    /// participating <see cref="Pawn"/> IDs so <see cref="PacketType.FloatMenuInvoke"/> relays pickup, slider,
    /// sidearm, and prioritized work commands authoritatively to Host with zero hard mod dependencies.
    /// </summary>
    private static bool TryResolveWrappedFloatMenuOrigin(FloatMenuOption? wrapperOpt, out FloatMenuOrigin origin)
    {
        origin = null!;
        if (wrapperOpt == null)
            return false;

        List<(FloatMenuOption InnerOpt, FloatMenuOrigin InnerOrigin)>? matches = null;
        HashSet<object>? visited = null;

        void HarvestFromObject(object? holder, int depth)
        {
            if (holder == null || depth > 4)
                return;
            if (holder is FloatMenuOption candidateOpt)
            {
                if (!ReferenceEquals(candidateOpt, wrapperOpt) &&
                    FloatMenuOrigins.TryGetValue(candidateOpt, out var foundOrigin))
                {
                    (matches ??= new List<(FloatMenuOption, FloatMenuOrigin)>(4)).Add((candidateOpt, foundOrigin));
                }
                return;
            }
            if (holder is string or ValueType or Thing or Def or Map or WorldObject)
                return;

            visited ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
            if (!visited.Add(holder))
                return;

            if (holder is System.Collections.IEnumerable seq)
            {
                int count = 0;
                foreach (var elem in seq)
                {
                    if (++count > 64) break;
                    HarvestFromObject(elem, depth);
                }
                return;
            }

            var type = holder.GetType();
            if (!ThingScribeSerializer.IsNonCoreModType(type) && !type.IsDefined(typeof(CompilerGeneratedAttribute), false))
                return;

            var fields = GetWrappedOptionInspectFields(type);
            for (int i = 0; i < fields.Length; i++)
            {
                object? val;
                try { val = fields[i].GetValue(holder); }
                catch { continue; }
                HarvestFromObject(val, depth + 1);
            }
        }

        if (wrapperOpt.GetType() != typeof(FloatMenuOption))
        {
            var optFields = GetWrappedOptionInspectFields(wrapperOpt.GetType());
            for (int i = 0; i < optFields.Length; i++)
            {
                object? val;
                try { val = optFields[i].GetValue(wrapperOpt); }
                catch { continue; }
                HarvestFromObject(val, 0);
            }
        }
        if (wrapperOpt.action?.Target is { } target)
        {
            HarvestFromObject(target, 0);
        }

        if (matches == null || matches.Count == 0)
            return false;

        var primary = matches[0];
        int[] mergedPawnIds;
        if (matches.Count == 1)
        {
            mergedPawnIds = primary.InnerOrigin.PawnIds;
        }
        else
        {
            var list = new List<int>(Math.Min(matches.Count * 2, UniversalIntentProtocol.MaxSelectedIds));
            for (int i = 0; i < matches.Count; i++)
            {
                var pids = matches[i].InnerOrigin.PawnIds;
                for (int p = 0; p < pids.Length && list.Count < UniversalIntentProtocol.MaxSelectedIds; p++)
                {
                    if (!list.Contains(pids[p]))
                        list.Add(pids[p]);
                }
            }
            mergedPawnIds = list.Count > 0 ? list.ToArray() : primary.InnerOrigin.PawnIds;
        }

        string canonicalLabel = !string.IsNullOrEmpty(primary.InnerOrigin.CanonicalLabel)
            ? primary.InnerOrigin.CanonicalLabel
            : (primary.InnerOpt.Label ?? wrapperOpt.Label ?? string.Empty);

        origin = new FloatMenuOrigin
        {
            MapId = primary.InnerOrigin.MapId,
            CellX = primary.InnerOrigin.CellX,
            CellZ = primary.InnerOrigin.CellZ,
            PawnIds = mergedPawnIds,
            OptionIndex = primary.InnerOrigin.OptionIndex,
            OptionKey = primary.InnerOrigin.OptionKey,
            TargetThingId = primary.InnerOrigin.TargetThingId,
            ClickX = primary.InnerOrigin.ClickX,
            ClickZ = primary.InnerOrigin.ClickZ,
            CanonicalLabel = canonicalLabel
        };
        return true;
    }

    internal static int PropagateWrappedFloatMenuOrigins(FloatMenu? menu)
    {
        if (menu == null || menu is RemotePromptBridge.ClientRemoteFloatMenu)
            return 0;
        var options = DropdownOptionCapture.Options(menu);
        if (options == null || options.Count == 0)
            return 0;

        int propagated = 0;
        for (int i = 0; i < options.Count; i++)
        {
            var opt = options[i];
            if (opt == null || FloatMenuOrigins.TryGetValue(opt, out _) || RightClickGizmoOrigins.TryGetValue(opt, out _))
                continue;
            if (TryResolveWrappedFloatMenuOrigin(opt, out var resolved))
            {
                FloatMenuOrigins.Add(opt, resolved);
                propagated++;
            }
        }
        return propagated;
    }

    internal static void TagMapFloatMenuOptionForTest(
        FloatMenuOption option,
        int mapId,
        int cellX,
        int cellZ,
        int[] pawnIds,
        int optionIndex = 0,
        int targetThingId = -1,
        float clickX = float.NaN,
        float clickZ = float.NaN)
    {
        FloatMenuOrigins.Remove(option);
        FloatMenuOrigins.Add(option, new FloatMenuOrigin
        {
            MapId = mapId,
            CellX = cellX,
            CellZ = cellZ,
            PawnIds = pawnIds,
            OptionIndex = optionIndex,
            OptionKey = IntentIdentity.OptionKey(option),
            TargetThingId = targetThingId,
            ClickX = clickX,
            ClickZ = clickZ,
            CanonicalLabel = option.Label ?? string.Empty
        });
    }

    internal static bool TryGetTaggedMapFloatMenuOriginForTest(
        FloatMenuOption option,
        out int mapId,
        out int[] pawnIds,
        out string canonicalLabel,
        out long optionKey)
    {
        if (!FloatMenuOrigins.TryGetValue(option, out var found) &&
            TryResolveWrappedFloatMenuOrigin(option, out found))
        {
            FloatMenuOrigins.Add(option, found);
        }
        if (found != null)
        {
            mapId = found.MapId;
            pawnIds = found.PawnIds;
            canonicalLabel = found.CanonicalLabel;
            optionKey = found.OptionKey;
            return true;
        }
        mapId = -1;
        pawnIds = Array.Empty<int>();
        canonicalLabel = string.Empty;
        optionKey = 0L;
        return false;
    }

    internal static bool TryGetTaggedWorldFloatMenuOriginForTest(
        FloatMenuOption option,
        out int mapId,
        out int caravanId,
        out int targetWorldObjectId,
        out int tileId,
        out int layerId,
        out string canonicalLabel)
    {
        if (FloatMenuOrigins.TryGetValue(option, out var found))
        {
            mapId = found.MapId;
            caravanId = found.PawnIds is { Length: > 0 } ? found.PawnIds[0] : -1;
            targetWorldObjectId = found.TargetThingId;
            tileId = found.CellX;
            layerId = found.CellZ;
            canonicalLabel = found.CanonicalLabel;
            return true;
        }
        mapId = 0;
        caravanId = -1;
        targetWorldObjectId = -1;
        tileId = -1;
        layerId = 0;
        canonicalLabel = string.Empty;
        return false;
    }

    private static void WindowStack_Add_WrappedFloatMenu_Postfix(Window __0)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote || __0 is not FloatMenu menu)
            return;
        PropagateWrappedFloatMenuOrigins(menu);
    }

    private static bool WindowStack_Add_Prefix(Window __0)
    {
        if (RemotePromptBridge.IsCapturingHostPrompt && __0 != null)
            return !RemotePromptBridge.TryInterceptWindowAdd(__0);
        return true;
    }

    private static bool WorldTargeter_BeginTargeting_Prefix(
        Func<GlobalTargetInfo, bool> __0,
        bool __1,
        bool __3,
        Func<GlobalTargetInfo, bool>? __6,
        PlanetTile? __7,
        bool __8)
    {
        if (RemotePromptBridge.IsCapturingHostPrompt && __0 != null)
            return !RemotePromptBridge.TryInterceptWorldTargeter(__0, __1, __3, __6, __7, __8);
        return true;
    }

    private static void Gizmo_RightClickFloatMenuOptions_Postfix(Gizmo __instance, ref IEnumerable<FloatMenuOption> __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || RemotePromptBridge.IsCapturingHostPrompt) return;
        if (__instance is not Command cmd || cmd is Designator || __result == null) return;
        if (__result is ICollection<FloatMenuOption> { Count: 0 }) return;
        if (ShouldAllowLocalOnlyGizmo(cmd)) return;

        int targetMapId;
        int[] selectedIds;
        int selectedZoneId = -1;
        if (WorldRendererUtility.WorldSelected)
        {
            if (IsLocalWorldGizmo(cmd)) return;
            selectedIds = CaptureSelectedWorldObjectIds();
            if (selectedIds.Length == 0 || !SelectedWorldObjectsContainCommand(cmd)) return;
            targetMapId = -1;
        }
        else
        {
            var map = Find.CurrentMap;
            if (map == null) return;
            ResolveEffectiveMapCommandSelection(map, cmd, out selectedIds, out selectedZoneId);
            if (selectedIds.Length == 0 && selectedZoneId < 0) return;
            targetMapId = map.uniqueID;
        }

        string typeName = cmd.GetType().FullName ?? cmd.GetType().Name;
        string label = cmd.Label ?? cmd.defaultLabel ?? string.Empty;

        var tagged = new List<FloatMenuOption>();
        int idx = 0;
        foreach (var opt in __result)
        {
            if (opt == null) continue;
            RightClickGizmoOrigins.Remove(opt);
            RightClickGizmoOrigins.Add(opt, new RightClickGizmoOrigin
            {
                MapId = targetMapId,
                SelectedThingIds = selectedIds,
                SelectedZoneId = selectedZoneId,
                GizmoTypeName = typeName,
                GizmoLabel = label,
                GizmoOrder = cmd.Order,
                OptionIndex = idx,
                OptionKey = IntentIdentity.OptionKey(opt),
                CommandKey = IntentIdentity.CommandKey(cmd)
            });
            tagged.Add(opt);
            idx++;
        }

        __result = tagged;
    }

    private static object? BeginLocalDropdownCaptures(FloatMenuOption? option) =>
        DropdownOptionCapture.Begin(option);

    [HarmonyPriority(Priority.First)]
    private static bool FloatMenuOption_Chosen_Prefix(FloatMenuOption __instance, out object? __state)
    {
        __state = null;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            __state = BeginLocalDropdownCaptures(__instance);
            return true;
        }
        if (_localReplayDepth > 0)
        {
            __state = BeginLocalDropdownCaptures(__instance);
            return true;
        }
        if (__instance == null || __instance.Disabled) return false;
        if (ShouldAllowLocalOnlyFloatMenu(__instance))
        {
            __state = BeginLocalDropdownCaptures(__instance);
            return true;
        }

        if (!FloatMenuOrigins.TryGetValue(__instance, out var origin) &&
            !RightClickGizmoOrigins.TryGetValue(__instance, out _) &&
            TryResolveWrappedFloatMenuOrigin(__instance, out var wrappedOrigin))
        {
            FloatMenuOrigins.Add(__instance, wrappedOrigin);
            origin = wrappedOrigin;
        }

        if (origin != null)
        {
            if (CoopPresenceManager.IsLocalSpectator || !MirrorWorldBootstrap.IsMirrorWorldReady) return false;
            if (!MirrorInteractionGuard.TryFilterOrBlockClientFloatMenu(
                    origin.MapId, origin.PawnIds, origin.TargetThingId, origin.CellX, origin.CellZ, out int[] effectivePawnIds))
            {
                return false;
            }

            long epoch = RimCoopSession.HostEpoch;
            if (epoch <= 0) return false;

            string label = !string.IsNullOrEmpty(origin.CanonicalLabel)
                ? origin.CanonicalLabel
                : (__instance.Label ?? string.Empty);
            if (string.IsNullOrEmpty(label)) return false;

            int seq = UniversalIntentRouter.Shared.NextClientSequence();
            bool queueOrder = KeyBindingDefOf.QueueOrder?.IsDownEvent ?? false;
            var payload = new FloatMenuInvokePayload(
                epoch, origin.MapId, seq, origin.CellX, origin.CellZ, effectivePawnIds, label, origin.OptionIndex,
                origin.OptionKey, IntentIdentity.Language, origin.TargetThingId, origin.ClickX, origin.ClickZ, queueOrder);
            byte[] bytes = UniversalIntentProtocol.EncodeFloatMenu(payload);
            RimCoopSession.TrySendToHost(PacketType.FloatMenuInvoke, bytes);
            return false;
        }

        if (RightClickGizmoOrigins.TryGetValue(__instance, out var rcOrigin))
        {
            if (CoopPresenceManager.IsLocalSpectator || !MirrorWorldBootstrap.IsMirrorWorldReady) return false;
            if (!MirrorInteractionGuard.TryFilterOrBlockClientSelectionIds(
                    rcOrigin.MapId, rcOrigin.SelectedThingIds, allowSplit: false, out int[] effectiveRcIds))
            {
                return false;
            }

            long epoch = RimCoopSession.HostEpoch;
            if (epoch <= 0) return false;

            string optionLabel = __instance.Label ?? string.Empty;
            if (string.IsNullOrEmpty(optionLabel)) return false;

            int seq = UniversalIntentRouter.Shared.NextClientSequence();
            var payload = new GizmoInvokePayload(
                epoch, rcOrigin.MapId, seq, effectiveRcIds,
                rcOrigin.GizmoTypeName, rcOrigin.GizmoLabel, rcOrigin.GizmoOrder,
                HasTarget: false, TargetCellX: 0, TargetCellZ: 0, TargetThingId: -1,
                IsRightClick: true, RightClickOptionIndex: rcOrigin.OptionIndex, RightClickOptionLabel: optionLabel,
                SelectedZoneId: rcOrigin.SelectedZoneId, CommandKey: rcOrigin.CommandKey,
                OptionKey: rcOrigin.OptionKey, LanguageKey: IntentIdentity.Language);
            ClearInspectSuppressionFor(effectiveRcIds);
            byte[] bytes = UniversalIntentProtocol.EncodeGizmo(payload);
            RimCoopSession.TrySendToHost(PacketType.GizmoInvoke, bytes);
            return false;
        }

        // Non-map FloatMenu (e.g., pure UI/ITab/Gizmo dropdown or client-replayed RemotePrompt): allow locally & capture diffs.
        __state = BeginLocalDropdownCaptures(__instance);
        return true;
    }

    private static void FloatMenuOption_Chosen_Postfix(object? __state) =>
        DropdownOptionCapture.End(__state);

    [HarmonyPriority(Priority.First)]
    private static bool Command_ProcessInput_Prefix(Command __instance, Event? __0, out object? __state)
    {
        __state = null;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (_localReplayDepth > 0) return true;
        if (__instance is Designator) return true;
        if (__instance == null) return false;
        if (Current.Game == null) return false;

        try
        {
            if (__instance is MirrorInteractionGuard.ReadOnlyCommandProxy readOnlyProxy)
            {
                MirrorInteractionGuard.NotifyBlockedOnce(readOnlyProxy.disabledReason);
                return false;
            }
            if (HostInteractionBus.HandleTargetCommand(__instance)) return false;
            if (ShouldAllowLocalOnlyGizmo(__instance))
                return true;

            // World Map / Caravan / Settlement / Tile gizmos (#7 item 24): branch BEFORE map-only
            // IsStatefulModCommand so WorldObject/Tile gizmos resolve Find.WorldSelector (MapId = -1)
            // instead of leaking to Find.CurrentMap Thing selections.
            if (WorldRendererUtility.WorldSelected)
            {
                if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;
                if (IsLocalWorldGizmo(__instance))
                    return true;
                if (!TryReadMirrorCommandMetadata(__instance, out string worldTypeName, out string worldLabel, out float worldOrder, out bool worldDisabled) || worldDisabled)
                    return false;
                if (!Agent.AgentGameplayActions.IsDirectlyInvokableCommand(__instance)) return false;

                bool worldRightClick = __0?.button == 1;
                int[] worldIds = CaptureSelectedWorldObjectIds();
                bool hasTargetTile = false;
                int targetTileId = 0;
                int targetLayerId = 0;

                if (worldIds.Length > 0)
                {
                    if (!SelectedWorldObjectsContainCommand(__instance))
                        return true;
                }
                else if (Find.WorldSelector?.SelectedTile is { Valid: true } selectedTile &&
                         SelectedWorldTileContainsCommand(selectedTile, __instance))
                {
                    hasTargetTile = true;
                    targetTileId = selectedTile.tileId;
                    if (Current.Game?.World?.grid != null)
                    {
                        try { targetLayerId = selectedTile.Layer?.LayerID ?? 0; }
                        catch { targetLayerId = 0; }
                    }
                }
                else
                {
                    return true;
                }

                if (CoopPresenceManager.IsLocalSpectator) return false;
                if (worldIds.Length > 0 &&
                    !MirrorInteractionGuard.TryFilterOrBlockClientCommand(__instance, null, worldIds, out worldIds))
                {
                    return false;
                }
                long worldEpoch = RimCoopSession.HostEpoch;
                if (worldEpoch <= 0) return false;

                int worldFrame = RealTime.frameCount;
                string worldDedupKey = hasTargetTile
                    ? $"WT|{worldTypeName}|{worldLabel}|{worldOrder}|{(worldRightClick ? 1 : 0)}|{targetTileId}:{targetLayerId}"
                    : $"W|{worldTypeName}|{worldLabel}|{worldOrder}|{(worldRightClick ? 1 : 0)}|{string.Join(",", worldIds)}";
                if (worldFrame == _lastGizmoFrame && string.Equals(worldDedupKey, _lastGizmoKey, StringComparison.Ordinal))
                    return false;
                _lastGizmoFrame = worldFrame;
                _lastGizmoKey = worldDedupKey;

                int worldSeq = UniversalIntentRouter.Shared.NextClientSequence();
                var worldPayload = new GizmoInvokePayload(
                    worldEpoch, -1, worldSeq, worldIds, worldTypeName, worldLabel, worldOrder,
                    HasTarget: hasTargetTile, TargetCellX: targetTileId, TargetCellZ: targetLayerId, TargetThingId: -1,
                    IsRightClick: worldRightClick, RightClickOptionIndex: -1, RightClickOptionLabel: string.Empty,
                    SelectedZoneId: -1, CommandKey: IntentIdentity.CommandKey(__instance), LanguageKey: IntentIdentity.Language);
                RimCoopSession.TrySendToHost(PacketType.GizmoInvoke, UniversalIntentProtocol.EncodeGizmo(worldPayload));
                return false;
            }

            if (UniversalGizmoInteractionObserver.IsStatefulModCommand(__instance))
            {
                if (CoopPresenceManager.IsLocalSpectator) return false;
                if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;
                if (!MirrorInteractionGuard.TryFilterOrBlockClientCommand(__instance, Find.CurrentMap, CaptureSelectedThingIds(), out _))
                    return false;
                __state = UniversalGizmoInteractionObserver.BeginDirectCommandObservation(__instance);
                return true;
            }
            if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;
            if (!TryReadMirrorCommandMetadata(__instance, out string typeName, out string label, out float order, out bool disabled) || disabled)
                return false;
            if (!Agent.AgentGameplayActions.IsDirectlyInvokableCommand(__instance)) return false;

            bool isDirectRightClick = __0?.button == 1;

            var map = Find.CurrentMap;
            if (map == null) return false;

            ResolveEffectiveMapCommandSelection(map, __instance, out int[] selectedIds, out int selectedZoneId);
            if (selectedIds.Length == 0 && selectedZoneId < 0) return true;
            if (selectedIds.Length > 0 &&
                !MirrorInteractionGuard.TryFilterOrBlockClientCommand(__instance, map, selectedIds, out selectedIds))
            {
                return false;
            }

            // All Command_Ability inputs (local 1-step, 2-step DestinationSelector like Skip, self-cast,
            // and world-map targeting like Farskip), Command_Ritual setup dialogs (Ideology rituals and
            // Odyssey Precept_GravshipLaunch / Dialog_BeginGravshipLaunch), and BuildCopyCommandUtility
            // local designator selectors run directly on the Mirror Client.
            if (IsDirectLocalClientCommand(__instance))
                return true;
            if (!isDirectRightClick && __instance is Command_VerbTarget { verb.Targetable: true } or Command_Target)
            {
                _pendingTargetedGizmo = new PendingTargetedGizmo
                {
                    MapId = map.uniqueID,
                    SelectedThingIds = selectedIds,
                    SelectedZoneId = selectedZoneId,
                    GizmoTypeName = typeName,
                    GizmoLabel = label,
                    GizmoOrder = order,
                    CommandKey = IntentIdentity.CommandKey(__instance)
                };
                return true;
            }

            if (CoopPresenceManager.IsLocalSpectator) return false;
            long epoch = RimCoopSession.HostEpoch;
            if (epoch <= 0) return false;

            // GizmoGridDrawer invokes ProcessInput once per grouped gizmo on multi-select in the same frame.
            // Deduplicate per frame so the host receives a single GizmoInvoke for the full selection.
            int frame = RealTime.frameCount;
            string dedupKey = $"{typeName}|{label}|{order}|{(isDirectRightClick ? 1 : 0)}|{selectedZoneId}|{string.Join(",", selectedIds)}";
            if (frame == _lastGizmoFrame && string.Equals(dedupKey, _lastGizmoKey, StringComparison.Ordinal))
                return false;
            _lastGizmoFrame = frame;
            _lastGizmoKey = dedupKey;

            int seq = UniversalIntentRouter.Shared.NextClientSequence();
            var payload = new GizmoInvokePayload(
                epoch, map.uniqueID, seq, selectedIds, typeName, label, order,
                HasTarget: false, TargetCellX: 0, TargetCellZ: 0, TargetThingId: -1,
                IsRightClick: isDirectRightClick, RightClickOptionIndex: -1, RightClickOptionLabel: string.Empty,
                SelectedZoneId: selectedZoneId, CommandKey: IntentIdentity.CommandKey(__instance), LanguageKey: IntentIdentity.Language);
            ClearInspectSuppressionFor(selectedIds);
            byte[] bytes = UniversalIntentProtocol.EncodeGizmo(payload);
            RimCoopSession.TrySendToHost(PacketType.GizmoInvoke, bytes);
            if (!isDirectRightClick && IsNonCoreCopySettingsCommand(__instance))
                return true;
            return false;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(
                SyncFaultCategory.AuthoritativeExecution,
                "UniversalIntentPatches.Command_ProcessInput_Prefix",
                ex);
            return false;
        }
    }

    private static bool TryReadMirrorCommandMetadata(
        Command command,
        out string typeName,
        out string label,
        out float order,
        out bool disabled)
    {
        typeName = command.GetType().FullName ?? command.GetType().Name;
        label = string.Empty;
        order = 0f;
        disabled = true;
        try
        {
            disabled = command.Disabled;
            label = command.Label ?? command.defaultLabel ?? string.Empty;
            order = command.Order;
            return true;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(
                SyncFaultCategory.AuthoritativeExecution,
                $"UniversalIntentPatches.ReadCommandMetadata:{typeName}",
                ex);
            return false;
        }
    }

    private static void ResolveEffectiveMapCommandSelection(
        Map map,
        Command cmd,
        out int[] selectedIds,
        out int selectedZoneId)
    {
        selectedIds = CaptureSelectedThingIds();
        selectedZoneId = selectedIds.Length == 0 ? CaptureSelectedZoneId() : -1;

        if (PeerPossessionRegistry.Shared.GetLocallyPossessedPawnId() is not { } possessedId || possessedId < 0)
            return;
        if (selectedIds.Length > 0 && Array.IndexOf(selectedIds, possessedId) >= 0)
            return;
        if (selectedIds.Length > 0 && SelectedMapThingsContainCommand(map, selectedIds, cmd))
            return;

        if (PeerPossessionRegistry.Shared.TryResolveFloatingHudGizmoOwner(map, cmd, out int hudOwnerId))
        {
            selectedIds = [hudOwnerId];
            selectedZoneId = -1;
        }
    }

    private static bool SelectedMapThingsContainCommand(Map map, int[] selectedIds, Command cmd)
    {
        string typeName = cmd.GetType().FullName ?? cmd.GetType().Name;
        string label = cmd.Label ?? cmd.defaultLabel ?? string.Empty;
        long key = IntentIdentity.CommandKey(cmd);

        for (int i = 0; i < selectedIds.Length; i++)
        {
            if (EntityLookup.FindThingOnMap(map, selectedIds[i]) is not { Spawned: true } t)
                continue;
            foreach (var g in t.GetGizmos())
            {
                if (g is not Command c) continue;
                if (ReferenceEquals(c, cmd))
                    return true;
                if (key != 0L && IntentIdentity.CommandKey(c) == key)
                    return true;
                string cType = c.GetType().FullName ?? c.GetType().Name;
                string cLabel = c.Label ?? c.defaultLabel ?? string.Empty;
                if (string.Equals(cType, typeName, StringComparison.Ordinal) &&
                    string.Equals(cLabel, label, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static Exception? Command_ProcessInput_Finalizer(object? __state, Exception? __exception)
    {
        if (__state != null)
            UniversalGizmoInteractionObserver.EndDirectCommandObservation(__state);
        return __exception;
    }

    private static void ClearInspectSuppressionFor(int[] thingIds)
    {
        for (int i = 0; i < thingIds.Length; i++)
            MirrorSyncRuntime.ClientApplier.ClearInspectSuppression(thingIds[i]);
    }

    private static IEnumerable<CodeInstruction> Targeter_InterceptConfirmation(IEnumerable<CodeInstruction> instructions)
    {
        var runVerb = AccessTools.Method(typeof(UniversalIntentPatches), nameof(ConfirmVerbTarget));
        var runAction = AccessTools.Method(typeof(UniversalIntentPatches), nameof(ConfirmActionTarget));
        var code = instructions.ToList();
        if (!code.Any(instruction => instruction.Calls(OrderVerbForceTarget)) ||
            !code.Any(instruction => instruction.Calls(InvokeTargetAction)))
        {
            throw new InvalidOperationException("RimWorld target confirmation call sites changed.");
        }
        foreach (var instruction in code)
        {
            if (instruction.Calls(OrderVerbForceTarget))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = runVerb;
            }
            else if (instruction.Calls(InvokeTargetAction))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = runAction;
            }
        }
        return code;
    }

    private static void ConfirmVerbTarget(Targeter targeter)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            RunOrderVerbForceTarget(targeter);
        else if (_pendingTargetedGizmo != null)
            SendGizmoTarget(TargetUnderMouse(targeter, true));
        else
            RunOrderVerbForceTarget(targeter);
    }

    private static void ConfirmActionTarget(Action<LocalTargetInfo> action, LocalTargetInfo target)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            action(target);
        else if (_pendingTargetedGizmo != null)
            SendGizmoTarget(target);
        else
            action(target);
    }

    internal static void ClearMirrorSelection()
    {
        _pendingTargetedGizmo = null;
        _lastGizmoFrame = -1;
        _lastGizmoKey = string.Empty;
        PendingDirectDesignations.Clear();
    }

    private static void Targeter_ClearPendingConfirmation()
    {
        if (MirrorWorldBootstrap.IsCurrentGameMirror) _pendingTargetedGizmo = null;
    }

    internal static bool HasPendingTargetedGizmo =>
        MirrorWorldBootstrap.IsCurrentGameMirror && _pendingTargetedGizmo != null;

    internal static bool TryConfirmPendingTargetedGizmoFromAgent(LocalTargetInfo target)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || _pendingTargetedGizmo == null)
            return false;
        SendGizmoTarget(target);
        return true;
    }

    private static void SendGizmoTarget(LocalTargetInfo target)
    {
        var pending = _pendingTargetedGizmo;
        _pendingTargetedGizmo = null;
        if (pending == null || !target.IsValid || !MirrorWorldBootstrap.IsMirrorWorldReady) return;

        long epoch = RimCoopSession.HostEpoch;
        if (epoch <= 0 || Find.CurrentMap?.uniqueID != pending.MapId) return;
        int targetThingId = target.Thing?.thingIDNumber ?? -1;
        if (!MirrorInteractionGuard.ShouldAllowClientMapTargetConfirmation(pending.MapId, target.Cell.x, target.Cell.z, targetThingId))
            return;
        if (!MirrorInteractionGuard.TryFilterOrBlockClientSelectionIds(pending.MapId, pending.SelectedThingIds, allowSplit: true, out int[] effectiveSelectedIds))
            return;

        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        var payload = new GizmoInvokePayload(
            epoch, pending.MapId, seq, effectiveSelectedIds,
            pending.GizmoTypeName, pending.GizmoLabel, pending.GizmoOrder,
            HasTarget: true, TargetCellX: target.Cell.x, TargetCellZ: target.Cell.z, TargetThingId: targetThingId,
            SelectedZoneId: pending.SelectedZoneId, CommandKey: pending.CommandKey, LanguageKey: IntentIdentity.Language);
        byte[] bytes = UniversalIntentProtocol.EncodeGizmo(payload);
        RimCoopSession.TrySendToHost(PacketType.GizmoInvoke, bytes);
    }

    private static void Build_PlacingDef_Postfix(Designator_Build __instance, ref BuildableDef? __result)
    {
        if (__result == null && ReferenceEquals(__instance, _forwardedBuild.Owner))
            __result = _forwardedBuild.Def;
    }

    private static DesignatorStateSnapshot CaptureDesignatorState(Designator? designator)
    {
        if (designator == null) return default;
        bool isPlace = false;
        Rot4 placingRot = default;
        if (designator is Designator_Place place)
        {
            isPlace = true;
            if (DesignatorPlaceRotField?.GetValue(place) is Rot4 rot)
                placingRot = rot;
        }

        bool isBuild = false;
        BuildableDef? entDef = null;
        ThingDef? stuffDef = null;
        ThingDef? resetStuff = null;
        bool writeStuff = false;
        Precept_Building? sourcePrecept = null;
        ThingStyleDef? styleDef = null;
        bool styleOverridden = false;
        ColorInt? glowerColorOverride = null;
        if (designator is Designator_Build build)
        {
            isBuild = true;
            entDef = DesignatorBuildEntDefField?.GetValue(build) as BuildableDef;
            stuffDef = DesignatorBuildStuffDefField?.GetValue(build) as ThingDef;
            resetStuff = DesignatorBuildResetStuffField?.GetValue(build) as ThingDef;
            writeStuff = DesignatorBuildWriteStuffField?.GetValue(build) is true;
            sourcePrecept = build.sourcePrecept;
            styleDef = build.styleDef;
            styleOverridden = build.styleOverridden;
            glowerColorOverride = build.glowerColorOverride;
        }

        if (!isPlace && !isBuild) return default;
        var previous = _forwardedBuild;
        if (designator is Designator_Build owner)
            _forwardedBuild = (owner, entDef);
        return new DesignatorStateSnapshot
        {
            PreviousBuild = previous,
            Saved = true,
            IsBuild = isBuild,
            EntDef = entDef,
            StuffDef = stuffDef,
            ResetStuff = resetStuff,
            WriteStuff = writeStuff,
            SourcePrecept = sourcePrecept,
            StyleDef = styleDef,
            StyleOverridden = styleOverridden,
            GlowerColorOverride = glowerColorOverride,
            IsPlace = isPlace,
            PlacingRot = placingRot
        };
    }

    private static void RestoreDesignatorState(Designator? designator, in DesignatorStateSnapshot state)
    {
        if (!state.Saved || designator == null) return;
        if (state.IsPlace && designator is Designator_Place place && DesignatorPlaceRotField != null)
            DesignatorPlaceRotField.SetValue(place, state.PlacingRot);

        if (state.IsBuild && designator is Designator_Build build)
        {
            DesignatorBuildEntDefField?.SetValue(build, state.EntDef);
            DesignatorBuildStuffDefField?.SetValue(build, state.StuffDef);
            DesignatorBuildResetStuffField?.SetValue(build, state.ResetStuff);
            DesignatorBuildWriteStuffField?.SetValue(build, state.WriteStuff);
            build.sourcePrecept = state.SourcePrecept;
            build.styleDef = state.StyleDef;
            build.styleOverridden = state.StyleOverridden;
            build.glowerColorOverride = state.GlowerColorOverride;
        }
    }

    [HarmonyPriority(Priority.Last)]
    private static void Designator_RestoreState_Postfix(Designator __instance, bool __runOriginal, DesignatorStateSnapshot __state)
    {
        if (__state.IsBuild) _forwardedBuild = __state.PreviousBuild;
        if (__runOriginal || !__state.Saved || __instance == null) return;
        RestoreDesignatorState(__instance, __state);
    }

    [HarmonyPriority(Priority.First)]
    private static bool Designator_DesignateSingleCell_Prefix(Designator __instance, IntVec3 __0, out DesignatorStateSnapshot __state)
    {
        __state = default;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (_blueprintExpandDepth > 0 || _colorRelayCaptureDepth > 0) return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady)
        {
            __state = CaptureDesignatorState(__instance);
            return false;
        }
        if (__instance == null)
        {
            return false;
        }
        if (__instance is Designator_MoveGravship)
            return true;
        if (IsClientLocalReadOnlyDesignator(__instance))
            return true;

        __state = CaptureDesignatorState(__instance);
        if (CoopPresenceManager.IsLocalSpectator)
            return false;
        var map = __instance.Map ?? Find.CurrentMap;
        if (map == null || !__0.InBounds(map)) return false;
        if (!MirrorInteractionGuard.ShouldAllowClientDesignator(__instance, map, null, new[] { __0 }))
            return false;

        long epoch = RimCoopSession.HostEpoch;
        if (epoch > 0)
        {
            if (IsExpandableBlueprintDesignator(__instance))
            {
                if (TryExpandAndSendBlueprintDesignator(map, epoch, () => __instance.DesignateSingleCell(__0), __instance))
                    return false;
                if (__instance is Designator_Plan_Copy or Designator_Plan_CopySelectionPaste ||
                    UsesClientOnlyMousePositionInDesignate(__instance.GetType()))
                    return false;
            }
            if (IsClientColorRelayDesignator(__instance))
            {
                RunClientColorRelayCapture(() => __instance.DesignateSingleCell(__0));
                return false;
            }
            if (HasUnimplementedCellDesignation(__instance.GetType()))
            {
                return false;
            }
            if (UsesClientOnlyMousePositionInSingleCell(__instance.GetType()))
            {
                Log.WarningOnce(
                    $"[RimCoop.Commands] Suppressed client-only mouse/selection designator '{__instance.GetType().FullName}' to prevent Host InvalidOperationException.",
                    unchecked(7841401 ^ (__instance.GetType().FullName?.GetHashCode() ?? 0)));
                return false;
            }
            bool sent = SendDesignator(__instance, map.uniqueID, epoch, targetThingId: -1, new[] { new GridCell(__0.x, __0.z) });
            // PLAY-48: Vanilla Designator_Install.DesignateSingleCell calls Find.DesignatorManager.Deselect()
            // after placing the one-shot install/reinstall blueprint; mirror that local cursor cleanup on Client
            // only when the packet was accepted and the clicked cell passes CanDesignateCell.
            if (sent && __instance is Designator_Install && __instance.CanDesignateCell(__0).Accepted)
            {
                Find.DesignatorManager?.Deselect();
            }
        }
        return false;
    }

    [HarmonyPriority(Priority.First)]
    private static bool Designator_DesignateMultiCell_Prefix(Designator __instance, IEnumerable<IntVec3> __0, out DesignatorStateSnapshot __state)
    {
        __state = default;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (_blueprintExpandDepth > 0 || _colorRelayCaptureDepth > 0) return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || __instance == null || __0 == null)
        {
            __state = CaptureDesignatorState(__instance);
            return false;
        }

        if (__instance is Designator_MoveGravship)
            return true;
        if (IsClientLocalReadOnlyDesignator(__instance))
            return true;

        __state = CaptureDesignatorState(__instance);
        if (CoopPresenceManager.IsLocalSpectator)
            return false;
        var map = __instance.Map ?? Find.CurrentMap;
        long epoch = RimCoopSession.HostEpoch;
        if (map == null || epoch <= 0) return false;

        var rawCells = new List<IntVec3>();
        var cellList = new List<GridCell>();
        foreach (var c in __0)
        {
            if (!c.InBounds(map)) continue;
            if (cellList.Count >= UniversalIntentProtocol.MaxDesignatorCells)
            {
                Messages.Message("RimCoop_SelectionTooLarge".Translate(), MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            rawCells.Add(c);
            cellList.Add(new GridCell(c.x, c.z));
        }
        if (cellList.Count == 0) return false;
        if (!MirrorInteractionGuard.ShouldAllowClientDesignator(__instance, map, null, rawCells))
            return false;

        if (IsExpandableBlueprintDesignator(__instance))
        {
            if (TryExpandAndSendBlueprintDesignator(map, epoch, () => __instance.DesignateMultiCell(rawCells), __instance))
                return false;

            // M3: Drag-primed shape/plan designators (e.g. BaseShapePlanDesignator) read UI.MouseMapPosition
            // in DesignateMultiCell and require hover-primed shape buffers that are empty on non-drag/programmatic
            // multi-cell calls, while their DesignateSingleCell places plans directly without mouse queries.
            bool isMouseDependentMulti = UsesClientOnlyMousePositionInDesignate(__instance.GetType());
            if (isMouseDependentMulti &&
                !UsesClientOnlyMousePositionInSingleCell(__instance.GetType()) &&
                HasNonCoreDesignateSingleCellOverride(__instance.GetType()) &&
                (Current.Root_Play?.uiRoot as UIRoot_Play)?.mapUI?.designatorManager?.Dragger?.Dragging != true)
            {
                TryExpandAndSendBlueprintDesignator(map, epoch, () =>
                {
                    for (int i = 0; i < rawCells.Count; i++)
                    {
                        if (__instance.CanDesignateCell(rawCells[i]).Accepted)
                            __instance.DesignateSingleCell(rawCells[i]);
                    }
                }, __instance);
                return false;
            }

            if (isMouseDependentMulti || __instance is Designator_Plan_Copy or Designator_Plan_CopySelectionPaste)
                return false;
        }
        if (IsClientColorRelayDesignator(__instance))
        {
            RunClientColorRelayCapture(() => __instance.DesignateMultiCell(rawCells));
            return false;
        }
        if (HasUnimplementedCellDesignation(__instance.GetType()))
        {
            return false;
        }
        if (UsesClientOnlyMousePositionInDesignate(__instance.GetType()))
        {
            Log.WarningOnce(
                $"[RimCoop.Commands] Suppressed client-only mouse/selection designator '{__instance.GetType().FullName}' to prevent Host InvalidOperationException.",
                unchecked(7841401 ^ (__instance.GetType().FullName?.GetHashCode() ?? 0)));
            return false;
        }

        SendDesignator(__instance, map.uniqueID, epoch, targetThingId: -1, cellList.ToArray(), isMultiCell: true);
        return false;
    }

    [HarmonyPriority(Priority.First)]
    private static bool Designator_DesignateThing_Prefix(Designator __instance, Thing __0, out DesignatorStateSnapshot __state)
    {
        __state = default;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (_blueprintExpandDepth > 0 || _colorRelayCaptureDepth > 0) return true;
        if (__instance != null && IsClientLocalReadOnlyDesignator(__instance))
            return true;
        __state = CaptureDesignatorState(__instance);
        if (CoopPresenceManager.IsLocalSpectator) return false;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;
        if (__instance == null || __0 == null) return false;

        var map = __instance.Map ?? __0.Map ?? Find.CurrentMap;
        long epoch = RimCoopSession.HostEpoch;
        if (map == null || epoch <= 0) return false;
        if (!MirrorInteractionGuard.ShouldAllowClientDesignator(__instance, map, __0, null))
            return false;

        if (IsExpandableBlueprintDesignator(__instance))
        {
            if (TryExpandAndSendBlueprintDesignator(map, epoch, () => __instance.DesignateThing(__0), __instance))
                return false;
            if (UsesClientOnlyMousePositionInDesignate(__instance.GetType()))
                return false;
        }
        if (IsClientColorRelayDesignator(__instance))
        {
            RunClientColorRelayCapture(() => __instance.DesignateThing(__0));
            return false;
        }
        if (UsesClientOnlyMousePositionInDesignate(__instance.GetType()))
        {
            Log.WarningOnce(
                $"[RimCoop.Commands] Suppressed client-only mouse/selection designator '{__instance.GetType().FullName}' to prevent Host InvalidOperationException.",
                unchecked(7841401 ^ (__instance.GetType().FullName?.GetHashCode() ?? 0)));
            return false;
        }

        SendDesignator(__instance, map.uniqueID, epoch, targetThingId: __0.thingIDNumber, Array.Empty<GridCell>());
        return false;
    }

    private static bool SendDesignator(Designator designator, int mapId, long epoch, int targetThingId, GridCell[] cells, bool isMultiCell = false)
    {
        string typeName = designator.GetType().FullName ?? designator.GetType().Name;
        string buildDef = string.Empty;
        string stuffDef = string.Empty;
        byte rot = 0;
        int selectedAreaId = -1;
        string styleDefName = string.Empty;
        bool styleOverridden = false;
        int sourcePreceptId = -1;
        bool hasGlowerColor = false;
        int glowerR = 0, glowerG = 0, glowerB = 0;

        if (designator is Designator_Place placement)
        {
            buildDef = placement.PlacingDef?.defName ?? string.Empty;
            stuffDef = placement.StuffDef?.defName ?? string.Empty;
            var placingRot = Traverse.Create(placement).Field("placingRot").GetValue<Rot4>();
            rot = placingRot.AsByte;
            if (placement is Designator_Build build)
            {
                styleDefName = build.styleDef?.defName ?? string.Empty;
                styleOverridden = build.styleOverridden;
                sourcePreceptId = build.sourcePrecept?.Id ?? -1;
                if (build.glowerColorOverride is { } gc)
                {
                    hasGlowerColor = true;
                    glowerR = gc.r;
                    glowerG = gc.g;
                    glowerB = gc.b;
                }
            }
        }
        else if (designator is Designator_AreaAllowed)
        {
            selectedAreaId = Designator_AreaAllowed.SelectedArea?.ID ?? -1;
            if (selectedAreaId < 0) return false;
        }
        else if (designator is Designator_Paint || designator is Designator_Plan_Add)
        {
            var colorDef = Traverse.Create(designator).Field("colorDef").GetValue<ColorDef>();
            stuffDef = colorDef?.defName ?? string.Empty;
        }
        else if (ThingScribeSerializer.IsNonCoreModType(designator.GetType()))
        {
            if (TryExtractCustomDesignatorArea(designator, out var customArea) &&
                customArea != null &&
                customArea.ID >= 0)
            {
                selectedAreaId = customArea.ID;
            }
            if (TryEncodeCustomDesignatorDefFields(designator, out string encodedDefFields))
            {
                stuffDef = encodedDefFields;
            }
        }

        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        int selectedZoneId = Find.Selector?.SelectedZone?.ID ?? -1;
        var payload = new DesignatorInvokePayload(
            epoch, mapId, seq, typeName, buildDef, stuffDef, rot, targetThingId, cells,
            selectedAreaId, isMultiCell, selectedZoneId, CaptureSelectedThingIds(),
            styleDefName, styleOverridden, sourcePreceptId, hasGlowerColor, glowerR, glowerG, glowerB);
        return EmitDesignatorPayload(payload);
    }

    private static bool EmitDesignatorPayload(in DesignatorInvokePayload payload)
    {
        if (TestDesignatorSendOverride != null)
        {
            TestDesignatorSendOverride(payload);
            return true;
        }
        byte[] bytes = UniversalIntentProtocol.EncodeDesignator(payload);
        bool sent = RimCoopSession.TrySendToHost(PacketType.DesignatorInvoke, bytes);
        if (!sent && LanguageDatabase.activeLanguage != null)
        {
            MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                Messages.Message("RimCoop_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false));
        }
        if (sent) Task3Session.RegisterSubmittedDesignator(payload);
        return sent;
    }

    // ==================== M3: Generic Client-Local Read-Only Designator Pass-Through ====================

    internal static bool IsClientLocalReadOnlyDesignator(Designator? designator)
    {
        if (designator == null) return false;

        if (designator is Designator_Eyedropper)
            return true;

        if (designator is DesignatorWithEyedropper && EyedropModeField?.GetValue(designator) is true)
            return true;

        // RimWorld 1.7 Plan clipboard selector only copies cells locally and selects Designator_Plan_CopySelectionPaste.
        if (designator is Designator_Plan_CopySelection)
            return true;

        for (int i = 0; i < LocalOnlyDesignatorPredicates.Count; i++)
        {
            if (LocalOnlyDesignatorPredicates[i](designator))
                return true;
        }

        var type = designator.GetType();
        if (!ThingScribeSerializer.IsNonCoreModType(type))
            return false;

        if (IsCoreMutatingDesignatorBase(type))
            return false;

        lock (ClientLocalReadOnlyDesignatorCache)
        {
            if (ClientLocalReadOnlyDesignatorCache.TryGetValue(type, out bool cached))
                return cached;
        }

        bool isReadOnly = ClassifyClientLocalReadOnlyDesignatorType(type);
        lock (ClientLocalReadOnlyDesignatorCache)
        {
            ClientLocalReadOnlyDesignatorCache[type] = isReadOnly;
        }
        return isReadOnly;
    }

    private static bool IsCoreMutatingDesignatorBase(Type? type)
    {
        for (Type? cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            if (ThingScribeSerializer.IsNonCoreModType(cur))
                continue;
            if (cur == typeof(Designator) ||
                cur == typeof(Designator_Cells) ||
                cur == typeof(DesignatorWithEyedropper) ||
                cur == typeof(Designator_Eyedropper))
            {
                return false;
            }
            // Any other core/DLC Designator base (Designator_AreaHome, Designator_AreaBuildRoof,
            // Designator_AreaNoRoof, Designator_Strip, Designator_Open, Designator_Place, Designator_Zone,
            // Designator_Mine, Designator_Plan, etc.) performs authoritative world mutations.
            return true;
        }
        return false;
    }

    private static bool ClassifyClientLocalReadOnlyDesignatorType(Type type)
    {
        var roots = new List<MethodInfo>(3);
        AddNonCoreOverride(AccessTools.Method(type, nameof(Designator.DesignateSingleCell), new[] { typeof(IntVec3) }), roots);
        AddNonCoreOverride(AccessTools.Method(type, nameof(Designator.DesignateMultiCell), new[] { typeof(IEnumerable<IntVec3>) }), roots);
        AddNonCoreOverride(AccessTools.Method(type, nameof(Designator.DesignateThing), new[] { typeof(Thing) }), roots);

        bool hasLocalUiOrSelectionCall = false;
        if (roots.Count > 0)
        {
            if (InspectDesignatorIl(
                    type,
                    roots,
                    out bool hasWorldMutation,
                    out bool hasLocalUiCall,
                    out _,
                    out _,
                    out _,
                    out _,
                    out bool hasUninspectedNonCoreSideEffect))
            {
                if (hasWorldMutation || hasUninspectedNonCoreSideEffect)
                    return false;
                hasLocalUiOrSelectionCall = hasLocalUiCall;
            }
            else
            {
                // Fail-closed: if IL cannot be inspected safely, never classify as client-local read-only.
                return false;
            }
        }

        if (hasLocalUiOrSelectionCall)
            return true;

        string name = type.FullName ?? type.Name;
        return name.IndexOf("SelectSimilar", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("Eyedropper", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("Pipette", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("ColorPicker", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("CopyPlan", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("CopyBlueprint", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("Visibility", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("Collapsible", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("CategoryToggle", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("GroupToggle", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("Measure", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("Ruler", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal static bool UsesClientOnlyMousePositionInDesignate(Type? type)
    {
        if (type == null || !ThingScribeSerializer.IsNonCoreModType(type))
            return false;

        lock (ClientMouseOnlyDesignatorCache)
        {
            if (ClientMouseOnlyDesignatorCache.TryGetValue(type, out bool cached))
                return cached;
        }

        var roots = new List<MethodInfo>(3);
        AddNonCoreOverride(AccessTools.Method(type, nameof(Designator.DesignateSingleCell), new[] { typeof(IntVec3) }), roots);
        AddNonCoreOverride(AccessTools.Method(type, nameof(Designator.DesignateMultiCell), new[] { typeof(IEnumerable<IntVec3>) }), roots);
        AddNonCoreOverride(AccessTools.Method(type, nameof(Designator.DesignateThing), new[] { typeof(Thing) }), roots);

        bool usesMouse = roots.Count > 0 &&
            InspectDesignatorIl(type, roots, out _, out _, out _, out _, out _, out bool callsMousePos, out _) &&
            callsMousePos;

        lock (ClientMouseOnlyDesignatorCache)
        {
            ClientMouseOnlyDesignatorCache[type] = usesMouse;
        }
        return usesMouse;
    }

    internal static bool UsesClientOnlyMousePositionInSingleCell(Type? type)
    {
        if (type == null || !ThingScribeSerializer.IsNonCoreModType(type))
            return false;

        lock (ClientMouseOnlySingleCellDesignatorCache)
        {
            if (ClientMouseOnlySingleCellDesignatorCache.TryGetValue(type, out bool cached))
                return cached;
        }

        var roots = new List<MethodInfo>(1);
        AddNonCoreOverride(AccessTools.Method(type, nameof(Designator.DesignateSingleCell), new[] { typeof(IntVec3) }), roots);
        bool usesMouse = roots.Count > 0 &&
            InspectDesignatorIl(type, roots, out _, out _, out _, out _, out _, out bool callsMousePos, out _) &&
            callsMousePos;

        lock (ClientMouseOnlySingleCellDesignatorCache)
        {
            ClientMouseOnlySingleCellDesignatorCache[type] = usesMouse;
        }
        return usesMouse;
    }

    private static bool HasNonCoreDesignateSingleCellOverride(Type? type)
    {
        if (type == null) return false;
        var m = AccessTools.Method(type, nameof(Designator.DesignateSingleCell), new[] { typeof(IntVec3) });
        return m != null && !m.IsAbstract && m.DeclaringType != null &&
               m.DeclaringType != typeof(Designator) &&
               ThingScribeSerializer.IsNonCoreModType(m.DeclaringType);
    }

    private static bool IsOwnedByDesignatorType(Type? candidate, Type rootType)
    {
        if (candidate == null) return false;
        if (candidate == rootType || candidate.IsAssignableFrom(rootType)) return true;
        for (Type? nested = candidate.DeclaringType; nested != null; nested = nested.DeclaringType)
        {
            if (nested == rootType || nested.IsAssignableFrom(rootType))
                return true;
        }
        return false;
    }

    private static bool InspectDesignatorIl(
        Type type,
        List<MethodInfo> roots,
        out bool hasWorldMutation,
        out bool hasLocalUiOrSelectionCall,
        out bool hasBlueprintOrPlanCall,
        out bool hasDesignationCall,
        out bool hasOtherWorldMutation,
        out bool hasMousePositionCall,
        out bool hasUninspectedNonCoreSideEffect)
    {
        hasWorldMutation = false;
        hasLocalUiOrSelectionCall = false;
        hasBlueprintOrPlanCall = false;
        hasDesignationCall = false;
        hasOtherWorldMutation = false;
        hasMousePositionCall = false;
        hasUninspectedNonCoreSideEffect = false;

        var visited = new HashSet<MethodBase>();
        var queue = new Queue<(MethodInfo Method, int Depth)>();
        for (int i = 0; i < roots.Count; i++)
        {
            if (visited.Add(roots[i]))
                queue.Enqueue((roots[i], 0));
        }

        while (queue.Count > 0)
        {
            var (method, depth) = queue.Dequeue();
            if (method.GetMethodBody() == null) continue;

            List<CodeInstruction> instructions;
            try { instructions = PatchProcessor.GetCurrentInstructions(method); }
            catch { return false; }

            for (int i = 0; i < instructions.Count; i++)
            {
                var instr = instructions[i];
                if ((instr.opcode == OpCodes.Stfld || instr.opcode == OpCodes.Stsfld) &&
                    instr.operand is FieldInfo storedField)
                {
                    if ((instr.opcode == OpCodes.Stsfld || storedField.DeclaringType?.IsValueType != true) &&
                        !IsOwnedByDesignatorType(storedField.DeclaringType, type))
                    {
                        hasUninspectedNonCoreSideEffect = true;
                    }
                    continue;
                }

                if (instr.opcode != OpCodes.Call && instr.opcode != OpCodes.Callvirt)
                    continue;
                if (instr.operand is not MethodBase callee)
                    continue;

                var decl = callee.DeclaringType;
                if (decl == null) continue;
                string calleeName = callee.Name;

                if (decl == typeof(Verse.UI) && (calleeName == nameof(Verse.UI.MouseMapPosition) || calleeName == nameof(Verse.UI.MouseCell)))
                {
                    hasMousePositionCall = true;
                }
                else if (decl == typeof(Selector) && calleeName == nameof(Selector.Select))
                {
                    hasLocalUiOrSelectionCall = true;
                }
                else if (decl == typeof(DesignatorManager) && calleeName == nameof(DesignatorManager.Select))
                {
                    hasLocalUiOrSelectionCall = true;
                }
                else if (decl == typeof(GenConstruct) && calleeName.StartsWith("PlaceBlueprint", StringComparison.Ordinal))
                {
                    hasWorldMutation = true;
                    hasBlueprintOrPlanCall = true;
                }
                else if (decl == typeof(PlanManager) || decl == typeof(Plan))
                {
                    if (calleeName.StartsWith("Add", StringComparison.Ordinal) ||
                        calleeName.StartsWith("Remove", StringComparison.Ordinal) ||
                        calleeName.StartsWith("Register", StringComparison.Ordinal) ||
                        calleeName.StartsWith("Deregister", StringComparison.Ordinal))
                    {
                        hasWorldMutation = true;
                        hasBlueprintOrPlanCall = true;
                    }
                }
                else if (decl == typeof(DesignationManager) &&
                         (calleeName == nameof(DesignationManager.AddDesignation) ||
                          calleeName == nameof(DesignationManager.RemoveDesignation) ||
                          calleeName == nameof(DesignationManager.TryRemoveDesignation) ||
                          calleeName == nameof(DesignationManager.TryRemoveDesignationOn) ||
                          calleeName == nameof(DesignationManager.RemoveAllDesignationsOn)))
                {
                    hasWorldMutation = true;
                    hasDesignationCall = true;
                }
                else if (decl == typeof(GenSpawn) ||
                         decl == typeof(GenPlace) ||
                         decl == typeof(TerrainGrid) ||
                         decl == typeof(RoofGrid) ||
                         decl == typeof(ZoneManager) ||
                         decl == typeof(AreaManager) ||
                         typeof(Area).IsAssignableFrom(decl) ||
                         typeof(Zone).IsAssignableFrom(decl) ||
                         decl == typeof(CompColorable) ||
                         decl == typeof(ForbidUtility) ||
                         decl == typeof(Verse.AI.Pawn_JobTracker) ||
                         typeof(ThingOwner).IsAssignableFrom(decl) ||
                         (typeof(Thing).IsAssignableFrom(decl) &&
                          (calleeName == nameof(Thing.Destroy) || calleeName == nameof(Thing.DeSpawn))) ||
                         (typeof(Designator).IsAssignableFrom(decl) &&
                          decl != type &&
                          !decl.IsAssignableFrom(type) &&
                          (calleeName == nameof(Designator.DesignateSingleCell) ||
                           calleeName == nameof(Designator.DesignateMultiCell) ||
                           calleeName == nameof(Designator.DesignateThing))))
                {
                    hasWorldMutation = true;
                    hasOtherWorldMutation = true;
                }
                else if (typeof(Delegate).IsAssignableFrom(decl) && calleeName == "Invoke")
                {
                    hasUninspectedNonCoreSideEffect = true;
                }
                else if (ThingScribeSerializer.IsNonCoreModType(decl))
                {
                    bool canInspectHelper =
                        depth < 2 &&
                        visited.Count < 48 &&
                        callee is MethodInfo helper &&
                        helper != method &&
                        helper.DeclaringType != null &&
                        helper.DeclaringType.Assembly == type.Assembly &&
                        !helper.IsAbstract &&
                        (!helper.IsVirtual || helper.IsFinal || helper.DeclaringType == type) &&
                        helper.GetMethodBody() != null;

                    if (canInspectHelper)
                    {
                        var helperMethod = (MethodInfo)callee;
                        if (visited.Add(helperMethod))
                            queue.Enqueue((helperMethod, depth + 1));
                    }
                    else if (callee != method && !IsOwnedByDesignatorType(decl, type))
                    {
                        // Fail-closed on uninspected external/virtual/deep non-core calls.
                        hasUninspectedNonCoreSideEffect = true;
                    }
                    else if (callee != method && depth >= 2)
                    {
                        hasUninspectedNonCoreSideEffect = true;
                    }
                }
            }
        }

        return true;
    }

    internal static bool HasUnimplementedCellDesignation(Type? type)
    {
        if (type == null || !ThingScribeSerializer.IsNonCoreModType(type))
            return false;

        lock (UnimplementedCellDesignatorCache)
        {
            if (UnimplementedCellDesignatorCache.TryGetValue(type, out bool cached))
                return cached;
        }

        var single = AccessTools.Method(type, nameof(Designator.DesignateSingleCell), new[] { typeof(IntVec3) });
        var multi = AccessTools.Method(type, nameof(Designator.DesignateMultiCell), new[] { typeof(IEnumerable<IntVec3>) });
        bool unimplemented = single != null && single.DeclaringType == typeof(Designator) &&
                             multi != null && multi.DeclaringType == typeof(Designator);

        lock (UnimplementedCellDesignatorCache)
        {
            UnimplementedCellDesignatorCache[type] = unimplemented;
        }
        return unimplemented;
    }

    internal static bool IsSupportedCustomDesignatorFieldType(Type ft) =>
        typeof(Def).IsAssignableFrom(ft) ||
        ft == typeof(bool) ||
        ft == typeof(int) ||
        ft == typeof(short) ||
        ft == typeof(byte) ||
        ft == typeof(sbyte) ||
        ft.IsEnum;

    internal static FieldInfo[] GetCustomDefFields(Type desType)
    {
        lock (CustomDefFieldCache)
        {
            if (CustomDefFieldCache.TryGetValue(desType, out var cached))
                return cached;
        }

        var list = new List<FieldInfo>();
        for (Type? cur = desType; cur != null && cur != typeof(Designator) && cur != typeof(object); cur = cur.BaseType)
        {
            if (!ThingScribeSerializer.IsNonCoreModType(cur))
                continue;
            var declared = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < declared.Length; i++)
            {
                var f = declared[i];
                if (f.IsInitOnly || !IsSupportedCustomDesignatorFieldType(f.FieldType))
                    continue;
                if (typeof(SoundDef).IsAssignableFrom(f.FieldType) ||
                    typeof(KeyBindingDef).IsAssignableFrom(f.FieldType) ||
                    typeof(DrawStyleCategoryDef).IsAssignableFrom(f.FieldType))
                    continue;
                list.Add(f);
            }
        }

        var arr = list.ToArray();
        lock (CustomDefFieldCache)
        {
            CustomDefFieldCache[desType] = arr;
        }
        return arr;
    }

    internal static bool TryEncodeCustomDesignatorDefFields(Designator? designator, out string encoded)
    {
        encoded = string.Empty;
        if (designator == null || designator is Designator_Place)
            return false;

        var fields = GetCustomDefFields(designator.GetType());
        if (fields.Length == 0)
            return false;

        List<(FieldInfo Field, string EncodedValue)>? populated = null;
        for (int i = 0; i < fields.Length; i++)
        {
            var f = fields[i];
            if (f.Name.IndexOfAny(new[] { '=', '|' }) >= 0)
                continue;
            object? val;
            try { val = f.GetValue(designator); }
            catch { continue; }
            if (val == null) continue;

            string? serialized = val switch
            {
                Def def when !string.IsNullOrEmpty(def.defName) && def.defName.IndexOfAny(new[] { '=', '|' }) < 0 => def.defName,
                bool b => b ? "1" : "0",
                Enum e => (e.GetTypeCode() == TypeCode.UInt64
                    ? unchecked((long)Convert.ToUInt64(e, System.Globalization.CultureInfo.InvariantCulture))
                    : Convert.ToInt64(e, System.Globalization.CultureInfo.InvariantCulture))
                    .ToString(System.Globalization.CultureInfo.InvariantCulture),
                int n => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                short s => s.ToString(System.Globalization.CultureInfo.InvariantCulture),
                byte by => by.ToString(System.Globalization.CultureInfo.InvariantCulture),
                sbyte sbv => sbv.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => null
            };
            if (serialized != null)
            {
                populated ??= new List<(FieldInfo, string)>(2);
                populated.Add((f, serialized));
            }
        }

        if (populated == null || populated.Count == 0)
            return false;

        if (populated.Count == 1 &&
            string.Equals(populated[0].Field.Name, "colorDef", StringComparison.Ordinal) &&
            populated[0].Field.FieldType == typeof(ColorDef))
        {
            if (System.Text.Encoding.UTF8.GetByteCount(populated[0].EncodedValue) <= UniversalIntentProtocol.MaxDefNameBytes)
            {
                encoded = populated[0].EncodedValue;
                return true;
            }
            return false;
        }

        var sb = new System.Text.StringBuilder(CustomDesignatorDefFieldPrefix);
        int count = 0;
        for (int i = 0; i < populated.Count; i++)
        {
            string entry = (count > 0 ? "|" : string.Empty) + populated[i].Field.Name + "=" + populated[i].EncodedValue;
            if (System.Text.Encoding.UTF8.GetByteCount(sb.ToString() + entry) > UniversalIntentProtocol.MaxDefNameBytes)
                break;
            sb.Append(entry);
            count++;
        }

        if (count == 0)
            return false;

        encoded = sb.ToString();
        return true;
    }

    internal static bool TryExtractCustomDesignatorArea(Designator? designator, out Area? area)
    {
        area = null;
        if (designator == null) return false;
        var fields = GetCustomAreaFields(designator.GetType());
        for (int i = 0; i < fields.Length; i++)
        {
            object? val = fields[i].IsStatic ? fields[i].GetValue(null) : fields[i].GetValue(designator);
            if (val is Area found)
            {
                area = found;
                return true;
            }
        }
        return false;
    }

    internal static FieldInfo[] GetCustomAreaFields(Type desType)
    {
        lock (CustomAreaFieldCache)
        {
            if (CustomAreaFieldCache.TryGetValue(desType, out var cached))
                return cached;
        }

        var list = new List<FieldInfo>();
        for (Type? cur = desType; cur != null && cur != typeof(Designator) && cur != typeof(object); cur = cur.BaseType)
        {
            var declared = cur.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < declared.Length; i++)
            {
                if (typeof(Area).IsAssignableFrom(declared[i].FieldType))
                    list.Add(declared[i]);
            }
        }

        var arr = list.ToArray();
        lock (CustomAreaFieldCache)
        {
            CustomAreaFieldCache[desType] = arr;
        }
        return arr;
    }

    // ==================== M3: Direct DesignationManager.AddDesignation Relay (StripMine / Custom Draggers) ====================

    internal static bool TryMapDesignationToStandardDesignator(Designation? des, out string designatorTypeName, out string colorDefName)
    {
        designatorTypeName = string.Empty;
        colorDefName = string.Empty;
        var def = des?.def;
        if (def == null) return false;

        if (def == DesignationDefOf.Plan || (def.defName != null && def.defName.StartsWith("Plan", StringComparison.Ordinal)))
        {
            designatorTypeName = typeof(Designator_Plan_Add).FullName ?? "RimWorld.Designator_Plan_Add";
            colorDefName = des!.colorDef?.defName ?? string.Empty;
            return true;
        }
        if (def == DesignationDefOf.Mine) { designatorTypeName = typeof(Designator_Mine).FullName!; return true; }
        if (def == DesignationDefOf.MineVein) { designatorTypeName = typeof(Designator_MineVein).FullName!; return true; }
        if (def == DesignationDefOf.Deconstruct) { designatorTypeName = typeof(Designator_Deconstruct).FullName!; return true; }
        if (def == DesignationDefOf.Uninstall) { designatorTypeName = typeof(Designator_Uninstall).FullName!; return true; }
        if (def == DesignationDefOf.Haul) { designatorTypeName = typeof(Designator_Haul).FullName!; return true; }
        if (def == DesignationDefOf.CutPlant) { designatorTypeName = typeof(Designator_PlantsCut).FullName!; return true; }
        if (def == DesignationDefOf.HarvestPlant) { designatorTypeName = typeof(Designator_PlantsHarvest).FullName!; return true; }
        if (def == DesignationDefOf.Hunt) { designatorTypeName = typeof(Designator_Hunt).FullName!; return true; }
        if (def == DesignationDefOf.Tame) { designatorTypeName = typeof(Designator_Tame).FullName!; return true; }
        if (def == DesignationDefOf.Slaughter) { designatorTypeName = typeof(Designator_Slaughter).FullName!; return true; }
        if (def == DesignationDefOf.Strip) { designatorTypeName = typeof(Designator_Strip).FullName!; return true; }
        if (def == DesignationDefOf.SmoothFloor || def == DesignationDefOf.SmoothWall)
        {
            designatorTypeName = typeof(Designator_SmoothSurface).FullName!;
            return true;
        }
        return false;
    }

    internal static bool ShouldSuppressDirectDesignationWithoutRelay(
        bool isMirrorClient,
        bool isApplyingRemote,
        bool isRunningMirrorModComponentUpdate) =>
        UniversalWindowSideEffectRelay.ShouldSuppressMirrorModUpdateSideEffect(
            isMirrorClient, isApplyingRemote, isRunningMirrorModComponentUpdate);

    internal static bool InvokeAddDesignationPrefixForTest(DesignationManager manager, Designation des) =>
        DesignationManager_AddDesignation_Prefix(manager, des);

    internal static bool InvokeRemoveDesignationPrefixForTest(DesignationManager manager, Designation des) =>
        DesignationManager_RemoveDesignation_Prefix(manager, des);

    private static bool DesignationManager_AddDesignation_Prefix(DesignationManager __instance, Designation __0)
    {
        bool isMirrorOrTest = (MirrorWorldBootstrap.IsCurrentGameMirror && MirrorWorldBootstrap.IsMirrorWorldReady) ||
                              TestDesignatorSendOverride != null;
        if (ShouldSuppressDirectDesignationWithoutRelay(
                isMirrorOrTest,
                MirrorSyncRuntime.IsApplyingRemote,
                MirrorClientPatches.IsRunningMirrorModComponentUpdate))
        {
            return false;
        }
        if (!isMirrorOrTest || MirrorSyncRuntime.IsApplyingRemote || _blueprintExpandDepth > 0 || _colorRelayCaptureDepth > 0)
            return true;
        if (__instance?.map == null || __0 == null || !__0.target.IsValid)
            return false;
        if (!TryMapDesignationToStandardDesignator(__0, out string desTypeName, out string colorDefName))
            return false;

        int targetThingId = __0.target.HasThing && __0.target.Thing != null ? __0.target.Thing.thingIDNumber : -1;
        var cell = __0.target.Cell.IsValid ? new GridCell(__0.target.Cell.x, __0.target.Cell.z) : default;
        if (targetThingId < 0 && !__0.target.Cell.IsValid)
            return false;

        if (PendingDirectDesignations.Count < UniversalIntentProtocol.MaxDesignatorCells)
        {
            PendingDirectDesignations.Add(new PendingDirectDesignation(__instance.map.uniqueID, desTypeName, colorDefName, targetThingId, cell));
        }
        return false;
    }

    private static bool DesignationManager_RemoveDesignation_Prefix(DesignationManager __instance, Designation __0)
    {
        bool isMirrorOrTest = (MirrorWorldBootstrap.IsCurrentGameMirror && MirrorWorldBootstrap.IsMirrorWorldReady) ||
                              TestDesignatorSendOverride != null;
        if (ShouldSuppressDirectDesignationWithoutRelay(
                isMirrorOrTest,
                MirrorSyncRuntime.IsApplyingRemote,
                MirrorClientPatches.IsRunningMirrorModComponentUpdate))
        {
            return false;
        }
        if (!isMirrorOrTest || MirrorSyncRuntime.IsApplyingRemote || _blueprintExpandDepth > 0 || _colorRelayCaptureDepth > 0)
            return true;
        if (__instance?.map == null || __0 == null || !__0.target.IsValid)
            return false;

        if (__0.def?.designateCancelable ?? true)
        {
            int targetThingId = __0.target.HasThing && __0.target.Thing != null ? __0.target.Thing.thingIDNumber : -1;
            var cell = __0.target.Cell.IsValid ? new GridCell(__0.target.Cell.x, __0.target.Cell.z) : default;
            if ((targetThingId >= 0 || __0.target.Cell.IsValid) &&
                PendingDirectDesignations.Count < UniversalIntentProtocol.MaxDesignatorCells)
            {
                PendingDirectDesignations.Add(new PendingDirectDesignation(
                    __instance.map.uniqueID,
                    typeof(Designator_Cancel).FullName ?? "RimWorld.Designator_Cancel",
                    string.Empty,
                    targetThingId,
                    cell));
            }
        }
        return false;
    }

    internal static void FlushPendingDirectDesignations()
    {
        if (PendingDirectDesignations.Count == 0)
            return;

        long epoch = TestDesignatorSendOverride != null ? Math.Max(1L, RimCoopSession.HostEpoch) : RimCoopSession.HostEpoch;
        if (epoch <= 0)
        {
            PendingDirectDesignations.Clear();
            return;
        }

        try
        {
            var cellGroups = new Dictionary<(int MapId, string TypeName, string ColorDef), List<GridCell>>();
            for (int i = 0; i < PendingDirectDesignations.Count; i++)
            {
                var item = PendingDirectDesignations[i];
                if (item.TargetThingId >= 0)
                {
                    EmitDesignatorPayload(new DesignatorInvokePayload(
                        epoch,
                        item.MapId,
                        UniversalIntentRouter.Shared.NextClientSequence(),
                        item.DesignatorTypeName,
                        BuildDefName: string.Empty,
                        StuffDefName: item.ColorDefName,
                        Rotation: 0,
                        TargetThingId: item.TargetThingId,
                        Cells: Array.Empty<GridCell>(),
                        SelectedAreaId: -1,
                        IsMultiCell: false,
                        SelectedZoneId: -1,
                        SelectedThingIds: Array.Empty<int>()));
                }
                else
                {
                    var key = (item.MapId, item.DesignatorTypeName, item.ColorDefName);
                    if (!cellGroups.TryGetValue(key, out var list))
                    {
                        list = new List<GridCell>();
                        cellGroups[key] = list;
                    }
                    list.Add(item.Cell);
                }
            }

            int maxCells = UniversalIntentProtocol.MaxDesignatorCells;
            foreach (var kv in cellGroups)
            {
                var all = kv.Value;
                for (int offset = 0; offset < all.Count; offset += maxCells)
                {
                    int take = Math.Min(maxCells, all.Count - offset);
                    var chunk = new GridCell[take];
                    all.CopyTo(offset, chunk, 0, take);
                    EmitDesignatorPayload(new DesignatorInvokePayload(
                        epoch,
                        kv.Key.MapId,
                        UniversalIntentRouter.Shared.NextClientSequence(),
                        kv.Key.TypeName,
                        BuildDefName: string.Empty,
                        StuffDefName: kv.Key.ColorDef,
                        Rotation: 0,
                        TargetThingId: -1,
                        Cells: chunk,
                        SelectedAreaId: -1,
                        IsMultiCell: take > 1,
                        SelectedZoneId: -1,
                        SelectedThingIds: Array.Empty<int>()));
                }
            }
        }
        finally
        {
            PendingDirectDesignations.Clear();
        }
    }

    // ==================== ARCH-U19: Client Color Relay Designator Classifier & Capture ====================

    internal static bool IsClientColorRelayDesignator(Designator? designator)
    {
        if (designator == null) return false;
        if (designator is Designator_Place ||
            designator is Designator_Zone ||
            designator is Designator_AreaAllowed ||
            designator is Designator_Paint ||
            designator is Designator_Plan_Add ||
            designator is Designator_Plan_Remove ||
            designator is Designator_Dropdown)
        {
            return false;
        }

        var type = designator.GetType();
        if (!ThingScribeSerializer.IsNonCoreModType(type)) return false;

        lock (ColorRelayDesignatorTypeCache)
        {
            if (ColorRelayDesignatorTypeCache.TryGetValue(type, out bool cached))
                return cached;
        }

        bool classified = ClassifyColorRelayDesignatorType(type);
        lock (ColorRelayDesignatorTypeCache)
        {
            ColorRelayDesignatorTypeCache[type] = classified;
        }
        return classified;
    }

    private static bool ClassifyColorRelayDesignatorType(Type type)
    {
        var roots = new List<MethodInfo>(2);
        AddNonCoreOverride(AccessTools.Method(type, nameof(Designator.DesignateThing), new[] { typeof(Thing) }), roots);
        AddNonCoreOverride(AccessTools.Method(type, nameof(Designator.DesignateSingleCell), new[] { typeof(IntVec3) }), roots);
        if (roots.Count == 0) return false;

        bool hasColorCall = false;
        bool hasGenSpawn = false;
        var visited = new HashSet<MethodBase>();
        var queue = new Queue<(MethodInfo Method, int Depth)>();

        for (int i = 0; i < roots.Count; i++)
        {
            if (visited.Add(roots[i]))
                queue.Enqueue((roots[i], 0));
        }

        while (queue.Count > 0)
        {
            var (method, depth) = queue.Dequeue();
            if (method.GetMethodBody() == null) continue;

            List<CodeInstruction> instructions;
            try
            {
                instructions = PatchProcessor.GetCurrentInstructions(method);
            }
            catch
            {
                continue;
            }

            for (int i = 0; i < instructions.Count; i++)
            {
                var instr = instructions[i];
                if (instr.opcode != OpCodes.Call && instr.opcode != OpCodes.Callvirt)
                    continue;
                if (instr.operand is not MethodBase callee)
                    continue;

                if (callee.DeclaringType == typeof(CompColorable) &&
                    (callee.Name == nameof(CompColorable.SetColor) || callee.Name == nameof(CompColorable.Disable)))
                {
                    hasColorCall = true;
                }
                else if (callee.DeclaringType == typeof(GenSpawn) && callee.Name == nameof(GenSpawn.Spawn))
                {
                    hasGenSpawn = true;
                    break;
                }
                else if (depth == 0 &&
                         callee is MethodInfo helper &&
                         helper != method &&
                         helper.DeclaringType != null &&
                         (helper.DeclaringType == method.DeclaringType || helper.DeclaringType == type) &&
                         !helper.IsPublic &&
                         visited.Add(helper))
                {
                    queue.Enqueue((helper, 1));
                }
            }

            if (hasGenSpawn) return false;
        }

        return hasColorCall && !hasGenSpawn;
    }

    private static void AddNonCoreOverride(MethodInfo? method, List<MethodInfo> roots)
    {
        if (method == null || method.IsAbstract || method.DeclaringType == null) return;
        if (method.DeclaringType == typeof(Designator)) return;
        if (!ThingScribeSerializer.IsNonCoreModType(method.DeclaringType)) return;
        if (!roots.Contains(method)) roots.Add(method);
    }

    internal static bool IsInsideColorRelayCapture => _colorRelayCaptureDepth > 0;

    internal static void InvokeWithFallbackGuiEvent(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        bool injectedEvent = Event.current == null;
        if (injectedEvent)
            Event.current = new Event();
        try
        {
            action();
        }
        finally
        {
            if (injectedEvent)
                Event.current = null!;
        }
    }

    internal static bool RunClientColorRelayCapture(Action localRun)
    {
        ArgumentNullException.ThrowIfNull(localRun);
        int seqBefore = UniversalIntentRouter.Shared.CurrentClientSequence;
        _colorRelayCaptureDepth++;
        try
        {
            InvokeWithFallbackGuiEvent(localRun);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop] Color relay Designator local capture threw: {ex.Message}");
        }
        finally
        {
            _colorRelayCaptureDepth = Math.Max(0, _colorRelayCaptureDepth - 1);
        }
        return UniversalIntentRouter.Shared.CurrentClientSequence != seqBefore;
    }

    // ==================== ARCH-U18b: Client Local Blueprint Designator Expansion ====================

    private static readonly Dictionary<Type, bool> ExpandableBlueprintTypeCache = new();

    internal static bool IsExpandableBlueprintDesignator(Designator? designator)
    {
        if (designator == null) return false;
        // RimWorld 1.7 Plan copy/paste designators inherit Designator_Plan_Add and stamp client-local grid+rotation;
        // expand them via the PlanManager-diff path into standard Designator_Plan_Add payloads grouped by ColorDef.
        if (designator is Designator_Plan_Copy or Designator_Plan_CopySelectionPaste)
            return true;
        if (designator is Designator_Place ||
            designator is Designator_Zone ||
            designator is Designator_AreaAllowed ||
            designator is Designator_Paint ||
            designator is Designator_Plan_Add ||
            designator is Designator_Plan_Remove ||
            designator is Designator_Dropdown)
        {
            return false;
        }

        var type = designator.GetType();
        if (!ThingScribeSerializer.IsNonCoreModType(type)) return false;

        if (ExpandableBlueprintTypeCache.TryGetValue(type, out bool cached))
            return cached;

        string fullName = type.FullName ?? type.Name;
        bool isBlueprintOrPlan =
            fullName.IndexOf("Blueprint", StringComparison.OrdinalIgnoreCase) >= 0 ||
            fullName.IndexOf("MorePlanning", StringComparison.OrdinalIgnoreCase) >= 0 ||
            fullName.IndexOf("Planning", StringComparison.OrdinalIgnoreCase) >= 0 ||
            fullName.IndexOf("Prefab", StringComparison.OrdinalIgnoreCase) >= 0 ||
            fullName.IndexOf("Projection", StringComparison.OrdinalIgnoreCase) >= 0;

        if (!isBlueprintOrPlan)
        {
            for (Type? cur = type; cur != null && cur != typeof(Designator) && cur != typeof(object); cur = cur.BaseType)
            {
                var fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < fields.Length; i++)
                {
                    string fn = fields[i].FieldType.Name;
                    if (fn.IndexOf("Blueprint", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        fn.IndexOf("Prefab", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        fn.IndexOf("Projection", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        isBlueprintOrPlan = true;
                        break;
                    }
                }
                if (isBlueprintOrPlan) break;
            }
        }

        // M3: Generically recognize custom mod blueprint/designation producers (e.g. static stuff/style
        // eave builders or mode-filtered pipe/deconstruct designators) whose Designate* methods produce
        // standard blueprints or designations without spawning/destroying arbitrary entities directly.
        if (!isBlueprintOrPlan && !IsClientLocalReadOnlyDesignator(designator))
        {
            var roots = new List<MethodInfo>(3);
            AddNonCoreOverride(AccessTools.Method(type, nameof(Designator.DesignateSingleCell), new[] { typeof(IntVec3) }), roots);
            AddNonCoreOverride(AccessTools.Method(type, nameof(Designator.DesignateMultiCell), new[] { typeof(IEnumerable<IntVec3>) }), roots);
            AddNonCoreOverride(AccessTools.Method(type, nameof(Designator.DesignateThing), new[] { typeof(Thing) }), roots);
            if (roots.Count > 0 &&
                InspectDesignatorIl(
                    type,
                    roots,
                    out _,
                    out _,
                    out bool hasBpOrPlan,
                    out bool hasDesCall,
                    out bool hasOtherMutation,
                    out _,
                    out bool hasUninspectedNonCoreSideEffect) &&
                !hasOtherMutation &&
                !hasUninspectedNonCoreSideEffect &&
                (hasBpOrPlan || hasDesCall))
            {
                isBlueprintOrPlan = true;
            }
        }

        ExpandableBlueprintTypeCache[type] = isBlueprintOrPlan;
        return isBlueprintOrPlan;
    }

    internal static bool TryExpandAndSendBlueprintDesignatorForTest(Map map, long epoch, Action localRun, Designator? sourceDesignator = null) =>
        TryExpandAndSendBlueprintDesignator(map, epoch, localRun, sourceDesignator);

    private static bool TryExpandAndSendBlueprintDesignator(Map map, long epoch, Action localRun, Designator? sourceDesignator = null)
    {
        var beforeBlueprints = new HashSet<Thing>();
        var existingBps = map.listerThings?.ThingsInGroup(ThingRequestGroup.Blueprint);
        if (existingBps != null)
        {
            for (int i = 0; i < existingBps.Count; i++)
            {
                if (existingBps[i] != null) beforeBlueprints.Add(existingBps[i]);
            }
        }

        var beforeDesignations = new HashSet<Designation>();
        var existingDes = map.designationManager?.AllDesignations;
        if (existingDes != null)
        {
            for (int i = 0; i < existingDes.Count; i++)
            {
                if (existingDes[i] != null) beforeDesignations.Add(existingDes[i]);
            }
        }

        var beforePlanCells = new Dictionary<IntVec3, (Plan Plan, ColorDef? Color)>();
        var existingPlans = map.planManager?.AllPlans;
        if (existingPlans != null)
        {
            for (int i = 0; i < existingPlans.Count; i++)
            {
                var plan = existingPlans[i];
                if (plan?.Cells == null) continue;
                foreach (var c in plan.Cells)
                    beforePlanCells[c] = (plan, plan.Color);
            }
        }

        int windowCountBefore = Find.UIRoot != null ? (Find.WindowStack?.Count ?? 0) : 0;
        Designator? selectedBefore = (Current.Root_Play?.uiRoot as UIRoot_Play)?.mapUI?.designatorManager?.SelectedDesignator;

        _blueprintExpandDepth++;
        try
        {
            InvokeWithFallbackGuiEvent(localRun);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop] Blueprint Designator local expansion threw: {ex.Message}");
        }
        finally
        {
            _blueprintExpandDepth = Math.Max(0, _blueprintExpandDepth - 1);
        }

        var capturedBuilds = new List<(string BuildDef, string StuffDef, byte Rot, GridCell Cell)>();
        var toDestroy = new List<Thing>();
        var afterBps = map.listerThings?.ThingsInGroup(ThingRequestGroup.Blueprint);
        if (afterBps != null)
        {
            for (int i = 0; i < afterBps.Count; i++)
            {
                var bp = afterBps[i];
                if (bp == null || beforeBlueprints.Contains(bp)) continue;
                toDestroy.Add(bp);
                if (bp is Blueprint_Build build && build.def?.entityDefToBuild != null)
                {
                    capturedBuilds.Add((
                        build.def.entityDefToBuild.defName,
                        build.EntityToBuildStuff()?.defName ?? string.Empty,
                        build.Rotation.AsByte,
                        new GridCell(build.Position.x, build.Position.z)));
                }
            }
        }

        var capturedPlans = new List<(string ColorDef, GridCell Cell)>();
        var capturedCustomPlans = new List<(string DesignatorTypeName, string ColorDef, GridCell Cell)>();
        var capturedPlanRemovals = new List<GridCell>();
        var capturedStandardDesignations = new List<(string DesignatorTypeName, int TargetThingId, GridCell Cell)>();
        bool canReplaySourceSingleCell = sourceDesignator != null &&
            ThingScribeSerializer.IsNonCoreModType(sourceDesignator.GetType()) &&
            HasNonCoreDesignateSingleCellOverride(sourceDesignator.GetType()) &&
            !UsesClientOnlyMousePositionInSingleCell(sourceDesignator.GetType());
        var toRemoveDes = new List<Designation>();
        var afterDesSet = new HashSet<Designation>();
        var afterDes = map.designationManager?.AllDesignations;
        if (afterDes != null)
        {
            for (int i = 0; i < afterDes.Count; i++)
            {
                var des = afterDes[i];
                if (des == null) continue;
                afterDesSet.Add(des);
                if (beforeDesignations.Contains(des)) continue;
                // Always clean up every designation added during client-local blueprint sandbox expansion.
                toRemoveDes.Add(des);
                if (des.def == DesignationDefOf.Plan && des.target.IsValid && des.target.Cell.IsValid)
                {
                    capturedPlans.Add((
                        des.colorDef?.defName ?? string.Empty,
                        new GridCell(des.target.Cell.x, des.target.Cell.z)));
                }
                else if (des.def?.defName != null &&
                         des.def.defName.StartsWith("Plan", StringComparison.Ordinal) &&
                         des.target.IsValid && des.target.Cell.IsValid)
                {
                    if (canReplaySourceSingleCell)
                    {
                        capturedCustomPlans.Add((
                            sourceDesignator!.GetType().FullName ?? sourceDesignator.GetType().Name,
                            des.colorDef?.defName ?? string.Empty,
                            new GridCell(des.target.Cell.x, des.target.Cell.z)));
                    }
                    else
                    {
                        capturedPlans.Add((
                            des.colorDef?.defName ?? string.Empty,
                            new GridCell(des.target.Cell.x, des.target.Cell.z)));
                    }
                }
                else if (des.target.IsValid &&
                         TryMapDesignationToStandardDesignator(des, out string stdDesType, out _))
                {
                    int targetId = des.target.HasThing && des.target.Thing != null ? des.target.Thing.thingIDNumber : -1;
                    var cell = des.target.Cell.IsValid ? new GridCell(des.target.Cell.x, des.target.Cell.z) : default;
                    if (targetId >= 0 || des.target.Cell.IsValid)
                        capturedStandardDesignations.Add((stdDesType, targetId, cell));
                }
            }
        }

        // Roll back ALL removed designations locally so Host remains single source of truth;
        // also relay removed Plan* designations via Designator_Plan_Remove.
        var toRestoreDes = new List<Designation>();
        foreach (var prevDes in beforeDesignations)
        {
            if (prevDes == null || afterDesSet.Contains(prevDes)) continue;
            toRestoreDes.Add(prevDes);
            if ((prevDes.def == DesignationDefOf.Plan ||
                 (prevDes.def?.defName != null && prevDes.def.defName.StartsWith("Plan", StringComparison.Ordinal))) &&
                prevDes.target.IsValid && prevDes.target.Cell.IsValid)
            {
                capturedPlanRemovals.Add(new GridCell(prevDes.target.Cell.x, prevDes.target.Cell.z));
            }
        }

        // RimWorld 1.7 PlanManager diff (added & removed plan cells) with full O(N) local rollback.
        var afterPlanCells = new Dictionary<IntVec3, (Plan Plan, ColorDef? Color)>();
        var currentPlans = map.planManager?.AllPlans;
        if (currentPlans != null)
        {
            for (int i = 0; i < currentPlans.Count; i++)
            {
                var plan = currentPlans[i];
                if (plan?.Cells == null) continue;
                foreach (var c in plan.Cells)
                    afterPlanCells[c] = (plan, plan.Color);
            }
        }

        var addedPlanCellsToUndo = new List<(Plan Plan, IntVec3 Cell)>();
        foreach (var kv in afterPlanCells)
        {
            if (!beforePlanCells.TryGetValue(kv.Key, out var oldInfo) || oldInfo.Color != kv.Value.Color)
            {
                capturedPlans.Add((kv.Value.Color?.defName ?? string.Empty, new GridCell(kv.Key.x, kv.Key.z)));
                addedPlanCellsToUndo.Add((kv.Value.Plan, kv.Key));
            }
        }
        var removedPlanCellsToRestore = new List<(IntVec3 Cell, Plan OrigPlan, ColorDef? Color)>();
        foreach (var kv in beforePlanCells)
        {
            if (!afterPlanCells.ContainsKey(kv.Key))
            {
                capturedPlanRemovals.Add(new GridCell(kv.Key.x, kv.Key.z));
                removedPlanCellsToRestore.Add((kv.Key, kv.Value.Plan, kv.Value.Color));
            }
        }

        // Clean up temporary mirror-client ghosts so Host remains single source of truth.
        for (int i = 0; i < toDestroy.Count; i++)
        {
            try
            {
                if (!toDestroy[i].Destroyed) toDestroy[i].Destroy(DestroyMode.Vanish);
            }
            catch
            {
                // best-effort cleanup
            }
        }

        for (int i = 0; i < toRemoveDes.Count; i++)
        {
            try
            {
                map.designationManager?.RemoveDesignation(toRemoveDes[i]);
            }
            catch
            {
                // best-effort cleanup
            }
        }

        for (int i = 0; i < toRestoreDes.Count; i++)
        {
            try
            {
                _blueprintExpandDepth++;
                map.designationManager?.AddDesignation(toRestoreDes[i]);
            }
            catch
            {
                // best-effort restore
            }
            finally
            {
                _blueprintExpandDepth = Math.Max(0, _blueprintExpandDepth - 1);
            }
        }

        for (int i = 0; i < addedPlanCellsToUndo.Count; i++)
        {
            try { addedPlanCellsToUndo[i].Plan.RemoveCell(addedPlanCellsToUndo[i].Cell); }
            catch { }
        }
        if (removedPlanCellsToRestore.Count > 0 && map.planManager != null)
        {
            var livePlans = new HashSet<Plan>(ReferenceEqualityComparer.Instance);
            if (map.planManager.AllPlans != null)
            {
                for (int i = 0; i < map.planManager.AllPlans.Count; i++)
                {
                    if (map.planManager.AllPlans[i] != null)
                        livePlans.Add(map.planManager.AllPlans[i]);
                }
            }
            var fallbackPlansByColor = new Dictionary<ColorDef, Plan>();
            for (int i = 0; i < removedPlanCellsToRestore.Count; i++)
            {
                try
                {
                    var (rc, origPlan, color) = removedPlanCellsToRestore[i];
                    if (map.planManager.PlanAt(rc) != null) continue;
                    if (origPlan != null && livePlans.Contains(origPlan))
                    {
                        origPlan.AddCell(rc);
                    }
                    else if (color != null)
                    {
                        if (!fallbackPlansByColor.TryGetValue(color, out var restored))
                        {
                            restored = new Plan(color, map.planManager);
                            fallbackPlansByColor[color] = restored;
                        }
                        restored.AddCell(rc);
                    }
                }
                catch { }
            }
        }

        int windowCountAfter = Find.UIRoot != null ? (Find.WindowStack?.Count ?? 0) : 0;
        Designator? selectedAfter = (Current.Root_Play?.uiRoot as UIRoot_Play)?.mapUI?.designatorManager?.SelectedDesignator;

        if (ShouldTreatEmptyBlueprintSandboxAsHandled(
                capturedBuilds.Count,
                capturedPlans.Count + capturedCustomPlans.Count + capturedPlanRemovals.Count + capturedStandardDesignations.Count,
                toDestroy.Count,
                toRemoveDes.Count + addedPlanCellsToUndo.Count + removedPlanCellsToRestore.Count,
                windowCountBefore,
                windowCountAfter,
                selectedBefore,
                selectedAfter))
        {
            return true;
        }

        if (capturedBuilds.Count == 0 && capturedPlans.Count == 0 && capturedCustomPlans.Count == 0 &&
            capturedPlanRemovals.Count == 0 && capturedStandardDesignations.Count == 0)
        {
            return false;
        }

        var payloads = BuildBatchedBlueprintPayloads(
            epoch,
            map.uniqueID,
            capturedBuilds,
            capturedPlans,
            () => UniversalIntentRouter.Shared.NextClientSequence(),
            capturedPlanRemovals,
            capturedStandardDesignations,
            capturedCustomPlans);

        for (int i = 0; i < payloads.Count; i++)
        {
            EmitDesignatorPayload(payloads[i]);
        }
        return true;
    }

    internal static List<DesignatorInvokePayload> BuildBatchedBlueprintPayloads(
        long epoch,
        int mapId,
        IReadOnlyList<(string BuildDef, string StuffDef, byte Rot, GridCell Cell)> builds,
        IReadOnlyList<(string ColorDef, GridCell Cell)> plans,
        Func<int> nextSeq,
        IReadOnlyList<GridCell>? planRemovals = null,
        IReadOnlyList<(string DesignatorTypeName, int TargetThingId, GridCell Cell)>? standardDesignations = null,
        IReadOnlyList<(string DesignatorTypeName, string ColorDef, GridCell Cell)>? customSingleCellPlans = null)
    {
        var result = new List<DesignatorInvokePayload>();
        int maxCells = UniversalIntentProtocol.MaxDesignatorCells;

        if (builds.Count > 0)
        {
            string buildType = typeof(Designator_Build).FullName ?? "RimWorld.Designator_Build";
            var groups = new Dictionary<(string BuildDef, string StuffDef, byte Rot), List<GridCell>>();
            for (int i = 0; i < builds.Count; i++)
            {
                var b = builds[i];
                if (string.IsNullOrEmpty(b.BuildDef)) continue;
                var key = (b.BuildDef, b.StuffDef ?? string.Empty, b.Rot);
                if (!groups.TryGetValue(key, out var list))
                {
                    list = new List<GridCell>();
                    groups[key] = list;
                }
                list.Add(b.Cell);
            }

            foreach (var kv in groups)
            {
                var all = kv.Value;
                for (int offset = 0; offset < all.Count; offset += maxCells)
                {
                    int take = Math.Min(maxCells, all.Count - offset);
                    var chunk = new GridCell[take];
                    all.CopyTo(offset, chunk, 0, take);
                    result.Add(new DesignatorInvokePayload(
                        epoch,
                        mapId,
                        nextSeq(),
                        buildType,
                        kv.Key.BuildDef,
                        kv.Key.StuffDef,
                        kv.Key.Rot,
                        TargetThingId: -1,
                        chunk,
                        SelectedAreaId: -1,
                        IsMultiCell: take > 1,
                        SelectedZoneId: -1,
                        SelectedThingIds: Array.Empty<int>()));
                }
            }
        }

        if (plans.Count > 0)
        {
            string planType = typeof(Designator_Plan_Add).FullName ?? "RimWorld.Designator_Plan_Add";
            var groups = new Dictionary<string, List<GridCell>>(StringComparer.Ordinal);
            for (int i = 0; i < plans.Count; i++)
            {
                string colorKey = plans[i].ColorDef ?? string.Empty;
                if (!groups.TryGetValue(colorKey, out var list))
                {
                    list = new List<GridCell>();
                    groups[colorKey] = list;
                }
                list.Add(plans[i].Cell);
            }

            foreach (var kv in groups)
            {
                var all = kv.Value;
                for (int offset = 0; offset < all.Count; offset += maxCells)
                {
                    int take = Math.Min(maxCells, all.Count - offset);
                    var chunk = new GridCell[take];
                    all.CopyTo(offset, chunk, 0, take);
                    result.Add(new DesignatorInvokePayload(
                        epoch,
                        mapId,
                        nextSeq(),
                        planType,
                        BuildDefName: string.Empty,
                        StuffDefName: kv.Key,
                        Rotation: 0,
                        TargetThingId: -1,
                        chunk,
                        SelectedAreaId: -1,
                        IsMultiCell: take > 1,
                        SelectedZoneId: -1,
                        SelectedThingIds: Array.Empty<int>()));
                }
            }
        }

        if (customSingleCellPlans != null && customSingleCellPlans.Count > 0)
        {
            var groups = new Dictionary<(string TypeName, string ColorDef), List<GridCell>>();
            for (int i = 0; i < customSingleCellPlans.Count; i++)
            {
                var cp = customSingleCellPlans[i];
                if (string.IsNullOrEmpty(cp.DesignatorTypeName)) continue;
                var key = (cp.DesignatorTypeName, cp.ColorDef ?? string.Empty);
                if (!groups.TryGetValue(key, out var list))
                {
                    list = new List<GridCell>();
                    groups[key] = list;
                }
                list.Add(cp.Cell);
            }

            foreach (var kv in groups)
            {
                var all = kv.Value;
                for (int offset = 0; offset < all.Count; offset += maxCells)
                {
                    int take = Math.Min(maxCells, all.Count - offset);
                    var chunk = new GridCell[take];
                    all.CopyTo(offset, chunk, 0, take);
                    // IsMultiCell = false instructs Host NativeUniversalExecutors to replay DesignateSingleCell
                    // per expanded cell (avoiding mouse-dependent DesignateMultiCell while preserving custom PlanDesignation types).
                    result.Add(new DesignatorInvokePayload(
                        epoch,
                        mapId,
                        nextSeq(),
                        kv.Key.TypeName,
                        BuildDefName: string.Empty,
                        StuffDefName: kv.Key.ColorDef,
                        Rotation: 0,
                        TargetThingId: -1,
                        chunk,
                        SelectedAreaId: -1,
                        IsMultiCell: false,
                        SelectedZoneId: -1,
                        SelectedThingIds: Array.Empty<int>()));
                }
            }
        }

        if (planRemovals != null && planRemovals.Count > 0)
        {
            string removeType = typeof(Designator_Plan_Remove).FullName ?? "RimWorld.Designator_Plan_Remove";
            for (int offset = 0; offset < planRemovals.Count; offset += maxCells)
            {
                int take = Math.Min(maxCells, planRemovals.Count - offset);
                var chunk = new GridCell[take];
                for (int j = 0; j < take; j++) chunk[j] = planRemovals[offset + j];
                result.Add(new DesignatorInvokePayload(
                    epoch,
                    mapId,
                    nextSeq(),
                    removeType,
                    BuildDefName: string.Empty,
                    StuffDefName: string.Empty,
                    Rotation: 0,
                    TargetThingId: -1,
                    chunk,
                    SelectedAreaId: -1,
                    IsMultiCell: take > 1,
                    SelectedZoneId: -1,
                    SelectedThingIds: Array.Empty<int>()));
            }
        }

        if (standardDesignations != null && standardDesignations.Count > 0)
        {
            var cellGroups = new Dictionary<string, List<GridCell>>(StringComparer.Ordinal);
            for (int i = 0; i < standardDesignations.Count; i++)
            {
                var item = standardDesignations[i];
                if (string.IsNullOrEmpty(item.DesignatorTypeName)) continue;
                if (item.TargetThingId >= 0)
                {
                    result.Add(new DesignatorInvokePayload(
                        epoch,
                        mapId,
                        nextSeq(),
                        item.DesignatorTypeName,
                        BuildDefName: string.Empty,
                        StuffDefName: string.Empty,
                        Rotation: 0,
                        TargetThingId: item.TargetThingId,
                        Cells: Array.Empty<GridCell>(),
                        SelectedAreaId: -1,
                        IsMultiCell: false,
                        SelectedZoneId: -1,
                        SelectedThingIds: Array.Empty<int>()));
                }
                else
                {
                    if (!cellGroups.TryGetValue(item.DesignatorTypeName, out var list))
                    {
                        list = new List<GridCell>();
                        cellGroups[item.DesignatorTypeName] = list;
                    }
                    list.Add(item.Cell);
                }
            }

            foreach (var kv in cellGroups)
            {
                var all = kv.Value;
                for (int offset = 0; offset < all.Count; offset += maxCells)
                {
                    int take = Math.Min(maxCells, all.Count - offset);
                    var chunk = new GridCell[take];
                    all.CopyTo(offset, chunk, 0, take);
                    result.Add(new DesignatorInvokePayload(
                        epoch,
                        mapId,
                        nextSeq(),
                        kv.Key,
                        BuildDefName: string.Empty,
                        StuffDefName: string.Empty,
                        Rotation: 0,
                        TargetThingId: -1,
                        chunk,
                        SelectedAreaId: -1,
                        IsMultiCell: take > 1,
                        SelectedZoneId: -1,
                        SelectedThingIds: Array.Empty<int>()));
                }
            }
        }

        return result;
    }

    internal static bool ShouldTreatEmptyBlueprintSandboxAsHandled(
        int capturedBuildCount,
        int capturedPlanCount,
        int destroyedTempCount,
        int removedDesignationCount,
        int windowCountBefore,
        int windowCountAfter,
        Designator? selectedBefore,
        Designator? selectedAfter)
    {
        if (capturedBuildCount != 0 || capturedPlanCount != 0 ||
            destroyedTempCount != 0 || removedDesignationCount != 0)
        {
            return false;
        }

        return windowCountAfter > windowCountBefore ||
               !ReferenceEquals(selectedAfter, selectedBefore);
    }

    private static int[] CaptureSelectedThingIds() => EntityLookup.CaptureSelectedThingIds();
    private static int CaptureSelectedZoneId() => Find.Selector?.SelectedZone?.ID ?? -1;
}
