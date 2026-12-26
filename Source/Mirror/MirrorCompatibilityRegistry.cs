namespace RimCoop.Mirror;

public readonly record struct CompatibilityScope(
    long HostEpoch,
    Guid SnapshotId,
    int MapId,
    int MapGeneration);

public readonly record struct ClientDefDegradationInfo(
    DefCatalogKey Key,
    string Label,
    string SourcePackageName,
    DefDegradationReason Reason,
    bool IsSynthesizedSurrogate);

public readonly record struct HolderDomainStatus(
    bool IsReadOnly,
    DefDegradationReason Reason,
    int PrunedItemCount,
    string SourcePackageName,
    string SummaryDetail);

public readonly record struct SessionCompatMetrics(
    int MissingModCount,
    int VersionMismatchModCount,
    int ReadOnlyEntityCount,
    int VisualPlaceholderCount,
    int SanitizedPrunedItemCount,
    int RejectedWriteCount,
    int CatalogRetryCount,
    int SinglePeerRecoveryCount,
    string LastRecoveryOutcome);

/// <summary>
/// Scoped Host-side per-peer and Client-side mirror compatibility state registry (Task 4: T4-01..T4-07).
/// Pure .NET (zero Verse / Game / Map object retention) so stale world references can never leak across reloads
/// and MirrorChecks can verify all batch-staging, scope-isolation, and domain-locking invariants offline.
/// </summary>
public static class MirrorCompatibilityRegistry
{
    private sealed class HostPeerState
    {
        public int PeerId;
        public long HostEpoch;
        public bool IsExactMatch;
        public bool OrderOnlyDiff;
        public readonly HashSet<string> MissingPackages = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> VersionMismatchPackages = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> PackageNames = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<(string DefTypeName, string DefName), (DefCatalogKey Key, string Label, DefDegradationReason Reason)> AffectedDefs = new();
        public readonly Dictionary<string, (string PackageId, DefDegradationReason Reason)> AffectedTypes = new(StringComparer.Ordinal);
        public readonly Dictionary<(string DefTypeName, string DefName), List<AffectedDefExtensionRecord>> DefExtensions = new();
        public CatalogTruncationFlags Truncation;
        public int CatalogRetries;
        public int RejectedWrites;
        public int RecoveryAttempts;
        public string LastRecoveryOutcome = "none";
    }

    private sealed class HolderDomainRecord
    {
        public MirrorDataDomain LockedDomains;
        public readonly Dictionary<MirrorDataDomain, (DefDegradationReason Reason, int PrunedCount, string SourcePackage, string Detail)> ByDomain = new();
    }

    private sealed class StagedSnapshotBatch
    {
        public long HostEpoch;
        public Guid SnapshotId;
        public SanitizeReport Report = SanitizeReport.Empty;
    }

    private static readonly object Gate = new();

    // ---- Host per-peer authoritative compatibility state ----
    private static readonly Dictionary<int, HostPeerState> HostPeers = new();

    // ---- Client active session/snapshot/map compatibility state ----
    private static long _clientHostEpoch;
    private static Guid _clientSnapshotId;
    private static bool _clientAsymmetricSession;
    private static bool _clientWaitingForInitialCatalog;
    private static ulong _clientCatalogRevision;
    private static CatalogTruncationFlags _clientTruncation;
    private static bool _clientEmittedSummaryNotice;

    private static readonly List<string> ClientMissingMods = new();
    private static readonly List<string> ClientVersionMismatchMods = new();
    private static readonly Dictionary<(string DefTypeName, string DefName), ClientDefDegradationInfo> ClientDegradedDefs = new();
    private static readonly Dictionary<string, ClientDefDegradationInfo> ClientDegradedDefsByAnyName = new(StringComparer.Ordinal);
    private static readonly Dictionary<(string DefTypeName, string DefName), List<AffectedDefExtensionRecord>> ClientDefExtensions = new();
    private static readonly Dictionary<string, (string PackageId, DefDegradationReason Reason)> ClientAffectedTypes = new(StringComparer.Ordinal);

    private static readonly Dictionary<int, int> ClientMapGenerations = new();
    private static readonly Dictionary<(int MapId, SanitizeHolderKind Kind, int HolderId), HolderDomainRecord> ClientHolderDomains = new();
    private static readonly Dictionary<(int MapId, int ThingId), (MirrorDisplayMode Mode, int EntityGeneration, DefDegradationReason Reason, string DefName, string SourcePackage)> ClientEntityModes = new();

    private static StagedSnapshotBatch? _stagedSnapshot;
    private static int _clientSanitizedPrunedTotal;
    private static int _clientRejectedWrites;
    private static int _clientCatalogRetries;
    private static int _clientRecoveries;
    private static string _clientLastRecoveryOutcome = "none";
    private static int _activeVisualPlaceholderCount;

    // ==================== Host Per-Peer Registration & Classification ====================

