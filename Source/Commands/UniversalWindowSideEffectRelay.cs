using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Intercepts world-mutating side effects (IncidentWorker, DropPodUtility, GenSpawn, TradeUtility)
/// triggered inside active non-core Mod windows on Mirror Clients and executes them authoritatively on Host.
/// </summary>
public static class UniversalWindowSideEffectRelay
{
    internal enum IncidentTargetKind : byte
    {
        Map = 0,
        World = 1,
        WorldObject = 2
    }

    internal readonly record struct IncidentParmsPayload(
        IncidentTargetKind TargetKind,
        int TargetId,
        float Points,
        int FactionLoadId,
        bool Forced,
        IntVec3 SpawnCenter,
        string CustomLetterLabel,
        string CustomLetterText,
        bool BypassStorytellerSettings,
        bool SendLetter,
        bool Silent,
        byte SpawnRotation,
        int PodOpenDelay);

    internal readonly record struct WindowSpawnBatchPayload(
        byte Mode,
        int CellX,
        int CellZ,
        byte RotByte,
        int OpenDelay,
        bool CanInstaDrop,
        bool LeaveSlag,
        bool CanRoofPunch,
        bool Forbid,
        bool AllowFogged,
        int FactionLoadId,
        byte WipeModeByte,
        bool ForbidLeavings,
        IReadOnlyList<string> ThingXmls);

    private readonly record struct PendingWindowDirectSpawn(
        Thing NewThing,
        IntVec3 Loc,
        Map Map,
        Rot4 Rot,
        WipeMode WipeMode,
        bool ForbidLeavings);

    internal const int MaxDropPodThingsPerBatch = 64;
    internal const int MaxDropPodBatchXmlBytes = 384 * 1024;

    private static readonly FieldInfo? ThingMapIndexOrStateField =
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly List<PendingWindowDirectSpawn> PendingWindowDirectSpawns = new();
    private static bool _patched;
    private static Window? _activeModWindow;
    private static bool _capturedActionThisGuiFrame;
    private static int _inDropPodCaptureDepth;

    public static void EnsurePatched(Harmony harmony)
    {
        if (_patched && IsStillPatched()) return;
        _patched = true;

        var innerGui = AccessTools.DeclaredMethod(typeof(Window), "InnerWindowOnGUI", new[] { typeof(int) });
        if (innerGui != null && !IsMethodPatchedByThis(innerGui))
        {
            harmony.Patch(
                innerGui,
                prefix: new HarmonyMethod(typeof(UniversalWindowSideEffectRelay), nameof(Window_InnerWindowOnGUI_Prefix)),
                finalizer: new HarmonyMethod(typeof(UniversalWindowSideEffectRelay), nameof(Window_InnerWindowOnGUI_Finalizer)));
        }

        var incidentTryExec = AccessTools.DeclaredMethod(typeof(IncidentWorker), nameof(IncidentWorker.TryExecute), new[] { typeof(IncidentParms) });
        if (incidentTryExec != null && !IsMethodPatchedByThis(incidentTryExec))
        {
            harmony.Patch(
                incidentTryExec,
                prefix: new HarmonyMethod(typeof(UniversalWindowSideEffectRelay), nameof(IncidentWorker_TryExecute_Prefix)));
        }

        var dropThings = AccessTools.DeclaredMethod(
            typeof(DropPodUtility),
            nameof(DropPodUtility.DropThingsNear),
            new[]
            {
                typeof(IntVec3), typeof(Map), typeof(IEnumerable<Thing>), typeof(int),
                typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(Faction)
            });
        if (dropThings != null && !IsMethodPatchedByThis(dropThings))
        {
            harmony.Patch(
                dropThings,
                prefix: new HarmonyMethod(typeof(UniversalWindowSideEffectRelay), nameof(DropPodUtility_DropThingsNear_Prefix)));
        }

        var genSpawn = AccessTools.DeclaredMethod(
            typeof(GenSpawn),
            nameof(GenSpawn.Spawn),
            new[]
            {
                typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4),
                typeof(WipeMode), typeof(bool), typeof(bool)
            });
        if (genSpawn != null && !IsMethodPatchedByThis(genSpawn))
        {
            harmony.Patch(
                genSpawn,
                prefix: new HarmonyMethod(typeof(UniversalWindowSideEffectRelay), nameof(GenSpawn_Spawn_Prefix)));
        }

