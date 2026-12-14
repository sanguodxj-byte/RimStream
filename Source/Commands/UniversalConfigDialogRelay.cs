using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Unified <see cref="WindowStack.TryRemove"/> &amp; <see cref="WindowStack.Add"/> dispatch hub,
/// hash-deduplicated <see cref="IExposable"/> config-dialog sync relay, and ARCH-U8 generic
/// single-Pawn non-core Mod appearance/comp window close diff relay.
/// </summary>
public static class UniversalConfigDialogRelay
{
    private sealed class GlobalCompSnap(int scope, int mapId, string typeFullName, string shortName, string beforeXml)
    {
        public int Scope { get; } = scope;
        public int MapId { get; } = mapId;
        public string TypeFullName { get; } = typeFullName;
        public string ShortName { get; } = shortName;
        public string BeforeXml { get; set; } = beforeXml;
    }
    private sealed class FactionSnap(
        int loadId,
        string name,
        Color color,
        string factionDefName,
        byte leaderNameKind,
        string leaderFirst,
        string leaderNick,
        string leaderLast,
        List<FactionRelationEntry> relations)
    {
        public int LoadId { get; } = loadId;
        public string Name { get; set; } = name;
        public Color Color { get; set; } = color;
        public string FactionDefName { get; set; } = factionDefName;
        public byte LeaderNameKind { get; set; } = leaderNameKind;
        public string LeaderFirst { get; set; } = leaderFirst;
        public string LeaderNick { get; set; } = leaderNick;
        public string LeaderLast { get; set; } = leaderLast;
        public List<FactionRelationEntry> Relations { get; set; } = relations;
    }

    private sealed class PawnWindowSnapshot(
        int mapId,
        int pawnId,
        string appearancePayload,
        List<ExposableDiffSession.ModCompSnap> comps,
        List<ExposableDiffSession.ModHediffSnap> hediffs)
    {
        public int MapId { get; } = mapId;
        public int PawnId { get; } = pawnId;
        public string AppearancePayload { get; set; } = appearancePayload;
        public List<ExposableDiffSession.ModCompSnap> Comps { get; } = comps;
        public List<ExposableDiffSession.ModHediffSnap> Hediffs { get; } = hediffs;
    }

    private sealed class ThingWindowSnapshot(
        int mapId,
        int thingId,
        List<ExposableDiffSession.ModCompSnap> comps)
    {
        public int MapId { get; } = mapId;
        public int ThingId { get; } = thingId;
        public List<ExposableDiffSession.ModCompSnap> Comps { get; } = comps;
    }

    private sealed class WorldObjectWindowSnapshot(
        int worldObjectId,
        string typeFullName,
        string shortName,
        string beforeXml)
    {
        public int WorldObjectId { get; } = worldObjectId;
        public string TypeFullName { get; } = typeFullName;
        public string ShortName { get; } = shortName;
        public string BeforeXml { get; set; } = beforeXml;
    }

    private sealed class GlobalPanelWindowSnapshot(
        int mapId,
        string researchDefName,
        bool useWorkPriorities,
        List<GlobalCompSnap> components,
        List<FactionSnap> factions)
    {
        public int MapId { get; } = mapId;
        public string ResearchDefName { get; set; } = researchDefName;
        public bool UseWorkPriorities { get; set; } = useWorkPriorities;
        public List<GlobalCompSnap> Components { get; } = components;
        public List<FactionSnap> Factions { get; } = factions;
    }

    internal const int MaxDropPodThingsPerBatch = UniversalWindowSideEffectRelay.MaxDropPodThingsPerBatch;
    internal const int MaxDropPodBatchXmlBytes = UniversalWindowSideEffectRelay.MaxDropPodBatchXmlBytes;
    internal const int MaxFactionRelationsPerPayload = 256;

    private static readonly FieldInfo? SettlementCachedMatField =
        typeof(Settlement).GetField("cachedMat", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FactionRelationsField =
        typeof(Faction).GetField("relations", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly Dictionary<string, Func<Window, bool, bool>> CloseHandlersByKey = new(StringComparer.Ordinal);
    private static readonly List<Func<Window, bool, bool>> CloseHandlers = new();
    private static readonly Dictionary<(ColonyStateActionKind Kind, int MapId, string DefName), ulong> LastConfigHash = new();
    private static readonly Dictionary<Type, FieldInfo[]> PawnFieldCache = new();
    private static readonly Dictionary<Type, FieldInfo[]> ThingFieldCache = new();
    private static readonly Dictionary<Type, FieldInfo[]> WorldObjectFieldCache = new();
    private static readonly ConditionalWeakTable<Window, PawnWindowSnapshot> PawnWindowSnapshots = new();
    private static readonly ConditionalWeakTable<Window, ThingWindowSnapshot> ThingWindowSnapshots = new();
    private static readonly ConditionalWeakTable<Window, WorldObjectWindowSnapshot> WorldObjectWindowSnapshots = new();
    private static readonly ConditionalWeakTable<Window, GlobalPanelWindowSnapshot> GlobalPanelWindowSnapshots = new();
    private static readonly List<System.WeakReference<Window>> ActiveTrackedWindows = new();
    private static bool _patched;
    internal static Action<bool, int, ColonyStateActionKind, int, int, string, string>? TestEmitOverride;

    public static void EnsurePatched(Harmony harmony)
    {
        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterAddPostfix("UniversalConfigDialogRelay.Add", WindowStack_Add_Postfix);
        WindowLifecycleHub.RegisterRemovePostfix("UniversalConfigDialogRelay.Remove", WindowStack_TryRemove_Postfix);
        UniversalWindowSideEffectRelay.EnsurePatched(harmony);

        if (_patched) return;
        _patched = true;
    }

    public static void RegisterCloseHandler(string key, Func<Window, bool, bool> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(handler);
        if (CloseHandlersByKey.ContainsKey(key)) return;
        CloseHandlersByKey[key] = handler;
        CloseHandlers.Add(handler);
    }

    public static void RegisterExposable<TWindow>(
        string key,
        Func<TWindow, (int MapId, IExposable? Target, ColonyStateActionKind Kind, string DefName)> resolver)
        where TWindow : Window
    {
        ArgumentNullException.ThrowIfNull(resolver);
        RegisterCloseHandler(key, (window, isClient) =>
        {
            if (window is not TWindow typed) return false;
            var (mapId, target, kind, defName) = resolver(typed);
            if (target == null) return true;
            if (!ThingScribeSerializer.TrySerializeExposable(target, out string xml)) return true;

            ulong hash = SyncPerfTuning.ComputeFnv1a64($"{mapId}|{(int)kind}|{defName}|{xml}");
            var cacheKey = (kind, mapId, defName ?? string.Empty);
            if (LastConfigHash.TryGetValue(cacheKey, out ulong prev) && prev == hash) return true;
            LastConfigHash[cacheKey] = hash;

            EmitStateAction(isClient, mapId, kind, 0, 0, defName ?? string.Empty, xml);
            return true;
        });
    }

    public static void EmitStateAction(
        bool isClient,
        int mapId,
        ColonyStateActionKind kind,
        int targetId,
        int intParam,
        string defName,
        string xml = "") =>
        ColonyStateSync.EmitStateAction(isClient, mapId, kind, targetId, intParam, defName, xml);

    // ==================== ARCH-U8: Pawn Appearance Window Codec & Binding ====================

    public static string EncodePawnAppearancePayload(
        byte nameKind,
        string firstOrSingle,
        string nick,
        string last,
        string hairDefName,
        Color hairColor)
    {
        using var ms = new MemoryStream(128);
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write((byte)1);
            w.Write(nameKind);
            w.Write(firstOrSingle ?? string.Empty);
            w.Write(nick ?? string.Empty);
            w.Write(last ?? string.Empty);
            w.Write(hairDefName ?? string.Empty);
            w.Write(hairColor.r);
            w.Write(hairColor.g);
            w.Write(hairColor.b);
            w.Write(hairColor.a);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    public static bool TryDecodePawnAppearancePayload(
        string payload,
        out byte nameKind,
        out string firstOrSingle,
        out string nick,
        out string last,
        out string hairDefName,
        out Color hairColor)
    {
        nameKind = 0;
        firstOrSingle = string.Empty;
        nick = string.Empty;
        last = string.Empty;
        hairDefName = string.Empty;
        hairColor = Color.white;
        if (string.IsNullOrWhiteSpace(payload)) return false;

        byte[] raw;
        try { raw = Convert.FromBase64String(payload); }
        catch { return false; }

        try
        {
            using var ms = new MemoryStream(raw);
            using var r = new BinaryReader(ms, System.Text.Encoding.UTF8);
            byte ver = r.ReadByte();
            if (ver != 1) return false;
            nameKind = r.ReadByte();
            if (nameKind > 2) return false;
            firstOrSingle = r.ReadString();
            nick = r.ReadString();
            last = r.ReadString();
            hairDefName = r.ReadString();
            float cr = r.ReadSingle();
            float cg = r.ReadSingle();
            float cb = r.ReadSingle();
            float ca = r.ReadSingle();
            if (float.IsNaN(cr) || float.IsNaN(cg) || float.IsNaN(cb) || float.IsNaN(ca))
                return false;
            hairColor = new Color(cr, cg, cb, ca);
            return ms.Position == ms.Length;
        }
        catch
        {
            return false;
        }
    }

    internal static Pawn? TryExtractUniqueBoundPawn(Window? window)
    {
        if (window == null) return null;
        var fields = GetPawnFields(window.GetType());
        Pawn? found = null;
        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i].GetValue(window) is not Pawn p) continue;
            if (found == null) found = p;
            else if (!ReferenceEquals(found, p)) return null;
        }
        return found;
    }