    public static void RegisterHostPeerCompatibility(
        int peerId,
        long hostEpoch,
        bool isExactMatch,
        bool orderOnlyDiff,
        IEnumerable<(string PackageId, string DisplayName)>? missingPackages,
        IEnumerable<(string PackageId, string DisplayName)>? versionMismatchPackages)
    {
        if (peerId <= 0 || hostEpoch <= 0) return;
        lock (Gate)
        {
            var state = new HostPeerState
            {
                PeerId = peerId,
                HostEpoch = hostEpoch,
                IsExactMatch = isExactMatch,
                OrderOnlyDiff = orderOnlyDiff
            };
            if (missingPackages != null)
            {
                foreach (var (pkgId, name) in missingPackages)
                {
                    string norm = NormalizePkg(pkgId);
                    if (norm.Length == 0) continue;
                    state.MissingPackages.Add(norm);
                    state.PackageNames[norm] = string.IsNullOrWhiteSpace(name) ? pkgId.Trim() : name.Trim();
                }
            }
            if (versionMismatchPackages != null)
            {
                foreach (var (pkgId, name) in versionMismatchPackages)
                {
                    string norm = NormalizePkg(pkgId);
                    if (norm.Length == 0 || state.MissingPackages.Contains(norm)) continue;
                    state.VersionMismatchPackages.Add(norm);
                    state.PackageNames[norm] = string.IsNullOrWhiteSpace(name) ? pkgId.Trim() : name.Trim();
                }
            }
            HostPeers[peerId] = state;
        }
    }

    public static void RecordHostPeerCatalogMetadata(int peerId, DefCatalogPayload catalog)
    {
        if (peerId <= 0 || catalog == null) return;
        lock (Gate)
        {
            if (!HostPeers.TryGetValue(peerId, out var state) || state.HostEpoch != catalog.HostEpoch)
                return;

            state.Truncation |= catalog.Truncation;
            for (int i = 0; i < catalog.Entries.Count; i++)
            {
                var e = catalog.Entries[i];
                string dt = e.EffectiveDefTypeName;
                state.AffectedDefs[(dt, e.DefName)] = (e.Key, e.Label, e.Reason);
            }
            if (catalog.OmittedRecords != null)
            {
                for (int i = 0; i < catalog.OmittedRecords.Count; i++)
                {
                    var o = catalog.OmittedRecords[i];
                    state.AffectedDefs[(o.DefTypeName, o.DefName)] = (o.Key, o.Label, o.Reason);
                }
            }
            if (catalog.HostClassAncestry != null)
            {
                for (int i = 0; i < catalog.HostClassAncestry.Count; i++)
                {
                    var a = catalog.HostClassAncestry[i];
                    if (!string.IsNullOrEmpty(a.TypeFullName))
                        state.AffectedTypes[a.TypeFullName] = (NormalizePkg(a.SourcePackageId), a.Reason);
                }
            }
            if (catalog.AffectedDefExtensions != null)
            {
                for (int i = 0; i < catalog.AffectedDefExtensions.Count; i++)
                {
                    var ext = catalog.AffectedDefExtensions[i];
                    var key = (ext.TargetDefTypeName, ext.TargetDefName);
                    if (!state.DefExtensions.TryGetValue(key, out var list))
                    {
                        list = new List<AffectedDefExtensionRecord>(2);
                        state.DefExtensions[key] = list;
                    }
                    list.Add(ext);
                }
            }
        }
    }

    public static DefDegradationReason ClassifyHostPackageForPeer(int peerId, string? packageId)
    {
        if (peerId <= 0 || string.IsNullOrWhiteSpace(packageId)) return DefDegradationReason.None;
        string norm = NormalizePkg(packageId);
        lock (Gate)
        {
            if (!HostPeers.TryGetValue(peerId, out var state) || state.IsExactMatch || state.OrderOnlyDiff)
                return DefDegradationReason.None;
            if (state.MissingPackages.Contains(norm))
                return DefDegradationReason.MissingPackage;
            if (state.VersionMismatchPackages.Contains(norm))
                return DefDegradationReason.VersionMismatch;
            return DefDegradationReason.None;
        }
    }

    public static DefDegradationReason ClassifyHostDefForPeer(
        int peerId,
        string? packageId,
        string defTypeName,
        string defName)
    {
        if (peerId <= 0) return DefDegradationReason.None;
        lock (Gate)
        {
            if (!HostPeers.TryGetValue(peerId, out var state) || state.IsExactMatch || state.OrderOnlyDiff)
                return DefDegradationReason.None;

            if (!string.IsNullOrEmpty(defTypeName) && !string.IsNullOrEmpty(defName) &&
                state.AffectedDefs.TryGetValue((defTypeName, defName), out var hit))
            {
                return hit.Reason;
            }
            if (!string.IsNullOrWhiteSpace(packageId))
            {
                string norm = NormalizePkg(packageId);
                if (state.MissingPackages.Contains(norm)) return DefDegradationReason.MissingPackage;
                if (state.VersionMismatchPackages.Contains(norm)) return DefDegradationReason.VersionMismatch;
            }
            return DefDegradationReason.None;
        }
    }

    public static DefDegradationReason ClassifyHostTypeForPeer(int peerId, string? typeFullName, string? packageId = null)
    {
        if (peerId <= 0) return DefDegradationReason.None;
        lock (Gate)
        {
            if (!HostPeers.TryGetValue(peerId, out var state) || state.IsExactMatch || state.OrderOnlyDiff)
                return DefDegradationReason.None;

            if (!string.IsNullOrEmpty(typeFullName) && state.AffectedTypes.TryGetValue(typeFullName, out var hit))
                return hit.Reason;

            if (!string.IsNullOrWhiteSpace(packageId))
            {
                string norm = NormalizePkg(packageId);
                if (state.MissingPackages.Contains(norm)) return DefDegradationReason.MissingPackage;
                if (state.VersionMismatchPackages.Contains(norm)) return DefDegradationReason.VersionMismatch;
            }
            return DefDegradationReason.None;
        }
    }

