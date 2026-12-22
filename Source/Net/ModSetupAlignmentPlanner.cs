using System.Text;
using System.Xml;

namespace RimCoop.Net;

public enum ModAlignmentIssueKind : byte
{
    GameVersionMismatch = 1,
    MissingPackageNotInstalled = 2,
    MissingPackageInstalledLocally = 3,
    PackageVersionOrContentMismatch = 4,
    ExtraActiveModOnClient = 5,
    LoadOrderMismatch = 6,
    ModSettingsOrDefsHashMismatch = 7
}

public enum ModAlignmentHandling : byte
{
    AutoApplicable = 1,
    ManualActionRequired = 2
}

public sealed record ModAlignmentIssue(
    ModAlignmentIssueKind Kind,
    ModAlignmentHandling Handling,
    string PackageId,
    string DisplayName,
    int HostOrderIndex,
    int ClientOrderIndex,
    string Detail);

public sealed class ModSetupAlignmentPlan
{
    public ModManifest HostManifest { get; }
    public ModManifest ClientManifest { get; }
    public ModCompatibilityReport CompatibilityReport { get; }
    public IReadOnlyList<ModAlignmentIssue> Issues { get; }
    public IReadOnlyList<string> ProposedActivePackageIds { get; }
    public bool GameVersionCompatible { get; }
    public bool CompatibleModeAvailable { get; }
    public bool IsAlreadyExactMatch { get; }
    public bool CanAutoAlignExactModList { get; }
    public bool HasManualBlockers { get; }
    public bool RequiresRestart { get; }
    public bool RequiresModSettingsReview { get; }
    public string SummaryPrompt { get; }

    public ModSetupAlignmentPlan(
        ModManifest hostManifest,
        ModManifest clientManifest,
        ModCompatibilityReport compatibilityReport,
        IReadOnlyList<ModAlignmentIssue> issues,
        IReadOnlyList<string> proposedActivePackageIds,
        bool gameVersionCompatible,
        bool compatibleModeAvailable,
        bool isAlreadyExactMatch,
        bool canAutoAlignExactModList,
        bool hasManualBlockers,
        bool requiresRestart,
        bool requiresModSettingsReview,
        string summaryPrompt)
    {
        HostManifest = hostManifest;
        ClientManifest = clientManifest;
        CompatibilityReport = compatibilityReport;
        Issues = issues;
        ProposedActivePackageIds = proposedActivePackageIds;
        GameVersionCompatible = gameVersionCompatible;
        CompatibleModeAvailable = compatibleModeAvailable;
        IsAlreadyExactMatch = isAlreadyExactMatch;
        CanAutoAlignExactModList = canAutoAlignExactModList;
        HasManualBlockers = hasManualBlockers;
        RequiresRestart = requiresRestart;
        RequiresModSettingsReview = requiresModSettingsReview;
        SummaryPrompt = summaryPrompt;
    }
}

public sealed record ModsConfigPreviewDiff(
    string TargetConfigPath,
    IReadOnlyList<string> CurrentActivePackageIds,
    IReadOnlyList<string> ProposedActivePackageIds,
    IReadOnlyList<string> PackagesToEnable,
    IReadOnlyList<string> PackagesToDisable,
    int ReorderedPackageCount,
    bool RequiresRestart);

public enum RestartVerificationStatus : byte
{
    ExactMatchVerified = 0,
    DefsOrModSettingsStillDiffer = 1,
    ModListStillMismatched = 2,
    GameVersionMismatch = 3
}

public sealed record RestartVerificationResult(
    RestartVerificationStatus Status,
    bool PassedExactAlignment,
    bool CanEnterCompatibleModeOnly,
    ModCompatibilityReport PostRestartReport,
    string Detail);

