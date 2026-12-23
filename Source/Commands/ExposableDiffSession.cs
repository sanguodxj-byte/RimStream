using System.Xml;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Explicit concurrency resolution outcome for T7-07b operations.
/// </summary>
public enum ConcurrentOutcome : byte
{
    Applied = 0,
    IdempotentNoOp = 1,
    MergedDisjointFields = 2,
    ConflictReturnedCurrentValue = 3,
    StaleTargetDeleted = 4,
    HostArbitrated = 5,
    RouteToExistingTransaction = 6
}

/// <summary>
/// Per-operation concurrency rule classification for T7-07b.
/// </summary>
public enum ConcurrencyRuleKind : byte
{
    IdempotentTarget = 0,
    MergeDisjointConfig = 1,
    RejectStaleFieldReturnCurrent = 2,
    HostArbitratedItem = 3,
    DiscardIfDeleted = 4,
    ExistingTransaction = 5
}

public readonly record struct ExposableMergeResult(
    ConcurrentOutcome Outcome,
    string EffectiveXml,
    IReadOnlyList<string> ConflictingFields);

/// <summary>
/// Shared snapshot + top-level Scribe XML diff &amp; rebase utility for
/// <see cref="ThingComp"/>, <see cref="Hediff"/>, and <see cref="IExposable"/> windows/tabs/tables.
/// </summary>
public static class ExposableDiffSession
{
    // Dialogs, gizmos and agent actions must use the same identity as periodic
    // snapshots, including when two instances share a runtime type.
    internal sealed class GlobalCompSnap(int scope, int mapId, string key, IExposable instance, string beforeXml)
    {
        internal int Scope { get; } = scope;
        internal int MapId { get; } = mapId;
        internal string Key { get; } = key;
        internal IExposable Instance { get; } = instance;
        internal string ShortName => Instance.GetType().Name;
        internal string BeforeXml { get; set; } = beforeXml;

        internal bool TryBuildEdit(out string afterXml, out string payload)
        {
            afterXml = payload = string.Empty;
            var map = Scope == 2 ? ColonyStateSync.FindMap(MapId) : null;
            if (!ReferenceEquals(Instance, ComponentIdentity.ResolveModComponent(Scope, map, Key)) ||
                !ThingScribeSerializer.TrySerializeExposable(Instance, out afterXml) ||
                !ThingScribeSerializer.TryBuildExposableTopLevelDiff(BeforeXml, afterXml, out var diff) ||
                !LocalUiScribeFilter.StripLocalUiFieldsFromDiff(diff, out diff))
                return false;
            payload = GenericITabCompSync.EncodeThingCompXmlPayload(Key, diff);
            return payload.Length <= ColonyStateProtocol.MaxXmlBytes / 2;
        }
    }

    internal static GlobalCompSnap? CaptureGlobalComponent(IExposable? component)
    {
        if (component == null) return null;
        var (scope, baseType) = component switch
        {
            GameComponent => (0, typeof(GameComponent)),
            WorldComponent => (1, typeof(WorldComponent)),
            MapComponent => (2, typeof(MapComponent)),
            _ => (-1, null)
        };
        if (baseType == null || !HostSyncPublisher.IsStatefulModComponentType(component.GetType(), baseType))
            return null;
        var map = (component as MapComponent)?.map;
        if (scope == 2 && (map == null || map.uniqueID < 0)) return null;
        var key = ComponentIdentity.Key(component);
        return ReferenceEquals(component, ComponentIdentity.ResolveModComponent(scope, map, key)) &&
            ThingScribeSerializer.TrySerializeExposable(component, out var xml)
            ? new GlobalCompSnap(scope, map?.uniqueID ?? -1, key, component, xml) : null;
    }

    internal static List<GlobalCompSnap> CaptureGlobalComps(Map? map)
    {
        var result = new List<GlobalCompSnap>();
        void Capture<T>(List<T>? components) where T : class, IExposable
        {
            if (components == null) return;
            for (int i = 0; i < components.Count; i++)
                if (CaptureGlobalComponent(components[i]) is { } snapshot)
                    result.Add(snapshot);
        }
        Capture(Current.Game?.components);
        Capture(Current.Game?.World?.components);
        Capture(map?.components);
        return result;
    }