    public static bool IsHostPeerAsymmetric(int peerId)
    {
        if (peerId <= 0) return false;
        lock (Gate)
        {
            return HostPeers.TryGetValue(peerId, out var state) && !state.IsExactMatch && !state.OrderOnlyDiff &&
                   (state.MissingPackages.Count > 0 || state.VersionMismatchPackages.Count > 0);
        }
    }

    public static bool TryGetHostPackageDisplayName(int peerId, string? packageId, out string displayName)
    {
        displayName = string.Empty;
        if (peerId <= 0 || string.IsNullOrWhiteSpace(packageId)) return false;
        string norm = NormalizePkg(packageId);
        lock (Gate)
        {
            if (HostPeers.TryGetValue(peerId, out var state) && state.PackageNames.TryGetValue(norm, out var found))
            {
                displayName = found;
                return true;
            }
        }
        return false;
    }

    public static void RecordHostCatalogRetry(int peerId)
    {
        lock (Gate)
        {
            if (HostPeers.TryGetValue(peerId, out var state))
                state.CatalogRetries++;
        }
    }

    public static void RecordHostRejectedWrite(int peerId)
    {
        lock (Gate)
        {
            if (HostPeers.TryGetValue(peerId, out var state))
                state.RejectedWrites++;
        }
    }

    public static int RecordHostSinglePeerRecovery(int peerId, string outcome)
    {
        lock (Gate)
        {
            if (!HostPeers.TryGetValue(peerId, out var state))
                return 0;
            state.RecoveryAttempts++;
            state.LastRecoveryOutcome = string.IsNullOrWhiteSpace(outcome) ? "resync" : outcome;
            return state.RecoveryAttempts;
        }
    }

    public static int GetHostPeerRecoveryAttempts(int peerId)
    {
        lock (Gate)
            return HostPeers.TryGetValue(peerId, out var state) ? state.RecoveryAttempts : 0;
    }

    public static void ClearHostPeer(int peerId)
    {
        lock (Gate)
            HostPeers.Remove(peerId);
    }

    public static void ClearAllHostState()
    {
        lock (Gate)
            HostPeers.Clear();
    }

    // ==================== Client Scoped Session, Catalog & Batch Commit ====================

    public static bool IsClientCompatibilityActive
    {
        get
        {
            lock (Gate)
            {
                return _clientAsymmetricSession ||
                       _clientWaitingForInitialCatalog ||
                       ClientDegradedDefs.Count > 0 ||
                       ClientDefExtensions.Count > 0 ||
                       ClientHolderDomains.Count > 0 ||
                       _activeVisualPlaceholderCount > 0;
            }
        }
    }

    public static bool IsClientWaitingForInitialCatalog
    {
        get { lock (Gate) return _clientWaitingForInitialCatalog; }
    }

    public static ulong ClientCatalogRevision
    {
        get { lock (Gate) return _clientCatalogRevision; }
    }

    public static CompatibilityScope GetClientMapScope(int mapId)
    {
        lock (Gate)
        {
            int gen = ClientMapGenerations.TryGetValue(mapId, out int g) ? g : 0;
            return new CompatibilityScope(_clientHostEpoch, _clientSnapshotId, mapId, gen);
        }
    }

    public static DefDegradationReason ClassifyClientDef(
        string? defTypeName,
        string? defName,
        string? packageDisplayName = null)
    {
        lock (Gate)
        {
            if (!_clientAsymmetricSession && ClientDegradedDefs.Count == 0 && ClientVersionMismatchMods.Count == 0)
                return DefDegradationReason.None;

            if (!string.IsNullOrEmpty(defTypeName) && !string.IsNullOrEmpty(defName) &&
                ClientDegradedDefs.TryGetValue((defTypeName, defName), out var info))
            {
                return info.Reason;
            }
            if (!string.IsNullOrEmpty(defName) && ClientDegradedDefsByAnyName.TryGetValue(defName, out var anyInfo))
                return anyInfo.Reason;

            if (!string.IsNullOrWhiteSpace(packageDisplayName))
            {
                string trimmed = packageDisplayName.Trim();
                for (int i = 0; i < ClientVersionMismatchMods.Count; i++)
                {
                    if (string.Equals(ClientVersionMismatchMods[i], trimmed, StringComparison.OrdinalIgnoreCase))
                        return DefDegradationReason.VersionMismatch;
                }
                for (int i = 0; i < ClientMissingMods.Count; i++)
                {
                    if (string.Equals(ClientMissingMods[i], trimmed, StringComparison.OrdinalIgnoreCase))
                        return DefDegradationReason.MissingPackage;
                }
            }
            return DefDegradationReason.None;
        }
    }

