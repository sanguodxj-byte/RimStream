using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Shared snapshot + top-level Scribe XML diff &amp; rebase utility for
/// <see cref="ThingComp"/>, <see cref="Hediff"/>, and <see cref="IExposable"/> windows/tabs/tables.
/// </summary>
public static class ExposableDiffSession
{
    public sealed class ModCompSnap(int compIndex, string typeFullName, string beforeXml)
    {
        public int CompIndex { get; } = compIndex;
        public string TypeFullName { get; } = typeFullName;
        public string BeforeXml { get; set; } = beforeXml;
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

    public static List<ModHediffSnap> CapturePawnHediffs(Pawn? pawn, bool nonCoreOnly)
    {
        var hediffs = new List<ModHediffSnap>();
        var all = pawn?.health?.hediffSet?.hediffs;
        if (all == null) return hediffs;

        for (int i = 0; i < all.Count; i++)
        {
            var h = all[i];
            if (h == null) continue;
            if (nonCoreOnly && !ThingScribeSerializer.IsNonCoreModType(h.GetType())) continue;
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
        bool nonCoreOnlyOnPawn = true)
    {
        var allComps = thing.AllComps;
        if (allComps == null || trackedComps.Count == 0) return;
        bool isPawn = thing is Pawn;

        for (int i = 0; i < trackedComps.Count; i++)
        {
            var cSnap = trackedComps[i];
            if (cSnap.CompIndex < 0 || cSnap.CompIndex >= allComps.Count) continue;
            var comp = allComps[cSnap.CompIndex];
            if (comp == null || ComponentIdentity.Resolve(thing, cSnap.TypeFullName, cSnap.CompIndex) != comp)
                continue;
            if (isPawn && nonCoreOnlyOnPawn && !ThingScribeSerializer.IsNonCoreModType(comp.GetType()))
                continue;
            if (!ThingScribeSerializer.TrySerializeThingComp(comp, out string afterXml)) continue;
            if (string.Equals(cSnap.BeforeXml, afterXml, StringComparison.Ordinal)) continue;
            if (!ThingScribeSerializer.TryBuildExposableTopLevelDiff(cSnap.BeforeXml, afterXml, out string diffXml))
                continue;

            string encoded = GenericITabCompSync.EncodeThingCompXmlPayload(cSnap.TypeFullName, diffXml);
            if (encoded.Length > ColonyStateProtocol.MaxXmlBytes / 2) continue;

            if (isClient)
                MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(thing.thingIDNumber, 350);

            ColonyStateSync.EmitStateAction(
                isClient,
                mapId,
                ColonyStateActionKind.ThingCompScribe,
                thing.thingIDNumber,
                cSnap.CompIndex,
                comp.GetType().Name,
                encoded);
            if (advanceBaseline)
                cSnap.BeforeXml = afterXml;
        }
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

            if (isClient)
                MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(pawn.thingIDNumber, 350);

            ColonyStateSync.EmitStateAction(
                isClient,
                mapId,
                ColonyStateActionKind.PawnHediffScribe,
                pawn.thingIDNumber,
                hSnap.LoadId,
                matched.def?.defName ?? matched.GetType().Name,
                encoded);
            if (advanceBaseline)
                hSnap.BeforeXml = afterXml;
        }

        if (!detectAddedNonCoreHediffs) return;

        for (int i = 0; i < allHediffs.Count; i++)
        {
            var h = allHediffs[i];
            if (h == null || matchedLive!.Contains(h) || !ThingScribeSerializer.IsNonCoreModType(h.GetType()))
                continue;
            if (!ThingScribeSerializer.TrySerializeExposable(h, out string fullXml))
                continue;

            string typeName = h.GetType().FullName ?? h.GetType().Name;
            string defName = h.def?.defName ?? h.GetType().Name;
            string encoded = GenericITabCompSync.EncodeThingCompXmlPayload(typeName, "FULL:" + fullXml);
            if (encoded.Length > ColonyStateProtocol.MaxXmlBytes / 2)
                continue;

            if (isClient)
                MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(pawn.thingIDNumber, 350);

            ColonyStateSync.EmitStateAction(
                isClient,
                mapId,
                ColonyStateActionKind.PawnHediffScribe,
                pawn.thingIDNumber,
                h.loadID,
                defName,
                encoded);

            if (advanceBaseline)
                trackedHediffs.Add(new ModHediffSnap(h.loadID, typeName, defName, fullXml));
        }
    }

    public static bool RebaseLiveExposableAgainstOpenBaseline(
        IExposable comp,
        string remoteXml,
        Map? targetMap,
        ref string baselineXml)
    {
        bool hadPreXml = ThingScribeSerializer.TrySerializeExposable(comp, out string preRefreshLocalXml);
        string localDiff = string.Empty;
        if (hadPreXml && !string.Equals(preRefreshLocalXml, baselineXml, StringComparison.Ordinal))
        {
            ThingScribeSerializer.TryBuildExposableTopLevelDiff(baselineXml, preRefreshLocalXml, out localDiff);
        }

        if (!ThingScribeSerializer.TryRefreshExposableInPlace(comp, remoteXml, targetMap))
            return false;

        if (ThingScribeSerializer.TrySerializeExposable(comp, out string normalizedRemoteXml))
            baselineXml = normalizedRemoteXml;

        if (!string.IsNullOrEmpty(localDiff) &&
            ThingScribeSerializer.TryMergeExposableTopLevelDiff(baselineXml, localDiff, out string mergedWithLocalEdit))
        {
            ThingScribeSerializer.TryRefreshExposableInPlace(comp, mergedWithLocalEdit, targetMap);
        }
        return true;
    }
}
