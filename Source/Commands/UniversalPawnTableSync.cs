using System.Reflection;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Universal synchronizer for all concrete <see cref="PawnColumnWorker_Checkbox"/> subclasses
/// across vanilla/DLC (e.g., <c>AnimalDig</c>, <c>AnimalForage</c>, <c>Sterilize</c>) and third-party
/// PawnTable mods (e.g., <c>Milira</c>, <c>Numbers</c>, <c>WorkTab</c>), excluding workers already
/// handled by dedicated designator/animal hooks in <see cref="RenameAndAnimalSync"/>.
/// </summary>
public static class UniversalPawnTableSync
{
    private static readonly MethodInfo? BaseSetValueMethod =
        AccessTools.Method(typeof(PawnColumnWorker_Checkbox), "SetValue", new[] { typeof(Pawn), typeof(bool), typeof(PawnTable) });
    private static readonly FieldInfo? MainTabTableField =
        typeof(MainTabWindow_PawnTable).GetField("table", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly Dictionary<string, PawnColumnWorker_Checkbox?> FallbackWorkerCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, (PawnColumnWorker? Worker, MethodInfo? SetValue)> FallbackTwoArgWorkerCache = new(StringComparer.Ordinal);
    private static bool _patched;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        var prefix = new HarmonyMethod(typeof(UniversalPawnTableSync), nameof(CheckboxWorker_SetValue_Prefix));
        var postfix = new HarmonyMethod(typeof(UniversalPawnTableSync), nameof(CheckboxWorker_SetValue_Postfix));
        var patchedMethods = new HashSet<MethodInfo>();

        foreach (var workerType in typeof(PawnColumnWorker_Checkbox).AllSubclasses())
        {
            if (workerType.IsAbstract || IsExcludedCheckboxWorkerType(workerType))
                continue;

            var setValue = AccessTools.Method(workerType, "SetValue", new[] { typeof(Pawn), typeof(bool), typeof(PawnTable) })?.GetDeclaredMember();
            if (setValue == null || setValue.IsAbstract || !patchedMethods.Add(setValue))
                continue;

            // Do not patch a shared base SetValue if an excluded subclass shares that exact MethodInfo.
            if (IsSharedWithExcludedSubclass(setValue))
                continue;

            try
            {
                harmony.Patch(setValue, prefix: prefix, postfix: postfix);
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimStream.Commands] Skip PawnColumnWorker_Checkbox patch {workerType.FullName}: {ex.Message}");
            }
        }

        // ARCH-U11: Scan non-core PawnColumnWorker subclasses for 2-arg SetValue(Pawn, bool/int) and DoCell row clicks
        var twoBoolPre = new HarmonyMethod(typeof(UniversalPawnTableSync), nameof(TwoArgBoolWorker_SetValue_Prefix));
        var twoBoolPost = new HarmonyMethod(typeof(UniversalPawnTableSync), nameof(TwoArgBoolWorker_SetValue_Postfix));
        var twoIntPre = new HarmonyMethod(typeof(UniversalPawnTableSync), nameof(TwoArgIntWorker_SetValue_Prefix));
        var twoIntPost = new HarmonyMethod(typeof(UniversalPawnTableSync), nameof(TwoArgIntWorker_SetValue_Postfix));
        var doCellPre = new HarmonyMethod(typeof(UniversalPawnTableSync), nameof(ModColumnWorker_DoCell_Prefix));
        var doCellPost = new HarmonyMethod(typeof(UniversalPawnTableSync), nameof(ModColumnWorker_DoCell_Postfix));
        var patchedTwoArg = new HashSet<MethodInfo>();
        var patchedDoCell = new HashSet<MethodInfo>();