    public static DefDegradationReason ClassifyClientType(
        string? typeFullName,
        string? packageDisplayName = null)
    {
        lock (Gate)
        {
            if (!_clientAsymmetricSession && ClientAffectedTypes.Count == 0 && ClientVersionMismatchMods.Count == 0)
                return DefDegradationReason.None;

            if (!string.IsNullOrEmpty(typeFullName) && ClientAffectedTypes.TryGetValue(typeFullName, out var hit))
                return hit.Reason;

            if (!string.IsNullOrWhiteSpace(packageDisplayName))
            {
                string trimmed = packageDisplayName.Trim();
                for (int i = 0; i < ClientVersionMismatchMods.Count; i++)
                {
                    if (string.Equals(ClientVersionMismatchMods[i], trimmed, StringComparison.OrdinalIgnoreCase))
                        return DefDegradationReason.VersionMismatch;
                }
                for (int i = 0; i < ClientMissingMods.Count; i++)
                {
                    if (string.Equals(ClientMissingMods[i], trimmed, StringComparison.OrdinalIgnoreCase))
                        return DefDegradationReason.MissingPackage;
                }
            }
            return DefDegradationReason.None;
        }
    }

    public static void BeginClientSession(long hostEpoch, bool isAsymmetricManifest)
    {
        lock (Gate)
        {
            ClearClientStateLocked();
            _clientHostEpoch = hostEpoch;
            _clientAsymmetricSession = isAsymmetricManifest;
            _clientWaitingForInitialCatalog = isAsymmetricManifest;
        }
    }

    public static void ApplyClientCatalog(DefCatalogPayload catalog, Func<SurrogateDefKind, string, bool>? localDefAlreadyExists = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        lock (Gate)
        {
            if (_clientHostEpoch > 0 && catalog.HostEpoch != _clientHostEpoch)
                return;

            _clientHostEpoch = catalog.HostEpoch;
            if (catalog.IsFullSnapshotCatalog)
            {
                ClientMissingMods.Clear();
                ClientVersionMismatchMods.Clear();
                ClientDegradedDefs.Clear();
                ClientDegradedDefsByAnyName.Clear();
                ClientDefExtensions.Clear();
                ClientAffectedTypes.Clear();
                _clientTruncation = CatalogTruncationFlags.None;
            }

            _clientWaitingForInitialCatalog = false;
            _clientCatalogRevision++;
            _clientTruncation |= catalog.Truncation;

            for (int i = 0; i < catalog.MissingModNames.Count; i++)
            {
                string m = catalog.MissingModNames[i];
                if (!string.IsNullOrWhiteSpace(m) && !ClientMissingMods.Contains(m))
                    ClientMissingMods.Add(m);
            }
            if (catalog.VersionMismatchModNames != null)
            {
                for (int i = 0; i < catalog.VersionMismatchModNames.Count; i++)
                {
                    string vm = catalog.VersionMismatchModNames[i];
                    if (!string.IsNullOrWhiteSpace(vm) && !ClientVersionMismatchMods.Contains(vm))
                        ClientVersionMismatchMods.Add(vm);
                }
            }

            bool hasCatalogAsymmetry =
                ClientMissingMods.Count > 0 ||
                ClientVersionMismatchMods.Count > 0 ||
                catalog.Entries.Count > 0 ||
                catalog.OmittedDefNames.Count > 0 ||
                (catalog.OmittedRecords?.Count ?? 0) > 0 ||
                (catalog.HostClassAncestry?.Count ?? 0) > 0 ||
                (catalog.AffectedDefExtensions?.Count ?? 0) > 0 ||
                catalog.Truncation != CatalogTruncationFlags.None;
            if (hasCatalogAsymmetry)
            {
                _clientAsymmetricSession = true;
            }
            else if (catalog.IsFullSnapshotCatalog)
            {
                // Host and Client run identical mod packages with zero missing/degraded/omitted Defs
                // (e.g., handshake differed only in runtime-mutated DefsHash between Main Menu and Playing).
                _clientAsymmetricSession = false;
            }

            for (int i = 0; i < catalog.Entries.Count; i++)
            {
                var e = catalog.Entries[i];
                bool existedLocally = localDefAlreadyExists?.Invoke(e.Kind, e.DefName) ?? false;
                var effectiveReason = e.Reason == DefDegradationReason.None
                    ? (existedLocally ? DefDegradationReason.VersionMismatch : DefDegradationReason.MissingPackage)
                    : e.Reason;
                var info = new ClientDefDegradationInfo(
                    e.Key,
                    string.IsNullOrWhiteSpace(e.Label) ? e.DefName : e.Label,
                    e.SourcePackageName,
                    effectiveReason,
                    IsSynthesizedSurrogate: !existedLocally);
                ClientDegradedDefs[(e.EffectiveDefTypeName, e.DefName)] = info;
                ClientDegradedDefsByAnyName[e.DefName] = info;
            }

            if (catalog.OmittedRecords != null && catalog.OmittedRecords.Count > 0)
            {
                for (int i = 0; i < catalog.OmittedRecords.Count; i++)
                {
                    var o = catalog.OmittedRecords[i];
                    var info = new ClientDefDegradationInfo(
                        o.Key,
                        string.IsNullOrWhiteSpace(o.Label) ? o.DefName : o.Label,
                        o.PackageName,
                        o.Reason == DefDegradationReason.None ? DefDegradationReason.MissingPackage : o.Reason,
                        IsSynthesizedSurrogate: false);
                    ClientDegradedDefs[(o.DefTypeName, o.DefName)] = info;
                    if (!ClientDegradedDefsByAnyName.ContainsKey(o.DefName))
                        ClientDegradedDefsByAnyName[o.DefName] = info;
                }
            }
            else
            {
                for (int i = 0; i < catalog.OmittedDefNames.Count; i++)
                {
                    string om = catalog.OmittedDefNames[i];
                    if (string.IsNullOrWhiteSpace(om)) continue;
                    var info = new ClientDefDegradationInfo(
                        new DefCatalogKey(string.Empty, "Def", om),
                        om,
                        string.Empty,
                        DefDegradationReason.MissingPackage,
                        IsSynthesizedSurrogate: false);
                    if (!ClientDegradedDefsByAnyName.ContainsKey(om))
                        ClientDegradedDefsByAnyName[om] = info;
                }
            }

            if (catalog.HostClassAncestry != null)
            {
                for (int i = 0; i < catalog.HostClassAncestry.Count; i++)
                {
                    var a = catalog.HostClassAncestry[i];
                    if (!string.IsNullOrEmpty(a.TypeFullName))
                        ClientAffectedTypes[a.TypeFullName] = (NormalizePkg(a.SourcePackageId), a.Reason);
                }
            }

            if (catalog.AffectedDefExtensions != null)
            {
                for (int i = 0; i < catalog.AffectedDefExtensions.Count; i++)
                {
                    var ext = catalog.AffectedDefExtensions[i];
                    var key = (ext.TargetDefTypeName, ext.TargetDefName);
                    if (!ClientDefExtensions.TryGetValue(key, out var list))
                    {
                        list = new List<AffectedDefExtensionRecord>(2);
                        ClientDefExtensions[key] = list;
                    }
                    list.Add(ext);
                }
            }
        }
    }