    public sealed class ModCompSnap(int compIndex, string typeFullName, string beforeXml)
    {
        public int CompIndex { get; private set; } = compIndex;
        public string TypeFullName { get; } = typeFullName;
        public string BeforeXml { get; set; } = beforeXml;

        internal ThingComp? Resolve(ThingWithComps owner)
        {
            var comp = ComponentIdentity.Resolve(owner, TypeFullName, CompIndex);
            if (comp == null || comp.parent != owner || ComponentIdentity.Key(comp) != TypeFullName)
                return null;
            var list = owner.AllComps;
            if ((uint)CompIndex >= (uint)list.Count || !ReferenceEquals(list[CompIndex], comp))
                CompIndex = list.FindIndex(item => ReferenceEquals(item, comp));
            return CompIndex >= 0 ? comp : null;
        }
    }

    public sealed class ModHediffSnap(int loadId, string typeFullName, string defName, string beforeXml)
    {
        public int LoadId { get; } = loadId;
        public string TypeFullName { get; } = typeFullName;
        public string DefName { get; } = defName;
        public string BeforeXml { get; set; } = beforeXml;
    }

    public static List<ModCompSnap> CaptureThingComps(ThingWithComps? twc, bool nonCoreOnly)
    {
        var comps = new List<ModCompSnap>();
        var allComps = twc?.AllComps;
        if (allComps == null) return comps;

        for (int i = 0; i < allComps.Count; i++)
        {
            var c = allComps[i];
            if (c == null) continue;
            if (nonCoreOnly && !ThingScribeSerializer.IsNonCoreModType(c.GetType())) continue;
            if (!ThingScribeSerializer.TrySerializeThingComp(c, out string xml)) continue;
            comps.Add(new ModCompSnap(i, ComponentIdentity.Key(c), xml));
        }
        return comps;
    }

    public static bool IsModStatefulHediff(Hediff? h)
    {
        if (h == null) return false;
        if (ThingScribeSerializer.IsNonCoreModType(h.GetType()))
            return true;
        if (h is HediffWithComps hwc && hwc.comps != null)
        {
            for (int i = 0; i < hwc.comps.Count; i++)
            {
                var c = hwc.comps[i];
                if (c != null && ThingScribeSerializer.IsNonCoreModType(c.GetType()))
                    return true;
            }
        }
        return false;
    }

    public static bool IsModStatefulHediffDef(HediffDef? def)
    {
        if (def == null) return false;
        if (def.hediffClass != null && ThingScribeSerializer.IsNonCoreModType(def.hediffClass))
            return true;
        if (def.comps != null)
        {
            for (int i = 0; i < def.comps.Count; i++)
            {
                var cp = def.comps[i];
                if (cp?.compClass != null && ThingScribeSerializer.IsNonCoreModType(cp.compClass))
                    return true;
            }
        }
        return def.modContentPack != null && !def.modContentPack.IsOfficialMod;
    }

    public static List<ModHediffSnap> CapturePawnHediffs(Pawn? pawn, bool nonCoreOnly)
    {
        var hediffs = new List<ModHediffSnap>();
        var all = pawn?.health?.hediffSet?.hediffs;
        if (all == null) return hediffs;

        for (int i = 0; i < all.Count; i++)
        {
            var h = all[i];
            if (h == null) continue;
            if (nonCoreOnly && !IsModStatefulHediff(h)) continue;
            if (!ThingScribeSerializer.TrySerializeExposable(h, out string xml)) continue;
            hediffs.Add(new ModHediffSnap(h.loadID, h.GetType().FullName ?? h.GetType().Name, h.def?.defName ?? string.Empty, xml));
        }
        return hediffs;
    }

    public static void FlushThingCompsDiff(
        int mapId,
        ThingWithComps thing,
        IReadOnlyList<ModCompSnap> trackedComps,
        bool isClient,
        bool advanceBaseline,
        bool nonCoreOnlyOnPawn = true) =>
        FlushThingComponentEdits(mapId, thing, trackedComps, isClient, advanceBaseline, nonCoreOnlyOnPawn);