        var launchThings = AccessTools.DeclaredMethod(
            typeof(TradeUtility),
            nameof(TradeUtility.LaunchThingsOfType),
            new[] { typeof(ThingDef), typeof(int), typeof(Map), typeof(TradeShip) });
        if (launchThings != null && !IsMethodPatchedByThis(launchThings))
        {
            harmony.Patch(
                launchThings,
                prefix: new HarmonyMethod(typeof(UniversalWindowSideEffectRelay), nameof(TradeUtility_LaunchThingsOfType_Prefix)));
        }
    }

    private static bool IsStillPatched()
    {
        var innerGui = AccessTools.DeclaredMethod(typeof(Window), "InnerWindowOnGUI", new[] { typeof(int) });
        return innerGui != null && IsMethodPatchedByThis(innerGui);
    }

    private static bool IsMethodPatchedByThis(MethodBase method)
    {
        var info = Harmony.GetPatchInfo(method);
        if (info == null) return false;
        for (int i = 0; i < info.Prefixes.Count; i++)
        {
            if (info.Prefixes[i].PatchMethod.DeclaringType == typeof(UniversalWindowSideEffectRelay))
                return true;
        }
        return false;
    }

    internal static void ResetForTest()
    {
        CleanupAndClearPendingWindowDirectSpawns();
        _activeModWindow = null;
        _capturedActionThisGuiFrame = false;
        _inDropPodCaptureDepth = 0;
        _patched = false;
    }

    internal static string EncodeIncidentParmsPayload(in IncidentParmsPayload p)
    {
        using var ms = new MemoryStream(128);
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write((byte)1);
            w.Write((byte)p.TargetKind);
            w.Write(p.TargetId);
            w.Write(p.Points);
            w.Write(p.FactionLoadId);
            byte flags = 0;
            if (p.Forced) flags |= 1 << 0;
            if (p.BypassStorytellerSettings) flags |= 1 << 1;
            if (p.SendLetter) flags |= 1 << 2;
            if (p.Silent) flags |= 1 << 3;
            w.Write(flags);
            w.Write(p.SpawnCenter.x);
            w.Write(p.SpawnCenter.y);
            w.Write(p.SpawnCenter.z);
            w.Write(p.SpawnRotation);
            w.Write(p.PodOpenDelay);
            w.Write(p.CustomLetterLabel ?? string.Empty);
            w.Write(p.CustomLetterText ?? string.Empty);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    internal static bool TryDecodeIncidentParmsPayload(string payload, out IncidentParmsPayload decoded)
    {
        decoded = default;
        if (string.IsNullOrWhiteSpace(payload) || payload.Length > ColonyStateProtocol.MaxXmlBytes / 2)
            return false;

        byte[] raw;
        try { raw = Convert.FromBase64String(payload); }
        catch { return false; }

        try
        {
            using var ms = new MemoryStream(raw);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            if (r.ReadByte() != 1) return false;
            byte tk = r.ReadByte();
            if (tk > (byte)IncidentTargetKind.WorldObject) return false;
            int targetId = r.ReadInt32();
            float points = r.ReadSingle();
            if (!float.IsFinite(points)) return false;
            int factionLoadId = r.ReadInt32();
            byte flags = r.ReadByte();
            int sx = r.ReadInt32();
            int sy = r.ReadInt32();
            int sz = r.ReadInt32();
            byte rot = r.ReadByte();
            if (rot > 3) return false;
            int openDelay = r.ReadInt32();
            string letterLabel = r.ReadString();
            string letterText = r.ReadString();
            if (ms.Position != ms.Length) return false;

            decoded = new IncidentParmsPayload(
                (IncidentTargetKind)tk,
                targetId,
                points,
                factionLoadId,
                (flags & (1 << 0)) != 0,
                new IntVec3(sx, sy, sz),
                letterLabel,
                letterText,
                (flags & (1 << 1)) != 0,
                (flags & (1 << 2)) != 0,
                (flags & (1 << 3)) != 0,
                rot,
                openDelay);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryEncodeWindowSpawnBatchPayload(in WindowSpawnBatchPayload p, out string encoded)
    {
        encoded = string.Empty;
        if (p.Mode > 1 || p.RotByte > 3 || p.WipeModeByte > (byte)WipeMode.VanishOrMoveAside)
            return false;
        if (p.ThingXmls == null || p.ThingXmls.Count == 0 || p.ThingXmls.Count > MaxDropPodThingsPerBatch)
            return false;

        int totalXmlBytes = 0;
        for (int i = 0; i < p.ThingXmls.Count; i++)
        {
            string xml = p.ThingXmls[i];
            if (string.IsNullOrEmpty(xml)) return false;
            totalXmlBytes += Encoding.UTF8.GetByteCount(xml);
            if (totalXmlBytes > MaxDropPodBatchXmlBytes) return false;
        }

        byte flags = 0;
        if (p.CanInstaDrop) flags |= 1 << 0;
        if (p.LeaveSlag) flags |= 1 << 1;
        if (p.CanRoofPunch) flags |= 1 << 2;
        if (p.Forbid) flags |= 1 << 3;
        if (p.AllowFogged) flags |= 1 << 4;
        if (p.ForbidLeavings) flags |= 1 << 5;

        var sb = new StringBuilder(totalXmlBytes + p.ThingXmls.Count * 16 + 64);
        sb.Append(string.Create(
            CultureInfo.InvariantCulture,
            $"WSB1|{p.Mode}|{p.CellX}|{p.CellZ}|{p.RotByte}|{p.OpenDelay}|{flags}|{p.FactionLoadId}|{p.WipeModeByte}|{p.ThingXmls.Count}\n"));

        for (int i = 0; i < p.ThingXmls.Count; i++)
        {
            string xml = p.ThingXmls[i];
            sb.Append(xml.Length.ToString(CultureInfo.InvariantCulture)).Append('\n').Append(xml).Append('\n');
        }

        string candidate = sb.ToString();
        if (Encoding.UTF8.GetByteCount(candidate) > ColonyStateProtocol.MaxXmlBytes)
            return false;

        encoded = candidate;
        return true;
    }

    internal static bool TryDecodeWindowSpawnBatchPayload(string payload, out WindowSpawnBatchPayload decoded)
    {
        decoded = default;
        if (string.IsNullOrEmpty(payload) || Encoding.UTF8.GetByteCount(payload) > ColonyStateProtocol.MaxXmlBytes)
            return false;

        int headerEnd = payload.IndexOf('\n');
        if (headerEnd <= 0) return false;

        string[] parts = payload.Substring(0, headerEnd).Split('|');
        if (parts.Length != 10 || !string.Equals(parts[0], "WSB1", StringComparison.Ordinal))
            return false;

        if (!byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte mode) || mode > 1 ||
            !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cellX) ||
            !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cellZ) ||
            !byte.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte rotByte) || rotByte > 3 ||
            !int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int openDelay) ||
            !byte.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte flags) ||
            !int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out int factionLoadId) ||
            !byte.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte wipeModeByte) || wipeModeByte > (byte)WipeMode.VanishOrMoveAside ||
            !int.TryParse(parts[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count <= 0 || count > MaxDropPodThingsPerBatch)
        {
            return false;
        }

        var xmls = new List<string>(count);
        int pos = headerEnd + 1;
        int totalXmlBytes = 0;
        for (int i = 0; i < count; i++)
        {
            if (pos >= payload.Length) return false;
            int lenEnd = payload.IndexOf('\n', pos);
            if (lenEnd <= pos) return false;
            if (!int.TryParse(payload.AsSpan(pos, lenEnd - pos), NumberStyles.Integer, CultureInfo.InvariantCulture, out int charLen) || charLen <= 0)
                return false;
            pos = lenEnd + 1;
            if (pos + charLen >= payload.Length) return false;
            string xml = payload.Substring(pos, charLen);
            pos += charLen;
            if (payload[pos] != '\n') return false;
            pos++;

            totalXmlBytes += Encoding.UTF8.GetByteCount(xml);
            if (totalXmlBytes > MaxDropPodBatchXmlBytes) return false;
            xmls.Add(xml);
        }

        if (pos != payload.Length) return false;

        decoded = new WindowSpawnBatchPayload(
            mode,
            cellX,
            cellZ,
            rotByte,
            openDelay,
            (flags & (1 << 0)) != 0,
            (flags & (1 << 1)) != 0,
            (flags & (1 << 2)) != 0,
            (flags & (1 << 3)) != 0,
            (flags & (1 << 4)) != 0,
            factionLoadId,
            wipeModeByte,
            (flags & (1 << 5)) != 0,
            xmls);
        return true;
    }

    internal static bool TryApplySideEffectScope(in ColonyStateActionPayload act, bool isHost)
    {
        switch (act.IntParam)
        {
            case 6:
            {
                if (!isHost) return true;
                if (string.IsNullOrEmpty(act.DefName)) return false;
                if (!TryDecodeIncidentParmsPayload(act.XmlPayload, out var p)) return false;
                var def = DefDatabase<IncidentDef>.GetNamedSilentFail(act.DefName);
                if (def?.Worker == null) return false;

                IIncidentTarget? target = p.TargetKind switch
                {
                    IncidentTargetKind.Map => EntityLookup.FindMap(p.TargetId) ?? Find.CurrentMap,
                    IncidentTargetKind.World => (IIncidentTarget?)Current.Game?.World ?? Find.CurrentMap,
                    IncidentTargetKind.WorldObject => Current.Game?.World?.worldObjects?.AllWorldObjects?.FirstOrDefault(w => w != null && w.ID == p.TargetId) as IIncidentTarget ?? Find.CurrentMap,
                    _ => Find.CurrentMap
                };
                if (target == null) return false;

                Faction? faction = p.FactionLoadId >= 0
                    ? Current.Game?.World?.factionManager?.AllFactionsListForReading?.FirstOrDefault(f => f != null && f.loadID == p.FactionLoadId)
                    : null;

                var parms = new IncidentParms
                {
                    target = target,
                    points = p.Points,
                    faction = faction,
                    forced = p.Forced,
                    spawnCenter = p.SpawnCenter,
                    spawnRotation = new Rot4(p.SpawnRotation),
                    podOpenDelay = p.PodOpenDelay,
                    bypassStorytellerSettings = p.BypassStorytellerSettings,
                    sendLetter = p.SendLetter,
                    silent = p.Silent,
                    customLetterLabel = string.IsNullOrEmpty(p.CustomLetterLabel) ? null : p.CustomLetterLabel,
                    customLetterText = string.IsNullOrEmpty(p.CustomLetterText) ? null : p.CustomLetterText
                };
                def.Worker.TryExecute(parms);
                return true;
            }
            case 7:
            {
                if (!isHost) return true;
                var map = EntityLookup.FindMap(act.MapId);
                if (map == null) return false;
                if (!TryDecodeWindowSpawnBatchPayload(act.XmlPayload, out var batch)) return false;

                var things = new List<Thing>(batch.ThingXmls.Count);
                for (int i = 0; i < batch.ThingXmls.Count; i++)
                {
                    if (!ThingScribeSerializer.TryDeserializeThing(batch.ThingXmls[i], map, out var thing) || thing == null)
                        continue;
                    ReassignFreshHostThingIds(thing);
                    things.Add(thing);
                }
                if (things.Count == 0) return false;

                var cell = new IntVec3(batch.CellX, 0, batch.CellZ);
                if (batch.Mode == 0)
                {
                    if (!cell.IsValid || !cell.InBounds(map))
                        cell = DropCellFinder.TradeDropSpot(map);
                    Faction? faction = batch.FactionLoadId >= 0
                        ? Current.Game?.World?.factionManager?.AllFactionsListForReading?.FirstOrDefault(f => f != null && f.loadID == batch.FactionLoadId)
                        : null;
                    DropPodUtility.DropThingsNear(
                        cell,
                        map,
                        things,
                        batch.OpenDelay,
                        batch.CanInstaDrop,
                        batch.LeaveSlag,
                        batch.CanRoofPunch,
                        batch.Forbid,
                        batch.AllowFogged,
                        faction);
                    return true;
                }
                else
                {
                    if (!cell.IsValid || !cell.InBounds(map)) return false;
                    var rot = new Rot4(batch.RotByte);
                    var wipeMode = (WipeMode)batch.WipeModeByte;
                    for (int i = 0; i < things.Count; i++)
                    {
                        GenSpawn.Spawn(things[i], cell, map, rot, wipeMode, respawningAfterLoad: false, forbidLeavings: batch.ForbidLeavings);
                    }
                    return true;
                }
            }
            case 8:
            {
                if (!isHost) return true;
                if (act.TargetId <= 0 || string.IsNullOrEmpty(act.DefName)) return false;
                var map = EntityLookup.FindMap(act.MapId);
                if (map == null) return false;
                var resDef = DefDatabase<ThingDef>.GetNamedSilentFail(act.DefName);
                if (resDef == null) return false;
                TradeUtility.LaunchThingsOfType(resDef, act.TargetId, map, null);
                return true;
            }
            default:
                return false;
        }
    }

    internal static void ReassignFreshHostThingIds(Thing? thing, Func<int>? idAllocator = null)
    {
        if (thing == null) return;
        var visitedThings = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
        var visitedHolders = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
        ReassignFreshHostThingIdsCore(thing, idAllocator, visitedThings, visitedHolders);
    }

    private static void ReassignFreshHostThingIdsCore(
        Thing? thing,
        Func<int>? idAllocator,
        HashSet<Thing> visitedThings,
        HashSet<IThingHolder> visitedHolders)
    {
        if (thing == null || !visitedThings.Add(thing)) return;

        if (thing.def == null || thing.def.HasThingIDNumber)
        {
            thing.thingIDNumber = -1;
            if (idAllocator != null)
                thing.thingIDNumber = idAllocator();
            else
                ThingIDMaker.GiveIDTo(thing);
        }

        if (thing is Pawn pawn)
        {
            if (pawn.equipment != null)
            {
                visitedHolders.Add(pawn.equipment);
                var eq = pawn.equipment.AllEquipmentListForReading;
                for (int i = 0; i < eq.Count; i++)
                    ReassignFreshHostThingIdsCore(eq[i], idAllocator, visitedThings, visitedHolders);
            }
            if (pawn.apparel != null)
            {
                visitedHolders.Add(pawn.apparel);
                var ap = pawn.apparel.WornApparel;
                for (int i = 0; i < ap.Count; i++)
                    ReassignFreshHostThingIdsCore(ap[i], idAllocator, visitedThings, visitedHolders);
            }
            if (pawn.inventory?.innerContainer != null)
            {
                visitedHolders.Add(pawn.inventory);
                for (int i = 0; i < pawn.inventory.innerContainer.Count; i++)
                    ReassignFreshHostThingIdsCore(pawn.inventory.innerContainer[i], idAllocator, visitedThings, visitedHolders);
            }
        }

        if (thing is IThingHolder holder)
            TraverseThingHolder(holder, idAllocator, visitedThings, visitedHolders);

        if (thing is ThingWithComps twc && twc.AllComps != null)
        {
            var comps = twc.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                if (comps[i] is IThingHolder compHolder)
                    TraverseThingHolder(compHolder, idAllocator, visitedThings, visitedHolders);
            }
        }
    }

    private static void TraverseThingHolder(
        IThingHolder holder,
        Func<int>? idAllocator,
        HashSet<Thing> visitedThings,
        HashSet<IThingHolder> visitedHolders)
    {
        if (!visitedHolders.Add(holder)) return;

        var held = holder.GetDirectlyHeldThings();
        if (held != null)
        {
            for (int i = 0; i < held.Count; i++)
                ReassignFreshHostThingIdsCore(held[i], idAllocator, visitedThings, visitedHolders);
        }

        var childHolders = new List<IThingHolder>();
        holder.GetChildHolders(childHolders);
        for (int i = 0; i < childHolders.Count; i++)
        {
            if (childHolders[i] != null)
                TraverseThingHolder(childHolders[i], idAllocator, visitedThings, visitedHolders);
        }
    }

    internal static void SimulateModWindowGuiFrameForTest(Window modWindow, Action guiCallback)
    {
        var prev = (_activeModWindow, _capturedActionThisGuiFrame);
        _activeModWindow = modWindow;
        _capturedActionThisGuiFrame = false;
        try
        {
            guiCallback();
            if (_capturedActionThisGuiFrame && !MirrorSyncRuntime.IsApplyingRemote)
            {
                UniversalConfigDialogRelay.FlushTrackedWindowDiffs(_activeModWindow, advanceBaseline: true);
                FlushPendingWindowDirectSpawns();
            }
        }
        finally
        {
            _activeModWindow = prev.Item1;
            _capturedActionThisGuiFrame = prev.Item2;
            if (_activeModWindow == null && PendingWindowDirectSpawns.Count > 0)
            {
                CleanupAndClearPendingWindowDirectSpawns();
            }
        }
    }

    internal static bool InvokeGenSpawnPrefixForTest(
        Thing newThing,
        IntVec3 loc,
        Map map,
        Rot4 rot,
        WipeMode wipeMode,
        bool forbidLeavings,
        out Thing result)
    {
        result = newThing;
        return GenSpawn_Spawn_Prefix(newThing, loc, map, rot, wipeMode, respawningAfterLoad: false, forbidLeavings, ref result);
    }

    internal static bool InvokeLaunchThingsPrefixForTest(ThingDef resDef, int debt, Map map, TradeShip? trader = null) =>
        TradeUtility_LaunchThingsOfType_Prefix(resDef, debt, map, trader);

    private static void Window_InnerWindowOnGUI_Prefix(
        Window __instance,
        out (Window? PrevWin, bool PrevCaptured) __state)
    {
        __state = (_activeModWindow, _capturedActionThisGuiFrame);
        if (__instance != null &&
            MirrorWorldBootstrap.IsCurrentGameMirror &&
            !MirrorSyncRuntime.IsApplyingRemote &&
            ThingScribeSerializer.IsNonCoreModType(__instance.GetType()))
        {
            _activeModWindow = __instance;
            _capturedActionThisGuiFrame = false;
        }
        else
        {
            _activeModWindow = null;
            _capturedActionThisGuiFrame = false;
        }
    }

    private static void Window_InnerWindowOnGUI_Finalizer(
        Window __instance,
        (Window? PrevWin, bool PrevCaptured) __state)
    {
        try
        {
            if (_activeModWindow != null &&
                ReferenceEquals(_activeModWindow, __instance) &&
                _capturedActionThisGuiFrame &&
                !MirrorSyncRuntime.IsApplyingRemote)
            {
                UniversalConfigDialogRelay.FlushTrackedWindowDiffs(_activeModWindow, advanceBaseline: true);
                FlushPendingWindowDirectSpawns();
            }
        }
        finally
        {
            _activeModWindow = __state.PrevWin;
            _capturedActionThisGuiFrame = __state.PrevCaptured;
            if (_activeModWindow == null && PendingWindowDirectSpawns.Count > 0)
            {
                CleanupAndClearPendingWindowDirectSpawns();
            }
        }
    }

    internal static bool ShouldSuppressMirrorModUpdateSideEffect(
        bool isMirrorClient,
        bool isApplyingRemote,
        bool isRunningMirrorModComponentUpdate)
    {
        return isMirrorClient && !isApplyingRemote && isRunningMirrorModComponentUpdate;
    }

    private static bool IncidentWorker_TryExecute_Prefix(IncidentWorker __instance, IncidentParms parms, ref bool __result)
    {
        if (ShouldSuppressMirrorModUpdateSideEffect(
                MirrorWorldBootstrap.IsCurrentGameMirror,
                MirrorSyncRuntime.IsApplyingRemote,
                MirrorClientPatches.IsRunningMirrorModComponentUpdate))
        {
            __result = false;
            return false;
        }
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote || _activeModWindow == null)
            return true;
        if (__instance?.def == null || parms == null)
            return true;

        UniversalConfigDialogRelay.FlushTrackedWindowDiffs(_activeModWindow, advanceBaseline: true);
        _capturedActionThisGuiFrame = true;

        IncidentTargetKind targetKind;
        int targetId;
        int mapId;
        if (parms.target is Map m)
        {
            targetKind = IncidentTargetKind.Map;
            targetId = m.uniqueID;
            mapId = m.uniqueID;
        }
        else if (parms.target is WorldObject wo)
        {
            targetKind = IncidentTargetKind.WorldObject;
            targetId = wo.ID;
            mapId = -1;
        }
        else if (parms.target is World)
        {
            targetKind = IncidentTargetKind.World;
            targetId = 0;
            mapId = -1;
        }
        else
        {
            targetKind = IncidentTargetKind.Map;
            targetId = Find.CurrentMap?.uniqueID ?? -1;
            mapId = targetId;
        }

        var payload = new IncidentParmsPayload(
            targetKind,
            targetId,
            parms.points,
            parms.faction?.loadID ?? -1,
            parms.forced,
            parms.spawnCenter,
            parms.customLetterLabel ?? string.Empty,
            parms.customLetterText ?? string.Empty,
            parms.bypassStorytellerSettings,
            parms.sendLetter,
            parms.silent,
            parms.spawnRotation.AsByte,
            parms.podOpenDelay);

        string encoded = EncodeIncidentParmsPayload(payload);
        ColonyStateSync.EmitStateAction(
            isClient: true,
            mapId,
            ColonyStateActionKind.ModGlobalComponentScribe,
            0,
            6,
            __instance.def.defName ?? string.Empty,
            encoded);

        __result = true;
        return false;
    }

    private static bool DropPodUtility_DropThingsNear_Prefix(
        IntVec3 dropCenter,
        Map map,
        IEnumerable<Thing> things,
        int openDelay,
        bool canInstaDropDuringInit,
        bool leaveSlag,
        bool canRoofPunch,
        bool forbid,
        bool allowFogged,
        Faction? faction)
    {
        if (ShouldSuppressMirrorModUpdateSideEffect(
                MirrorWorldBootstrap.IsCurrentGameMirror,
                MirrorSyncRuntime.IsApplyingRemote,
                MirrorClientPatches.IsRunningMirrorModComponentUpdate))
        {
            if (things != null)
            {
                var toClean = new List<Thing>();
                foreach (var t in things)
                {
                    if (t != null) toClean.Add(t);
                }
                CleanupUnspawnedClientThings(toClean);
            }
            return false;
        }
        if (!MirrorWorldBootstrap.IsCurrentGameMirror ||
            MirrorSyncRuntime.IsApplyingRemote ||
            _activeModWindow == null ||
            _inDropPodCaptureDepth > 0)
        {
            return true;
        }
        if (map == null || things == null)
            return true;

        var thingList = new List<Thing>();
        foreach (var t in things)
        {
            if (t != null) thingList.Add(t);
        }
        if (thingList.Count == 0)
            return true;

        _inDropPodCaptureDepth++;
        try
        {
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(_activeModWindow, advanceBaseline: true);
            _capturedActionThisGuiFrame = true;

            if (thingList.Count > MaxDropPodThingsPerBatch)
            {
                Log.Warning($"[RimStream.Commands] DropThingsNear batch exceeded {MaxDropPodThingsPerBatch} items ({thingList.Count}); suppressing client spawn.");
                CleanupUnspawnedClientThings(thingList);
                return false;
            }

            var xmls = new List<string>(thingList.Count);
            int totalBytes = 0;
            for (int i = 0; i < thingList.Count; i++)
            {
                if (!ThingScribeSerializer.TrySerializeThing(thingList[i], out string xml)) continue;
                totalBytes += Encoding.UTF8.GetByteCount(xml);
                if (totalBytes > MaxDropPodBatchXmlBytes)
                {
                    Log.Warning($"[RimStream.Commands] DropThingsNear batch XML exceeded {MaxDropPodBatchXmlBytes} bytes; suppressing client spawn.");
                    CleanupUnspawnedClientThings(thingList);
                    return false;
                }
                xmls.Add(xml);
            }

            if (xmls.Count > 0)
            {
                var batch = new WindowSpawnBatchPayload(
                    0,
                    dropCenter.x,
                    dropCenter.z,
                    0,
                    openDelay,
                    canInstaDropDuringInit,
                    leaveSlag,
                    canRoofPunch,
                    forbid,
                    allowFogged,
                    faction?.loadID ?? -1,
                    0,
                    false,
                    xmls);
                if (TryEncodeWindowSpawnBatchPayload(batch, out string encoded))
                {
                    ColonyStateSync.EmitStateAction(
                        isClient: true,
                        map.uniqueID,
                        ColonyStateActionKind.ModGlobalComponentScribe,
                        0,
                        7,
                        "DropThingsNear",
                        encoded);
                }
                else
                {
                    Log.Warning("[RimStream.Commands] DropThingsNear failed bounded batch encoding; suppressing client spawn.");
                }
            }

            CleanupUnspawnedClientThings(thingList);
            return false;
        }
        finally
        {
            _inDropPodCaptureDepth--;
        }
    }

    private static bool GenSpawn_Spawn_Prefix(
        Thing newThing,
        IntVec3 loc,
        Map map,
        Rot4 rot,
        WipeMode wipeMode,
        bool respawningAfterLoad,
        bool forbidLeavings,
        ref Thing __result)
    {
        bool isMirrorOrTest = MirrorWorldBootstrap.IsCurrentGameMirror || UniversalConfigDialogRelay.TestEmitOverride != null;
        if (!isMirrorOrTest)
            return true;
        if (ShouldSuppressMirrorModUpdateSideEffect(
                isMirrorOrTest,
                MirrorSyncRuntime.IsApplyingRemote,
                MirrorClientPatches.IsRunningMirrorModComponentUpdate))
        {
            if (newThing == null || map == null || respawningAfterLoad || newThing.Spawned || newThing.Destroyed)
                return true;
            if (newThing is Blueprint || newThing is Frame || newThing is Mote ||
                newThing.def == null || newThing.def.category == ThingCategory.Mote)
            {
                return true;
            }
            CleanupUnspawnedClientThing(newThing);
            __result = newThing;
            return false;
        }
        if (MirrorSyncRuntime.IsApplyingRemote || _activeModWindow == null || _inDropPodCaptureDepth > 0)
            return true;
        if (newThing == null || map == null || respawningAfterLoad || newThing.Spawned || newThing.Destroyed)
            return true;
        if (newThing is Blueprint || newThing is Frame || newThing is Mote ||
            newThing.def == null || newThing.def.category == ThingCategory.Mote)
        {
            return true;
        }

        if (PendingWindowDirectSpawns.Count < MaxDropPodThingsPerBatch)
            PendingWindowDirectSpawns.Add(new PendingWindowDirectSpawn(newThing, loc, map, rot, wipeMode, forbidLeavings));
        else
            CleanupUnspawnedClientThing(newThing);

        _capturedActionThisGuiFrame = true;
        __result = newThing;
        return false;
    }

    private static bool TradeUtility_LaunchThingsOfType_Prefix(
        ThingDef resDef,
        int debt,
        Map map,
        TradeShip? trader)
    {
        bool isMirrorOrTest = MirrorWorldBootstrap.IsCurrentGameMirror || UniversalConfigDialogRelay.TestEmitOverride != null;
        if (!isMirrorOrTest)
            return true;
        if (ShouldSuppressMirrorModUpdateSideEffect(
                isMirrorOrTest,
                MirrorSyncRuntime.IsApplyingRemote,
                MirrorClientPatches.IsRunningMirrorModComponentUpdate))
        {
            return false;
        }
        if (MirrorSyncRuntime.IsApplyingRemote || _activeModWindow == null || trader != null)
            return true;
        if (resDef == null || debt <= 0 || map == null)
            return true;

        UniversalConfigDialogRelay.FlushTrackedWindowDiffs(_activeModWindow, advanceBaseline: true);
        _capturedActionThisGuiFrame = true;
        ColonyStateSync.EmitStateAction(
            isClient: true,
            map.uniqueID,
            ColonyStateActionKind.ModGlobalComponentScribe,
            debt,
            8,
            resDef.defName ?? string.Empty,
            string.Empty);
        return false;
    }

    private static void FlushPendingWindowDirectSpawns()
    {
        if (PendingWindowDirectSpawns.Count == 0)
            return;

        _inDropPodCaptureDepth++;
        try
        {
            for (int i = 0; i < PendingWindowDirectSpawns.Count; i++)
            {
                var p = PendingWindowDirectSpawns[i];
                if (p.NewThing == null || p.NewThing.Destroyed || p.Map == null || p.NewThing.def == null)
                    continue;

                if (ThingScribeSerializer.TrySerializeThing(p.NewThing, out string xml) &&
                    Encoding.UTF8.GetByteCount(xml) <= MaxDropPodBatchXmlBytes)
                {
                    var batch = new WindowSpawnBatchPayload(
                        1,
                        p.Loc.x,
                        p.Loc.z,
                        p.Rot.AsByte,
                        0,
                        false,
                        false,
                        false,
                        false,
                        false,
                        -1,
                        (byte)p.WipeMode,
                        p.ForbidLeavings,
                        new[] { xml });
                    if (TryEncodeWindowSpawnBatchPayload(batch, out string encoded))
                    {
                        ColonyStateSync.EmitStateAction(
                            isClient: true,
                            p.Map.uniqueID,
                            ColonyStateActionKind.ModGlobalComponentScribe,
                            0,
                            7,
                            p.NewThing.def.defName ?? "GenSpawn",
                            encoded);
                    }
                }

                CleanupUnspawnedClientThing(p.NewThing);
            }
        }
        finally
        {
            PendingWindowDirectSpawns.Clear();
            _inDropPodCaptureDepth--;
        }
    }

    private static void CleanupAndClearPendingWindowDirectSpawns()
    {
        for (int i = 0; i < PendingWindowDirectSpawns.Count; i++)
            CleanupUnspawnedClientThing(PendingWindowDirectSpawns[i].NewThing);
        PendingWindowDirectSpawns.Clear();
    }

    private static void CleanupUnspawnedClientThings(List<Thing> things)
    {
        for (int i = 0; i < things.Count; i++)
            CleanupUnspawnedClientThing(things[i]);
    }

    private static void CleanupUnspawnedClientThing(Thing? thing)
    {
        if (thing == null || thing.Spawned || thing.Destroyed || thing.holdingOwner != null)
            return;
        if (thing.def == null || !thing.def.destroyable)
            return;

        if (thing is Pawn pawn)
        {
            var worldPawns = Current.Game?.World?.worldPawns;
            if (worldPawns != null && worldPawns.Contains(pawn))
                return;
            pawn.Destroy(DestroyMode.Vanish);
            worldPawns = Current.Game?.World?.worldPawns;
            if (worldPawns != null && worldPawns.Contains(pawn))
                worldPawns.RemovePawn(pawn);
            if (!pawn.Discarded)
                pawn.Discard(silentlyRemoveReferences: true);
            return;
        }

        try
        {
            thing.Destroy(DestroyMode.Vanish);
        }
        catch
        {
            ThingMapIndexOrStateField?.SetValue(thing, (sbyte)-2);
        }
    }
}