    internal static ThingWithComps? TryExtractUniqueBoundThingWithComps(Window? window)
    {
        if (window == null) return null;
        var fields = GetThingOrCompFields(window.GetType());
        ThingWithComps? found = null;
        for (int i = 0; i < fields.Length; i++)
        {
            object? val = fields[i].GetValue(window);
            ThingWithComps? twc = val as ThingWithComps ?? (val as ThingComp)?.parent;
            if (twc == null || twc is Pawn) continue;
            if (found == null) found = twc;
            else if (!ReferenceEquals(found, twc)) return null;
        }
        return found;
    }

    internal static WorldObject? TryExtractUniqueBoundWorldObject(Window? window)
    {
        if (window == null) return null;
        var fields = GetWorldObjectFields(window.GetType());
        WorldObject? found = null;
        for (int i = 0; i < fields.Length; i++)
        {
            object? val = fields[i].GetValue(window);
            WorldObject? wo = val as WorldObject ?? (val as WorldObjectComp)?.parent;
            if (wo == null || !ThingScribeSerializer.IsNonCoreModType(wo.GetType())) continue;
            if (found == null) found = wo;
            else if (!ReferenceEquals(found, wo)) return null;
        }
        return found;
    }

    internal static bool TryApplyAction(in ColonyStateActionPayload act, bool isHost, int sourcePeerId = 0)
    {
        if (act.Kind == ColonyStateActionKind.ModGlobalComponentScribe)
            return TryApplyGlobalComponentScribe(act, isHost, sourcePeerId);

        if (act.Kind != ColonyStateActionKind.PawnAppearanceWindowSync) return false;
        if (act.MapId < 0 || act.TargetId < 0) return false;
        if (!TryDecodePawnAppearancePayload(
                act.XmlPayload,
                out byte nameKind,
                out string firstOrSingle,
                out string nick,
                out string last,
                out string hairDefName,
                out Color hairColor))
        {
            return false;
        }

        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null) return false;
        if (ColonyStateSync.FindThingOnMap(map, act.TargetId) is not Pawn pawn) return false;

        if (nameKind == 1 && !string.IsNullOrEmpty(firstOrSingle))
        {
            pawn.Name = new NameSingle(firstOrSingle);
        }
        else if (nameKind == 2 && !string.IsNullOrEmpty(firstOrSingle) && !string.IsNullOrEmpty(last))
        {
            pawn.Name = new NameTriple(firstOrSingle, nick, last);
        }

        if (pawn.story != null)
        {
            if (!string.IsNullOrEmpty(hairDefName))
            {
                var hd = DefDatabase<HairDef>.GetNamedSilentFail(hairDefName);
                if (hd != null) pawn.story.hairDef = hd;
            }
            pawn.story.HairColor = hairColor;
        }