    internal static int FlushThingComponentEdits(int mapId, ThingWithComps thing, IReadOnlyList<ModCompSnap> trackedComps,
        bool isClient, bool advanceBaseline, bool nonCoreOnlyOnPawn = true, bool invalidatePawnInspect = false)
    {
        if (thing.AllComps == null || trackedComps.Count == 0) return 0;
        bool isPawn = thing is Pawn;
        int emitted = 0;

        for (int i = 0; i < trackedComps.Count; i++)
        {
            var cSnap = trackedComps[i];
            var comp = cSnap.Resolve(thing);
            if (comp == null) continue;
            if (isPawn && nonCoreOnlyOnPawn && !ThingScribeSerializer.IsNonCoreModType(comp.GetType()))
                continue;
            if (!ThingScribeSerializer.TrySerializeThingComp(comp, out string afterXml)) continue;
            if (string.Equals(cSnap.BeforeXml, afterXml, StringComparison.Ordinal)) continue;
            if (!ThingScribeSerializer.TryBuildExposableTopLevelDiff(cSnap.BeforeXml, afterXml, out string diffXml))
                continue;

            string encoded = GenericITabCompSync.EncodeThingCompXmlPayload(cSnap.TypeFullName, diffXml);
            if (encoded.Length > ColonyStateProtocol.MaxXmlBytes / 2) continue;

            if (isClient && CoopPresenceManager.IsLocalSpectator)
            {
                RollbackThingOrPawnComp(thing, comp, cSnap.CompIndex, cSnap.TypeFullName, cSnap.BeforeXml);
                continue;
            }

            bool sent = ColonyStateSync.EmitStateAction(
                isClient,
                mapId,
                ColonyStateActionKind.ThingCompScribe,
                thing.thingIDNumber,
                cSnap.CompIndex,
                comp.GetType().Name,
                encoded);
            if (!sent)
            {
                if (isClient)
                {
                    if (!advanceBaseline)
                        RollbackThingOrPawnComp(thing, comp, cSnap.CompIndex, cSnap.TypeFullName, cSnap.BeforeXml);
                    ColonyStateSync.NotifyClientSendFailed();
                }
                continue;
            }

            if (isClient)
            {
                MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(thing.thingIDNumber, 350);
                if (isPawn && invalidatePawnInspect)
                    MirrorSyncRuntime.ClientApplier.InvalidatePawnInspectXmlCache(thing.thingIDNumber);
            }
            emitted++;
            if (advanceBaseline)
                cSnap.BeforeXml = afterXml;
        }
        return emitted;
    }

    private static void RollbackThingOrPawnComp(Thing thing, ThingComp comp, int compIndex, string typeFullName, string beforeXml)
    {
        if (string.IsNullOrEmpty(beforeXml))
            return;
        if (thing is Pawn pawn)
            ThingScribeSerializer.TryRefreshPawnCustomCompInPlace(pawn, compIndex, typeFullName, beforeXml, thing.MapHeld);
        else
            ThingScribeSerializer.TryRefreshThingCompInPlace(comp, beforeXml, thing.MapHeld);
    }