    /// <summary>
    /// Stages a pure-data snapshot sanitization report produced during snapshot file preparation.
    /// Does not mutate active world bindings until main-thread native load completes for the matching (HostEpoch, SnapshotId).
    /// </summary>
    public static void StageClientSnapshotReport(long hostEpoch, Guid snapshotId, SanitizeReport report)
    {
        if (hostEpoch <= 0 || snapshotId == Guid.Empty) return;
        lock (Gate)
        {
            _stagedSnapshot = new StagedSnapshotBatch
            {
                HostEpoch = hostEpoch,
                SnapshotId = snapshotId,
                Report = report ?? SanitizeReport.Empty
            };
        }
    }

    /// <summary>
    /// Commits the staged snapshot sanitization report on the main thread after the matching snapshot finishes loading.
    /// Rejects stale epochs or superseded snapshot IDs cleanly.
    /// </summary>
    public static bool TryCommitStagedSnapshotReport(
        long hostEpoch,
        Guid snapshotId,
        out IReadOnlyList<RemovedEntityMarkerSeed> committedMarkers)
    {
        committedMarkers = Array.Empty<RemovedEntityMarkerSeed>();
        if (hostEpoch <= 0 || snapshotId == Guid.Empty) return false;

        lock (Gate)
        {
            if (_stagedSnapshot == null ||
                _stagedSnapshot.HostEpoch != hostEpoch ||
                _stagedSnapshot.SnapshotId != snapshotId)
            {
                return false;
            }

            var report = _stagedSnapshot.Report;
            _stagedSnapshot = null;
            _clientHostEpoch = hostEpoch;
            _clientSnapshotId = snapshotId;

            ClientHolderDomains.Clear();
            ClientEntityModes.Clear();
            ClientMapGenerations.Clear();

            ApplySanitizeRecordsLocked(report.Records);
            committedMarkers = report.RemovedMarkers;
            return true;
        }
    }

    public static bool CommitIncrementalSanitizeReport(
        long hostEpoch,
        int mapId,
        SanitizeHolderKind holderKind,
        int holderId,
        SanitizeReport? report,
        MirrorDataDomain refreshedDomainsMask,
        out IReadOnlyList<RemovedEntityMarkerSeed> committedMarkers)
    {
        committedMarkers = Array.Empty<RemovedEntityMarkerSeed>();
        if (hostEpoch <= 0) return false;

        lock (Gate)
        {
            if (_clientHostEpoch > 0 && hostEpoch != _clientHostEpoch)
                return false;

            if (holderId >= 0 && refreshedDomainsMask != MirrorDataDomain.None &&
                ClientHolderDomains.TryGetValue((mapId, holderKind, holderId), out var existingHolder))
            {
                existingHolder.LockedDomains &= ~refreshedDomainsMask;
                foreach (var dom in existingHolder.ByDomain.Keys.ToArray())
                {
                    if ((refreshedDomainsMask & dom) != 0)
                        existingHolder.ByDomain.Remove(dom);
                }
                if (existingHolder.LockedDomains == MirrorDataDomain.None && existingHolder.ByDomain.Count == 0)
                    ClientHolderDomains.Remove((mapId, holderKind, holderId));
            }

            if (report != null)
            {
                ApplySanitizeRecordsLocked(report.Records);
                committedMarkers = report.RemovedMarkers;
            }
            return true;
        }
    }

