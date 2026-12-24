using System.Xml;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Prevents partial or pruned client collections (BillStack, StorageSettings, ThingFilter,
/// equipment/containers, health lists, custom ThingComps, and global mod components) from
/// overwriting authoritative Host items invisible to an asymmetric client (Task 4: T4-02).
/// </summary>
public static class MirrorPartialStateGuard
{
    private static readonly object BaselineGate = new();
    private static readonly Dictionary<(int MapId, SanitizeHolderKind Kind, int HolderId, MirrorDataDomain Domain), string> ConfirmedClientBaselines = new();

    public static void CaptureConfirmedClientBaseline(
        int mapId,
        SanitizeHolderKind holderKind,
        int holderId,
        MirrorDataDomain domain,
        IExposable? exposable)
    {
        if (holderId < 0 || exposable == null || !MirrorWorldBootstrap.IsCurrentGameMirror)
            return;
        if (!MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return;

        if (ThingScribeSerializer.TrySerializeExposable(exposable, out string xml) && !string.IsNullOrEmpty(xml))
        {
            lock (BaselineGate)
                ConfirmedClientBaselines[(mapId, holderKind, holderId, domain)] = xml;
        }
    }

    public static void CaptureConfirmedClientBaselineXml(
        int mapId,
        SanitizeHolderKind holderKind,
        int holderId,
        MirrorDataDomain domain,
        string? xml)
    {
        if (holderId < 0 || string.IsNullOrEmpty(xml)) return;
        lock (BaselineGate)
            ConfirmedClientBaselines[(mapId, holderKind, holderId, domain)] = xml;
    }

    public static bool TryRestoreConfirmedClientBaseline(
        int mapId,
        SanitizeHolderKind holderKind,
        int holderId,
        MirrorDataDomain domain,
        IExposable? target,
        Map? map)
    {
        if (holderId < 0 || target == null) return false;
        string? baselineXml;
        lock (BaselineGate)
        {
            if (!ConfirmedClientBaselines.TryGetValue((mapId, holderKind, holderId, domain), out baselineXml) ||
                string.IsNullOrEmpty(baselineXml))
            {
                return false;
            }
        }

        bool restored = false;
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            restored = ThingScribeSerializer.TryRefreshExposableInPlace(target, baselineXml, map);
        });
        return restored;
    }

    public static void ClearMap(int mapId)
    {
        lock (BaselineGate)
        {
            foreach (var k in ConfirmedClientBaselines.Keys.Where(k => k.MapId == mapId).ToArray())
                ConfirmedClientBaselines.Remove(k);
        }
    }

    public static void ResetClientState()
    {
        lock (BaselineGate)
            ConfirmedClientBaselines.Clear();
    }

    // ==================== Client Pre-Edit & Postfix Interception ====================

    public static bool IsClientBillStackReadOnly(Thing? giverThing, BillStack? stack, out HolderDomainStatus status, out string localizedSummary)
    {
        status = default;
        localizedSummary = string.Empty;
        if (giverThing?.def == null || !MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return false;

        int mapId = giverThing.MapHeld?.uniqueID ?? -1;
        List<string>? liveRecipes = null;
        if (stack?.Bills != null && stack.Bills.Count > 0)
        {
            liveRecipes = new List<string>(stack.Bills.Count);
            for (int i = 0; i < stack.Bills.Count; i++)
            {
                string? rName = stack.Bills[i]?.recipe?.defName;
                if (!string.IsNullOrEmpty(rName))
                    liveRecipes.Add(rName);
            }
        }

        status = MirrorCompatibilityRegistry.EvaluateClientHolderDomain(
            mapId,
            giverThing is Pawn ? SanitizeHolderKind.Pawn : SanitizeHolderKind.Thing,
            giverThing.thingIDNumber,
            giverThing.def.defName,
            MirrorDataDomain.Bills,
            liveRecipes,
            "RecipeDef");

        if (!status.IsReadOnly)
            return false;

        localizedSummary = FormatPartialBillsSummary(status);
        return true;
    }

    public static bool ValidateHostGearAction(int sourcePeerId, Map? map, int pawnId, int itemThingId)
    {
        if (sourcePeerId <= 0 || map == null || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(sourcePeerId))
            return true;

        var pawn = EntityLookup.FindThingOnMap(map, pawnId) as Pawn;
        if (pawn != null && !MirrorInteractionGuard.CanPeerMutateEntityOnHost(sourcePeerId, pawn))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }

        Thing? heldItem = FindHeldItemOnPawn(pawn, itemThingId) ?? EntityLookup.FindThingOnMap(map, itemThingId);
        if (heldItem != null && !MirrorInteractionGuard.CanPeerMutateEntityOnHost(sourcePeerId, heldItem))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }

        return true;
    }

    private static Thing? FindHeldItemOnPawn(Pawn? pawn, int itemThingId)
    {
        if (pawn == null || itemThingId <= 0) return null;
        if (pawn.equipment?.AllEquipmentListForReading is { } eq)
        {
            for (int i = 0; i < eq.Count; i++)
                if (eq[i]?.thingIDNumber == itemThingId) return eq[i];
        }
        if (pawn.apparel?.WornApparel is { } ap)
        {
            for (int i = 0; i < ap.Count; i++)
                if (ap[i]?.thingIDNumber == itemThingId) return ap[i];
        }
        if (pawn.inventory?.innerContainer is { } inv)
        {
            for (int i = 0; i < inv.Count; i++)
                if (inv[i]?.thingIDNumber == itemThingId) return inv[i];
        }
        return null;
    }

    public static bool ValidateHostFullExposableWrite(
        int sourcePeerId,
        in ColonyStateActionPayload act,
        IExposable? liveExposable)
    {
        if (sourcePeerId <= 0 || liveExposable == null || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(sourcePeerId))
            return true;

        if (!ThingScribeSerializer.TrySerializeExposable(liveExposable, out string liveXml) || string.IsNullOrEmpty(liveXml))
            return true;

        var liveProtectedTokens = CollectPeerIncompatibleTokensInXml(sourcePeerId, liveXml);
        if (liveProtectedTokens.Count == 0)
            return true;

        var incomingTokens = CollectAllElementTokensInXml(act.XmlPayload);
        bool lostAny = false;
        foreach (string req in liveProtectedTokens)
        {
            if (!incomingTokens.Contains(req))
            {
                lostAny = true;
                break;
            }
        }

        if (!lostAny)
            return true;

        MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
        if (RimCoopSession.HostEpoch > 0)
        {
            var correction = act with { Sequence = 0, XmlPayload = liveXml };
            RimCoopSession.TrySendToPeer(sourcePeerId, PacketType.ColonyStateAction, ColonyStateProtocol.EncodeColonyStateAction(correction));
        }
        return false;
    }

    private static HashSet<string> CollectPeerIncompatibleTokensInXml(int peerId, string xml)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var doc = new XmlDocument { PreserveWhitespace = false };
            doc.LoadXml(xml.TrimStart('\uFEFF'));
            if (doc.DocumentElement != null)
                ScanIncompatibleTokensRecursive(peerId, doc.DocumentElement, result);
        }
        catch
        {
            // Ignore parse failure on live XML.
        }
        return result;
    }

    private static void ScanIncompatibleTokensRecursive(int peerId, XmlElement el, HashSet<string> acc)
    {
        string? cls = el.Attributes?["Class"]?.Value?.Trim();
        if (!string.IsNullOrEmpty(cls))
        {
            var t = GenTypes.GetTypeInAnyAssembly(cls);
            if ((t != null && ClassifyRuntimeTypeOnHost(peerId, t) != DefDegradationReason.None) ||
                MirrorCompatibilityRegistry.ClassifyHostTypeForPeer(peerId, cls) != DefDegradationReason.None)
            {
                acc.Add($"class:{cls}");
            }
        }

        if (el.FirstChild is XmlText && el.ChildNodes.Count == 1)
        {
            string val = el.InnerText.Trim();
            if (val.Length > 0 && val != "null")
            {
                Def? matchedDef =
                    (Def?)DefDatabase<ThingDef>.GetNamedSilentFail(val) ??
                    (Def?)DefDatabase<RecipeDef>.GetNamedSilentFail(val) ??
                    (Def?)DefDatabase<HediffDef>.GetNamedSilentFail(val);
                if ((matchedDef != null && ClassifyDefOnHost(peerId, matchedDef) != DefDegradationReason.None) ||
                    MirrorCompatibilityRegistry.ClassifyHostDefForPeer(peerId, null, "Def", val) != DefDegradationReason.None)
                {
                    acc.Add($"def:{val}");
                }
            }
        }

        for (var c = el.FirstChild; c != null; c = c.NextSibling)
        {
            if (c is XmlElement child)
                ScanIncompatibleTokensRecursive(peerId, child, acc);
        }
    }

    private static HashSet<string> CollectAllElementTokensInXml(string? xml)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(xml)) return result;
        try
        {
            var doc = new XmlDocument { PreserveWhitespace = false };
            doc.LoadXml(xml.TrimStart('\uFEFF'));
            if (doc.DocumentElement != null)
                ScanAllTokensRecursive(doc.DocumentElement, result);
        }
        catch
        {
            // Malformed incoming XML yields empty token set -> rejected if protected tokens exist.
        }
        return result;
    }

    private static void ScanAllTokensRecursive(XmlElement el, HashSet<string> acc)
    {
        string? cls = el.Attributes?["Class"]?.Value?.Trim();
        if (!string.IsNullOrEmpty(cls))
            acc.Add($"class:{cls}");

        if (el.FirstChild is XmlText && el.ChildNodes.Count == 1)
        {
            string val = el.InnerText.Trim();
            if (val.Length > 0)
                acc.Add($"def:{val}");
        }

        for (var c = el.FirstChild; c != null; c = c.NextSibling)
        {
            if (c is XmlElement child)
                ScanAllTokensRecursive(child, acc);
        }
    }

    public static string FormatPartialBillsSummary(in HolderDomainStatus status)
    {
        if (status.Reason == DefDegradationReason.CatalogPending)
            return MirrorInteractionGuard.SafeTranslateFormat("RimCoop_CompatCatalogPending", "Waiting for mod compatibility catalog");
        if (status.Reason == DefDegradationReason.VersionMismatch && !string.IsNullOrWhiteSpace(status.SourcePackageName))
            return MirrorInteractionGuard.SafeTranslateFormat("RimCoop_CompatVersionDiffNamed", "Mod version differs ({0}) — read-only", status.SourcePackageName);
        if (status.PrunedItemCount > 0)
            return MirrorInteractionGuard.SafeTranslateFormat("RimCoop_CompatPartialBillsCount", "{0} missing-mod bill(s) hidden — bill list read-only", status.PrunedItemCount);
        return MirrorInteractionGuard.SafeTranslateFormat("RimCoop_CompatPartialBillsGeneric", "Some recipes unavailable — bill list read-only");
    }

    public static bool TryBlockAndRollbackClientBillStackEdit(Thing giverThing, BillStack stack)
    {
        if (!IsClientBillStackReadOnly(giverThing, stack, out _, out string reason))
        {
            if (giverThing.Map != null)
            {
                CaptureConfirmedClientBaseline(
                    giverThing.Map.uniqueID,
                    giverThing is Pawn ? SanitizeHolderKind.Pawn : SanitizeHolderKind.Thing,
                    giverThing.thingIDNumber,
                    MirrorDataDomain.Bills,
                    stack);
            }
            return false;
        }

        MirrorCompatibilityRegistry.RecordClientRejectedWrite();
        if (giverThing.Map != null)
        {
            TryRestoreConfirmedClientBaseline(
                giverThing.Map.uniqueID,
                giverThing is Pawn ? SanitizeHolderKind.Pawn : SanitizeHolderKind.Thing,
                giverThing.thingIDNumber,
                MirrorDataDomain.Bills,
                stack,
                giverThing.Map);
        }
        MirrorInteractionGuard.NotifyBlockedOnce(reason);
        return true;
    }

    public static bool TryBlockAndRollbackClientStorageSettingsEdit(
        int mapId,
        SanitizeHolderKind holderKind,
        int holderId,
        string? holderDefName,
        StorageSettings settings,
        Map? map)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return false;

        List<string>? liveDefs = null;
        var allowed = settings.filter?.AllowedThingDefs;
        if (allowed != null)
        {
            liveDefs = new List<string>();
            foreach (var td in allowed)
            {
                if (td != null && !string.IsNullOrEmpty(td.defName))
                    liveDefs.Add(td.defName);
            }
        }

        var status = MirrorCompatibilityRegistry.EvaluateClientHolderDomain(
            mapId,
            holderKind,
            holderId,
            holderDefName,
            MirrorDataDomain.StorageFilter,
            liveDefs,
            "ThingDef");

        if (!status.IsReadOnly)
        {
            CaptureConfirmedClientBaseline(mapId, holderKind, holderId, MirrorDataDomain.StorageFilter, settings);
            return false;
        }

        MirrorCompatibilityRegistry.RecordClientRejectedWrite();
        TryRestoreConfirmedClientBaseline(mapId, holderKind, holderId, MirrorDataDomain.StorageFilter, settings, map);
        MirrorInteractionGuard.NotifyBlockedOnce("RimCoop_CompatActionDisabledPartialCollection".Translate());
        return true;
    }

    // ==================== Host Authoritative Validation & Targeted Origin Correction ====================

    public static bool ValidateHostBillStackWrite(
        int sourcePeerId,
        Map map,
        Thing giverThing,
        BillStack liveHostStack,
        string incomingXml)
    {
        if (sourcePeerId <= 0 || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(sourcePeerId))
            return true;

        bool reject = !MirrorInteractionGuard.CanPeerMutateEntityOnHost(sourcePeerId, giverThing) ||
                      HostBillStackHasPeerIncompatibleEntries(sourcePeerId, liveHostStack) ||
                      !IsIncomingBillXmlWellFormedForHost(incomingXml);

        if (!reject)
            return true;

        MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
        SendUnicastBillStackCorrection(sourcePeerId, map.uniqueID, giverThing.thingIDNumber, liveHostStack);
        return false;
    }

    public static bool HostBillStackHasPeerIncompatibleEntries(int peerId, BillStack? stack)
    {
        if (peerId <= 0 || stack?.Bills == null || stack.Bills.Count == 0)
            return false;
        if (!MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId))
            return false;

        var bills = stack.Bills;
        for (int i = 0; i < bills.Count; i++)
        {
            var b = bills[i];
            if (b == null) continue;
            if (b.recipe == null)
                return true;

            if (ClassifyDefOnHost(peerId, b.recipe) != DefDegradationReason.None)
                return true;

            if (ClassifyRuntimeTypeOnHost(peerId, b.GetType()) != DefDegradationReason.None)
                return true;

            var allowedDefs = b.ingredientFilter?.AllowedThingDefs;
            if (allowedDefs != null)
            {
                foreach (var td in allowedDefs)
                {
                    if (td != null && ClassifyDefOnHost(peerId, td) != DefDegradationReason.None)
                        return true;
                }
            }
        }
        return false;
    }

    private static bool IsIncomingBillXmlWellFormedForHost(string incomingXml)
    {
        if (string.IsNullOrWhiteSpace(incomingXml)) return false;
        try
        {
            var doc = new XmlDocument { PreserveWhitespace = false };
            doc.LoadXml(incomingXml.TrimStart('\uFEFF'));
            var billsNode = doc.DocumentElement?["bills"] ?? (doc.DocumentElement?.Name == "bills" ? doc.DocumentElement : null);
            if (billsNode == null) return true;
            foreach (XmlNode child in billsNode.ChildNodes)
            {
                if (child is not XmlElement li || li.Name != "li") continue;
                string? recName = li["recipe"]?.InnerText?.Trim();
                if (string.IsNullOrEmpty(recName) || DefDatabase<RecipeDef>.GetNamedSilentFail(recName) == null)
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void SendUnicastBillStackCorrection(int peerId, int mapId, int targetThingId, BillStack authoritativeStack)
    {
        if (peerId <= 0 || RimCoopSession.HostEpoch <= 0) return;
        if (!ThingScribeSerializer.TrySerializeExposable(authoritativeStack, out string authXml))
            return;
        var correction = new ColonyStateActionPayload(
            RimCoopSession.HostEpoch,
            mapId,
            0,
            ColonyStateActionKind.BillStackScribe,
            targetThingId,
            0,
            string.Empty,
            authXml);
        RimCoopSession.TrySendToPeer(peerId, PacketType.ColonyStateAction, ColonyStateProtocol.EncodeColonyStateAction(correction));
    }

    public static bool ValidateHostStorageSettingsWrite(
        int sourcePeerId,
        Map map,
        in ColonyStateActionPayload act,
        StorageSettings liveHostSettings,
        Thing? ownerThing = null)
    {
        if (sourcePeerId <= 0 || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(sourcePeerId))
            return true;

        bool reject = (ownerThing != null && !MirrorInteractionGuard.CanPeerMutateEntityOnHost(sourcePeerId, ownerThing)) ||
                      HostStorageFilterLosesPeerInvisibleDefs(sourcePeerId, liveHostSettings, act.XmlPayload);

        if (!reject)
            return true;

        MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
        SendUnicastStorageSettingsCorrection(sourcePeerId, act, liveHostSettings);
        return false;
    }

    public static bool HostStorageFilterLosesPeerInvisibleDefs(
        int peerId,
        StorageSettings? liveHostSettings,
        string incomingXml)
    {
        if (peerId <= 0 || liveHostSettings?.filter == null)
            return false;
        if (!MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId))
            return false;

        List<string>? requiredMissingDefs = null;
        var allowed = liveHostSettings.filter.AllowedThingDefs;
        if (allowed != null)
        {
            foreach (var td in allowed)
            {
                if (td != null && ClassifyDefOnHost(peerId, td) != DefDegradationReason.None)
                {
                    requiredMissingDefs ??= new List<string>(4);
                    requiredMissingDefs.Add(td.defName);
                }
            }
        }

        if (requiredMissingDefs == null || requiredMissingDefs.Count == 0)
            return false;

        if (string.IsNullOrWhiteSpace(incomingXml))
            return true;

        try
        {
            var doc = new XmlDocument { PreserveWhitespace = false };
            doc.LoadXml(incomingXml.TrimStart('\uFEFF'));
            var incomingAllowed = new HashSet<string>(StringComparer.Ordinal);
            var nodes = doc.GetElementsByTagName("allowedDefs");
            for (int n = 0; n < nodes.Count; n++)
            {
                if (nodes[n] is not XmlElement el) continue;
                foreach (XmlNode child in el.ChildNodes)
                {
                    if (child is XmlElement li && li.Name == "li")
                    {
                        string val = li.InnerText.Trim();
                        if (val.Length > 0) incomingAllowed.Add(val);
                    }
                }
            }
            for (int i = 0; i < requiredMissingDefs.Count; i++)
            {
                if (!incomingAllowed.Contains(requiredMissingDefs[i]))
                    return true;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static void SendUnicastStorageSettingsCorrection(
        int peerId,
        in ColonyStateActionPayload originalAct,
        StorageSettings authoritativeSettings)
    {
        if (peerId <= 0 || RimCoopSession.HostEpoch <= 0) return;
        if (!ThingScribeSerializer.TrySerializeExposable(authoritativeSettings, out string authXml))
            return;
        var correction = originalAct with { Sequence = 0, XmlPayload = authXml };
        RimCoopSession.TrySendToPeer(peerId, PacketType.ColonyStateAction, ColonyStateProtocol.EncodeColonyStateAction(correction));
    }

    public static bool ValidateHostCompOrHediffWrite(
        int sourcePeerId,
        ThingWithComps owner,
        object targetCompOrHediff,
        string liveXml,
        string diffXml)
    {
        if (sourcePeerId <= 0 || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(sourcePeerId))
            return true;

        if (!MirrorInteractionGuard.CanPeerMutateEntityOnHost(sourcePeerId, owner))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }

        if (ClassifyRuntimeTypeOnHost(sourcePeerId, targetCompOrHediff.GetType()) != DefDegradationReason.None)
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }

        if (targetCompOrHediff is Hediff h && h.def != null &&
            ClassifyDefOnHost(sourcePeerId, h.def) != DefDegradationReason.None)
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }

        if (XmlOverwriteDropsPeerIncompatibleNodes(sourcePeerId, liveXml, diffXml))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }

        return true;
    }

    public static bool ValidateHostGlobalComponentWrite(
        int sourcePeerId,
        object? targetComponent,
        string? liveXml = null,
        string? incomingDiffOrXml = null)
    {
        if (sourcePeerId <= 0 || targetComponent == null || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(sourcePeerId))
            return true;

        if (ClassifyRuntimeTypeOnHost(sourcePeerId, targetComponent.GetType()) != DefDegradationReason.None)
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }

        if (targetComponent is RimWorld.Planet.WorldObject wo && wo.def != null &&
            ClassifyDefOnHost(sourcePeerId, wo.def) != DefDegradationReason.None)
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }

        if (!string.IsNullOrEmpty(liveXml) && !string.IsNullOrEmpty(incomingDiffOrXml) &&
            XmlOverwriteDropsPeerIncompatibleNodes(sourcePeerId, liveXml, incomingDiffOrXml))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }

        return true;
    }

    /// <summary>
    /// T6-08b strict validation for restricted pure-config edits.
    /// Prohibits DTD/arbitrary XML class substitution, rejects unknown top-level fields,
    /// and prevents asymmetric peers from dropping invisible host entries.
    /// </summary>
    public static bool ValidateRestrictedConfigXml(
        int sourcePeerId,
        in ColonyStateActionPayload act,
        IExposable? target,
        string? liveXml,
        IReadOnlySet<string> allowedTopLevelTags,
        out string rejectReason)
    {
        rejectReason = string.Empty;
        if (target == null)
        {
            rejectReason = "TargetNotFound";
            return false;
        }
        if (string.IsNullOrWhiteSpace(act.XmlPayload))
        {
            rejectReason = "EmptyPayload";
            return false;
        }
        if (System.Text.Encoding.UTF8.GetByteCount(act.XmlPayload) > ColonyStateProtocol.MaxXmlBytes)
        {
            rejectReason = "PayloadTooLarge";
            return false;
        }

        XmlDocument doc;
        try
        {
            doc = new XmlDocument { PreserveWhitespace = false, XmlResolver = null };
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using var sr = new StringReader(act.XmlPayload.TrimStart('\uFEFF'));
            using var xr = XmlReader.Create(sr, settings);
            doc.Load(xr);
        }
        catch
        {
            rejectReason = "MalformedOrUnsafeXml";
            return false;
        }

        var root = doc.DocumentElement;
        if (root == null)
        {
            rejectReason = "MissingRootElement";
            return false;
        }

        string? rootClass = root.Attributes?["Class"]?.Value?.Trim();
        if (!string.IsNullOrEmpty(rootClass))
        {
            var targetType = target.GetType();
            if (!string.Equals(rootClass, targetType.FullName, StringComparison.Ordinal) &&
                !string.Equals(rootClass, targetType.Name, StringComparison.Ordinal))
            {
                rejectReason = "RootClassMismatch";
                return false;
            }
        }

        // Collect live top-level tags so RimWorld version-specific fields already present on the live object are allowed,
        // while any arbitrary injected/unknown field is strictly rejected.
        HashSet<string>? liveTags = null;
        if (!string.IsNullOrWhiteSpace(liveXml))
        {
            try
            {
                var liveDoc = new XmlDocument { PreserveWhitespace = false, XmlResolver = null };
                liveDoc.LoadXml(liveXml.TrimStart('\uFEFF'));
                if (liveDoc.DocumentElement != null)
                {
                    foreach (XmlNode n in liveDoc.DocumentElement.ChildNodes)
                    {
                        if (n is XmlElement le)
                        {
                            liveTags ??= new HashSet<string>(StringComparer.Ordinal);
                            liveTags.Add(le.Name);
                        }
                    }
                }
            }
            catch
            {
                // Ignore live XML parse error; fall back to schema allowlist.
            }
        }

        foreach (XmlNode child in root.ChildNodes)
        {
            if (child is not XmlElement el) continue;
            if (!allowedTopLevelTags.Contains(el.Name) && (liveTags == null || !liveTags.Contains(el.Name)))
            {
                rejectReason = $"UnknownField:{el.Name}";
                return false;
            }
        }

        if (sourcePeerId > 0 && !string.IsNullOrEmpty(liveXml) &&
            MirrorCompatibilityRegistry.IsHostPeerAsymmetric(sourcePeerId))
        {
            var liveProtectedTokens = CollectPeerIncompatibleTokensInXml(sourcePeerId, liveXml);
            if (liveProtectedTokens.Count > 0)
            {
                var incomingTokens = CollectAllElementTokensInXml(act.XmlPayload);
                foreach (string req in liveProtectedTokens)
                {
                    if (!incomingTokens.Contains(req))
                    {
                        rejectReason = $"InvisibleEntryDropped:{req}";
                        return false;
                    }
                }
            }
        }

        return true;
    }

    public static void SendUnicastConfigCorrection(
        int peerId,
        in ColonyStateActionPayload originalAct,
        string? authoritativeXml)
    {
        if (peerId <= 0 || RimCoopSession.HostEpoch <= 0 || string.IsNullOrEmpty(authoritativeXml))
            return;
        var correction = originalAct with { Sequence = 0, XmlPayload = authoritativeXml };
        RimCoopSession.TrySendToPeer(peerId, PacketType.ColonyStateAction, ColonyStateProtocol.EncodeColonyStateAction(correction));
    }

    internal static bool XmlOverwriteDropsPeerIncompatibleNodes(int peerId, string liveXml, string diffOrFullXml)
    {
        if (string.IsNullOrWhiteSpace(liveXml) || string.IsNullOrWhiteSpace(diffOrFullXml))
            return false;

        try
        {
            var liveDoc = new XmlDocument { PreserveWhitespace = false };
            liveDoc.LoadXml(liveXml.TrimStart('\uFEFF'));
            if (liveDoc.DocumentElement == null) return false;

            bool isFull = diffOrFullXml.StartsWith("FULL:", StringComparison.Ordinal) ||
                          !diffOrFullXml.StartsWith("DIFF:", StringComparison.Ordinal);

            if (isFull)
            {
                return ElementTreeContainsPeerIncompatibleReference(peerId, liveDoc.DocumentElement);
            }

            // DIFF: payload: check only top-level fields/collections actually touched by the diff.
            string rawDiff = diffOrFullXml["DIFF:".Length..].TrimStart('\uFEFF');
            var diffDoc = new XmlDocument { PreserveWhitespace = false };
            diffDoc.LoadXml(rawDiff);
            if (diffDoc.DocumentElement == null) return false;

            foreach (XmlNode touchedNode in diffDoc.DocumentElement.ChildNodes)
            {
                if (touchedNode is not XmlElement touchedEl) continue;
                var liveField = liveDoc.DocumentElement[touchedEl.Name];
                if (liveField != null && ElementTreeContainsPeerIncompatibleReference(peerId, liveField))
                    return true;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool ElementTreeContainsPeerIncompatibleReference(int peerId, XmlElement el)
    {
        string? cls = el.Attributes?["Class"]?.Value?.Trim();
        if (!string.IsNullOrEmpty(cls))
        {
            var t = GenTypes.GetTypeInAnyAssembly(cls);
            if (t != null && ClassifyRuntimeTypeOnHost(peerId, t) != DefDegradationReason.None)
                return true;
            if (MirrorCompatibilityRegistry.ClassifyHostTypeForPeer(peerId, cls) != DefDegradationReason.None)
                return true;
        }

        if (el.FirstChild is XmlText && el.ChildNodes.Count == 1)
        {
            string val = el.InnerText.Trim();
            if (val.Length > 0 && val != "null")
            {
                if (MirrorCompatibilityRegistry.ClassifyHostDefForPeer(peerId, null, "Def", val) != DefDegradationReason.None ||
                    MirrorCompatibilityRegistry.ClassifyHostDefForPeer(peerId, null, "ThingDef", val) != DefDegradationReason.None ||
                    MirrorCompatibilityRegistry.ClassifyHostDefForPeer(peerId, null, "RecipeDef", val) != DefDegradationReason.None ||
                    MirrorCompatibilityRegistry.ClassifyHostDefForPeer(peerId, null, "HediffDef", val) != DefDegradationReason.None)
                {
                    return true;
                }
            }
        }

        for (var c = el.FirstChild; c != null; c = c.NextSibling)
        {
            if (c is XmlElement childEl && ElementTreeContainsPeerIncompatibleReference(peerId, childEl))
                return true;
        }
        return false;
    }

    public static DefDegradationReason ClassifyDefOnHost(int peerId, Def? def)
    {
        if (peerId <= 0 || def == null) return DefDegradationReason.None;
        string? pkgId = def.modContentPack?.PackageId;
        return MirrorCompatibilityRegistry.ClassifyHostDefForPeer(peerId, pkgId, def.GetType().Name, def.defName);
    }

    public static DefDegradationReason ClassifyRuntimeTypeOnHost(int peerId, Type? type)
    {
        if (peerId <= 0 || type == null) return DefDegradationReason.None;
        HostDefCatalogBuilder.TryResolveModPackageForAssembly(type.Assembly, out string pkgId, out _);
        return MirrorCompatibilityRegistry.ClassifyHostTypeForPeer(peerId, type.FullName, pkgId);
    }

    public static DefDegradationReason ClassifyDefOnClient(Def? def)
    {
        if (def == null || !MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return DefDegradationReason.None;
        string? modName = def.modContentPack?.Name;
        return MirrorCompatibilityRegistry.ClassifyClientDef(def.GetType().Name, def.defName, modName);
    }

    public static DefDegradationReason ClassifyRuntimeTypeOnClient(Type? type)
    {
        if (type == null || !MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return DefDegradationReason.None;
        HostDefCatalogBuilder.TryResolveModPackageForAssembly(type.Assembly, out _, out string modName);
        return MirrorCompatibilityRegistry.ClassifyClientType(type.FullName, modName);
    }

    private static readonly string[] CoreCrossRefPrefixes =
    [
        "Quest_",
        "Thing_",
        "Faction_",
        "WorldObject_",
        "Settlement_",
        "Caravan_",
        "Site_",
        "PocketMapParent_",
        "Map_",
        "Lord_",
        "Ideo_",
        "PassingShip_",
        "TransportShip_",
        "Battle_",
        "Letter_"
    ];

    private static readonly HashSet<string> NonCrossRefLeafTagNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "id",
        "loadID",
        "uniqueID",
        "def",
        "defName",
        "label",
        "name",
        "title",
        "texPath",
        "iconPath",
        "graphicPath",
        "reason",
        "tag",
        "questTag",
        "signalTag",
        "inSignal",
        "outSignal"
    };

    /// <summary>
    /// R621: Validates for ALL client peers (symmetric or asymmetric) that a merged Scribe XML payload
    /// does not introduce dangling cross-reference loadIDs (e.g. client-only Quest_82 or replacing a
    /// deep-saved unspawned Thing with an unresolvable Thing_Human... reference) absent from Host's live state.
    /// </summary>
    public static bool ValidateHostIncomingScribeReferences(
        int sourcePeerId,
        string? liveXml,
        string? mergedXml,
        Map? targetMap = null)
    {
        if (sourcePeerId <= 0 || string.IsNullOrWhiteSpace(mergedXml))
            return true;

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };

            var mergedDoc = new XmlDocument { PreserveWhitespace = false, XmlResolver = null };
            using (var sr = new StringReader(mergedXml.TrimStart('\uFEFF')))
            using (var xr = XmlReader.Create(sr, settings))
            {
                mergedDoc.Load(xr);
            }
            if (mergedDoc.DocumentElement == null)
                return false;

            HashSet<string>? candidateRefs = null;
            HashSet<string>? inPayloadDefinedIds = null;
            CollectCoreCrossRefsAndDefinitions(mergedDoc.DocumentElement, ref candidateRefs, ref inPayloadDefinedIds);
            if (candidateRefs == null || candidateRefs.Count == 0)
                return true;

            HashSet<string>? existingLiveRefs = null;
            if (!string.IsNullOrWhiteSpace(liveXml))
            {
                var liveDoc = new XmlDocument { PreserveWhitespace = false, XmlResolver = null };
                using var lsr = new StringReader(liveXml.TrimStart('\uFEFF'));
                using var lxr = XmlReader.Create(lsr, settings);
                liveDoc.Load(lxr);
                if (liveDoc.DocumentElement != null)
                {
                    HashSet<string>? unusedDefs = null;
                    CollectCoreCrossRefsAndDefinitions(liveDoc.DocumentElement, ref existingLiveRefs, ref unusedDefs);
                }
            }

            foreach (string token in candidateRefs)
            {
                if (existingLiveRefs != null && existingLiveRefs.Contains(token))
                    continue;
                if (inPayloadDefinedIds != null && inPayloadDefinedIds.Contains(token))
                    continue;
                if (!Sync.ThingScribeSerializer.IsLiveCoreLoadIdResolvable(token, targetMap))
                {
                    MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
                    return false;
                }
            }

            return true;
        }
        catch
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }
    }

    private static void CollectCoreCrossRefsAndDefinitions(
        XmlElement el,
        ref HashSet<string>? crossRefs,
        ref HashSet<string>? definedIds)
    {
        if (el.ChildNodes.Count == 1 && el.FirstChild is XmlText textNode)
        {
            string val = (textNode.Value ?? string.Empty).Trim();
            if (val.Length > 0 && !string.Equals(val, "null", StringComparison.Ordinal))
            {
                if (string.Equals(el.Name, "id", StringComparison.Ordinal))
                {
                    definedIds ??= new HashSet<string>(StringComparer.Ordinal);
                    definedIds.Add(val.StartsWith("Thing_", StringComparison.Ordinal) ? val : "Thing_" + val);
                    return;
                }

                if (string.Equals(el.Name, "loadID", StringComparison.Ordinal) ||
                    string.Equals(el.Name, "uniqueID", StringComparison.Ordinal))
                {
                    if (LooksLikeCoreCrossRefLoadId(val))
                    {
                        definedIds ??= new HashSet<string>(StringComparer.Ordinal);
                        definedIds.Add(val);
                    }
                    return;
                }

                if (!el.HasAttributes &&
                    !NonCrossRefLeafTagNames.Contains(el.Name) &&
                    LooksLikeCoreCrossRefLoadId(val))
                {
                    crossRefs ??= new HashSet<string>(StringComparer.Ordinal);
                    crossRefs.Add(val);
                }
            }
            return;
        }

        for (var c = el.FirstChild; c != null; c = c.NextSibling)
        {
            if (c is XmlElement childEl)
                CollectCoreCrossRefsAndDefinitions(childEl, ref crossRefs, ref definedIds);
        }
    }

    internal static bool LooksLikeCoreCrossRefLoadId(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length < 4)
            return false;

        char last = value[^1];
        if (!char.IsAsciiDigit(last))
            return false;

        for (int i = 0; i < CoreCrossRefPrefixes.Length; i++)
        {
            string prefix = CoreCrossRefPrefixes[i];
            if (!value.StartsWith(prefix, StringComparison.Ordinal) || value.Length <= prefix.Length)
                continue;

            bool validBody = true;
            for (int k = prefix.Length; k < value.Length; k++)
            {
                char ch = value[k];
                if (!(char.IsAsciiLetterOrDigit(ch) || ch == '_' || (k == prefix.Length && ch == '-')))
                {
                    validBody = false;
                    break;
                }
            }
            if (validBody)
                return true;
        }

        return false;
    }
}