    public static void FlushPawnHediffsDiff(
        int mapId,
        Pawn pawn,
        List<ModHediffSnap> trackedHediffs,
        bool isClient,
        bool advanceBaseline,
        bool detectAddedNonCoreHediffs = true)
    {
        var allHediffs = pawn.health?.hediffSet?.hediffs;
        if (allHediffs == null) return;

        var matchedLive = detectAddedNonCoreHediffs ? new HashSet<Hediff>(ReferenceEqualityComparer.Instance) : null;

        for (int i = 0; i < trackedHediffs.Count; i++)
        {
            var hSnap = trackedHediffs[i];
            Hediff? matched = null;
            for (int j = 0; j < allHediffs.Count; j++)
            {
                var h = allHediffs[j];
                if (h != null && h.loadID == hSnap.LoadId &&
                    string.Equals(h.GetType().FullName ?? h.GetType().Name, hSnap.TypeFullName, StringComparison.Ordinal))
                {
                    matched = h;
                    break;
                }
            }
            if (matched == null) continue;
            matchedLive?.Add(matched);

            if (!ThingScribeSerializer.TrySerializeExposable(matched, out string afterXml)) continue;
            if (string.Equals(hSnap.BeforeXml, afterXml, StringComparison.Ordinal)) continue;
            if (!ThingScribeSerializer.TryBuildExposableTopLevelDiff(hSnap.BeforeXml, afterXml, out string diffXml))
                continue;

            string encoded = GenericITabCompSync.EncodeThingCompXmlPayload(hSnap.TypeFullName, diffXml);
            if (encoded.Length > ColonyStateProtocol.MaxXmlBytes / 2) continue;

            if (isClient && CoopPresenceManager.IsLocalSpectator)
            {
                ThingScribeSerializer.TryRefreshExposableInPlace(matched, hSnap.BeforeXml, pawn.MapHeld);
                pawn.health?.hediffSet?.DirtyCache();
                continue;
            }

            bool sent = ColonyStateSync.EmitStateAction(
                isClient,
                mapId,
                ColonyStateActionKind.PawnHediffScribe,
                pawn.thingIDNumber,
                hSnap.LoadId,
                matched.def?.defName ?? matched.GetType().Name,
                encoded);
            if (!sent)
            {
                if (isClient)
                {
                    if (!advanceBaseline)
                    {
                        ThingScribeSerializer.TryRefreshExposableInPlace(matched, hSnap.BeforeXml, pawn.MapHeld);
                        pawn.health?.hediffSet?.DirtyCache();
                    }
                    ColonyStateSync.NotifyClientSendFailed();
                }
                continue;
            }
            if (isClient)
                MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(pawn.thingIDNumber, 350);
            if (advanceBaseline)
                hSnap.BeforeXml = afterXml;
        }

        if (!detectAddedNonCoreHediffs) return;

        for (int i = 0; i < allHediffs.Count; i++)
        {
            var h = allHediffs[i];
            if (h == null || matchedLive!.Contains(h) || !IsModStatefulHediff(h))
                continue;
            if (isClient && CoopPresenceManager.IsLocalSpectator)
            {
                allHediffs.RemoveAt(i);
                i--;
                pawn.health?.hediffSet?.DirtyCache();
                continue;
            }
            if (!ThingScribeSerializer.TrySerializeExposable(h, out string fullXml))
                continue;

            string typeName = h.GetType().FullName ?? h.GetType().Name;
            string defName = h.def?.defName ?? h.GetType().Name;
            string encoded = GenericITabCompSync.EncodeThingCompXmlPayload(typeName, "FULL:" + fullXml);
            if (encoded.Length > ColonyStateProtocol.MaxXmlBytes / 2)
                continue;

            bool sentAdded = ColonyStateSync.EmitStateAction(
                isClient,
                mapId,
                ColonyStateActionKind.PawnHediffScribe,
                pawn.thingIDNumber,
                h.loadID,
                defName,
                encoded);
            if (!sentAdded)
            {
                if (isClient)
                {
                    if (!advanceBaseline)
                    {
                        allHediffs.RemoveAt(i);
                        i--;
                        pawn.health?.hediffSet?.DirtyCache();
                    }
                    ColonyStateSync.NotifyClientSendFailed();
                }
                continue;
            }

            if (isClient)
                MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(pawn.thingIDNumber, 350);
            if (advanceBaseline)
                trackedHediffs.Add(new ModHediffSnap(h.loadID, typeName, defName, fullXml));
        }
    }