    private static void ApplySanitizeRecordsLocked(IReadOnlyList<SanitizeDiagnosticRecord> records)
    {
        for (int i = 0; i < records.Count; i++)
        {
            var r = records[i];
            if (r.Action is SanitizeActionKind.ElementRemoved or SanitizeActionKind.ListItemPruned or
                SanitizeActionKind.DictEntryPruned or SanitizeActionKind.BodyPartPruned or SanitizeActionKind.PlanetLayerPruned)
            {
                _clientSanitizedPrunedTotal++;
            }

            if (r.MapId >= 0 && !ClientMapGenerations.ContainsKey(r.MapId))
                ClientMapGenerations[r.MapId] = 1;

            string pkgName = TryResolveClientPackageNameLocked(r.MissingIdentity);

            if ((r.HolderKind is SanitizeHolderKind.Thing or SanitizeHolderKind.Pawn) && r.HolderId > 0)
            {
                if (r.AffectedDomain == MirrorDataDomain.EntityCore && r.ResultingDisplayMode != MirrorDisplayMode.FullNative)
                {
                    int prevGen = ClientEntityModes.TryGetValue((r.MapId, r.HolderId), out var prev) ? prev.EntityGeneration : 1;
                    ClientEntityModes[(r.MapId, r.HolderId)] = (r.ResultingDisplayMode, prevGen, r.Reason, r.HolderDefName, pkgName);
                }
            }

            if (r.AffectedDomain != MirrorDataDomain.None &&
                r.AffectedDomain != MirrorDataDomain.EntityCore &&
                r.HolderId >= 0)
            {
                var key = (r.MapId, r.HolderKind, r.HolderId);
                if (!ClientHolderDomains.TryGetValue(key, out var holderRec))
                {
                    holderRec = new HolderDomainRecord();
                    ClientHolderDomains[key] = holderRec;
                }
                holderRec.LockedDomains |= r.AffectedDomain;
                if (holderRec.ByDomain.TryGetValue(r.AffectedDomain, out var cur))
                {
                    string mergedPkg = string.IsNullOrEmpty(cur.SourcePackage) ? pkgName : cur.SourcePackage;
                    holderRec.ByDomain[r.AffectedDomain] = (
                        cur.Reason != DefDegradationReason.None ? cur.Reason : r.Reason,
                        cur.PrunedCount + 1,
                        mergedPkg,
                        cur.Detail);
                }
                else
                {
                    holderRec.ByDomain[r.AffectedDomain] = (r.Reason, 1, pkgName, r.MissingIdentity);
                }
            }
        }
    }

    private static string TryResolveClientPackageNameLocked(string missingIdentity)
    {
        if (string.IsNullOrEmpty(missingIdentity)) return string.Empty;
        int colon = missingIdentity.LastIndexOf(':');
        string rawName = colon >= 0 && colon + 1 < missingIdentity.Length ? missingIdentity[(colon + 1)..] : missingIdentity;
        if (ClientDegradedDefsByAnyName.TryGetValue(rawName, out var defInfo) && !string.IsNullOrEmpty(defInfo.SourcePackageName))
            return defInfo.SourcePackageName;
        if (ClientAffectedTypes.TryGetValue(rawName, out var typeInfo))
            return typeInfo.PackageId;
        return string.Empty;
    }

    // ==================== Client Query & Lifecycle Helpers ====================

    public static DefDegradationReason ResolveClientReasonForXml(string categoryOrContainer, string identifier)
    {
        if (string.IsNullOrEmpty(identifier)) return DefDegradationReason.None;
        lock (Gate)
        {
            if (_clientWaitingForInitialCatalog)
                return DefDegradationReason.CatalogPending;

            if (categoryOrContainer == "Type")
            {
                if (ClientAffectedTypes.TryGetValue(identifier, out var tHit))
                    return tHit.Reason;
                return (_clientTruncation & CatalogTruncationFlags.AncestryTruncated) != 0
                    ? DefDegradationReason.CatalogTruncated
                    : DefDegradationReason.MissingType;
            }

            if (ClientDegradedDefs.TryGetValue((categoryOrContainer, identifier), out var exactHit))
                return exactHit.Reason;
            if (ClientDegradedDefsByAnyName.TryGetValue(identifier, out var anyHit))
                return anyHit.Reason;

            if ((_clientTruncation & (CatalogTruncationFlags.EntriesTruncated | CatalogTruncationFlags.OmittedTruncated)) != 0)
                return DefDegradationReason.CatalogTruncated;

            return _clientAsymmetricSession ? DefDegradationReason.MissingPackage : DefDegradationReason.None;
        }
    }

    public static bool TryGetClientDefDegradation(string defTypeName, string defName, out ClientDefDegradationInfo info)
    {
        info = default;
        if (string.IsNullOrEmpty(defName)) return false;
        lock (Gate)
        {
            if (!string.IsNullOrEmpty(defTypeName) && ClientDegradedDefs.TryGetValue((defTypeName, defName), out info))
                return true;
            return ClientDegradedDefsByAnyName.TryGetValue(defName, out info);
        }
    }

    public static MirrorDisplayMode GetClientEntityDisplayMode(int mapId, int thingId, string? defName = null, string defTypeName = "ThingDef")
    {
        lock (Gate)
        {
            if (thingId > 0 && ClientEntityModes.TryGetValue((mapId, thingId), out var state))
                return state.Mode;

            if (!string.IsNullOrEmpty(defName))
            {
                if (ClientDegradedDefs.TryGetValue((defTypeName, defName), out var dInfo) && dInfo.Reason != DefDegradationReason.None)
                    return MirrorDisplayMode.ReadOnlyEntity;
                if (ClientDegradedDefsByAnyName.TryGetValue(defName, out var anyInfo) && anyInfo.Reason != DefDegradationReason.None)
                    return MirrorDisplayMode.ReadOnlyEntity;
            }
            return MirrorDisplayMode.FullNative;
        }
    }