        foreach (var workerType in typeof(PawnColumnWorker).AllSubclasses())
        {
            if (workerType.IsAbstract || !ThingScribeSerializer.IsNonCoreModType(workerType))
                continue;

            if (!typeof(PawnColumnWorker_Checkbox).IsAssignableFrom(workerType))
            {
                var setBool2 = AccessTools.DeclaredMethod(workerType, "SetValue", new[] { typeof(Pawn), typeof(bool) });
                if (setBool2 != null && !setBool2.IsAbstract && patchedTwoArg.Add(setBool2))
                {
                    try { harmony.Patch(setBool2, prefix: twoBoolPre, postfix: twoBoolPost); }
                    catch (Exception ex) { Log.Warning($"[RimStream.Commands] Skip 2-arg bool PawnColumnWorker {workerType.FullName}: {ex.Message}"); }
                }

                var setInt2 = AccessTools.DeclaredMethod(workerType, "SetValue", new[] { typeof(Pawn), typeof(int) });
                if (setInt2 != null && !setInt2.IsAbstract && patchedTwoArg.Add(setInt2))
                {
                    try { harmony.Patch(setInt2, prefix: twoIntPre, postfix: twoIntPost); }
                    catch (Exception ex) { Log.Warning($"[RimStream.Commands] Skip 2-arg int PawnColumnWorker {workerType.FullName}: {ex.Message}"); }
                }
            }

            var doCell = AccessTools.DeclaredMethod(workerType, nameof(PawnColumnWorker.DoCell), new[] { typeof(Rect), typeof(Pawn), typeof(PawnTable) });
            if (doCell != null && !doCell.IsAbstract && patchedDoCell.Add(doCell))
            {
                try { harmony.Patch(doCell, prefix: doCellPre, postfix: doCellPost); }
                catch (Exception ex) { Log.Warning($"[RimStream.Commands] Skip DoCell PawnColumnWorker {workerType.FullName}: {ex.Message}"); }
            }
        }
    }

    public static bool IsExcludedCheckboxWorkerType(Type workerType)
    {
        ArgumentNullException.ThrowIfNull(workerType);
        return typeof(PawnColumnWorker_Designator).IsAssignableFrom(workerType);
    }

    private static bool IsSharedWithExcludedSubclass(MethodInfo candidate)
    {
        if (candidate.DeclaringType == null) return true;
        return candidate.DeclaringType.IsAssignableFrom(typeof(PawnColumnWorker_Designator));
    }

    internal static bool TryApplyAction(in ColonyStateActionPayload act, bool isHost)
    {
        if (act.Kind != ColonyStateActionKind.UniversalPawnColumnCheckbox) return false;
        if (act.TargetId < 0) return false;

        var pawn = ResolvePawnEverywhere(act.MapId, act.TargetId);
        if (pawn == null) return false;

        // ARCH-U11: Support 2-arg SetValue(Pawn, bool/int) encoded via "|2bool" or "|2int" suffix
        if (act.XmlPayload.EndsWith("|2bool", StringComparison.Ordinal) ||
            act.XmlPayload.EndsWith("|2int", StringComparison.Ordinal))
        {
            return TryApplyTwoArgWorker(act, pawn);
        }

        if (BaseSetValueMethod == null) return false;
        var worker = ResolveCheckboxWorker(act.DefName, act.XmlPayload);
        if (worker == null || IsExcludedCheckboxWorkerType(worker.GetType()))
            return false;

        bool desired = act.IntParam != 0;
        PawnTable? activeTable = FindOpenPawnTable();
        try
        {
            BaseSetValueMethod.Invoke(worker, new object?[] { pawn, desired, activeTable });
            activeTable?.SetDirty();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Commands] UniversalPawnColumnCheckbox apply failed ({act.DefName}/{act.XmlPayload}): {ex.Message}");
            return false;
        }
    }

    private static bool TryApplyTwoArgWorker(in ColonyStateActionPayload act, Pawn pawn)
    {
        bool isBool = act.XmlPayload.EndsWith("|2bool", StringComparison.Ordinal);
        string typeFullName = act.XmlPayload.Substring(0, act.XmlPayload.Length - (isBool ? 6 : 5));
        string cacheKey = act.XmlPayload;
        if (!FallbackTwoArgWorkerCache.TryGetValue(cacheKey, out var entry))
        {
            PawnColumnWorker? w = null;
            MethodInfo? m = null;
            if (!string.IsNullOrEmpty(act.DefName))
            {
                var colDef = DefDatabase<PawnColumnDef>.GetNamedSilentFail(act.DefName);
                w = colDef?.Worker;
            }
            if (w == null && !string.IsNullOrEmpty(typeFullName))
            {
                var t = ThingScribeSerializer.ResolveTypeInLoadedAssemblies(typeFullName);
                if (t != null && !t.IsAbstract && typeof(PawnColumnWorker).IsAssignableFrom(t) && ThingScribeSerializer.IsNonCoreModType(t))
                {
                    try { w = Activator.CreateInstance(t) as PawnColumnWorker; } catch { }
                }
            }
            if (w != null)
            {
                m = AccessTools.Method(w.GetType(), "SetValue", new[] { typeof(Pawn), isBool ? typeof(bool) : typeof(int) });
            }
            entry = (w, m);
            FallbackTwoArgWorkerCache[cacheKey] = entry;
        }

        if (entry.Worker == null || entry.SetValue == null) return false;
        try
        {
            object arg = isBool ? (object)(act.IntParam != 0) : act.IntParam;
            entry.SetValue.Invoke(entry.Worker, new[] { pawn, arg });
            FindOpenPawnTable()?.SetDirty();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Commands] Two-arg PawnColumnWorker apply failed ({act.DefName}/{typeFullName}): {ex.Message}");
            return false;
        }
    }

    private static bool TwoArgBoolWorker_SetValue_Prefix(PawnColumnWorker __instance, Pawn __0, bool __1)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || __instance == null || __0 == null) return true;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;
        string workerTypeName = (__instance.GetType().FullName ?? __instance.GetType().Name) + "|2bool";
        ColonyStateSync.SendClientStateAction(__0.MapHeld?.uniqueID ?? -1, ColonyStateActionKind.UniversalPawnColumnCheckbox,
            __0.thingIDNumber, __1 ? 1 : 0, __instance.def?.defName ?? string.Empty, workerTypeName);
        return false;
    }

    private static void TwoArgBoolWorker_SetValue_Postfix(PawnColumnWorker __instance, Pawn __0, bool __1)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !ColonyStateSync.CanBroadcastFromHost) return;
        if (__instance == null || __0 == null) return;
        string workerTypeName = (__instance.GetType().FullName ?? __instance.GetType().Name) + "|2bool";
        ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
            RimStreamSession.HostEpoch, __0.MapHeld?.uniqueID ?? -1, 0,
            ColonyStateActionKind.UniversalPawnColumnCheckbox, __0.thingIDNumber, __1 ? 1 : 0,
            __instance.def?.defName ?? string.Empty, workerTypeName));
    }

    private static bool TwoArgIntWorker_SetValue_Prefix(PawnColumnWorker __instance, Pawn __0, int __1)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || __instance == null || __0 == null) return true;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;
        string workerTypeName = (__instance.GetType().FullName ?? __instance.GetType().Name) + "|2int";
        ColonyStateSync.SendClientStateAction(__0.MapHeld?.uniqueID ?? -1, ColonyStateActionKind.UniversalPawnColumnCheckbox,
            __0.thingIDNumber, __1, __instance.def?.defName ?? string.Empty, workerTypeName);
        return false;
    }

    private static void TwoArgIntWorker_SetValue_Postfix(PawnColumnWorker __instance, Pawn __0, int __1)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !ColonyStateSync.CanBroadcastFromHost) return;
        if (__instance == null || __0 == null) return;
        string workerTypeName = (__instance.GetType().FullName ?? __instance.GetType().Name) + "|2int";
        ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
            RimStreamSession.HostEpoch, __0.MapHeld?.uniqueID ?? -1, 0,
            ColonyStateActionKind.UniversalPawnColumnCheckbox, __0.thingIDNumber, __1,
            __instance.def?.defName ?? string.Empty, workerTypeName));
    }

    private readonly struct DoCellCompSnap
    {
        public readonly Pawn? Pawn;
        public readonly List<ExposableDiffSession.ModCompSnap>? Comps;
        public readonly List<ExposableDiffSession.ModHediffSnap>? Hediffs;
        public readonly bool IsClient;
        public DoCellCompSnap(
            Pawn? pawn,
            List<ExposableDiffSession.ModCompSnap>? comps,
            List<ExposableDiffSession.ModHediffSnap>? hediffs,
            bool isClient)
        {
            Pawn = pawn;
            Comps = comps;
            Hediffs = hediffs;
            IsClient = isClient;
        }
    }

    internal static bool ShouldSnapshotDoCell(Rect cellRect, EventType eventType, Vector2 mousePosition)
    {
        if (eventType != EventType.MouseDown && eventType != EventType.MouseUp)
            return false;
        return cellRect.Contains(mousePosition);
    }

    private static void ModColumnWorker_DoCell_Prefix(Rect __0, Pawn __1, out DoCellCompSnap __state)
    {
        __state = default;
        if (MirrorSyncRuntime.IsApplyingRemote) return;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost) return;

        var ev = Event.current;
        if (ev == null || !ShouldSnapshotDoCell(__0, ev.type, ev.mousePosition)) return;
        if (__1 == null || !__1.Spawned || __1.Map == null) return;

        var comps = ExposableDiffSession.CaptureThingComps(__1, nonCoreOnly: true);
        var hediffs = ExposableDiffSession.CapturePawnHediffs(__1, nonCoreOnly: true);
        if (comps.Count > 0 || hediffs.Count > 0)
            __state = new DoCellCompSnap(__1, comps, hediffs, isClient);
    }

    private static void ModColumnWorker_DoCell_Postfix(DoCellCompSnap __state)
    {
        if (__state.Pawn == null || !__state.Pawn.Spawned || __state.Pawn.Map == null)
            return;
        if (MirrorSyncRuntime.IsApplyingRemote)
            return;
        if (__state.IsClient && !MirrorWorldBootstrap.IsCurrentGameMirror)
            return;
        if (!__state.IsClient && !ColonyStateSync.CanBroadcastFromHost)
            return;

        int mapId = __state.Pawn.Map.uniqueID;
        if (__state.Comps != null)
        {
            ExposableDiffSession.FlushThingCompsDiff(
                mapId, __state.Pawn, __state.Comps, __state.IsClient, advanceBaseline: false, nonCoreOnlyOnPawn: true);
        }
        if (__state.Hediffs != null)
        {
            ExposableDiffSession.FlushPawnHediffsDiff(
                mapId, __state.Pawn, __state.Hediffs, __state.IsClient, advanceBaseline: false, detectAddedNonCoreHediffs: false);
        }
    }
    private static bool CheckboxWorker_SetValue_Prefix(
        PawnColumnWorker_Checkbox __instance,
        Pawn __0,
        bool __1)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || __instance == null || __0 == null)
            return true;
        if (IsExcludedCheckboxWorkerType(__instance.GetType()))
            return true;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady)
            return false;

        int mapId = __0.MapHeld?.uniqueID ?? -1;
        string colDefName = __instance.def?.defName ?? string.Empty;
        string workerTypeName = __instance.GetType().FullName ?? __instance.GetType().Name;
        if (string.IsNullOrEmpty(colDefName) && string.IsNullOrEmpty(workerTypeName))
            return false;

        ColonyStateSync.SendClientStateAction(
            mapId,
            ColonyStateActionKind.UniversalPawnColumnCheckbox,
            __0.thingIDNumber,
            __1 ? 1 : 0,
            colDefName,
            workerTypeName);
        return false;
    }

    private static void CheckboxWorker_SetValue_Postfix(
        PawnColumnWorker_Checkbox __instance,
        Pawn __0,
        bool __1)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !ColonyStateSync.CanBroadcastFromHost)
            return;
        if (__instance == null || __0 == null || IsExcludedCheckboxWorkerType(__instance.GetType()))
            return;

        int mapId = __0.MapHeld?.uniqueID ?? -1;
        string colDefName = __instance.def?.defName ?? string.Empty;
        string workerTypeName = __instance.GetType().FullName ?? __instance.GetType().Name;

        ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
            RimStreamSession.HostEpoch,
            mapId,
            0,
            ColonyStateActionKind.UniversalPawnColumnCheckbox,
            __0.thingIDNumber,
            __1 ? 1 : 0,
            colDefName,
            workerTypeName));
    }

    private static Pawn? ResolvePawnEverywhere(int mapId, int pawnId) =>
        EntityLookup.FindPawnEverywhere(mapId, pawnId);

    private static PawnColumnWorker_Checkbox? ResolveCheckboxWorker(string colDefName, string workerTypeFullName)
    {
        if (!string.IsNullOrEmpty(colDefName))
        {
            var colDef = DefDatabase<PawnColumnDef>.GetNamedSilentFail(colDefName);
            if (colDef?.Worker is PawnColumnWorker_Checkbox defWorker)
                return defWorker;
        }

        if (string.IsNullOrEmpty(workerTypeFullName))
            return null;

        if (FallbackWorkerCache.TryGetValue(workerTypeFullName, out var cached))
            return cached;

        PawnColumnWorker_Checkbox? created = null;
        try
        {
            var type = ThingScribeSerializer.ResolveTypeInLoadedAssemblies(workerTypeFullName);
            if (type != null &&
                !type.IsAbstract &&
                typeof(PawnColumnWorker_Checkbox).IsAssignableFrom(type) &&
                !IsExcludedCheckboxWorkerType(type))
            {
                created = Activator.CreateInstance(type) as PawnColumnWorker_Checkbox;
            }
        }
        catch { }

        FallbackWorkerCache[workerTypeFullName] = created;
        return created;
    }

    private static PawnTable? FindOpenPawnTable()
    {
        var windows = Find.WindowStack?.Windows;
        if (windows == null) return null;
        for (int i = windows.Count - 1; i >= 0; i--)
        {
            if (windows[i] is MainTabWindow_PawnTable mtw && MainTabTableField != null)
            {
                return MainTabTableField.GetValue(mtw) as PawnTable;
            }
        }
        return null;
    }
}