    public static ExposableMergeResult ResolveConcurrencyOutcome(
        ConcurrencyRuleKind rule,
        bool targetExists,
        bool matchesDesiredState = false,
        bool hasDisjointFieldConflict = false,
        string? currentValueXml = null,
        IReadOnlyList<string>? conflictingFields = null)
    {
        if (!targetExists)
            return new ExposableMergeResult(ConcurrentOutcome.StaleTargetDeleted, string.Empty, Array.Empty<string>());

        return rule switch
        {
            ConcurrencyRuleKind.IdempotentTarget => new ExposableMergeResult(
                matchesDesiredState ? ConcurrentOutcome.IdempotentNoOp : ConcurrentOutcome.Applied,
                currentValueXml ?? string.Empty,
                Array.Empty<string>()),
            ConcurrencyRuleKind.MergeDisjointConfig => hasDisjointFieldConflict
                ? new ExposableMergeResult(
                    ConcurrentOutcome.ConflictReturnedCurrentValue,
                    currentValueXml ?? string.Empty,
                    conflictingFields ?? Array.Empty<string>())
                : new ExposableMergeResult(
                    ConcurrentOutcome.MergedDisjointFields,
                    currentValueXml ?? string.Empty,
                    Array.Empty<string>()),
            ConcurrencyRuleKind.RejectStaleFieldReturnCurrent => new ExposableMergeResult(
                ConcurrentOutcome.ConflictReturnedCurrentValue,
                currentValueXml ?? string.Empty,
                conflictingFields ?? Array.Empty<string>()),
            ConcurrencyRuleKind.HostArbitratedItem => new ExposableMergeResult(
                ConcurrentOutcome.HostArbitrated,
                currentValueXml ?? string.Empty,
                Array.Empty<string>()),
            ConcurrencyRuleKind.DiscardIfDeleted => new ExposableMergeResult(
                ConcurrentOutcome.Applied,
                currentValueXml ?? string.Empty,
                Array.Empty<string>()),
            ConcurrencyRuleKind.ExistingTransaction => new ExposableMergeResult(
                ConcurrentOutcome.RouteToExistingTransaction,
                currentValueXml ?? string.Empty,
                Array.Empty<string>()),
            _ => new ExposableMergeResult(
                ConcurrentOutcome.ConflictReturnedCurrentValue,
                currentValueXml ?? string.Empty,
                Array.Empty<string>())
        };
    }

    /// <summary>
    /// Attempts to merge a Scribe XML top-level diff onto <paramref name="liveXml"/> under T7-07b rules:
    /// deleted targets invalidate late edits, identical target state completes idempotently, disjoint
    /// field edits merge, and stale same-field edits return the authoritative current XML plus conflict paths.
    /// </summary>
    public static ExposableMergeResult TryMergeExposableEdit(
        string? liveXml,
        string? diffXml,
        bool targetExists = true)
    {
        if (!targetExists || string.IsNullOrWhiteSpace(liveXml))
            return new ExposableMergeResult(ConcurrentOutcome.StaleTargetDeleted, string.Empty, Array.Empty<string>());

        if (string.IsNullOrWhiteSpace(diffXml))
            return new ExposableMergeResult(ConcurrentOutcome.IdempotentNoOp, liveXml, Array.Empty<string>());

        if (ThingScribeSerializer.TryMergeExposableTopLevelDiff(liveXml, diffXml, out string mergedXml))
        {
            return string.Equals(mergedXml, liveXml, StringComparison.Ordinal)
                ? new ExposableMergeResult(ConcurrentOutcome.IdempotentNoOp, liveXml, Array.Empty<string>())
                : new ExposableMergeResult(ConcurrentOutcome.MergedDisjointFields, mergedXml, Array.Empty<string>());
        }

        var conflicts = FindConflictingFieldPaths(liveXml, diffXml);
        return new ExposableMergeResult(ConcurrentOutcome.ConflictReturnedCurrentValue, liveXml, conflicts);
    }

    private static IReadOnlyList<string> FindConflictingFieldPaths(string liveXml, string diffXml)
    {
        var conflicts = new List<string>();
        try
        {
            var live = ThingScribeSerializer.LoadXmlSafe(liveXml).DocumentElement;
            var patch = ThingScribeSerializer.LoadXmlSafe(diffXml).DocumentElement;
            if (live == null || patch == null || live.Name != patch.Name)
                return conflicts;
            CollectConflictingFields(live, patch, string.Empty, 0, conflicts);
        }
        catch
        {
            // Fall back to empty conflict list when malformed XML fails parsing.
        }
        return conflicts;
    }