    public static void SetClientEntityDisplayMode(
        int mapId,
        int thingId,
        MirrorDisplayMode mode,
        DefDegradationReason reason,
        string defName = "",
        string sourcePackage = "",
        bool advanceGeneration = false)
    {
        if (thingId <= 0) return;
        lock (Gate)
        {
            int gen = 1;
            if (ClientEntityModes.TryGetValue((mapId, thingId), out var existing))
                gen = advanceGeneration ? existing.EntityGeneration + 1 : existing.EntityGeneration;

            if (mode == MirrorDisplayMode.FullNative)
            {
                ClientEntityModes.Remove((mapId, thingId));
            }
            else
            {
                ClientEntityModes[(mapId, thingId)] = (mode, gen, reason, defName, sourcePackage);
            }
        }
    }

    public static HolderDomainStatus EvaluateClientHolderDomain(
        int mapId,
        SanitizeHolderKind holderKind,
        int holderId,
        string? holderDefName,
        MirrorDataDomain domain,
        IReadOnlyList<string>? liveMemberDefNames = null,
        string memberDefTypeName = "RecipeDef")
    {
        lock (Gate)
        {
            if (_clientWaitingForInitialCatalog && _clientAsymmetricSession)
            {
                return new HolderDomainStatus(
                    IsReadOnly: true,
                    DefDegradationReason.CatalogPending,
                    PrunedItemCount: 0,
                    SourcePackageName: string.Empty,
                    SummaryDetail: "catalog-pending");
            }

            // 1. If the entity itself is a surrogate or version-mismatched Def, all writable domains on it are read-only.
            if ((holderKind is SanitizeHolderKind.Thing or SanitizeHolderKind.Pawn) && !string.IsNullOrEmpty(holderDefName))
            {
                if (ClientDegradedDefs.TryGetValue(("ThingDef", holderDefName), out var entityDeg) &&
                    entityDeg.Reason != DefDegradationReason.None)
                {
                    return new HolderDomainStatus(
                        IsReadOnly: true,
                        entityDeg.Reason,
                        PrunedItemCount: 0,
                        entityDeg.SourcePackageName,
                        entityDeg.Key.ToString());
                }
            }

            // 2. Check concrete per-instance pruned/degraded domain records from XML sanitization.
            if (holderId >= 0 &&
                ClientHolderDomains.TryGetValue((mapId, holderKind, holderId), out var holderRec) &&
                (holderRec.LockedDomains & domain) != 0 &&
                holderRec.ByDomain.TryGetValue(domain, out var domInfo))
            {
                return new HolderDomainStatus(
                    IsReadOnly: true,
                    domInfo.Reason,
                    domInfo.PrunedCount,
                    domInfo.SourcePackage,
                    domInfo.Detail);
            }

            // 3. Check live member DefNames (e.g. same-named RecipeDefs from a VersionMismatch package currently in BillStack!).
            if (liveMemberDefNames != null)
            {
                for (int i = 0; i < liveMemberDefNames.Count; i++)
                {
                    string mDef = liveMemberDefNames[i];
                    if (string.IsNullOrEmpty(mDef)) continue;
                    if (ClientDegradedDefs.TryGetValue((memberDefTypeName, mDef), out var memDeg) &&
                        memDeg.Reason != DefDegradationReason.None)
                    {
                        return new HolderDomainStatus(
                            IsReadOnly: true,
                            memDeg.Reason,
                            PrunedItemCount: 0,
                            memDeg.SourcePackageName,
                            memDeg.Key.ToString());
                    }
                }
            }

            // 4. Check vanilla Def extensions contributed by missing/mismatched mods.
            if (!string.IsNullOrEmpty(holderDefName) &&
                ClientDefExtensions.TryGetValue(("ThingDef", holderDefName), out var exts))
            {
                for (int i = 0; i < exts.Count; i++)
                {
                    var ext = exts[i];
                    if ((ext.AffectedDomains & domain) == 0) continue;

                    // CustomComps & InspectTabs added by missing/mismatched mods cannot be verified complete.
                    // For Bills, lock if catalog was truncated (cannot prove all missing recipes were identified).
                    bool unprovable = domain is MirrorDataDomain.CustomComps or MirrorDataDomain.InspectTabs ||
                                      (_clientTruncation & (CatalogTruncationFlags.EntriesTruncated | CatalogTruncationFlags.OmittedTruncated | CatalogTruncationFlags.ExtensionsTruncated)) != 0;
                    if (unprovable)
                    {
                        return new HolderDomainStatus(
                            IsReadOnly: true,
                            ext.Reason != DefDegradationReason.None ? ext.Reason : DefDegradationReason.UnverifiedExtension,
                            PrunedItemCount: 0,
                            ext.SourcePackageName,
                            ext.MemberDetail);
                    }
                }
            }

            return new HolderDomainStatus(false, DefDegradationReason.None, 0, string.Empty, string.Empty);
        }
    }