/// <summary>
/// T2-07: Builds previewable, cancellable, and rollback-safe mod load-order & setup alignment plans
/// directly from handshake ModManifest / ModCompatibilityReport data without touching live player ModsConfig.xml.
/// Pure .NET (zero Verse dependency).
/// </summary>
public static class ModSetupAlignmentPlanner
{
    public static ModSetupAlignmentPlan BuildPlan(
        ModManifest host,
        ModManifest client,
        IReadOnlyDictionary<string, ModEntry>? localInactiveInstalledPackages = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(client);

        bool gameVersionOk = ModManifest.EvaluateCompatibility(
            host,
            client,
            out _,
            out string compatDetail,
            out var report);

        var issues = new List<ModAlignmentIssue>();
        if (!gameVersionOk)
        {
            issues.Add(new ModAlignmentIssue(
                ModAlignmentIssueKind.GameVersionMismatch,
                ModAlignmentHandling.ManualActionRequired,
                PackageId: "RimWorld",
                DisplayName: "RimWorld Core Engine",
                HostOrderIndex: -1,
                ClientOrderIndex: -1,
                Detail: compatDetail));

            return new ModSetupAlignmentPlan(
                host,
                client,
                report,
                issues.AsReadOnly(),
                client.ActiveMods.Select(static m => m.NormalizedPackageId).ToList().AsReadOnly(),
                gameVersionCompatible: false,
                compatibleModeAvailable: false,
                isAlreadyExactMatch: false,
                canAutoAlignExactModList: false,
                hasManualBlockers: true,
                requiresRestart: false,
                requiresModSettingsReview: false,
                summaryPrompt: $"Game version mismatch: host='{host.GameVersion}', client='{client.GameVersion}'. Upgrade/align game build manually.");
        }

        if (report.IsExactMatch)
        {
            return new ModSetupAlignmentPlan(
                host,
                client,
                report,
                Array.Empty<ModAlignmentIssue>(),
                host.ActiveMods.Select(static m => m.NormalizedPackageId).ToList().AsReadOnly(),
                gameVersionCompatible: true,
                compatibleModeAvailable: true,
                isAlreadyExactMatch: true,
                canAutoAlignExactModList: true,
                hasManualBlockers: false,
                requiresRestart: false,
                requiresModSettingsReview: false,
                summaryPrompt: "Exact mod list, package versions, load order, and DefDatabase hash match.");
        }

        var hostIndexByPkg = new Dictionary<string, (ModEntry Entry, int Index)>(host.ActiveMods.Count, StringComparer.Ordinal);
        for (int i = 0; i < host.ActiveMods.Count; i++)
            hostIndexByPkg[host.ActiveMods[i].NormalizedPackageId] = (host.ActiveMods[i], i);

        var clientIndexByPkg = new Dictionary<string, (ModEntry Entry, int Index)>(client.ActiveMods.Count, StringComparer.Ordinal);
        for (int i = 0; i < client.ActiveMods.Count; i++)
            clientIndexByPkg[client.ActiveMods[i].NormalizedPackageId] = (client.ActiveMods[i], i);

        var inactiveLookup = new Dictionary<string, ModEntry>(StringComparer.Ordinal);
        if (localInactiveInstalledPackages != null)
        {
            foreach (var (k, entry) in localInactiveInstalledPackages)
            {
                string norm = string.IsNullOrWhiteSpace(entry.PackageId) ? k.Trim().ToLowerInvariant() : entry.NormalizedPackageId;
                if (!string.IsNullOrEmpty(norm))
                    inactiveLookup[norm] = entry;
            }
        }

        bool hasMissingUninstalled = false;
        bool hasVersionMismatch = false;
        int autoEnableCount = 0;
        int autoDisableCount = 0;
        int reorderCount = 0;

        // 1. Evaluate every Host active mod in authoritative load order
        var proposedOrder = new List<string>(host.ActiveMods.Count);
        for (int hIdx = 0; hIdx < host.ActiveMods.Count; hIdx++)
        {
            var hm = host.ActiveMods[hIdx];
            string pkg = hm.NormalizedPackageId;

            if (clientIndexByPkg.TryGetValue(pkg, out var activeClient))
            {
                proposedOrder.Add(pkg);
                if (!string.Equals(hm.ContentHash, activeClient.Entry.ContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    hasVersionMismatch = true;
                    issues.Add(new ModAlignmentIssue(
                        ModAlignmentIssueKind.PackageVersionOrContentMismatch,
                        ModAlignmentHandling.ManualActionRequired,
                        hm.PackageId,
                        hm.Name,
                        hIdx,
                        activeClient.Index,
                        $"Content/version hash differs (host={hm.ContentHash[..8]}..., client={activeClient.Entry.ContentHash[..8]}...). Update mod manually."));
                }
            }
            else if (inactiveLookup.TryGetValue(pkg, out var localInstalled))
            {
                proposedOrder.Add(pkg);
                if (!string.Equals(hm.ContentHash, localInstalled.ContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    hasVersionMismatch = true;
                    issues.Add(new ModAlignmentIssue(
                        ModAlignmentIssueKind.PackageVersionOrContentMismatch,
                        ModAlignmentHandling.ManualActionRequired,
                        hm.PackageId,
                        hm.Name,
                        hIdx,
                        -1,
                        $"Installed locally (inactive) with mismatched version/content hash (host={hm.ContentHash[..8]}..., local={localInstalled.ContentHash[..8]}...)."));
                }
                else
                {
                    autoEnableCount++;
                    issues.Add(new ModAlignmentIssue(
                        ModAlignmentIssueKind.MissingPackageInstalledLocally,
                        ModAlignmentHandling.AutoApplicable,
                        hm.PackageId,
                        hm.Name,
                        hIdx,
                        -1,
                        "Installed locally with matching content hash; can be enabled automatically."));
                }
            }
            else
            {
                hasMissingUninstalled = true;
                issues.Add(new ModAlignmentIssue(
                    ModAlignmentIssueKind.MissingPackageNotInstalled,
                    ModAlignmentHandling.ManualActionRequired,
                    hm.PackageId,
                    hm.Name,
                    hIdx,
                    -1,
                    "Package is not installed locally; install/subscribe manually or join in degraded compatible mode."));
            }
        }

        // 2. Evaluate extra active mods on Client that Host does not have active
        for (int cIdx = 0; cIdx < client.ActiveMods.Count; cIdx++)
        {
            var cm = client.ActiveMods[cIdx];
            if (!hostIndexByPkg.ContainsKey(cm.NormalizedPackageId))
            {
                autoDisableCount++;
                issues.Add(new ModAlignmentIssue(
                    ModAlignmentIssueKind.ExtraActiveModOnClient,
                    ModAlignmentHandling.AutoApplicable,
                    cm.PackageId,
                    cm.Name,
                    -1,
                    cIdx,
                    "Extra active mod on client; will be disabled in aligned load list."));
            }
        }

        // 3. Detect relative load-order inversions among shared active packages
        var sharedHostOrder = host.ActiveMods
            .Select(static m => m.NormalizedPackageId)
            .Where(clientIndexByPkg.ContainsKey)
            .ToList();
        var sharedClientOrder = client.ActiveMods
            .Select(static m => m.NormalizedPackageId)
            .Where(hostIndexByPkg.ContainsKey)
            .ToList();
        for (int i = 0; i < sharedHostOrder.Count; i++)
        {
            if (!string.Equals(sharedHostOrder[i], sharedClientOrder[i], StringComparison.Ordinal))
            {
                string pkg = sharedHostOrder[i];
                var hm = hostIndexByPkg[pkg];
                var cm = clientIndexByPkg[pkg];
                reorderCount++;
                issues.Add(new ModAlignmentIssue(
                    ModAlignmentIssueKind.LoadOrderMismatch,
                    ModAlignmentHandling.AutoApplicable,
                    hm.Entry.PackageId,
                    hm.Entry.Name,
                    hm.Index,
                    cm.Index,
                    $"Load order index differs (host #{hm.Index + 1} vs client #{cm.Index + 1}); can be reordered automatically."));
            }
        }

        // 4. Detect DefDatabase / Mod Settings divergence
        bool settingsReviewNeeded = report.DefsHashDiffers &&
                                    !hasMissingUninstalled &&
                                    !hasVersionMismatch &&
                                    autoEnableCount == 0 &&
                                    autoDisableCount == 0 &&
                                    reorderCount == 0;
        if (report.DefsHashDiffers)
        {
            issues.Add(new ModAlignmentIssue(
                ModAlignmentIssueKind.ModSettingsOrDefsHashMismatch,
                settingsReviewNeeded ? ModAlignmentHandling.ManualActionRequired : ModAlignmentHandling.AutoApplicable,
                PackageId: "DefDatabase",
                DisplayName: "Mod Settings / XML Patch Output",
                HostOrderIndex: -1,
                ClientOrderIndex: -1,
                Detail: settingsReviewNeeded
                    ? "Mod list and package versions match, yet DefsHash differs; align XML-affecting Mod Settings and restart."
                    : "DefsHash differs alongside mod list/order changes; re-verify DefsHash after restart."));
        }

        bool canAutoAlignList = !hasMissingUninstalled && !hasVersionMismatch;
        bool hasManualBlockers = hasMissingUninstalled || hasVersionMismatch || settingsReviewNeeded;
        bool requiresRestart = autoEnableCount > 0 || autoDisableCount > 0 || reorderCount > 0 || report.DefsHashDiffers;

        var summaryParts = new List<string>();
        if (hasMissingUninstalled)
            summaryParts.Add($"manual install required ({issues.Count(i => i.Kind == ModAlignmentIssueKind.MissingPackageNotInstalled)} missing)");
        if (hasVersionMismatch)
            summaryParts.Add($"manual version update required ({issues.Count(i => i.Kind == ModAlignmentIssueKind.PackageVersionOrContentMismatch)} content diff)");
        if (autoEnableCount > 0)
            summaryParts.Add($"auto-enable={autoEnableCount}");
        if (autoDisableCount > 0)
            summaryParts.Add($"auto-disable={autoDisableCount}");
        if (reorderCount > 0)
            summaryParts.Add($"auto-reorder={reorderCount}");
        if (settingsReviewNeeded)
            summaryParts.Add("mod settings / DefsHash review required");
        if (requiresRestart)
            summaryParts.Add("restart required");
        summaryParts.Add("compatible mode preserved");

        return new ModSetupAlignmentPlan(
            host,
            client,
            report,
            issues.AsReadOnly(),
            proposedOrder.AsReadOnly(),
            gameVersionCompatible: true,
            compatibleModeAvailable: true,
            isAlreadyExactMatch: false,
            canAutoAlignExactModList: canAutoAlignList,
            hasManualBlockers: hasManualBlockers,
            requiresRestart: requiresRestart,
            requiresModSettingsReview: settingsReviewNeeded,
            summaryPrompt: string.Join("; ", summaryParts));
    }

    public static void EnsureIsolatedConfigPath(string configXmlPath, bool allowLivePlayerConfig = false)
    {
        if (string.IsNullOrWhiteSpace(configXmlPath))
            throw new ArgumentException("Config path required.", nameof(configXmlPath));
        if (allowLivePlayerConfig)
            return;

        string full = Path.GetFullPath(configXmlPath);
        string normalized = full.Replace('/', '\\');
        if (normalized.Contains(@"\Ludeon Studios\RimWorld by Ludeon Studios\Config\ModsConfig.xml", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Refusing to mutate global player ModsConfig.xml without explicit live authorization; use an isolated profile path.");
        }
    }
}

/// <summary>
/// Transactional preview / cancel / apply / restart-reverify / rollback controller for isolated ModsConfig.xml files.
/// </summary>
public sealed class IsolatedModsConfigSession
{
    public string ConfigPath { get; }
    public string BackupPath => ConfigPath + ".rimcoop-align.bak";
    public ModSetupAlignmentPlan Plan { get; }
    public bool IsCancelled { get; private set; }
    public bool IsApplied { get; private set; }
    public bool PendingRestartVerification { get; private set; }

    public IsolatedModsConfigSession(string isolatedConfigPath, ModSetupAlignmentPlan plan, bool allowLivePlayerConfig = false)
    {
        ModSetupAlignmentPlanner.EnsureIsolatedConfigPath(isolatedConfigPath, allowLivePlayerConfig);
        ArgumentNullException.ThrowIfNull(plan);
        if (!File.Exists(isolatedConfigPath))
            throw new FileNotFoundException("Target ModsConfig.xml does not exist.", isolatedConfigPath);

        ConfigPath = Path.GetFullPath(isolatedConfigPath);
        Plan = plan;
    }

    public ModsConfigPreviewDiff Preview()
    {
        var doc = LoadConfigXml(ConfigPath);
        var current = ReadActivePackageIds(doc);
        var currentSet = new HashSet<string>(current, StringComparer.OrdinalIgnoreCase);
        var targetSet = new HashSet<string>(Plan.ProposedActivePackageIds, StringComparer.OrdinalIgnoreCase);

        var toEnable = Plan.ProposedActivePackageIds.Where(p => !currentSet.Contains(p)).ToList();
        var toDisable = current.Where(p => !targetSet.Contains(p)).ToList();

        var sharedCurrent = current.Where(targetSet.Contains).Select(static s => s.ToLowerInvariant()).ToList();
        var sharedTarget = Plan.ProposedActivePackageIds.Where(currentSet.Contains).Select(static s => s.ToLowerInvariant()).ToList();
        int reordered = 0;
        int len = Math.Min(sharedCurrent.Count, sharedTarget.Count);
        for (int i = 0; i < len; i++)
        {
            if (!string.Equals(sharedCurrent[i], sharedTarget[i], StringComparison.Ordinal))
                reordered++;
        }

        bool needsRestart = toEnable.Count > 0 || toDisable.Count > 0 || reordered > 0 || Plan.RequiresRestart;
        return new ModsConfigPreviewDiff(
            ConfigPath,
            current.AsReadOnly(),
            Plan.ProposedActivePackageIds,
            toEnable.AsReadOnly(),
            toDisable.AsReadOnly(),
            reordered,
            needsRestart);
    }

    public void Cancel()
    {
        if (IsApplied)
            throw new InvalidOperationException("Alignment plan was already applied; use Rollback() to restore backup.");
        IsCancelled = true;
    }

    public bool TryApply(out string statusDetail)
    {
        if (IsCancelled)
        {
            statusDetail = "Alignment session was cancelled; config file left untouched.";
            return false;
        }
        if (!Plan.GameVersionCompatible)
        {
            statusDetail = Plan.SummaryPrompt;
            return false;
        }
        if (!Plan.CanAutoAlignExactModList)
        {
            statusDetail = "Cannot auto-apply exact mod alignment due to manual blockers: " + Plan.SummaryPrompt;
            return false;
        }

        var doc = LoadConfigXml(ConfigPath);
        var root = doc.DocumentElement ?? throw new InvalidDataException("ModsConfig.xml has no root element.");
        var activeNode = root["activeMods"];
        if (activeNode == null)
        {
            activeNode = doc.CreateElement("activeMods");
            root.AppendChild(activeNode);
        }

        File.Copy(ConfigPath, BackupPath, overwrite: true);

        activeNode.RemoveAll();
        for (int i = 0; i < Plan.ProposedActivePackageIds.Count; i++)
        {
            var li = doc.CreateElement("li");
            li.InnerText = Plan.ProposedActivePackageIds[i];
            activeNode.AppendChild(li);
        }

        string tempPath = ConfigPath + ".tmp";
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true,
            IndentChars = "  "
        };
        using (var writer = XmlWriter.Create(tempPath, settings))
        {
            doc.Save(writer);
        }
        File.Move(tempPath, ConfigPath, overwrite: true);

        IsApplied = true;
        PendingRestartVerification = Plan.RequiresRestart;
        statusDetail = PendingRestartVerification
            ? "Applied aligned load order to isolated ModsConfig.xml; restart required to reload assemblies and verify DefDatabase."
            : "Isolated ModsConfig.xml already aligned.";
        return true;
    }

    public RestartVerificationResult VerifyPostRestart(ModManifest reloadedClientManifest)
    {
        ArgumentNullException.ThrowIfNull(reloadedClientManifest);
        bool compatible = ModManifest.EvaluateCompatibility(
            Plan.HostManifest,
            reloadedClientManifest,
            out _,
            out string detail,
            out var report);

        if (!compatible)
        {
            return new RestartVerificationResult(
                RestartVerificationStatus.GameVersionMismatch,
                PassedExactAlignment: false,
                CanEnterCompatibleModeOnly: false,
                report,
                detail);
        }

        PendingRestartVerification = false;
        if (report.IsExactMatch)
        {
            return new RestartVerificationResult(
                RestartVerificationStatus.ExactMatchVerified,
                PassedExactAlignment: true,
                CanEnterCompatibleModeOnly: true,
                report,
                "Post-restart verification passed: mod list, versions, order, and DefsHash match exactly.");
        }

        if (report.MissingOnClient.Count == 0 &&
            report.ExtraOnClient.Count == 0 &&
            report.ContentMismatches.Count == 0 &&
            !report.OrderDiffers &&
            report.DefsHashDiffers)
        {
            // Explicit T2-07 rule: compatible-mode room entry does NOT count as exact alignment pass when DefsHash still differs!
            return new RestartVerificationResult(
                RestartVerificationStatus.DefsOrModSettingsStillDiffer,
                PassedExactAlignment: false,
                CanEnterCompatibleModeOnly: true,
                report,
                "Active mods and order match, yet DefsHash still differs (Mod Settings divergence); compatible mode only, exact alignment NOT passed.");
        }

        return new RestartVerificationResult(
            RestartVerificationStatus.ModListStillMismatched,
            PassedExactAlignment: false,
            CanEnterCompatibleModeOnly: true,
            report,
            $"Post-restart mod list still differs ({report.Summary}); compatible mode only, exact alignment NOT passed.");
    }

    public bool Rollback()
    {
        if (!File.Exists(BackupPath))
            return false;
        File.Copy(BackupPath, ConfigPath, overwrite: true);
        File.Delete(BackupPath);
        IsApplied = false;
        PendingRestartVerification = false;
        return true;
    }

    public static IReadOnlyList<string> ReadActivePackageIdsFromFile(string path)
    {
        var doc = LoadConfigXml(path);
        return ReadActivePackageIds(doc);
    }

    private static XmlDocument LoadConfigXml(string path)
    {
        var doc = new XmlDocument { XmlResolver = null, PreserveWhitespace = false };
        using var reader = XmlReader.Create(path, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        doc.Load(reader);
        return doc;
    }

    private static List<string> ReadActivePackageIds(XmlDocument doc)
    {
        var list = new List<string>();
        var activeNode = doc.DocumentElement?["activeMods"];
        if (activeNode == null) return list;
        foreach (XmlNode child in activeNode.ChildNodes)
        {
            if (child is XmlElement { Name: "li" } li && !string.IsNullOrWhiteSpace(li.InnerText))
                list.Add(li.InnerText.Trim().ToLowerInvariant());
        }
        return list;
    }
}