    private static void CollectConflictingFields(
        XmlElement live,
        XmlElement patch,
        string prefix,
        int depth,
        List<string> conflicts)
    {
        if (depth > 24) return;
        var liveFields = GroupDirectChildrenByName(live);
        var patchFields = GroupDirectChildrenByName(patch);

        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in patch.GetAttribute("rimcoop_before").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0) expected[pair[..eq]] = pair[(eq + 1)..];
        }

        var removed = patch.GetAttribute("rimcoop_removed").Split(',', StringSplitOptions.RemoveEmptyEntries);
        foreach (string name in patchFields.Keys.Concat(removed))
        {
            liveFields.TryGetValue(name, out var old);
            patchFields.TryGetValue(name, out var updated);
            string path = string.IsNullOrEmpty(prefix) ? name : prefix + "." + name;

            if (updated?.Count == 1 && updated[0].GetAttribute("rimcoop_record") == "1")
            {
                if (old?.Count == 1 && old[0].GetAttribute("Class") == updated[0].GetAttribute("Class"))
                    CollectConflictingFields(old[0], updated[0], path, depth + 1, conflicts);
                else
                    conflicts.Add(path);
                continue;
            }

            if (expected.TryGetValue(name, out string? expectedVersion))
            {
                string currentVal = old == null ? string.Empty : string.Concat(old.Select(e => e.OuterXml));
                string updatedVal = updated == null ? string.Empty : string.Concat(updated.Select(e => e.OuterXml));
                if (currentVal == updatedVal) continue;
                string currentVersion = SyncPerfTuning.ComputeFnv1a64(currentVal).ToString("X16");
                if (currentVersion != expectedVersion)
                    conflicts.Add(path);
            }
        }
    }

    private static Dictionary<string, List<XmlElement>> GroupDirectChildrenByName(XmlElement root)
    {
        var map = new Dictionary<string, List<XmlElement>>(StringComparer.Ordinal);
        foreach (XmlNode child in root.ChildNodes)
        {
            if (child is not XmlElement el) continue;
            if (!map.TryGetValue(el.Name, out var list))
            {
                list = new List<XmlElement>(1);
                map[el.Name] = list;
            }
            list.Add(el);
        }
        return map;
    }

    public static ExposableMergeResult RebaseLiveExposableWithOutcome(
        IExposable comp,
        string remoteXml,
        Map? targetMap,
        ref string baselineXml)
    {
        if (comp == null)
            return new ExposableMergeResult(ConcurrentOutcome.StaleTargetDeleted, string.Empty, Array.Empty<string>());

        bool hadPreXml = ThingScribeSerializer.TrySerializeExposable(comp, out string preRefreshLocalXml);
        if (hadPreXml && string.Equals(preRefreshLocalXml, remoteXml, StringComparison.Ordinal))
        {
            baselineXml = preRefreshLocalXml;
            return new ExposableMergeResult(ConcurrentOutcome.IdempotentNoOp, preRefreshLocalXml, Array.Empty<string>());
        }

        string localDiff = string.Empty;
        if (hadPreXml && !string.Equals(preRefreshLocalXml, baselineXml, StringComparison.Ordinal))
        {
            ThingScribeSerializer.TryBuildExposableTopLevelDiff(baselineXml, preRefreshLocalXml, out localDiff);
        }

        if (!ClientSyncApplier.TryRefreshModComponentPreservingGizmos(comp, remoteXml, targetMap))
            return new ExposableMergeResult(ConcurrentOutcome.StaleTargetDeleted, string.Empty, Array.Empty<string>());

        if (ThingScribeSerializer.TrySerializeExposable(comp, out string normalizedRemoteXml))
            baselineXml = normalizedRemoteXml;

        if (string.IsNullOrEmpty(localDiff))
            return new ExposableMergeResult(ConcurrentOutcome.Applied, baselineXml, Array.Empty<string>());

        var mergeResult = TryMergeExposableEdit(baselineXml, localDiff, targetExists: true);
        if (mergeResult.Outcome == ConcurrentOutcome.MergedDisjointFields &&
            !string.Equals(mergeResult.EffectiveXml, baselineXml, StringComparison.Ordinal))
        {
            if (!ClientSyncApplier.TryRefreshModComponentPreservingGizmos(comp, mergeResult.EffectiveXml, targetMap))
                return new ExposableMergeResult(ConcurrentOutcome.ConflictReturnedCurrentValue, baselineXml, Array.Empty<string>());
        }
        return mergeResult;
    }

    public static bool RebaseLiveExposableAgainstOpenBaseline(
        IExposable comp,
        string remoteXml,
        Map? targetMap,
        ref string baselineXml)
    {
        var result = RebaseLiveExposableWithOutcome(comp, remoteXml, targetMap, ref baselineXml);
        return result.Outcome != ConcurrentOutcome.StaleTargetDeleted;
    }
}