    public static void UpdateActiveVisualPlaceholderCount(int activeCount)
    {
        lock (Gate)
            _activeVisualPlaceholderCount = Math.Max(0, activeCount);
    }

    public static void RecordClientRejectedWrite()
    {
        lock (Gate)
            _clientRejectedWrites++;
    }

    public static void RecordClientCatalogRetry()
    {
        lock (Gate)
            _clientCatalogRetries++;
    }

    public static void RecordClientRecovery(string outcome)
    {
        lock (Gate)
        {
            _clientRecoveries++;
            _clientLastRecoveryOutcome = string.IsNullOrWhiteSpace(outcome) ? "recovered" : outcome;
        }
    }

    public static bool TryConsumeClientSummaryNoticeGate()
    {
        lock (Gate)
        {
            if (_clientEmittedSummaryNotice || !IsClientCompatibilityActive)
                return false;
            if (ClientMissingMods.Count == 0 && ClientVersionMismatchMods.Count == 0)
                return false;
            _clientEmittedSummaryNotice = true;
            return true;
        }
    }

    public static IReadOnlyList<string> GetClientVersionMismatchModNames()
    {
        lock (Gate) return ClientVersionMismatchMods.ToArray();
    }

    public static SessionCompatMetrics GetSessionMetricsSnapshot(bool isHost)
    {
        lock (Gate)
        {
            if (isHost)
            {
                int missingMods = 0;
                int versionMods = 0;
                int rejected = 0;
                int retries = 0;
                int recoveries = 0;
                string lastOutcome = "none";
                foreach (var p in HostPeers.Values)
                {
                    missingMods += p.MissingPackages.Count;
                    versionMods += p.VersionMismatchPackages.Count;
                    rejected += p.RejectedWrites;
                    retries += p.CatalogRetries;
                    recoveries += p.RecoveryAttempts;
                    if (p.LastRecoveryOutcome != "none")
                        lastOutcome = $"peer{p.PeerId}:{p.LastRecoveryOutcome}";
                }
                return new SessionCompatMetrics(
                    missingMods,
                    versionMods,
                    ReadOnlyEntityCount: 0,
                    VisualPlaceholderCount: 0,
                    SanitizedPrunedItemCount: 0,
                    RejectedWriteCount: rejected,
                    CatalogRetryCount: retries,
                    SinglePeerRecoveryCount: recoveries,
                    LastRecoveryOutcome: lastOutcome);
            }

            int roCount = 0;
            foreach (var kv in ClientEntityModes)
            {
                if (kv.Value.Mode == MirrorDisplayMode.ReadOnlyEntity)
                    roCount++;
            }
            return new SessionCompatMetrics(
                ClientMissingMods.Count,
                ClientVersionMismatchMods.Count,
                ReadOnlyEntityCount: roCount,
                VisualPlaceholderCount: _activeVisualPlaceholderCount,
                SanitizedPrunedItemCount: _clientSanitizedPrunedTotal,
                RejectedWriteCount: _clientRejectedWrites,
                CatalogRetryCount: _clientCatalogRetries,
                SinglePeerRecoveryCount: _clientRecoveries,
                LastRecoveryOutcome: _clientLastRecoveryOutcome);
        }
    }

    public static void ClearClientMap(int mapId)
    {
        if (mapId < 0) return;
        lock (Gate)
        {
            int nextGen = ClientMapGenerations.TryGetValue(mapId, out int cur) ? cur + 1 : 1;
            ClientMapGenerations[mapId] = nextGen;

            foreach (var k in ClientHolderDomains.Keys.Where(k => k.MapId == mapId).ToArray())
                ClientHolderDomains.Remove(k);
            foreach (var k in ClientEntityModes.Keys.Where(k => k.MapId == mapId).ToArray())
                ClientEntityModes.Remove(k);
        }
    }

    public static void ClearClientState()
    {
        lock (Gate)
            ClearClientStateLocked();
    }

    public static void ResetAll()
    {
        lock (Gate)
        {
            HostPeers.Clear();
            ClearClientStateLocked();
        }
    }

    private static void ClearClientStateLocked()
    {
        _clientHostEpoch = 0;
        _clientSnapshotId = Guid.Empty;
        _clientAsymmetricSession = false;
        _clientWaitingForInitialCatalog = false;
        _clientCatalogRevision = 0;
        _clientTruncation = CatalogTruncationFlags.None;
        _clientEmittedSummaryNotice = false;
        ClientMissingMods.Clear();
        ClientVersionMismatchMods.Clear();
        ClientDegradedDefs.Clear();
        ClientDegradedDefsByAnyName.Clear();
        ClientDefExtensions.Clear();
        ClientAffectedTypes.Clear();
        ClientMapGenerations.Clear();
        ClientHolderDomains.Clear();
        ClientEntityModes.Clear();
        _stagedSnapshot = null;
        _clientSanitizedPrunedTotal = 0;
        _clientRejectedWrites = 0;
        _clientCatalogRetries = 0;
        _clientRecoveries = 0;
        _clientLastRecoveryOutcome = "none";
        _activeVisualPlaceholderCount = 0;
    }

    private static string NormalizePkg(string? pkgId) =>
        (pkgId ?? string.Empty).Trim().ToLowerInvariant();
}
