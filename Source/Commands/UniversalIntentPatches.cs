using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimStream.Commands;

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

    internal readonly struct DesignatorStateSnapshot
    {
        public bool Saved { get; init; }
        public bool IsBuild { get; init; }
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
    private static readonly Dictionary<Type, bool> ColorRelayDesignatorTypeCache = new();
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
    public static void RegisterLocalOnlyGizmoPredicate(Func<Command, bool> predicate)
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
    public static bool IsDirectLocalClientCommand(Command? cmd)
    {
        return cmd is Command_Ability or Command_Ritual or Command_SetPlantToGrow || IsBuildCopyCommand(cmd);
    }

    public static bool IsBuildCopyCommand(Command? cmd)
    {
        if (cmd is not Command_Action ca || ca.action == null)
            return false;
        return IsTypeOrNestedIn(ca.action.Method.DeclaringType, typeof(BuildCopyCommandUtility));
    }

    private static bool IsTypeOrNestedIn(Type? candidate, Type target)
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
    public static void RegisterLocalOnlyFloatMenuPredicate(Func<FloatMenuOption, bool> predicate)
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

    public static void ApplyAll(Harmony harmony)
    {
        // 1. FloatMenuMakerMap.GetOptions -> tag generated options with click cell + selected pawns
        var getOptions = AccessTools.Method(typeof(FloatMenuMakerMap), nameof(FloatMenuMakerMap.GetOptions));
        if (getOptions != null)
        {
            harmony.Patch(
                getOptions,
                postfix: new HarmonyMethod(typeof(UniversalIntentPatches), nameof(FloatMenuMakerMap_GetOptions_Postfix)));
        }

        // 2. FloatMenuOption.Chosen -> unified single patch site for mirror-client FloatMenuInvoke (33)
        // AND GenericITabCompSync ITab dropdown diff capture (eliminating duplicate FloatMenuOption.Chosen patch).
        // ARCH-U18a: Priority.First ensures RimStream's mirror-client funnel preempts third-party Prefixes.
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
                        harmony.Patch(m, prefix: cmdPrefix);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[RimStream.Commands] Skip command patch {cmdType.FullName}.ProcessInput: {ex.Message}");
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
                    Log.Warning($"[RimStream.Commands] Skip gizmo right-click patch {cmdType.FullName}: {ex.Message}");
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
        // Priority.Last Postfix restores Designator_Build/Place state clobbered by third-party Postfixes (e.g. NanameFloors) whose Prefix was skipped.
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
                    harmony.Patch(m, prefix: prefix, postfix: postfix);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimStream.Commands] Skip designator patch {desType.FullName}.{m.Name}: {ex.Message}");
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
            FloatMenuOrigins.Remove(opt);
            FloatMenuOrigins.Add(opt, new FloatMenuOrigin
            {
                MapId = map.uniqueID,
                CellX = cell.x,
                CellZ = cell.z,
                PawnIds = pawnIds,
                OptionIndex = i,
                OptionKey = IntentIdentity.OptionKey(opt)
            });
        }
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

        var map = Find.CurrentMap;
        if (map == null) return;
        int[] selectedIds = CaptureSelectedThingIds();
        int selectedZoneId = selectedIds.Length == 0 ? CaptureSelectedZoneId() : -1;
        if (selectedIds.Length == 0 && selectedZoneId < 0) return;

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
                MapId = map.uniqueID,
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

    [HarmonyPriority(Priority.First)]
    private static bool FloatMenuOption_Chosen_Prefix(FloatMenuOption __instance, out object? __state)
    {
        __state = null;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            __state = GenericITabCompSync.BeginDropdownOptionCapture(__instance);
            return true;
        }
        if (_localReplayDepth > 0)
        {
            __state = GenericITabCompSync.BeginDropdownOptionCapture(__instance);
            return true;
        }
        if (__instance == null || __instance.Disabled) return false;
        if (ShouldAllowLocalOnlyFloatMenu(__instance))
        {
            __state = GenericITabCompSync.BeginDropdownOptionCapture(__instance);
            return true;
        }

        if (FloatMenuOrigins.TryGetValue(__instance, out var origin))
        {
            if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;

            long epoch = RimStreamSession.HostEpoch;
            if (epoch <= 0) return false;

            string label = __instance.Label ?? string.Empty;
            if (string.IsNullOrEmpty(label)) return false;

            int seq = UniversalIntentRouter.Shared.NextClientSequence();
            var payload = new FloatMenuInvokePayload(
                epoch, origin.MapId, seq, origin.CellX, origin.CellZ, origin.PawnIds, label, origin.OptionIndex,
                origin.OptionKey, IntentIdentity.Language);
            byte[] bytes = UniversalIntentProtocol.EncodeFloatMenu(payload);
            RimStreamSession.TrySendToHost(PacketType.FloatMenuInvoke, bytes);
            return false;
        }

        if (RightClickGizmoOrigins.TryGetValue(__instance, out var rcOrigin))
        {
            if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;

            long epoch = RimStreamSession.HostEpoch;
            if (epoch <= 0) return false;

            string optionLabel = __instance.Label ?? string.Empty;
            if (string.IsNullOrEmpty(optionLabel)) return false;

            int seq = UniversalIntentRouter.Shared.NextClientSequence();
            var payload = new GizmoInvokePayload(
                epoch, rcOrigin.MapId, seq, rcOrigin.SelectedThingIds,
                rcOrigin.GizmoTypeName, rcOrigin.GizmoLabel, rcOrigin.GizmoOrder,
                HasTarget: false, TargetCellX: 0, TargetCellZ: 0, TargetThingId: -1,
                IsRightClick: true, RightClickOptionIndex: rcOrigin.OptionIndex, RightClickOptionLabel: optionLabel,
                SelectedZoneId: rcOrigin.SelectedZoneId, CommandKey: rcOrigin.CommandKey,
                OptionKey: rcOrigin.OptionKey, LanguageKey: IntentIdentity.Language);
            ClearInspectSuppressionFor(rcOrigin.SelectedThingIds);
            byte[] bytes = UniversalIntentProtocol.EncodeGizmo(payload);
            RimStreamSession.TrySendToHost(PacketType.GizmoInvoke, bytes);
            return false;
        }

        // Non-map FloatMenu (e.g., pure UI/ITab dropdown or client-replayed RemotePrompt): allow locally & capture ITab comp diffs.
        __state = GenericITabCompSync.BeginDropdownOptionCapture(__instance);
        return true;
    }

    private static void FloatMenuOption_Chosen_Postfix(object? __state)
    {
        GenericITabCompSync.EndDropdownOptionCapture(__state);
    }

    [HarmonyPriority(Priority.First)]
    private static bool Command_ProcessInput_Prefix(Command __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (_localReplayDepth > 0) return true;
        if (__instance is Designator) return true;
        if (__instance == null) return false;
        if (ShouldAllowLocalOnlyGizmo(__instance)) return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;
        if (__instance.Disabled) return false;

        var map = Find.CurrentMap;
        if (map == null) return false;

        int[] selectedIds = CaptureSelectedThingIds();
        int selectedZoneId = selectedIds.Length == 0 ? CaptureSelectedZoneId() : -1;
        if (selectedIds.Length == 0 && selectedZoneId < 0) return true;

        string typeName = __instance.GetType().FullName ?? __instance.GetType().Name;
        string label = __instance.Label ?? __instance.defaultLabel ?? string.Empty;

        // All Command_Ability inputs (local 1-step, 2-step DestinationSelector like Skip, self-cast,
        // and world-map targeting like Farskip), Command_Ritual setup dialogs (Ideology rituals and
        // Odyssey Precept_GravshipLaunch / Dialog_BeginGravshipLaunch), and BuildCopyCommandUtility
        // local designator selectors run directly on the Mirror Client.
        if (IsDirectLocalClientCommand(__instance))
            return true;
        if (__instance is Command_VerbTarget { verb.Targetable: true } or Command_Target)
        {
            _pendingTargetedGizmo = new PendingTargetedGizmo
            {
                MapId = map.uniqueID,
                SelectedThingIds = selectedIds,
                SelectedZoneId = selectedZoneId,
                GizmoTypeName = typeName,
                GizmoLabel = label,
                GizmoOrder = __instance.Order,
                CommandKey = IntentIdentity.CommandKey(__instance)
            };
            return true;
        }

        long epoch = RimStreamSession.HostEpoch;
        if (epoch <= 0) return false;

        // GizmoGridDrawer invokes ProcessInput once per grouped gizmo on multi-select in the same frame.
        // Deduplicate per frame so the host receives a single GizmoInvoke for the full selection.
        int frame = RealTime.frameCount;
        string dedupKey = $"{typeName}|{label}|{__instance.Order}|{selectedZoneId}";
        if (frame == _lastGizmoFrame && string.Equals(dedupKey, _lastGizmoKey, StringComparison.Ordinal))
            return false;
        _lastGizmoFrame = frame;
        _lastGizmoKey = dedupKey;

        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        var payload = new GizmoInvokePayload(
            epoch, map.uniqueID, seq, selectedIds, typeName, label, __instance.Order,
            HasTarget: false, TargetCellX: 0, TargetCellZ: 0, TargetThingId: -1,
            SelectedZoneId: selectedZoneId, CommandKey: IntentIdentity.CommandKey(__instance), LanguageKey: IntentIdentity.Language);
        ClearInspectSuppressionFor(selectedIds);
        byte[] bytes = UniversalIntentProtocol.EncodeGizmo(payload);
        RimStreamSession.TrySendToHost(PacketType.GizmoInvoke, bytes);
        return false;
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

    private static void Targeter_ClearPendingConfirmation()
    {
        if (MirrorWorldBootstrap.IsCurrentGameMirror) _pendingTargetedGizmo = null;
    }

    private static void SendGizmoTarget(LocalTargetInfo target)
    {
        var pending = _pendingTargetedGizmo;
        _pendingTargetedGizmo = null;
        if (pending == null || !target.IsValid || !MirrorWorldBootstrap.IsMirrorWorldReady) return;

        long epoch = RimStreamSession.HostEpoch;
        if (epoch <= 0 || Find.CurrentMap?.uniqueID != pending.MapId) return;
        int targetThingId = target.Thing?.thingIDNumber ?? -1;

        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        var payload = new GizmoInvokePayload(
            epoch, pending.MapId, seq, pending.SelectedThingIds,
            pending.GizmoTypeName, pending.GizmoLabel, pending.GizmoOrder,
            HasTarget: true, TargetCellX: target.Cell.x, TargetCellZ: target.Cell.z, TargetThingId: targetThingId,
            SelectedZoneId: pending.SelectedZoneId, CommandKey: pending.CommandKey, LanguageKey: IntentIdentity.Language);
        byte[] bytes = UniversalIntentProtocol.EncodeGizmo(payload);
        RimStreamSession.TrySendToHost(PacketType.GizmoInvoke, bytes);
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
        return new DesignatorStateSnapshot
        {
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
        if (__runOriginal || !__state.Saved || __instance == null) return;
        RestoreDesignatorState(__instance, __state);
    }

    [HarmonyPriority(Priority.First)]
    private static bool Designator_DesignateSingleCell_Prefix(Designator __instance, IntVec3 __0, out DesignatorStateSnapshot __state)
    {
        __state = default;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (_blueprintExpandDepth > 0 || _colorRelayCaptureDepth > 0) return true;
        var captured = CaptureDesignatorState(__instance);
        if (!MirrorWorldBootstrap.IsMirrorWorldReady)
        {
            __state = captured;
            return false;
        }
        if (__instance == null)
        {
            __state = captured;
            return false;
        }
        if (__instance is DesignatorWithEyedropper && Traverse.Create(__instance).Field("eyedropMode").GetValue<bool>())
            return true;

        __state = captured;
        var map = __instance.Map ?? Find.CurrentMap;
        if (map == null || !__0.InBounds(map)) return false;

        long epoch = RimStreamSession.HostEpoch;
        if (epoch > 0)
        {
            if (IsExpandableBlueprintDesignator(__instance) &&
                TryExpandAndSendBlueprintDesignator(map, epoch, () => __instance.DesignateSingleCell(__0)))
            {
                return false;
            }
            if (IsClientColorRelayDesignator(__instance))
            {
                RunClientColorRelayCapture(() => __instance.DesignateSingleCell(__0));
                return false;
            }
            SendDesignator(__instance, map.uniqueID, epoch, targetThingId: -1, new[] { new GridCell(__0.x, __0.z) });
            // PLAY-48: Vanilla Designator_Install.DesignateSingleCell calls Find.DesignatorManager.Deselect()
            // after placing the one-shot install/reinstall blueprint; mirror that local cursor cleanup on Client
            // only when the clicked cell passes CanDesignateCell.
            if (__instance is Designator_Install && __instance.CanDesignateCell(__0).Accepted)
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
        var captured = CaptureDesignatorState(__instance);
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || __instance == null || __0 == null)
        {
            __state = captured;
            return false;
        }

        if (__instance is DesignatorWithEyedropper && Traverse.Create(__instance).Field("eyedropMode").GetValue<bool>())
            return true;

        __state = captured;
        var map = __instance.Map ?? Find.CurrentMap;
        long epoch = RimStreamSession.HostEpoch;
        if (map == null || epoch <= 0) return false;

        var rawCells = new List<IntVec3>();
        var cellList = new List<GridCell>();
        foreach (var c in __0)
        {
            if (!c.InBounds(map)) continue;
            if (cellList.Count >= UniversalIntentProtocol.MaxDesignatorCells)
            {
                Messages.Message("RimStream_SelectionTooLarge".Translate(), MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            rawCells.Add(c);
            cellList.Add(new GridCell(c.x, c.z));
        }
        if (cellList.Count == 0) return false;

        if (IsExpandableBlueprintDesignator(__instance) &&
            TryExpandAndSendBlueprintDesignator(map, epoch, () => __instance.DesignateMultiCell(rawCells)))
        {
            return false;
        }
        if (IsClientColorRelayDesignator(__instance))
        {
            RunClientColorRelayCapture(() => __instance.DesignateMultiCell(rawCells));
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
        if (_colorRelayCaptureDepth > 0) return true;
        __state = CaptureDesignatorState(__instance);
        if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;
        if (__instance == null || __0 == null) return false;

        var map = __instance.Map ?? __0.Map ?? Find.CurrentMap;
        long epoch = RimStreamSession.HostEpoch;
        if (map == null || epoch <= 0) return false;

        if (IsClientColorRelayDesignator(__instance))
        {
            RunClientColorRelayCapture(() => __instance.DesignateThing(__0));
            return false;
        }

        SendDesignator(__instance, map.uniqueID, epoch, targetThingId: __0.thingIDNumber, Array.Empty<GridCell>());
        return false;
    }

    private static void SendDesignator(Designator designator, int mapId, long epoch, int targetThingId, GridCell[] cells, bool isMultiCell = false)
    {
        string typeName = designator.GetType().FullName ?? designator.GetType().Name;
        string buildDef = string.Empty;
        string stuffDef = string.Empty;
        byte rot = 0;
        int selectedAreaId = -1;

        if (designator is Designator_Place placement)
        {
            buildDef = placement.PlacingDef?.defName ?? string.Empty;
            stuffDef = placement.StuffDef?.defName ?? string.Empty;
            var placingRot = Traverse.Create(placement).Field("placingRot").GetValue<Rot4>();
            rot = placingRot.AsByte;
        }
        else if (designator is Designator_AreaAllowed)
        {
            selectedAreaId = Designator_AreaAllowed.SelectedArea?.ID ?? -1;
            if (selectedAreaId < 0) return;
        }
        else if (designator is Designator_Paint || designator is Designator_Plan_Add)
        {
            var colorDef = Traverse.Create(designator).Field("colorDef").GetValue<ColorDef>();
            stuffDef = colorDef?.defName ?? string.Empty;
        }

        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        int selectedZoneId = Find.Selector?.SelectedZone?.ID ?? -1;
        var payload = new DesignatorInvokePayload(
            epoch, mapId, seq, typeName, buildDef, stuffDef, rot, targetThingId, cells,
            selectedAreaId, isMultiCell, selectedZoneId, CaptureSelectedThingIds());
        byte[] bytes = UniversalIntentProtocol.EncodeDesignator(payload);
        if (!RimStreamSession.TrySendToHost(PacketType.DesignatorInvoke, bytes))
            Messages.Message("RimStream_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false);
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
            Log.Warning($"[RimStream] Color relay Designator local capture threw: {ex.Message}");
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
            fullName.IndexOf(".Planning.", StringComparison.OrdinalIgnoreCase) >= 0;

        if (!isBlueprintOrPlan)
        {
            for (Type? cur = type; cur != null && cur != typeof(Designator) && cur != typeof(object); cur = cur.BaseType)
            {
                var fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < fields.Length; i++)
                {
                    if (fields[i].FieldType.Name.IndexOf("Blueprint", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        isBlueprintOrPlan = true;
                        break;
                    }
                }
                if (isBlueprintOrPlan) break;
            }
        }

        ExpandableBlueprintTypeCache[type] = isBlueprintOrPlan;
        return isBlueprintOrPlan;
    }

    private static bool TryExpandAndSendBlueprintDesignator(Map map, long epoch, Action localRun)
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

        int windowCountBefore = Find.UIRoot != null ? (Find.WindowStack?.Count ?? 0) : 0;
        Designator? selectedBefore = Find.MapUI != null ? Find.DesignatorManager?.SelectedDesignator : null;

        _blueprintExpandDepth++;
        try
        {
            InvokeWithFallbackGuiEvent(localRun);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream] Blueprint Designator local expansion threw: {ex.Message}");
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
        var toRemoveDes = new List<Designation>();
        var afterDes = map.designationManager?.AllDesignations;
        if (afterDes != null)
        {
            for (int i = 0; i < afterDes.Count; i++)
            {
                var des = afterDes[i];
                if (des == null || beforeDesignations.Contains(des)) continue;
                // Always clean up every designation added during client-local blueprint sandbox expansion.
                toRemoveDes.Add(des);
                if ((des.def == DesignationDefOf.Plan ||
                     (des.def?.defName != null && des.def.defName.StartsWith("Plan", StringComparison.Ordinal))) &&
                    des.target.IsValid && des.target.Cell.IsValid)
                {
                    capturedPlans.Add((
                        des.colorDef?.defName ?? string.Empty,
                        new GridCell(des.target.Cell.x, des.target.Cell.z)));
                }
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

        int windowCountAfter = Find.UIRoot != null ? (Find.WindowStack?.Count ?? 0) : 0;
        Designator? selectedAfter = Find.MapUI != null ? Find.DesignatorManager?.SelectedDesignator : null;

        if (ShouldTreatEmptyBlueprintSandboxAsHandled(
                capturedBuilds.Count,
                capturedPlans.Count,
                toDestroy.Count,
                toRemoveDes.Count,
                windowCountBefore,
                windowCountAfter,
                selectedBefore,
                selectedAfter))
        {
            return true;
        }

        if (capturedBuilds.Count == 0 && capturedPlans.Count == 0)
            return false;

        var payloads = BuildBatchedBlueprintPayloads(
            epoch,
            map.uniqueID,
            capturedBuilds,
            capturedPlans,
            () => UniversalIntentRouter.Shared.NextClientSequence());

        for (int i = 0; i < payloads.Count; i++)
        {
            byte[] bytes = UniversalIntentProtocol.EncodeDesignator(payloads[i]);
            if (!RimStreamSession.TrySendToHost(PacketType.DesignatorInvoke, bytes))
            {
                Messages.Message("RimStream_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false);
                break;
            }
        }
        return true;
    }

    internal static List<DesignatorInvokePayload> BuildBatchedBlueprintPayloads(
        long epoch,
        int mapId,
        IReadOnlyList<(string BuildDef, string StuffDef, byte Rot, GridCell Cell)> builds,
        IReadOnlyList<(string ColorDef, GridCell Cell)> plans,
        Func<int> nextSeq)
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
