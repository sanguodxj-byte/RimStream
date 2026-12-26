using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using LudeonTK;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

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

    internal const byte WindowSpawnModeDropPod = 0;
    internal const byte WindowSpawnModeDirectNew = 1;
    internal const byte WindowSpawnModeExistingEntity = 2;

    internal enum ClientSideEffectCaptureKind : byte
    {
        InterceptBeforeExecution = 0,
        ClientConstructedResult = 1
    }

    internal readonly record struct WindowSideEffectRoute(
        int Scope,
        byte? SpawnMode,
        string OperationKind,
        string CapturePoint,
        string CommitPoint,
        ClientSideEffectCaptureKind CaptureKind,
        string AuthoritativeCommitter,
        string Status,
        string SafetyBehavior);

    /// <summary>
    /// T6-02a authoritative route table for Scope 6..8 window side-effect paths.
    /// Explicitly distinguishes pre-execution interception vs. client-constructed Thing payloads
    /// and documents the single committer and unmigrated safety behavior for each path.
    /// </summary>
    internal static readonly IReadOnlyList<WindowSideEffectRoute> SideEffectRoutes =
    [
        new(
            Scope: 6,
            SpawnMode: null,
            OperationKind: "Incident",
            CapturePoint: "IncidentWorker.TryExecute (Prefix)",
            CommitPoint: "Host IncidentWorker.TryExecute(parms)",
            CaptureKind: ClientSideEffectCaptureKind.InterceptBeforeExecution,
            AuthoritativeCommitter: "Host (Scope 6 or WindowSettlementSession when migrated)",
            Status: "InterceptedPreExec",
            SafetyBehavior: "Stable defName + IncidentParms only; rejects missing IncidentDef or negative/non-finite points; closes when migrated."),
        new(
            Scope: 7,
            SpawnMode: WindowSpawnModeDropPod,
            OperationKind: "DropPod",
            CapturePoint: "DropPodUtility.DropThingsNear / DropThingGroupsNear (Prefix)",
            CommitPoint: "Host DropPodUtility.DropThingsNear after fresh ThingID reassignment",
            CaptureKind: ClientSideEffectCaptureKind.ClientConstructedResult,
            AuthoritativeCommitter: "Host (Scope 7 Mode 0 or WindowSettlementSession when migrated)",
            Status: "UnmigratedGenericFallback",
            SafetyBehavior: "Bounded <=64 items / <=384 KiB XML; prevents existing Host Pawn cloning; suppressed and rejected once migrated to WindowSettlementSession."),
        new(
            Scope: 7,
            SpawnMode: WindowSpawnModeDirectNew,
            OperationKind: "DirectNewSpawn",
            CapturePoint: "GenSpawn.Spawn (Prefix)",
            CommitPoint: "Host GenSpawn.Spawn after fresh ThingID reassignment",
            CaptureKind: ClientSideEffectCaptureKind.ClientConstructedResult,
            AuthoritativeCommitter: "Host (Scope 7 Mode 1 or WindowSettlementSession when migrated)",
            Status: "UnmigratedGenericFallback",
            SafetyBehavior: "Deferred frame flush; cleans up unspawned client Thing; suppressed and rejected once migrated to WindowSettlementSession."),
        new(
            Scope: 7,
            SpawnMode: WindowSpawnModeExistingEntity,
            OperationKind: "ExistingEntityUncontain",
            CapturePoint: "ThingOwner.NotifyRemoved (Postfix) + GenSpawn.Spawn / DropPodUtility (Prefix)",
            CommitPoint: "Host TryUncontainAndSpawnExistingHostEntity",
            CaptureKind: ClientSideEffectCaptureKind.InterceptBeforeExecution,
            AuthoritativeCommitter: "Host (Scope 7 Mode 2 via stable EID1 descriptor)",
            Status: "IdentityPreservingHostCommit",
            SafetyBehavior: "Sends stable EID1(thingId, holderRootId, holderPath, defName) only; restores client container before diff flush; never clones."),
        new(
            Scope: 8,
            SpawnMode: null,
            OperationKind: "TradeLaunch",
            CapturePoint: "TradeUtility.LaunchThingsOfType (Prefix)",
            CommitPoint: "Host TradeUtility.LaunchThingsOfType(resDef, debt, map, null)",
            CaptureKind: ClientSideEffectCaptureKind.InterceptBeforeExecution,
            AuthoritativeCommitter: "Host (Scope 8 or WindowSettlementSession when migrated)",
            Status: "InterceptedPreExec",
            SafetyBehavior: "Stable ThingDef defName + debt + mapId only; rejects missing ThingDef or debt <= 0; closes when migrated.")
    ];

    internal static int RejectedLegacyBypassCount { get; private set; }
    internal static int RejectedMissingDefCount { get; private set; }
    internal static int RejectedInvalidPayloadCount { get; private set; }
    internal static int SuppressedSettledWindowSideEffectCount { get; private set; }

    private readonly record struct PendingWindowDirectSpawn(
        Thing NewThing,
        IntVec3 Loc,
        Map Map,
        Rot4 Rot,
        WipeMode WipeMode,
        bool ForbidLeavings);

    internal readonly record struct ExistingEntityOrigin(
        ThingOwner? OriginOwner,
        int MapId,
        int HolderRootId,
        string HolderPath,
        string DefName);

    private readonly record struct PendingExistingEntitySpawn(
        Thing ExistingThing,
        ExistingEntityOrigin Origin,
        IntVec3 Loc,
        Map Map,
        Rot4 Rot,
        WipeMode WipeMode,
        bool ForbidLeavings);

    internal const int MaxDropPodThingsPerBatch = 64;
    internal const int MaxDropPodBatchXmlBytes = 384 * 1024;

    private static readonly FieldInfo? ThingMapIndexOrStateField =
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DebugToolsCurToolField =
        typeof(DebugTools).GetField(nameof(DebugTools.curTool), BindingFlags.Static | BindingFlags.Public);
    private static readonly List<PendingWindowDirectSpawn> PendingWindowDirectSpawns = new();
    private static readonly List<PendingExistingEntitySpawn> PendingExistingEntitySpawns = new();
    private static readonly Dictionary<Thing, ExistingEntityOrigin> RemovedFromContainerThisFrame = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<Window> BlockedMirrorQuestGenWindows = new(ReferenceEqualityComparer.Instance);

    internal static void NotifyBlockedMirrorAuthoritativeQuestGen()
    {
        if (_activeModWindow != null)
            BlockedMirrorQuestGenWindows.Add(_activeModWindow);
    }

    internal static bool ConsumeBlockedMirrorAuthoritativeQuestGen(Window? window) =>
        window != null && BlockedMirrorQuestGenWindows.Remove(window);
    private static readonly ConditionalWeakTable<Thing, object> ClientFreshlyAllocatedThings = new();
    private static readonly ConditionalWeakTable<Window, Window> ChildModWindowOwner = new();
    private static readonly Dictionary<Type, bool> UnsafeMirrorEditorWindowCache = new();
    private static readonly object EditorCacheLock = new();
    private static readonly object FreshAllocSentinel = new();
    private static bool _patched;
    private static Window? _activeModWindow;
    private static bool _capturedActionThisGuiFrame;
    private static int _inDropPodCaptureDepth;
    private static bool _restoringContainerOnClient;

    public static void EnsurePatched(Harmony harmony)
    {
        if (_patched && IsStillPatched()) return;
        _patched = true;

        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterAddPrefix("UniversalWindowSideEffectRelay.UnsafeEditorGuard", WindowStack_Add_UnsafeMirrorEditorGuard_Prefix);
        WindowLifecycleHub.RegisterAddPostfix("UniversalWindowSideEffectRelay.TrackChildPrompt", WindowStack_Add_TrackChildPrompt_Postfix);
        WindowSettlementSession.EnsureUiWired();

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

        var dropThingGroups = AccessTools.DeclaredMethod(
            typeof(DropPodUtility),
            nameof(DropPodUtility.DropThingGroupsNear),
            new[]
            {
                typeof(IntVec3), typeof(Map), typeof(List<List<Thing>>), typeof(int),
                typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(Faction)
            });
        if (dropThingGroups != null && !IsMethodPatchedByThis(dropThingGroups))
        {
            harmony.Patch(
                dropThingGroups,
                prefix: new HarmonyMethod(typeof(UniversalWindowSideEffectRelay), nameof(DropPodUtility_DropThingGroupsNear_Prefix)));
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

        var thingOwnerNotifyRemoved = AccessTools.DeclaredMethod(typeof(ThingOwner), "NotifyRemoved", new[] { typeof(Thing) });
        if (thingOwnerNotifyRemoved != null && !IsMethodPatchedByThis(thingOwnerNotifyRemoved, checkPostfixes: true))
        {
            harmony.Patch(
                thingOwnerNotifyRemoved,
                postfix: new HarmonyMethod(typeof(UniversalWindowSideEffectRelay), nameof(ThingOwner_NotifyRemoved_Postfix)));
        }

        var giveIdTo = AccessTools.DeclaredMethod(typeof(ThingIDMaker), nameof(ThingIDMaker.GiveIDTo), new[] { typeof(Thing) });
        if (giveIdTo != null && !IsMethodPatchedByThis(giveIdTo, checkPostfixes: true))
        {
            harmony.Patch(
                giveIdTo,
                postfix: new HarmonyMethod(typeof(UniversalWindowSideEffectRelay), nameof(ThingIDMaker_GiveIDTo_Postfix)));
        }
    }

    private static bool IsStillPatched()
    {
        var innerGui = AccessTools.DeclaredMethod(typeof(Window), "InnerWindowOnGUI", new[] { typeof(int) });
        return innerGui != null && IsMethodPatchedByThis(innerGui);
    }

    private static bool IsMethodPatchedByThis(MethodBase method, bool checkPostfixes = false)
    {
        var info = Harmony.GetPatchInfo(method);
        if (info == null) return false;
        var list = checkPostfixes ? info.Postfixes : info.Prefixes;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].PatchMethod.DeclaringType == typeof(UniversalWindowSideEffectRelay))
                return true;
        }
        return false;
    }

    internal static void ResetSessionTracking()
    {
        CleanupAndClearPendingWindowDirectSpawns();
        RemovedFromContainerThisFrame.Clear();
        PendingExistingEntitySpawns.Clear();
        ClientFreshlyAllocatedThings.Clear();
        BlockedMirrorQuestGenWindows.Clear();
        _activeModWindow = null;
        _capturedActionThisGuiFrame = false;
        _inDropPodCaptureDepth = 0;
        _restoringContainerOnClient = false;
    }

    internal static void ResetForTest()
    {
        CleanupAndClearPendingWindowDirectSpawns();
        PendingExistingEntitySpawns.Clear();
        RemovedFromContainerThisFrame.Clear();
        ClientFreshlyAllocatedThings.Clear();
        BlockedMirrorQuestGenWindows.Clear();
        _activeModWindow = null;
        _capturedActionThisGuiFrame = false;
        _inDropPodCaptureDepth = 0;
        _restoringContainerOnClient = false;
        RejectedLegacyBypassCount = 0;
        RejectedMissingDefCount = 0;
        RejectedInvalidPayloadCount = 0;
        SuppressedSettledWindowSideEffectCount = 0;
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
        if (p.Mode > WindowSpawnModeExistingEntity || p.RotByte > 3 || p.WipeModeByte > (byte)WipeMode.VanishOrMoveAside)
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

        if (!byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte mode) || mode > WindowSpawnModeExistingEntity ||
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

    internal static bool ShouldDisableUnsupportedClientSideEffect(
        Window? activeWindow,
        int scope,
        string? defName,
        out string reason)
    {
        if (WindowSettlementSession.IsLegacyScopeClosedForWindow(activeWindow, scope, defName, out string? closedReason))
        {
            reason = closedReason ?? $"Legacy side-effect scope {scope} is closed.";
            return true;
        }
        if (activeWindow != null && IsUnsafeMirrorEditorWindowType(activeWindow.GetType()))
        {
            reason = $"Window '{activeWindow.GetType().Name}' mutates host-only definitions or debug state and is disabled on Mirror Clients.";
            return true;
        }
        reason = string.Empty;
        return false;
    }

    internal static bool TryApplySideEffectScope(in ColonyStateActionPayload act, bool isHost)
    {
        if (isHost && act.IntParam is >= 6 and <= 8 &&
            WindowSettlementSession.IsLegacySideEffectScopeClosed(act.IntParam, act.DefName, out string? closedReason))
        {
            RejectedLegacyBypassCount++;
            SyncFaultTracker.RecordRecoverable(
                SyncFaultCategory.AuthoritativeExecution,
                "WindowSettlement.LegacyBypassRejected",
                new InvalidOperationException(closedReason ?? $"Legacy scope {act.IntParam} is closed."));
            return false;
        }

        switch (act.IntParam)
        {
            case 6:
            {
                if (!isHost) return true;
                if (string.IsNullOrEmpty(act.DefName))
                {
                    RejectedInvalidPayloadCount++;
                    return false;
                }
                if (!TryDecodeIncidentParmsPayload(act.XmlPayload, out var p) || !float.IsFinite(p.Points) || p.Points < 0f)
                {
                    RejectedInvalidPayloadCount++;
                    return false;
                }
                var def = DefDatabase<IncidentDef>.GetNamedSilentFail(act.DefName);
                if (def?.Worker == null)
                {
                    RejectedMissingDefCount++;
                    return false;
                }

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
                if (!TryDecodeWindowSpawnBatchPayload(act.XmlPayload, out var batch))
                {
                    RejectedInvalidPayloadCount++;
                    return false;
                }

                var cell = new IntVec3(batch.CellX, 0, batch.CellZ);
                if (batch.Mode == WindowSpawnModeExistingEntity)
                {
                    if (!cell.IsValid || !cell.InBounds(map)) return false;
                    var rot = new Rot4(batch.RotByte);
                    var wipeMode = (WipeMode)batch.WipeModeByte;
                    bool handledAny = false;
                    for (int i = 0; i < batch.ThingXmls.Count; i++)
                    {
                        if (!TryDecodeExistingEntitySpawnDescriptor(
                                batch.ThingXmls[i],
                                out int existingId,
                                out int holderRootId,
                                out string holderPath,
                                out string expectedDefName))
                        {
                            continue;
                        }
                        if (TryUncontainAndSpawnExistingHostEntity(
                                map, existingId, holderRootId, holderPath, expectedDefName,
                                cell, rot, wipeMode, batch.ForbidLeavings))
                        {
                            handledAny = true;
                        }
                    }
                    return handledAny;
                }

                var things = new List<Thing>(batch.ThingXmls.Count);
                var existingPawnsToUncontain = new List<Pawn>();
                bool handledExistingDuplicate = false;
                for (int i = 0; i < batch.ThingXmls.Count; i++)
                {
                    if (!ThingScribeSerializer.TryDeserializeThing(batch.ThingXmls[i], map, out var thing) || thing == null)
                        continue;

                    // Defense-in-depth (M1): Never clone an existing Host-registered Pawn via ReassignFreshHostThingIds.
                    if (TryFindExistingHostPawnDuplicate(map, thing, out var existingHostPawn) && existingHostPawn != null)
                    {
                        DiscardDetachedDuplicateSilently(thing);
                        handledExistingDuplicate = true;
                        if (!existingHostPawn.Spawned && !existingHostPawn.Destroyed)
                        {
                            existingPawnsToUncontain.Add(existingHostPawn);
                        }
                        Log.WarningOnce(
                            $"[RimCoop.Commands] Prevented duplicate Pawn spawn for existing Host Pawn #{existingHostPawn.thingIDNumber}.",
                            unchecked(7841301 ^ existingHostPawn.thingIDNumber));
                        continue;
                    }

                    ReassignFreshHostThingIds(thing);
                    things.Add(thing);
                }

                if (existingPawnsToUncontain.Count > 0 && cell.IsValid && cell.InBounds(map))
                {
                    var rot = new Rot4(batch.RotByte);
                    var wipeMode = (WipeMode)batch.WipeModeByte;
                    for (int i = 0; i < existingPawnsToUncontain.Count; i++)
                    {
                        TrySpawnExistingHostThingDirectly(
                            map, existingPawnsToUncontain[i], cell, rot, wipeMode, batch.ForbidLeavings);
                    }
                }

                if (things.Count == 0) return handledExistingDuplicate;

                if (batch.Mode == WindowSpawnModeDropPod)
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
                if (act.TargetId <= 0 || string.IsNullOrEmpty(act.DefName))
                {
                    RejectedInvalidPayloadCount++;
                    return false;
                }
                var map = EntityLookup.FindMap(act.MapId);
                if (map == null) return false;
                var resDef = DefDatabase<ThingDef>.GetNamedSilentFail(act.DefName);
                if (resDef == null)
                {
                    RejectedMissingDefCount++;
                    return false;
                }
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

    internal static string EncodeExistingEntitySpawnDescriptor(int thingId, int holderRootId, string? holderPath, string? defName) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"EID1|{thingId}|{holderRootId}|{holderPath ?? string.Empty}|{defName ?? string.Empty}");

    internal static bool TryDecodeExistingEntitySpawnDescriptor(
        string descriptor,
        out int thingId,
        out int holderRootId,
        out string holderPath,
        out string defName)
    {
        thingId = -1;
        holderRootId = -1;
        holderPath = string.Empty;
        defName = string.Empty;
        if (string.IsNullOrEmpty(descriptor)) return false;

        string[] parts = descriptor.Split('|');
        if (parts.Length != 5 || !string.Equals(parts[0], "EID1", StringComparison.Ordinal))
            return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out thingId) || thingId < 0)
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out holderRootId) || holderRootId < -1)
            return false;

        holderPath = parts[3];
        if (holderPath.Length != 0 && holderPath.Length != 64)
            return false;
        defName = parts[4];
        return true;
    }

    private static bool TryUncontainAndSpawnExistingHostEntity(
        Map map,
        int existingThingId,
        int holderRootId,
        string holderPath,
        string expectedDefName,
        IntVec3 cell,
        Rot4 rot,
        WipeMode wipeMode,
        bool forbidLeavings)
    {
        Thing? liveThing = null;
        if (!string.IsNullOrEmpty(holderPath))
        {
            liveThing = EntityLookup.FindHeldThing(map.uniqueID, existingThingId, holderRootId, holderPath);
        }
        liveThing ??= EntityLookup.FindAnyHeldThingOnMap(map, existingThingId, expectedDefName);
        liveThing ??= EntityLookup.FindThingOrWorldPawn(map.uniqueID, existingThingId);
        if (liveThing == null || liveThing.Destroyed)
            return false;
        if (!string.IsNullOrEmpty(expectedDefName) &&
            !string.Equals(liveThing.def?.defName, expectedDefName, StringComparison.Ordinal))
        {
            return false;
        }

        return TrySpawnExistingHostThingDirectly(map, liveThing, cell, rot, wipeMode, forbidLeavings);
    }

    private static bool TrySpawnExistingHostThingDirectly(
        Map map,
        Thing liveThing,
        IntVec3 cell,
        Rot4 rot,
        WipeMode wipeMode,
        bool forbidLeavings)
    {
        if (liveThing == null || liveThing.Destroyed || map == null || !cell.IsValid || !cell.InBounds(map))
            return false;
        if (liveThing.Spawned)
            return true;

        Thing? carrier = null;
        if (liveThing.holdingOwner != null)
        {
            carrier = FindSpawnedCarrier(liveThing.holdingOwner.Owner);
            liveThing.holdingOwner.Remove(liveThing);
        }

        if (liveThing is Pawn pawn && Current.Game?.World?.worldPawns is { } worldPawns && worldPawns.Contains(pawn))
        {
            worldPawns.RemovePawn(pawn);
        }

        GenSpawn.Spawn(liveThing, cell, map, rot, wipeMode, respawningAfterLoad: false, forbidLeavings: forbidLeavings);
        if (carrier != null && carrier.Spawned && carrier.Map != null)
        {
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(carrier, carrier.Map);
        }
        return true;
    }

    private static Thing? FindSpawnedCarrier(IThingHolder? holder)
    {
        for (int depth = 0; holder != null && depth < 64; depth++, holder = holder.ParentHolder)
        {
            Thing? carrier = holder as Thing ?? (holder as ThingComp)?.parent;
            if (carrier != null && carrier.Spawned)
                return carrier;
        }
        return null;
    }

    internal static bool TryFindExistingHostPawnDuplicate(Map map, Thing? incoming, out Pawn? existingHostPawn)
    {
        existingHostPawn = null;
        if (incoming is not Pawn incomingPawn || incomingPawn.thingIDNumber < 0)
            return false;

        Pawn? candidate = EntityLookup.FindPawnEverywhere(map.uniqueID, incomingPawn.thingIDNumber)
            ?? EntityLookup.FindAnyHeldThingOnMap(map, incomingPawn.thingIDNumber, incomingPawn.def?.defName) as Pawn;
        if (candidate == null || ReferenceEquals(candidate, incomingPawn))
            return false;
        if (!IsSamePawnIdentity(candidate, incomingPawn))
            return false;

        existingHostPawn = candidate;
        return true;
    }

    internal static bool IsSamePawnIdentity(Pawn existing, Pawn incoming)
    {
        if (existing.thingIDNumber != incoming.thingIDNumber || existing.thingIDNumber < 0)
            return false;
        if (existing.def != null && incoming.def != null && existing.def != incoming.def)
            return false;
        if (existing.kindDef != null && incoming.kindDef != null && existing.kindDef != incoming.kindDef)
            return false;
        if (existing.gender != Gender.None && incoming.gender != Gender.None && existing.gender != incoming.gender)
            return false;
        if (existing.Name != null && incoming.Name != null &&
            !string.Equals(existing.Name.ToStringFull, incoming.Name.ToStringFull, StringComparison.Ordinal))
        {
            return false;
        }
        if (existing.ageTracker != null && incoming.ageTracker != null &&
            existing.ageTracker.BirthAbsTicks != incoming.ageTracker.BirthAbsTicks)
        {
            return false;
        }
        return true;
    }

    private static void DiscardDetachedDuplicateSilently(Thing? thing)
    {
        if (thing == null) return;
        // Mark the detached deserialized clone as discarded without firing Pawn.Destroy/relations/faction hooks
        // that could interfere with the live Host Pawn sharing the same thingIDNumber.
        ThingMapIndexOrStateField?.SetValue(thing, (sbyte)-2);
    }

    internal static bool IsClientFreshlyAllocated(Thing? thing) =>
        thing != null && ClientFreshlyAllocatedThings.TryGetValue(thing, out _);

    internal static void MarkClientFreshlyAllocatedForTest(Thing thing)
    {
        if (thing != null)
            ClientFreshlyAllocatedThings.AddOrUpdate(thing, FreshAllocSentinel);
    }

    internal static void NotifyContainerRemovalForTest(ThingOwner owner, Thing item) =>
        ThingOwner_NotifyRemoved_Postfix(owner, item);

    internal static bool TryClassifyExistingHostEntityForSpawn(Thing? thing, Map? map, out ExistingEntityOrigin origin)
    {
        origin = default;
        if (thing == null || thing.thingIDNumber < 0 || IsClientFreshlyAllocated(thing))
            return false;

        if (RemovedFromContainerThisFrame.TryGetValue(thing, out var removedOrigin))
        {
            origin = removedOrigin;
            return true;
        }

        if (thing.holdingOwner != null &&
            EntityLookup.TryDescribeHeldThing(thing, out var heldMap, out int heldRootId, out string heldPath))
        {
            origin = new ExistingEntityOrigin(thing.holdingOwner, heldMap.uniqueID, heldRootId, heldPath, thing.def?.defName ?? string.Empty);
            return true;
        }

        if (thing is Pawn wp && Current.Game?.World?.worldPawns?.Contains(wp) == true)
        {
            origin = new ExistingEntityOrigin(null, map?.uniqueID ?? -1, -1, string.Empty, thing.def?.defName ?? string.Empty);
            return true;
        }

        if (map != null)
        {
            var foundOnMap = EntityLookup.FindThingOrWorldPawn(map.uniqueID, thing.thingIDNumber);
            if (foundOnMap != null && ReferenceEquals(foundOnMap, thing))
            {
                origin = new ExistingEntityOrigin(null, map.uniqueID, -1, string.Empty, thing.def?.defName ?? string.Empty);
                return true;
            }
            var foundHeld = EntityLookup.FindAnyHeldThingOnMap(map, thing.thingIDNumber, thing.def?.defName);
            if (foundHeld != null && ReferenceEquals(foundHeld, thing))
            {
                EntityLookup.TryDescribeHeldThing(thing, out var hm, out int hr, out string hp);
                origin = new ExistingEntityOrigin(thing.holdingOwner, hm?.uniqueID ?? map.uniqueID, hr, hp, thing.def?.defName ?? string.Empty);
                return true;
            }
        }

        return false;
    }

    private static void ThingIDMaker_GiveIDTo_Postfix(Thing? __0)
    {
        if (__0 == null || __0.thingIDNumber < 0) return;
        if ((!MirrorWorldBootstrap.IsCurrentGameMirror && UniversalConfigDialogRelay.TestEmitOverride == null) ||
            MirrorSyncRuntime.IsApplyingRemote ||
            MirrorWorldBootstrap.IsMirrorWorldLoading)
        {
            return;
        }
        ClientFreshlyAllocatedThings.AddOrUpdate(__0, FreshAllocSentinel);
    }

    private static void ThingOwner_NotifyRemoved_Postfix(ThingOwner? __instance, Thing? __0)
    {
        if (_restoringContainerOnClient || _activeModWindow == null || __instance == null || __0 == null)
            return;
        if ((!MirrorWorldBootstrap.IsCurrentGameMirror && UniversalConfigDialogRelay.TestEmitOverride == null) ||
            MirrorSyncRuntime.IsApplyingRemote)
        {
            return;
        }
        if (__0.thingIDNumber < 0 || IsClientFreshlyAllocated(__0))
            return;

        if (EntityLookup.TryDescribeHolderOrigin(__0, __instance.Owner, out var originMap, out int rootId, out string path))
        {
            RemovedFromContainerThisFrame[__0] = new ExistingEntityOrigin(
                __instance,
                originMap.uniqueID,
                rootId,
                path,
                __0.def?.defName ?? string.Empty);
        }
    }

    /// <summary>
    /// M1 generic client safety guard: identifies non-core Mod windows whose methods directly
    /// mutate static DefDatabase tables, assign LudeonTK.DebugTools.curTool, or invoke
    /// GameDataSaveLoader.SaveGame — blocking them cleanly on Mirror Clients without hardcoding any mod name.
    /// </summary>
    internal static bool IsUnsafeMirrorEditorWindowType(Type? winType)
    {
        if (winType == null || winType.Assembly == typeof(UniversalWindowSideEffectRelay).Assembly)
            return false;
        if (typeof(Page_SelectStorytellerInGame).IsAssignableFrom(winType))
            return true;
        // #545-U1: Block mutating vanilla LudeonTK debug windows on Mirror Clients while preserving read-only Log/Inspector.
        if (typeof(LudeonTK.Dialog_Debug).IsAssignableFrom(winType) ||
            typeof(LudeonTK.Dialog_DevPalette).IsAssignableFrom(winType) ||
            typeof(LudeonTK.Dialog_DebugOptionListLister).IsAssignableFrom(winType) ||
            typeof(LudeonTK.EditWindow_TweakValues).IsAssignableFrom(winType))
        {
            return true;
        }
        if (!ThingScribeSerializer.IsNonCoreModType(winType))
            return false;

        lock (EditorCacheLock)
        {
            if (UnsafeMirrorEditorWindowCache.TryGetValue(winType, out bool cached))
                return cached;
        }

        bool unsafeEditor = ClassifyUnsafeMirrorEditorWindowType(winType);
        lock (EditorCacheLock)
        {
            UnsafeMirrorEditorWindowCache[winType] = unsafeEditor;
        }
        return unsafeEditor;
    }

    private static bool ClassifyUnsafeMirrorEditorWindowType(Type winType)
    {
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var visited = new HashSet<MethodBase>();
        var queue = new Queue<(MethodBase Method, int Depth)>();

        for (Type? cur = winType; cur != null && cur != typeof(Window) && cur != typeof(object); cur = cur.BaseType)
        {
            if (!ThingScribeSerializer.IsNonCoreModType(cur)) break;
            var methods = cur.GetMethods(Flags);
            for (int i = 0; i < methods.Length; i++)
            {
                var m = methods[i];
                if (!m.IsAbstract && m.GetMethodBody() != null && visited.Add(m))
                    queue.Enqueue((m, 0));
            }
        }

        int inspected = 0;
        while (queue.Count > 0 && inspected < 4096)
        {
            var (method, depth) = queue.Dequeue();
            inspected++;

            List<CodeInstruction> instructions;
            try { instructions = PatchProcessor.GetCurrentInstructions(method); }
            catch { continue; }

            for (int i = 0; i < instructions.Count; i++)
            {
                var ins = instructions[i];
                if (ins.opcode == OpCodes.Stsfld && ins.operand is FieldInfo fi && fi == DebugToolsCurToolField)
                    return true;

                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Ldftn) &&
                    ins.operand is MethodBase callee)
                {
                    var decl = callee.DeclaringType;
                    if (decl == typeof(GameDataSaveLoader) && callee.Name == nameof(GameDataSaveLoader.SaveGame))
                        return true;
                    if (decl != null && decl.IsGenericType && decl.GetGenericTypeDefinition() == typeof(DefDatabase<>) &&
                        (callee.Name == "Add" || callee.Name == "Remove" || callee.Name == "Clear"))
                    {
                        var defArg = decl.GetGenericArguments()[0];
                        bool allowedDynamicDef =
                            (ThingScribeSerializer.IsNonCoreModType(defArg) && defArg.Assembly == winType.Assembly) ||
                            defArg == typeof(TimeAssignmentDef);
                        if (!allowedDynamicDef)
                            return true;
                    }

                    if (depth < 7 &&
                        callee is MethodInfo helper &&
                        helper.DeclaringType != null &&
                        helper.DeclaringType.Assembly == winType.Assembly &&
                        !helper.IsAbstract)
                    {
                        MethodBody? body;
                        try { body = helper.GetMethodBody(); }
                        catch { body = null; }
                        if (body == null) continue;
                        if (helper.IsSpecialName &&
                            helper.Name.StartsWith("get_", StringComparison.Ordinal) &&
                            (body.GetILAsByteArray()?.Length ?? 0) <= 16)
                        {
                            continue;
                        }
                        if (visited.Add(helper))
                            queue.Enqueue((helper, depth + 1));
                    }
                }
            }
        }
        return false;
    }

    private static bool WindowStack_Add_UnsafeMirrorEditorGuard_Prefix(Window win)
    {
        if (win == null || MirrorSyncRuntime.IsApplyingRemote)
            return true;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorWorldBootstrap.IsMirrorWorldReady)
            return true;
        if (!IsUnsafeMirrorEditorWindowType(win.GetType()))
            return true;

        if (win is Page_SelectStorytellerInGame && LanguageDatabase.activeLanguage != null)
        {
            MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                Messages.Message("RimCoop_HostOnlyStorytellerMsg".Translate(), MessageTypeDefOf.RejectInput, historical: false));
        }
        Log.WarningOnce(
            $"[RimCoop.Mirror] Blocked host-only editor/Def-mutating window '{win.GetType().FullName}' on Mirror Client.",
            unchecked(7841309 ^ (win.GetType().FullName?.GetHashCode() ?? 0)));
        return false;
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
                // M1: Restore unloaded existing entities back into their client containers BEFORE
                // flushing tracked window diffs so ThingCompScribe never emits an empty-container
                // wipe ahead of Mode 2 ExistingEntitySpawn or corrupts the client baseline.
                RestorePendingExistingEntityOrigins();
                UniversalConfigDialogRelay.FlushTrackedWindowDiffs(_activeModWindow, advanceBaseline: true);
                FlushPendingWindowDirectSpawns();
            }
        }
        finally
        {
            _activeModWindow = prev.Item1;
            _capturedActionThisGuiFrame = prev.Item2;
            if (_activeModWindow == null)
            {
                if (PendingWindowDirectSpawns.Count > 0)
                    CleanupAndClearPendingWindowDirectSpawns();
                if (PendingExistingEntitySpawns.Count > 0)
                    RestoreAndClearPendingExistingEntitySpawns();
                RemovedFromContainerThisFrame.Clear();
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

    internal static bool InvokeDropThingGroupsPrefixForTest(
        IntVec3 dropCenter,
        Map map,
        List<List<Thing>> thingsGroups,
        int openDelay = 110,
        bool instaDrop = false,
        bool leaveSlag = false,
        bool canRoofPunch = true,
        bool forbid = true,
        bool allowFogged = true,
        bool canTransfer = false,
        Faction? faction = null) =>
        DropPodUtility_DropThingGroupsNear_Prefix(
            dropCenter, map, thingsGroups, openDelay, instaDrop, leaveSlag, canRoofPunch, forbid, allowFogged, canTransfer, faction);

    internal static bool InvokeLaunchThingsPrefixForTest(ThingDef resDef, int debt, Map map, TradeShip? trader = null) =>
        TradeUtility_LaunchThingsOfType_Prefix(resDef, debt, map, trader);

    internal static Window? ActiveModWindowForTest => _activeModWindow;

    internal static void TrackChildPromptForTest(Window child, Window ownerModWindow)
    {
        ChildModWindowOwner.Remove(child);
        ChildModWindowOwner.Add(child, ownerModWindow);
    }

    internal static bool TryGetChildModWindowOwner(Window? child, out Window? owner)
    {
        if (child != null && ChildModWindowOwner.TryGetValue(child, out var found))
        {
            owner = found;
            return true;
        }
        owner = null;
        return false;
    }

    private static void WindowStack_Add_TrackChildPrompt_Postfix(Window win)
    {
        if (_activeModWindow != null && win != null &&
            MirrorWorldBootstrap.IsCurrentGameMirror &&
            !MirrorSyncRuntime.IsApplyingRemote &&
            (win is Dialog_MessageBox || win is FloatMenu))
        {
            ChildModWindowOwner.Remove(win);
            ChildModWindowOwner.Add(win, _activeModWindow);
            if (win is Dialog_MessageBox confirmation)
                HostInteractionBus.BindConfirmation(_activeModWindow, confirmation);
        }
    }

    private static void Window_InnerWindowOnGUI_Prefix(
        Window __instance,
        out (Window? PrevWin, Window? ExpectedActive, bool PrevCaptured, Window? LiveFlushTarget, bool ShouldLiveFlush, ColonyStateSync.BillDialogGuiScopeState BillScope) __state)
    {
        Window? prevWin = _activeModWindow;
        bool prevCaptured = _capturedActionThisGuiFrame;
        Window? expectedActive = null;
        Window? liveFlushTarget = null;
        bool shouldLiveFlush = false;
        var billScope = ColonyStateSync.BeginBillWindowGuiScope(__instance);

        if (__instance != null && !MirrorSyncRuntime.IsApplyingRemote)
        {
            var instType = __instance.GetType();
            Window? modOwner = ThingScribeSerializer.IsNonCoreModType(instType) && instType.Assembly != typeof(UniversalWindowSideEffectRelay).Assembly
                ? __instance
                : (ChildModWindowOwner.TryGetValue(__instance, out var parentModWin) ? parentModWin : null);

            if (modOwner != null)
            {
                bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
                if (isClient)
                {
                    expectedActive = modOwner;
                    if (ReferenceEquals(__instance, modOwner)) HostInteractionBus.BeforeWindowInput(modOwner);
                }

                if ((isClient || ColonyStateSync.CanBroadcastFromHost) &&
                    UniversalConfigDialogRelay.IsWindowTracked(modOwner))
                {
                    UniversalConfigDialogRelay.EnsureTrackedBoundPawnCurrent(modOwner, isClient);
                    liveFlushTarget = modOwner;
                    var evType = Event.current?.type;
                    shouldLiveFlush = evType is EventType.MouseUp or EventType.Used or EventType.KeyUp;
                }
            }
        }

        _activeModWindow = expectedActive;
        _capturedActionThisGuiFrame = false;
        __state = (prevWin, expectedActive, prevCaptured, liveFlushTarget, shouldLiveFlush, billScope);
    }

    private static void Window_InnerWindowOnGUI_Finalizer(
        Window __instance,
        (Window? PrevWin, Window? ExpectedActive, bool PrevCaptured, Window? LiveFlushTarget, bool ShouldLiveFlush, ColonyStateSync.BillDialogGuiScopeState BillScope) __state)
    {
        try
        {
            ColonyStateSync.EndBillWindowGuiScope(__state.BillScope);
            if (_activeModWindow != null &&
                __state.ExpectedActive != null &&
                ReferenceEquals(_activeModWindow, __state.ExpectedActive) &&
                _capturedActionThisGuiFrame &&
                !MirrorSyncRuntime.IsApplyingRemote)
            {
                // M1: Restore unloaded existing entities back into their client containers BEFORE
                // flushing tracked window diffs so ThingCompScribe never emits an empty-container
                // wipe ahead of Mode 2 ExistingEntitySpawn or corrupts the client baseline.
                RestorePendingExistingEntityOrigins();
                UniversalConfigDialogRelay.FlushTrackedWindowDiffs(_activeModWindow, advanceBaseline: true);
                FlushPendingWindowDirectSpawns();
            }
            else if (__state.LiveFlushTarget != null &&
                     !MirrorSyncRuntime.IsApplyingRemote &&
                     (__state.ShouldLiveFlush || Event.current?.type is EventType.MouseUp or EventType.Used or EventType.KeyUp))
            {
                UniversalConfigDialogRelay.FlushTrackedWindowDiffs(__state.LiveFlushTarget, advanceBaseline: true);
            }
        }
        finally
        {
            _activeModWindow = __state.PrevWin;
            _capturedActionThisGuiFrame = __state.PrevCaptured;
            if (_activeModWindow == null)
            {
                if (PendingWindowDirectSpawns.Count > 0)
                    CleanupAndClearPendingWindowDirectSpawns();
                if (PendingExistingEntitySpawns.Count > 0)
                    RestoreAndClearPendingExistingEntitySpawns();
                RemovedFromContainerThisFrame.Clear();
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
        if (ShouldDisableUnsupportedClientSideEffect(_activeModWindow, 6, __instance.def.defName, out _))
        {
            SuppressedSettledWindowSideEffectCount++;
            __result = false;
            return false;
        }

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
        var thingList = new List<Thing>();
        if (things != null)
        {
            foreach (var t in things)
            {
                if (t != null) thingList.Add(t);
            }
        }
        return HandleClientDropPodThings(
            dropCenter, map, thingList, openDelay, canInstaDropDuringInit,
            leaveSlag, canRoofPunch, forbid, allowFogged, faction, "DropThingsNear");
    }

    private static bool DropPodUtility_DropThingGroupsNear_Prefix(
        IntVec3 dropCenter,
        Map map,
        List<List<Thing>> thingsGroups,
        int openDelay,
        bool instaDrop,
        bool leaveSlag,
        bool canRoofPunch,
        bool forbid,
        bool allowFogged,
        bool canTransfer,
        Faction? faction)
    {
        _ = canTransfer;
        var thingList = new List<Thing>();
        if (thingsGroups != null)
        {
            for (int g = 0; g < thingsGroups.Count; g++)
            {
                var group = thingsGroups[g];
                if (group == null) continue;
                for (int i = 0; i < group.Count; i++)
                {
                    if (group[i] != null) thingList.Add(group[i]);
                }
            }
        }
        return HandleClientDropPodThings(
            dropCenter, map, thingList, openDelay, instaDrop,
            leaveSlag, canRoofPunch, forbid, allowFogged, faction, "DropThingGroupsNear");
    }

    private static bool HandleClientDropPodThings(
        IntVec3 dropCenter,
        Map? map,
        List<Thing> thingList,
        int openDelay,
        bool canInstaDropDuringInit,
        bool leaveSlag,
        bool canRoofPunch,
        bool forbid,
        bool allowFogged,
        Faction? faction,
        string sourceLabel)
    {
        bool isMirrorOrTest = MirrorWorldBootstrap.IsCurrentGameMirror || UniversalConfigDialogRelay.TestEmitOverride != null;
        if (ShouldSuppressMirrorModUpdateSideEffect(
                isMirrorOrTest,
                MirrorSyncRuntime.IsApplyingRemote,
                MirrorClientPatches.IsRunningMirrorModComponentUpdate))
        {
            CleanupUnspawnedClientThingsSafe(thingList, map);
            return false;
        }
        if (!isMirrorOrTest ||
            MirrorSyncRuntime.IsApplyingRemote ||
            _activeModWindow == null ||
            _inDropPodCaptureDepth > 0)
        {
            return true;
        }
        if (map == null || thingList.Count == 0)
            return true;
        if (ShouldDisableUnsupportedClientSideEffect(_activeModWindow, 7, sourceLabel, out _))
        {
            SuppressedSettledWindowSideEffectCount++;
            CleanupUnspawnedClientThingsSafe(thingList, map);
            return false;
        }

        _inDropPodCaptureDepth++;
        try
        {
            if (thingList.Count > MaxDropPodThingsPerBatch)
            {
                Log.Warning($"[RimCoop.Commands] {sourceLabel} batch exceeded {MaxDropPodThingsPerBatch} items ({thingList.Count}); suppressing client spawn.");
                CleanupUnspawnedClientThingsSafe(thingList, map);
                return false;
            }

            var newThings = new List<Thing>(thingList.Count);
            var existingDescriptors = new List<string>();
            var existingToRestore = new List<(Thing Thing, ExistingEntityOrigin Origin)>();
            for (int i = 0; i < thingList.Count; i++)
            {
                var t = thingList[i];
                if (TryClassifyExistingHostEntityForSpawn(t, map, out var existingOrigin))
                {
                    existingDescriptors.Add(EncodeExistingEntitySpawnDescriptor(
                        t.thingIDNumber,
                        existingOrigin.HolderRootId,
                        existingOrigin.HolderPath,
                        existingOrigin.DefName));
                    existingToRestore.Add((t, existingOrigin));
                }
                else
                {
                    newThings.Add(t);
                }
            }

            // M1: Restore existing entities into their client containers BEFORE flushing tracked
            // window diffs so ThingCompScribe never emits an empty-container wipe ahead of Mode 2.
            for (int i = 0; i < existingToRestore.Count; i++)
                TryRestoreClientContainerOrigin(existingToRestore[i].Thing, existingToRestore[i].Origin);

            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(_activeModWindow, advanceBaseline: true);
            _capturedActionThisGuiFrame = true;

            if (existingDescriptors.Count > 0)
            {
                var existingBatch = new WindowSpawnBatchPayload(
                    WindowSpawnModeExistingEntity,
                    dropCenter.x,
                    dropCenter.z,
                    0,
                    0,
                    false,
                    false,
                    false,
                    false,
                    false,
                    -1,
                    (byte)WipeMode.Vanish,
                    false,
                    existingDescriptors);
                if (TryEncodeWindowSpawnBatchPayload(existingBatch, out string existingEncoded))
                {
                    ColonyStateSync.EmitStateAction(
                        isClient: true,
                        map.uniqueID,
                        ColonyStateActionKind.ModGlobalComponentScribe,
                        0,
                        7,
                        sourceLabel,
                        existingEncoded);
                }
            }

            if (newThings.Count > 0)
            {
                var xmls = new List<string>(newThings.Count);
                int totalBytes = 0;
                for (int i = 0; i < newThings.Count; i++)
                {
                    if (!ThingScribeSerializer.TrySerializeThing(newThings[i], out string xml)) continue;
                    totalBytes += Encoding.UTF8.GetByteCount(xml);
                    if (totalBytes > MaxDropPodBatchXmlBytes)
                    {
                        Log.Warning($"[RimCoop.Commands] {sourceLabel} batch XML exceeded {MaxDropPodBatchXmlBytes} bytes; suppressing client spawn.");
                        CleanupUnspawnedClientThings(newThings);
                        return false;
                    }
                    xmls.Add(xml);
                }

                if (xmls.Count > 0)
                {
                    var batch = new WindowSpawnBatchPayload(
                        WindowSpawnModeDropPod,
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
                            sourceLabel,
                            encoded);
                    }
                    else
                    {
                        Log.Warning($"[RimCoop.Commands] {sourceLabel} failed bounded batch encoding; suppressing client spawn.");
                    }
                }

                CleanupUnspawnedClientThings(newThings);
            }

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
            if (!TryClassifyExistingHostEntityForSpawn(newThing, map, out _))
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
        if (ShouldDisableUnsupportedClientSideEffect(_activeModWindow, 7, newThing.def.defName, out _))
        {
            SuppressedSettledWindowSideEffectCount++;
            if (TryClassifyExistingHostEntityForSpawn(newThing, map, out var suppressedOrigin))
                TryRestoreClientContainerOrigin(newThing, suppressedOrigin);
            else
                CleanupUnspawnedClientThing(newThing);
            __result = newThing;
            return false;
        }

        // M1 (ARCH-U20b): Existing registered Host entity (e.g. passenger ejected from a container/vehicle
        // or WorldPawn) must never be serialized & cloned via ReassignFreshHostThingIds or destroyed on Client.
        if (TryClassifyExistingHostEntityForSpawn(newThing, map, out var existingOrigin))
        {
            if (PendingExistingEntitySpawns.Count < MaxDropPodThingsPerBatch)
            {
                PendingExistingEntitySpawns.Add(new PendingExistingEntitySpawn(
                    newThing, existingOrigin, loc, map, rot, wipeMode, forbidLeavings));
            }
            else
            {
                TryRestoreClientContainerOrigin(newThing, existingOrigin);
            }
            _capturedActionThisGuiFrame = true;
            __result = newThing;
            return false;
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
        if (ShouldDisableUnsupportedClientSideEffect(_activeModWindow, 8, resDef.defName, out _))
        {
            SuppressedSettledWindowSideEffectCount++;
            return false;
        }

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
        if (PendingWindowDirectSpawns.Count == 0 && PendingExistingEntitySpawns.Count == 0)
            return;

        _inDropPodCaptureDepth++;
        try
        {
            for (int i = 0; i < PendingExistingEntitySpawns.Count; i++)
            {
                var p = PendingExistingEntitySpawns[i];
                if (p.ExistingThing == null || p.ExistingThing.Destroyed || p.Map == null || p.ExistingThing.def == null)
                    continue;

                string descriptor = EncodeExistingEntitySpawnDescriptor(
                    p.ExistingThing.thingIDNumber,
                    p.Origin.HolderRootId,
                    p.Origin.HolderPath,
                    p.ExistingThing.def.defName ?? p.Origin.DefName);
                var batch = new WindowSpawnBatchPayload(
                    WindowSpawnModeExistingEntity,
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
                    new[] { descriptor });
                if (TryEncodeWindowSpawnBatchPayload(batch, out string encoded))
                {
                    ColonyStateSync.EmitStateAction(
                        isClient: true,
                        p.Map.uniqueID,
                        ColonyStateActionKind.ModGlobalComponentScribe,
                        p.ExistingThing.thingIDNumber,
                        7,
                        p.ExistingThing.def.defName ?? "ExistingSpawn",
                        encoded);
                }

                TryRestoreClientContainerOrigin(p.ExistingThing, p.Origin);
            }

            for (int i = 0; i < PendingWindowDirectSpawns.Count; i++)
            {
                var p = PendingWindowDirectSpawns[i];
                if (p.NewThing == null || p.NewThing.Destroyed || p.Map == null || p.NewThing.def == null)
                    continue;

                if (ThingScribeSerializer.TrySerializeThing(p.NewThing, out string xml) &&
                    Encoding.UTF8.GetByteCount(xml) <= MaxDropPodBatchXmlBytes)
                {
                    var batch = new WindowSpawnBatchPayload(
                        WindowSpawnModeDirectNew,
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
            PendingExistingEntitySpawns.Clear();
            PendingWindowDirectSpawns.Clear();
            _inDropPodCaptureDepth--;
        }
    }

    private static void TryRestoreClientContainerOrigin(Thing? thing, in ExistingEntityOrigin origin)
    {
        if (thing == null || origin.OriginOwner == null || thing.Spawned || thing.Destroyed || thing.holdingOwner != null)
            return;
        _restoringContainerOnClient = true;
        try
        {
            origin.OriginOwner.TryAdd(thing, canMergeWithExistingStacks: false);
        }
        catch
        {
            // Best-effort container restoration until Host authoritative delta arrives.
        }
        finally
        {
            _restoringContainerOnClient = false;
        }
    }

    private static void RestorePendingExistingEntityOrigins()
    {
        for (int i = 0; i < PendingExistingEntitySpawns.Count; i++)
            TryRestoreClientContainerOrigin(PendingExistingEntitySpawns[i].ExistingThing, PendingExistingEntitySpawns[i].Origin);
    }

    private static void RestoreAndClearPendingExistingEntitySpawns()
    {
        RestorePendingExistingEntityOrigins();
        PendingExistingEntitySpawns.Clear();
    }

    private static void CleanupUnspawnedClientThingsSafe(List<Thing> things, Map? map)
    {
        for (int i = 0; i < things.Count; i++)
        {
            if (!TryClassifyExistingHostEntityForSpawn(things[i], map, out var origin))
                CleanupUnspawnedClientThing(things[i]);
            else
                TryRestoreClientContainerOrigin(things[i], origin);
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