        pawn.Drawer?.renderer?.SetAllGraphicsDirty();
        return true;
    }

    // ==================== ARCH-U20a / ARCH-U20b Codecs ====================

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

    internal readonly record struct FactionRelationEntry(
        int OtherFactionLoadId,
        int BaseGoodwill,
        FactionRelationKind Kind);

    internal readonly record struct FactionMetaPayload(
        string Name,
        Color Color,
        string FactionDefName,
        byte LeaderNameKind,
        string LeaderFirst,
        string LeaderNick,
        string LeaderLast,
        IReadOnlyList<FactionRelationEntry> Relations);

    internal static string EncodeFactionMetaPayload(string name, Color color)
    {
        using var ms = new MemoryStream(64);
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write((byte)1);
            w.Write(name ?? string.Empty);
            w.Write(color.r);
            w.Write(color.g);
            w.Write(color.b);
            w.Write(color.a);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    internal static string EncodeFactionMetaPayload(in FactionMetaPayload meta)
    {
        var rels = meta.Relations ?? Array.Empty<FactionRelationEntry>();
        int count = Math.Min(rels.Count, MaxFactionRelationsPerPayload);
        using var ms = new MemoryStream(128 + count * 9);
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write((byte)2);
            w.Write(meta.Name ?? string.Empty);
            w.Write(meta.Color.r);
            w.Write(meta.Color.g);
            w.Write(meta.Color.b);
            w.Write(meta.Color.a);
            w.Write(meta.FactionDefName ?? string.Empty);
            w.Write(meta.LeaderNameKind);
            w.Write(meta.LeaderFirst ?? string.Empty);
            w.Write(meta.LeaderNick ?? string.Empty);
            w.Write(meta.LeaderLast ?? string.Empty);
            w.Write(count);
            for (int i = 0; i < count; i++)
            {
                w.Write(rels[i].OtherFactionLoadId);
                w.Write(Math.Clamp(rels[i].BaseGoodwill, -100, 100));
                w.Write((byte)rels[i].Kind);
            }
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    internal static bool TryDecodeFactionMetaPayload(string payload, out string name, out Color color)
    {
        name = string.Empty;
        color = Color.white;
        if (!TryDecodeFactionMetaPayload(payload, out FactionMetaPayload meta))
            return false;
        name = meta.Name;
        color = meta.Color;
        return true;
    }

    internal static bool TryDecodeFactionMetaPayload(string payload, out FactionMetaPayload meta)
    {
        meta = default;
        if (string.IsNullOrWhiteSpace(payload) || payload.Length > ColonyStateProtocol.MaxXmlBytes / 2)
            return false;

        byte[] raw;
        try { raw = Convert.FromBase64String(payload); }
        catch { return false; }

        try
        {
            using var ms = new MemoryStream(raw);
            using var r = new BinaryReader(ms, System.Text.Encoding.UTF8);
            byte ver = r.ReadByte();
            if (ver != 1 && ver != 2) return false;
            string name = r.ReadString();
            float cr = r.ReadSingle();
            float cg = r.ReadSingle();
            float cb = r.ReadSingle();
            float ca = r.ReadSingle();
            if (!float.IsFinite(cr) || !float.IsFinite(cg) || !float.IsFinite(cb) || !float.IsFinite(ca))
                return false;
            var color = new Color(cr, cg, cb, ca);

            if (ver == 1)
            {
                if (ms.Position != ms.Length) return false;
                meta = new FactionMetaPayload(
                    name,
                    color,
                    string.Empty,
                    0,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    Array.Empty<FactionRelationEntry>());
                return true;
            }

            string defName = r.ReadString();
            byte leaderKind = r.ReadByte();
            if (leaderKind > 2) return false;
            string leaderFirst = r.ReadString();
            string leaderNick = r.ReadString();
            string leaderLast = r.ReadString();
            int relCount = r.ReadInt32();
            if (relCount < 0 || relCount > MaxFactionRelationsPerPayload) return false;
            var rels = relCount == 0 ? Array.Empty<FactionRelationEntry>() : new FactionRelationEntry[relCount];
            for (int i = 0; i < relCount; i++)
            {
                int otherId = r.ReadInt32();
                int goodwill = r.ReadInt32();
                byte kindByte = r.ReadByte();
                if (kindByte > (byte)FactionRelationKind.Ally) return false;
                if (goodwill < -100 || goodwill > 100) return false;
                rels[i] = new FactionRelationEntry(otherId, goodwill, (FactionRelationKind)kindByte);
            }
            if (ms.Position != ms.Length) return false;

            meta = new FactionMetaPayload(
                name,
                color,
                defName,
                leaderKind,
                leaderFirst,
                leaderNick,
                leaderLast,
                rels);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string EncodeIncidentParmsPayload(in IncidentParmsPayload p) =>
        UniversalWindowSideEffectRelay.EncodeIncidentParmsPayload(new UniversalWindowSideEffectRelay.IncidentParmsPayload(
            (UniversalWindowSideEffectRelay.IncidentTargetKind)(byte)p.TargetKind,
            p.TargetId,
            p.Points,
            p.FactionLoadId,
            p.Forced,
            p.SpawnCenter,
            p.CustomLetterLabel,
            p.CustomLetterText,
            p.BypassStorytellerSettings,
            p.SendLetter,
            p.Silent,
            p.SpawnRotation,
            p.PodOpenDelay));

    internal static bool TryDecodeIncidentParmsPayload(string payload, out IncidentParmsPayload decoded)
    {
        if (!UniversalWindowSideEffectRelay.TryDecodeIncidentParmsPayload(payload, out var inner))
        {
            decoded = default;
            return false;
        }
        decoded = new IncidentParmsPayload(
            (IncidentTargetKind)(byte)inner.TargetKind,
            inner.TargetId,
            inner.Points,
            inner.FactionLoadId,
            inner.Forced,
            inner.SpawnCenter,
            inner.CustomLetterLabel,
            inner.CustomLetterText,
            inner.BypassStorytellerSettings,
            inner.SendLetter,
            inner.Silent,
            inner.SpawnRotation,
            inner.PodOpenDelay);
        return true;
    }

    internal static bool TryEncodeWindowSpawnBatchPayload(in WindowSpawnBatchPayload p, out string encoded) =>
        UniversalWindowSideEffectRelay.TryEncodeWindowSpawnBatchPayload(new UniversalWindowSideEffectRelay.WindowSpawnBatchPayload(
            p.Mode,
            p.CellX,
            p.CellZ,
            p.RotByte,
            p.OpenDelay,
            p.CanInstaDrop,
            p.LeaveSlag,
            p.CanRoofPunch,
            p.Forbid,
            p.AllowFogged,
            p.FactionLoadId,
            p.WipeModeByte,
            p.ForbidLeavings,
            p.ThingXmls), out encoded);

    internal static bool TryDecodeWindowSpawnBatchPayload(string payload, out WindowSpawnBatchPayload decoded)
    {
        if (!UniversalWindowSideEffectRelay.TryDecodeWindowSpawnBatchPayload(payload, out var inner))
        {
            decoded = default;
            return false;
        }
        decoded = new WindowSpawnBatchPayload(
            inner.Mode,
            inner.CellX,
            inner.CellZ,
            inner.RotByte,
            inner.OpenDelay,
            inner.CanInstaDrop,
            inner.LeaveSlag,
            inner.CanRoofPunch,
            inner.Forbid,
            inner.AllowFogged,
            inner.FactionLoadId,
            inner.WipeModeByte,
            inner.ForbidLeavings,
            inner.ThingXmls);
        return true;
    }

    internal static void ReassignFreshHostThingIds(Thing? thing, Func<int>? idAllocator = null) =>
        UniversalWindowSideEffectRelay.ReassignFreshHostThingIds(thing, idAllocator);

    private static bool TryApplyGlobalComponentScribe(in ColonyStateActionPayload act, bool isHost, int sourcePeerId)
    {
        // Scope: 0=GameComponent, 1=WorldComponent, 2=MapComponent, 3=WorldObject,
        //        4=PlaySettings.useWorkPriorities, 5=FactionMeta, 6=WindowIncident, 7=WindowDropPod/Spawn, 8=WindowLaunchThingsOfType
        switch (act.IntParam)
        {
            case 4:
            {
                if (Current.Game?.playSettings == null) return false;
                Current.Game.playSettings.useWorkPriorities = act.TargetId != 0;
                return true;
            }
            case 5:
            {
                if (act.TargetId < 0) return false;
                if (!TryDecodeFactionMetaPayload(act.XmlPayload, out FactionMetaPayload meta))
                    return false;
                var factions = Current.Game?.World?.factionManager?.AllFactionsListForReading;
                if (factions == null) return false;
                for (int i = 0; i < factions.Count; i++)
                {
                    var f = factions[i];
                    if (f != null && f.loadID == act.TargetId)
                    {
                        ApplyFactionMetaToLive(f, meta, factions);
                        return true;
                    }
                }
                return false;
            }
            case 6:
            case 7:
            case 8:
                return UniversalWindowSideEffectRelay.TryApplySideEffectScope(act, isHost);
        }

        if (!GenericITabCompSync.TryDecodeThingCompXmlPayload(act.XmlPayload, out string typeFullName, out string diffXml))
            return false;

        Map? mapCtx = act.IntParam == 2 ? ColonyStateSync.FindMap(act.MapId) : null;
        IExposable? targetExposable = act.IntParam switch
        {
            0 => ComponentIdentity.Resolve(Current.Game?.components, typeFullName),
            1 => ComponentIdentity.Resolve(Current.Game?.World?.components, typeFullName),
            2 => ComponentIdentity.Resolve(mapCtx?.components, typeFullName),
            3 => EntityLookup.FindUniqueWorldObject(act.TargetId),
            _ => null
        };
        if (targetExposable == null || targetExposable.GetType().FullName != typeFullName ||
            !ThingScribeSerializer.IsNonCoreModType(targetExposable.GetType()) ||
            targetExposable is MapComponent mc && mc.map != mapCtx ||
            targetExposable is WorldComponent wc && wc.world != Current.Game?.World) return false;
        if (!ThingScribeSerializer.TrySerializeExposable(targetExposable, out string liveXml)) return false;
        if (!GenericITabCompSync.TryMergeEdit(act, isHost, sourcePeerId, typeFullName, liveXml, diffXml, out string mergedXml)) return false;
        bool applied = ThingScribeSerializer.TryRefreshExposableInPlace(targetExposable, mergedXml, mapCtx);
        if (applied && isHost)
        {
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(
                act.IntParam == 2 ? mapCtx : null,
                act.IntParam == 3 ? MapSubstateKind.WorldObjects : MapSubstateKind.ModComponents);
        }
        return applied;
    }

    internal static bool DispatchWindowCloseForTest(Window? window, bool isClient)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || window == null) return false;
        for (int i = 0; i < CloseHandlers.Count; i++)
        {
            if (CloseHandlers[i](window, isClient))
                return true;
        }
        return false;
    }

    internal static void ResetForTest()
    {
        CloseHandlersByKey.Clear();
        CloseHandlers.Clear();
        LastConfigHash.Clear();
        TestEmitOverride = null;
        ActiveTrackedWindows.Clear();
        UniversalWindowSideEffectRelay.ResetForTest();
        _patched = false;
    }

    internal static void ApplyFactionMetaToLive(Faction f, in FactionMetaPayload meta, IReadOnlyList<Faction>? allFactions = null)
    {
        Color prevColor = f.color ?? (f.def != null ? f.Color : Color.white);
        string prevDefName = f.def?.defName ?? string.Empty;

        f.Name = meta.Name;
        f.color = meta.Color;
        bool visualChanged = !ColorsBitEqual(prevColor, meta.Color);

        if (!string.IsNullOrEmpty(meta.FactionDefName) &&
            !string.Equals(prevDefName, meta.FactionDefName, StringComparison.Ordinal))
        {
            var newDef = DefDatabase<FactionDef>.GetNamedSilentFail(meta.FactionDefName);
            if (newDef != null)
            {
                f.def = newDef;
                visualChanged = true;
            }
        }

        if (f.leader != null && meta.LeaderNameKind != 0)
        {
            if (meta.LeaderNameKind == 1 && !string.IsNullOrEmpty(meta.LeaderFirst))
            {
                f.leader.Name = new NameSingle(meta.LeaderFirst);
            }
            else if (meta.LeaderNameKind == 2 && !string.IsNullOrEmpty(meta.LeaderFirst) && !string.IsNullOrEmpty(meta.LeaderLast))
            {
                f.leader.Name = new NameTriple(meta.LeaderFirst, meta.LeaderNick, meta.LeaderLast);
            }
        }

        if (meta.Relations is { Count: > 0 } && allFactions != null)
        {
            for (int i = 0; i < meta.Relations.Count; i++)
            {
                var relEntry = meta.Relations[i];
                if (relEntry.OtherFactionLoadId == f.loadID) continue;
                Faction? other = null;
                for (int j = 0; j < allFactions.Count; j++)
                {
                    if (allFactions[j] != null && allFactions[j].loadID == relEntry.OtherFactionLoadId)
                    {
                        other = allFactions[j];
                        break;
                    }
                }
                if (other == null) continue;

                int clampedGoodwill = Math.Clamp(relEntry.BaseGoodwill, -100, 100);
                var relAB = FindDirectFactionRelation(f, other);
                if (relAB != null)
                {
                    relAB.baseGoodwill = clampedGoodwill;
                    relAB.kind = relEntry.Kind;
                }
                var relBA = FindDirectFactionRelation(other, f);
                if (relBA != null)
                {
                    relBA.baseGoodwill = clampedGoodwill;
                    relBA.kind = relEntry.Kind;
                }
            }
        }

        if (visualChanged && SettlementCachedMatField != null)
        {
            var settlements = Current.Game?.World?.worldObjects?.Settlements;
            if (settlements != null)
            {
                for (int i = 0; i < settlements.Count; i++)
                {
                    var s = settlements[i];
                    if (s != null && ReferenceEquals(s.Faction, f))
                    {
                        SettlementCachedMatField.SetValue(s, null);
                    }
                }
            }
        }
    }

    private static void WindowStack_Add_Postfix(Window __0)
    {
        if (__0 == null || MirrorSyncRuntime.IsApplyingRemote) return;
        bool isReadyMirrorClient = MirrorWorldBootstrap.IsCurrentGameMirror && MirrorWorldBootstrap.IsMirrorWorldReady;
        if (!isReadyMirrorClient && !ColonyStateSync.CanBroadcastFromHost) return;
        var winType = __0.GetType();
        if (winType.Assembly == typeof(UniversalConfigDialogRelay).Assembly) return;
        if (!ThingScribeSerializer.IsNonCoreModType(winType)) return;
        if (typeof(ImmediateWindow).IsAssignableFrom(winType) ||
            typeof(FloatMenu).IsAssignableFrom(winType) ||
            typeof(Dialog_NodeTree).IsAssignableFrom(winType) ||
            typeof(Dialog_MessageBox).IsAssignableFrom(winType) ||
            typeof(Dialog_Slider).IsAssignableFrom(winType) ||
            UniversalTransferableRelay.IsRegisteredCargoWindow(winType))
            return;

        // ARCH-U17: Non-core MainTabWindow -> snapshot stateful global/world/map components + Research + PlaySettings
        if (typeof(MainTabWindow).IsAssignableFrom(winType))
        {
            SnapshotGlobalPanel(__0);
            return;
        }

        if (__0.layer != WindowLayer.Dialog) return;
        if (!IsEligibleBoundPawnWindow(winType)) return;
        if (ColonyStateSync.FindChoiceLetterField(__0) != null) return;
        // 1. ARCH-U8 + ARCH-U15: Unique bound Pawn (appearance + non-core ThingComps + non-core Hediffs)
        var pawn = TryExtractUniqueBoundPawn(__0);
        if (pawn != null && pawn.Spawned && pawn.Map != null)
        {
            var comps = ExposableDiffSession.CaptureThingComps(pawn, nonCoreOnly: true);
            var hediffs = ExposableDiffSession.CapturePawnHediffs(pawn, nonCoreOnly: true);

            PawnWindowSnapshots.Remove(__0);
            PawnWindowSnapshots.Add(__0, new PawnWindowSnapshot(
                pawn.Map.uniqueID,
                pawn.thingIDNumber,
                EncodePawnAppearanceFromPawn(pawn),
                comps,
                hediffs));
            TrackActiveWindow(__0);
            return;
        }

        // 2. ARCH-U15: Unique bound non-Pawn ThingWithComps / ThingComp -> snapshot ThingComps
        var thing = TryExtractUniqueBoundThingWithComps(__0);
        if (thing != null && thing.Spawned && thing.Map != null && thing.AllComps != null && thing.AllComps.Count > 0)
        {
            var comps = ExposableDiffSession.CaptureThingComps(thing, nonCoreOnly: false);
            if (comps.Count > 0)
            {
                ThingWindowSnapshots.Remove(__0);
                ThingWindowSnapshots.Add(__0, new ThingWindowSnapshot(thing.Map.uniqueID, thing.thingIDNumber, comps));
                TrackActiveWindow(__0);
                return;
            }
        }

        // 3. ARCH-U15: Unique bound non-core WorldObject -> snapshot Exposable XML
        var wo = TryExtractUniqueBoundWorldObject(__0);
        if (wo != null && ThingScribeSerializer.TrySerializeExposable(wo, out string woXml))
        {
            WorldObjectWindowSnapshots.Remove(__0);
            WorldObjectWindowSnapshots.Add(__0, new WorldObjectWindowSnapshot(
                wo.ID,
                wo.GetType().FullName ?? wo.GetType().Name,
                wo.GetType().Name,
                woXml));
            TrackActiveWindow(__0);
            return;
        }

        // 4. ARCH-U17: Fallback for non-core global Window (no unique bound entity) -> snapshot global components
        SnapshotGlobalPanel(__0);
    }

    private static void WindowStack_TryRemove_Postfix(Window window, bool __result)
    {
        if (!__result || MirrorSyncRuntime.IsApplyingRemote || window == null) return;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror && MirrorWorldBootstrap.IsMirrorWorldReady;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost) return;

        UntrackActiveWindow(window);

        for (int i = 0; i < CloseHandlers.Count; i++)
        {
            if (CloseHandlers[i](window, isClient))
            {
                PawnWindowSnapshots.Remove(window);
                ThingWindowSnapshots.Remove(window);
                WorldObjectWindowSnapshots.Remove(window);
                GlobalPanelWindowSnapshots.Remove(window);
                return;
            }
        }

        FlushTrackedWindowDiffs(window, isClient, advanceBaseline: false);
        PawnWindowSnapshots.Remove(window);
        ThingWindowSnapshots.Remove(window);
        WorldObjectWindowSnapshots.Remove(window);
        GlobalPanelWindowSnapshots.Remove(window);
    }

    internal static void FlushTrackedWindowDiffs(Window? window, bool advanceBaseline)
    {
        if (window == null || MirrorSyncRuntime.IsApplyingRemote) return;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost)
        {
            if (TestEmitOverride == null) return;
            isClient = true;
        }

        FlushTrackedWindowDiffs(window, isClient, advanceBaseline);
    }

    private static void FlushTrackedWindowDiffs(Window window, bool isClient, bool advanceBaseline)
    {
        if (PawnWindowSnapshots.TryGetValue(window, out var snap))
        {
            FlushPawnWindowDiff(snap, isClient, advanceBaseline);
            return;
        }

        if (ThingWindowSnapshots.TryGetValue(window, out var tSnap))
        {
            FlushThingWindowDiff(tSnap, isClient, advanceBaseline);
            return;
        }

        if (WorldObjectWindowSnapshots.TryGetValue(window, out var woSnap))
        {
            FlushWorldObjectWindowDiff(woSnap, isClient, advanceBaseline);
            return;
        }

        if (GlobalPanelWindowSnapshots.TryGetValue(window, out var gSnap))
        {
            FlushGlobalPanelDiff(gSnap, isClient, advanceBaseline);
        }
    }

    internal static void SimulateModWindowGuiFrameForTest(Window modWindow, Action guiCallback) =>
        UniversalWindowSideEffectRelay.SimulateModWindowGuiFrameForTest(modWindow, guiCallback);

    internal static bool InvokeGenSpawnPrefixForTest(
        Thing newThing,
        IntVec3 loc,
        Map map,
        Rot4 rot,
        WipeMode wipeMode,
        bool forbidLeavings,
        out Thing result) =>
        UniversalWindowSideEffectRelay.InvokeGenSpawnPrefixForTest(newThing, loc, map, rot, wipeMode, forbidLeavings, out result);

    internal static bool InvokeLaunchThingsPrefixForTest(ThingDef resDef, int debt, Map map, TradeShip? trader = null) =>
        UniversalWindowSideEffectRelay.InvokeLaunchThingsPrefixForTest(resDef, debt, map, trader);

    private static void FlushPawnWindowDiff(PawnWindowSnapshot snap, bool isClient, bool advanceBaseline)
    {
        var map = ColonyStateSync.FindMap(snap.MapId);
        if (map == null || ColonyStateSync.FindThingOnMap(map, snap.PawnId) is not Pawn pawn || !pawn.Spawned)
            return;

        string afterAppearance = EncodePawnAppearanceFromPawn(pawn);
        if (!string.Equals(snap.AppearancePayload, afterAppearance, StringComparison.Ordinal))
        {
            if (isClient)
                MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(pawn.thingIDNumber, 350);
            EmitStateAction(
                isClient,
                snap.MapId,
                ColonyStateActionKind.PawnAppearanceWindowSync,
                snap.PawnId,
                0,
                pawn.def?.defName ?? string.Empty,
                afterAppearance);
            if (advanceBaseline)
                snap.AppearancePayload = afterAppearance;
        }

        ExposableDiffSession.FlushThingCompsDiff(snap.MapId, pawn, snap.Comps, isClient, advanceBaseline, nonCoreOnlyOnPawn: true);
        ExposableDiffSession.FlushPawnHediffsDiff(snap.MapId, pawn, snap.Hediffs, isClient, advanceBaseline, detectAddedNonCoreHediffs: true);
    }

    private static void FlushThingWindowDiff(ThingWindowSnapshot snap, bool isClient, bool advanceBaseline)
    {
        var map = ColonyStateSync.FindMap(snap.MapId);
        if (map == null || ColonyStateSync.FindThingOnMap(map, snap.ThingId) is not ThingWithComps thing || !thing.Spawned)
            return;

        ExposableDiffSession.FlushThingCompsDiff(snap.MapId, thing, snap.Comps, isClient, advanceBaseline, nonCoreOnlyOnPawn: false);
    }

    private static void FlushWorldObjectWindowDiff(WorldObjectWindowSnapshot snap, bool isClient, bool advanceBaseline)
    {
        var matched = EntityLookup.FindUniqueWorldObject(snap.WorldObjectId);
        if (matched == null || matched.GetType().FullName != snap.TypeFullName) return;
        if (!ThingScribeSerializer.TrySerializeExposable(matched, out string afterXml)) return;
        if (string.Equals(snap.BeforeXml, afterXml, StringComparison.Ordinal)) return;
        if (!ThingScribeSerializer.TryBuildExposableTopLevelDiff(snap.BeforeXml, afterXml, out string diffXml)) return;

        string encoded = GenericITabCompSync.EncodeThingCompXmlPayload(snap.TypeFullName, diffXml);
        if (encoded.Length > ColonyStateProtocol.MaxXmlBytes / 2) return;

        EmitStateAction(
            isClient,
            -1,
            ColonyStateActionKind.ModGlobalComponentScribe,
            snap.WorldObjectId,
            3, // WorldObject scope
            snap.ShortName,
            encoded);
        if (advanceBaseline)
            snap.BeforeXml = afterXml;
    }

    private static void SnapshotGlobalPanel(Window window)
    {
        var comps = new List<GlobalCompSnap>();
        var gameComps = Current.Game?.components;
        if (gameComps != null)
        {
            for (int i = 0; i < gameComps.Count; i++)
            {
                var c = gameComps[i];
                if (c == null || !HostSyncPublisher.IsStatefulModComponentType(c.GetType(), typeof(GameComponent))) continue;
                if (!ThingScribeSerializer.TrySerializeExposable(c, out string xml)) continue;
                comps.Add(new GlobalCompSnap(0, -1, c.GetType().FullName ?? c.GetType().Name, c.GetType().Name, xml));
            }
        }

        var worldComps = Current.Game?.World?.components;
        if (worldComps != null)
        {
            for (int i = 0; i < worldComps.Count; i++)
            {
                var c = worldComps[i];
                if (c == null || !HostSyncPublisher.IsStatefulModComponentType(c.GetType(), typeof(WorldComponent))) continue;
                if (!ThingScribeSerializer.TrySerializeExposable(c, out string xml)) continue;
                comps.Add(new GlobalCompSnap(1, -1, c.GetType().FullName ?? c.GetType().Name, c.GetType().Name, xml));
            }
        }

        int curMapId = Find.CurrentMap?.uniqueID ?? -1;
        var mapComps = Find.CurrentMap?.components;
        if (mapComps != null && curMapId >= 0)
        {
            for (int i = 0; i < mapComps.Count; i++)
            {
                var c = mapComps[i];
                if (c == null || !HostSyncPublisher.IsStatefulModComponentType(c.GetType(), typeof(MapComponent))) continue;
                if (!ThingScribeSerializer.TrySerializeExposable(c, out string xml)) continue;
                comps.Add(new GlobalCompSnap(2, curMapId, c.GetType().FullName ?? c.GetType().Name, c.GetType().Name, xml));
            }
        }

        var factions = new List<FactionSnap>();
        var allFactions = Current.Game?.World?.factionManager?.AllFactionsListForReading;
        if (allFactions != null)
        {
            for (int i = 0; i < allFactions.Count; i++)
            {
                var f = allFactions[i];
                if (f == null) continue;
                factions.Add(BuildFactionSnap(f, allFactions));
            }
        }

        string researchDef = Current.Game?.researchManager?.GetProject()?.defName ?? string.Empty;
        bool useWorkPrio = Current.Game?.playSettings?.useWorkPriorities ?? false;

        GlobalPanelWindowSnapshots.Remove(window);
        GlobalPanelWindowSnapshots.Add(window, new GlobalPanelWindowSnapshot(curMapId, researchDef, useWorkPrio, comps, factions));
        TrackActiveWindow(window);
    }

    internal static void SnapshotGlobalPanelForTest(Window window) => SnapshotGlobalPanel(window);

    private static bool ColorsBitEqual(Color a, Color b)
    {
        return BitConverter.SingleToInt32Bits(a.r) == BitConverter.SingleToInt32Bits(b.r) &&
               BitConverter.SingleToInt32Bits(a.g) == BitConverter.SingleToInt32Bits(b.g) &&
               BitConverter.SingleToInt32Bits(a.b) == BitConverter.SingleToInt32Bits(b.b) &&
               BitConverter.SingleToInt32Bits(a.a) == BitConverter.SingleToInt32Bits(b.a);
    }

    private static void FlushGlobalPanelDiff(GlobalPanelWindowSnapshot snap, bool isClient, bool advanceBaseline)
    {
        string afterResearch = Current.Game?.researchManager?.GetProject()?.defName ?? string.Empty;
        if (!string.Equals(snap.ResearchDefName, afterResearch, StringComparison.Ordinal))
        {
            EmitStateAction(isClient, -1, ColonyStateActionKind.ResearchProject, -1, 0, afterResearch);
            if (advanceBaseline)
                snap.ResearchDefName = afterResearch;
        }

        var playSettings = Current.Game?.playSettings;
        if (playSettings != null && playSettings.useWorkPriorities != snap.UseWorkPriorities)
        {
            EmitStateAction(
                isClient,
                -1,
                ColonyStateActionKind.ModGlobalComponentScribe,
                playSettings.useWorkPriorities ? 1 : 0,
                4, // PlaySettings.useWorkPriorities scope
                "useWorkPriorities");
            if (advanceBaseline)
                snap.UseWorkPriorities = playSettings.useWorkPriorities;
        }

        for (int i = 0; i < snap.Components.Count; i++)
        {
            var cSnap = snap.Components[i];
            IExposable? live = null;
            if (cSnap.Scope == 0 && Current.Game?.components != null)
            {
                live = Current.Game.components.FirstOrDefault(c => c != null && string.Equals(c.GetType().FullName ?? c.GetType().Name, cSnap.TypeFullName, StringComparison.Ordinal));
            }
            else if (cSnap.Scope == 1 && Current.Game?.World?.components != null)
            {
                live = Current.Game.World.components.FirstOrDefault(c => c != null && string.Equals(c.GetType().FullName ?? c.GetType().Name, cSnap.TypeFullName, StringComparison.Ordinal));
            }
            else if (cSnap.Scope == 2)
            {
                var map = ColonyStateSync.FindMap(cSnap.MapId);
                live = map?.components?.FirstOrDefault(c => c != null && string.Equals(c.GetType().FullName ?? c.GetType().Name, cSnap.TypeFullName, StringComparison.Ordinal));
            }

            if (live == null) continue;
            if (!ThingScribeSerializer.TrySerializeExposable(live, out string afterXml)) continue;
            if (string.Equals(cSnap.BeforeXml, afterXml, StringComparison.Ordinal)) continue;
            if (!ThingScribeSerializer.TryBuildExposableTopLevelDiff(cSnap.BeforeXml, afterXml, out string diffXml)) continue;

            string encoded = GenericITabCompSync.EncodeThingCompXmlPayload(cSnap.TypeFullName, diffXml);
            if (encoded.Length > ColonyStateProtocol.MaxXmlBytes / 2) continue;

            EmitStateAction(
                isClient,
                cSnap.MapId,
                ColonyStateActionKind.ModGlobalComponentScribe,
                0,
                cSnap.Scope,
                cSnap.ShortName,
                encoded);
            if (advanceBaseline)
                cSnap.BeforeXml = afterXml;
        }

        if (snap.Factions.Count > 0)
        {
            var allFactions = Current.Game?.World?.factionManager?.AllFactionsListForReading;
            if (allFactions != null)
            {
                for (int i = 0; i < snap.Factions.Count; i++)
                {
                    var fSnap = snap.Factions[i];
                    Faction? live = null;
                    for (int j = 0; j < allFactions.Count; j++)
                    {
                        var cand = allFactions[j];
                        if (cand != null && cand.loadID == fSnap.LoadId)
                        {
                            live = cand;
                            break;
                        }
                    }
                    if (live == null) continue;

                    var curSnap = BuildFactionSnap(live, allFactions);
                    var changedRels = CollectChangedFactionRelations(fSnap.Relations, curSnap.Relations);
                    bool metaSame =
                        string.Equals(fSnap.Name, curSnap.Name, StringComparison.Ordinal) &&
                        ColorsBitEqual(fSnap.Color, curSnap.Color) &&
                        string.Equals(fSnap.FactionDefName, curSnap.FactionDefName, StringComparison.Ordinal) &&
                        fSnap.LeaderNameKind == curSnap.LeaderNameKind &&
                        string.Equals(fSnap.LeaderFirst, curSnap.LeaderFirst, StringComparison.Ordinal) &&
                        string.Equals(fSnap.LeaderNick, curSnap.LeaderNick, StringComparison.Ordinal) &&
                        string.Equals(fSnap.LeaderLast, curSnap.LeaderLast, StringComparison.Ordinal) &&
                        changedRels.Count == 0;
                    if (metaSame)
                    {
                        continue;
                    }

                    var metaPayload = new FactionMetaPayload(
                        curSnap.Name,
                        curSnap.Color,
                        curSnap.FactionDefName,
                        curSnap.LeaderNameKind,
                        curSnap.LeaderFirst,
                        curSnap.LeaderNick,
                        curSnap.LeaderLast,
                        changedRels);
                    string payload = EncodeFactionMetaPayload(metaPayload);
                    EmitStateAction(
                        isClient,
                        -1,
                        ColonyStateActionKind.ModGlobalComponentScribe,
                        fSnap.LoadId,
                        5, // FactionMeta scope
                        "FactionMeta",
                        payload);

                    // Synchronize symmetric relation baseline on counterpart FactionSnap so changing
                    // relation(A,B) emits one Scope=5 packet instead of echoing from B as well.
                    if (changedRels.Count > 0)
                    {
                        for (int r = 0; r < changedRels.Count; r++)
                        {
                            SyncCounterpartRelationBaseline(snap.Factions, fSnap.LoadId, changedRels[r]);
                        }
                    }

                    if (advanceBaseline)
                    {
                        fSnap.Name = curSnap.Name;
                        fSnap.Color = curSnap.Color;
                        fSnap.FactionDefName = curSnap.FactionDefName;
                        fSnap.LeaderNameKind = curSnap.LeaderNameKind;
                        fSnap.LeaderFirst = curSnap.LeaderFirst;
                        fSnap.LeaderNick = curSnap.LeaderNick;
                        fSnap.LeaderLast = curSnap.LeaderLast;
                        fSnap.Relations = curSnap.Relations;
                    }
                }
            }
        }
    }

    private static FactionSnap BuildFactionSnap(Faction f, IReadOnlyList<Faction> allFactions)
    {
        Color fColor = f.color ?? (f.def != null ? f.Color : Color.white);
        string defName = f.def?.defName ?? string.Empty;
        byte leaderKind = 0;
        string lFirst = string.Empty, lNick = string.Empty, lLast = string.Empty;
        if (f.leader?.Name is NameSingle ns)
        {
            leaderKind = 1;
            lFirst = ns.Name ?? string.Empty;
        }
        else if (f.leader?.Name is NameTriple nt)
        {
            leaderKind = 2;
            lFirst = nt.First ?? string.Empty;
            lNick = nt.Nick ?? string.Empty;
            lLast = nt.Last ?? string.Empty;
        }

        var rels = new List<FactionRelationEntry>();
        if (FactionRelationsField?.GetValue(f) is List<FactionRelation> rawRels)
        {
            for (int i = 0; i < rawRels.Count; i++)
            {
                var rel = rawRels[i];
                var other = rel?.other;
                if (rel == null || other == null || ReferenceEquals(other, f) || other.loadID == f.loadID) continue;
                rels.Add(new FactionRelationEntry(other.loadID, Math.Clamp(rel.baseGoodwill, -100, 100), rel.kind));
            }
        }

        return new FactionSnap(f.loadID, f.Name ?? string.Empty, fColor, defName, leaderKind, lFirst, lNick, lLast, rels);
    }

    private static FactionRelation? FindDirectFactionRelation(Faction source, Faction target)
    {
        if (FactionRelationsField?.GetValue(source) is not List<FactionRelation> list)
            return null;
        for (int i = 0; i < list.Count; i++)
        {
            var rel = list[i];
            if (rel != null && (ReferenceEquals(rel.other, target) || (rel.other != null && rel.other.loadID == target.loadID)))
                return rel;
        }
        return null;
    }

    private static List<FactionRelationEntry> CollectChangedFactionRelations(
        List<FactionRelationEntry> before,
        List<FactionRelationEntry> after)
    {
        var changed = new List<FactionRelationEntry>();
        for (int i = 0; i < after.Count; i++)
        {
            var cur = after[i];
            bool matched = false;
            for (int j = 0; j < before.Count; j++)
            {
                if (before[j].OtherFactionLoadId == cur.OtherFactionLoadId)
                {
                    matched = true;
                    if (before[j].BaseGoodwill != cur.BaseGoodwill || before[j].Kind != cur.Kind)
                        changed.Add(cur);
                    break;
                }
            }
            if (!matched)
                changed.Add(cur);
        }
        return changed;
    }

    private static void SyncCounterpartRelationBaseline(
        List<FactionSnap> allSnaps,
        int sourceFactionId,
        FactionRelationEntry updated)
    {
        for (int i = 0; i < allSnaps.Count; i++)
        {
            var otherSnap = allSnaps[i];
            if (otherSnap.LoadId != updated.OtherFactionLoadId) continue;
            for (int j = 0; j < otherSnap.Relations.Count; j++)
            {
                if (otherSnap.Relations[j].OtherFactionLoadId == sourceFactionId)
                {
                    otherSnap.Relations[j] = new FactionRelationEntry(sourceFactionId, updated.BaseGoodwill, updated.Kind);
                    return;
                }
            }
            otherSnap.Relations.Add(new FactionRelationEntry(sourceFactionId, updated.BaseGoodwill, updated.Kind));
            return;
        }
    }

    // ==================== Open-Window Remote Refresh Rebase (Prevents Stale Rollback) ====================

    public static bool HasActiveWindowSnapshots => ActiveTrackedWindows.Count > 0;

    public static bool RefreshRemoteGlobalComponentWithWindowRebase(
        int scope,
        int mapId,
        string typeFullName,
        IExposable comp,
        string remoteXml,
        Map? targetMap)
    {
        if (ActiveTrackedWindows.Count == 0)
            return ThingScribeSerializer.TryRefreshExposableInPlace(comp, remoteXml, targetMap);

        GlobalCompSnap? matchedSnap = null;
        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var win))
            {
                ActiveTrackedWindows.RemoveAt(i);
                continue;
            }
            if (!GlobalPanelWindowSnapshots.TryGetValue(win, out var gSnap)) continue;
            for (int j = 0; j < gSnap.Components.Count; j++)
            {
                var cs = gSnap.Components[j];
                if (cs.Scope == scope && (scope != 2 || cs.MapId == mapId) &&
                    string.Equals(cs.TypeFullName, typeFullName, StringComparison.Ordinal))
                {
                    matchedSnap = cs;
                    break;
                }
            }
            if (matchedSnap != null) break;
        }

        if (matchedSnap == null)
            return ThingScribeSerializer.TryRefreshExposableInPlace(comp, remoteXml, targetMap);

        string newBaseline = matchedSnap.BeforeXml;
        bool ok = RebaseLiveExposableAgainstOpenBaseline(comp, remoteXml, targetMap, ref newBaseline);
        matchedSnap.BeforeXml = newBaseline;
        return ok;
    }

    public static void RebaseOpenPawnSnapshotsAfterRemoteInspect(int mapId, Pawn pawn)
    {
        if (ActiveTrackedWindows.Count == 0 || pawn == null) return;
        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var win))
            {
                ActiveTrackedWindows.RemoveAt(i);
                continue;
            }
            if (!PawnWindowSnapshots.TryGetValue(win, out var snap) ||
                snap.MapId != mapId || snap.PawnId != pawn.thingIDNumber)
            {
                continue;
            }

            var allComps = pawn.AllComps;
            if (allComps != null)
            {
                for (int c = 0; c < snap.Comps.Count; c++)
                {
                    var cs = snap.Comps[c];
                    if (cs.CompIndex >= 0 && cs.CompIndex < allComps.Count && allComps[cs.CompIndex] is { } liveComp &&
                        ThingScribeSerializer.TrySerializeThingComp(liveComp, out string liveCompXml))
                    {
                        cs.BeforeXml = liveCompXml;
                    }
                }
            }

            var allHediffs = pawn.health?.hediffSet?.hediffs;
            if (allHediffs != null)
            {
                for (int h = 0; h < snap.Hediffs.Count; h++)
                {
                    var hs = snap.Hediffs[h];
                    for (int k = 0; k < allHediffs.Count; k++)
                    {
                        if (allHediffs[k] is { } liveH && liveH.loadID == hs.LoadId &&
                            ThingScribeSerializer.TrySerializeExposable(liveH, out string liveHediffXml))
                        {
                            hs.BeforeXml = liveHediffXml;
                            break;
                        }
                    }
                }
            }
        }
    }

    internal static bool RebaseLiveExposableAgainstOpenBaseline(
        IExposable comp,
        string remoteXml,
        Map? targetMap,
        ref string baselineXml) =>
        ExposableDiffSession.RebaseLiveExposableAgainstOpenBaseline(comp, remoteXml, targetMap, ref baselineXml);

    private static void TrackActiveWindow(Window window)
    {
        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var existing))
                ActiveTrackedWindows.RemoveAt(i);
            else if (ReferenceEquals(existing, window))
                return;
        }
        ActiveTrackedWindows.Add(new System.WeakReference<Window>(window));
    }

    private static void UntrackActiveWindow(Window window)
    {
        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var existing) || ReferenceEquals(existing, window))
                ActiveTrackedWindows.RemoveAt(i);
        }
    }

    private static string EncodePawnAppearanceFromPawn(Pawn pawn)
    {
        byte kind = 0;
        string first = string.Empty, nick = string.Empty, last = string.Empty;
        if (pawn.Name is NameSingle ns)
        {
            kind = 1;
            first = ns.Name ?? string.Empty;
        }
        else if (pawn.Name is NameTriple nt)
        {
            kind = 2;
            first = nt.First ?? string.Empty;
            nick = nt.Nick ?? string.Empty;
            last = nt.Last ?? string.Empty;
        }

        string hairDef = pawn.story?.hairDef?.defName ?? string.Empty;
        Color hairColor = pawn.story?.HairColor ?? Color.white;
        return EncodePawnAppearancePayload(kind, first, nick, last, hairDef, hairColor);
    }

    private static bool IsEligibleBoundPawnWindow(Type winType)
    {
        if (!ThingScribeSerializer.IsNonCoreModType(winType)) return false;
        if (typeof(MainTabWindow).IsAssignableFrom(winType) ||
            typeof(ImmediateWindow).IsAssignableFrom(winType) ||
            typeof(FloatMenu).IsAssignableFrom(winType) ||
            typeof(Dialog_NodeTree).IsAssignableFrom(winType) ||
            typeof(Dialog_MessageBox).IsAssignableFrom(winType) ||
            typeof(Dialog_Slider).IsAssignableFrom(winType))
            return false;

        for (Type? t = winType; t != null && t != typeof(Window); t = t.BaseType)
        {
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dialog_Rename<>))
                return false;
        }
        return true;
    }

    private static FieldInfo[] GetPawnFields(Type winType)
    {
        if (!PawnFieldCache.TryGetValue(winType, out var fields))
        {
            var list = new List<FieldInfo>();
            for (Type? t = winType; t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < declared.Length; i++)
                {
                    if (typeof(Pawn).IsAssignableFrom(declared[i].FieldType))
                        list.Add(declared[i]);
                }
            }
            fields = list.ToArray();
            PawnFieldCache[winType] = fields;
        }
        return fields;
    }

    private static FieldInfo[] GetThingOrCompFields(Type winType)
    {
        if (!ThingFieldCache.TryGetValue(winType, out var fields))
        {
            var list = new List<FieldInfo>();
            for (Type? t = winType; t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < declared.Length; i++)
                {
                    var ft = declared[i].FieldType;
                    if ((typeof(ThingWithComps).IsAssignableFrom(ft) && !typeof(Pawn).IsAssignableFrom(ft)) ||
                        typeof(ThingComp).IsAssignableFrom(ft))
                        list.Add(declared[i]);
                }
            }
            fields = list.ToArray();
            ThingFieldCache[winType] = fields;
        }
        return fields;
    }

    private static FieldInfo[] GetWorldObjectFields(Type winType)
    {
        if (!WorldObjectFieldCache.TryGetValue(winType, out var fields))
        {
            var list = new List<FieldInfo>();
            for (Type? t = winType; t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < declared.Length; i++)
                {
                    var ft = declared[i].FieldType;
                    if (typeof(WorldObject).IsAssignableFrom(ft) || typeof(WorldObjectComp).IsAssignableFrom(ft))
                        list.Add(declared[i]);
                }
            }
            fields = list.ToArray();
            WorldObjectFieldCache[winType] = fields;
        }
        return fields;
    }
}
