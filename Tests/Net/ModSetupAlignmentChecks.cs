using System.Security.Cryptography;
using System.Text;
using RimCoop.Net;

internal static class ModSetupAlignmentChecks
{
    private static void Check(bool condition, string label)
    {
        if (!condition)
            throw new InvalidOperationException("T2-07 ModSetupAlignment check failed: " + label);
        Console.WriteLine($"PASS: [T2-07] {label}");
    }

    private static string HexHash(string seed) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)));

    private static string SampleModsConfigXml(params string[] activeMods)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.AppendLine("<ModsConfigData>");
        sb.AppendLine("  <version>1.7.5028 rev893</version>");
        sb.AppendLine("  <activeMods>");
        foreach (string pkg in activeMods)
            sb.AppendLine($"    <li>{pkg}</li>");
        sb.AppendLine("  </activeMods>");
        sb.AppendLine("  <knownExpansions>");
        sb.AppendLine("    <li>ludeon.rimworld.royalty</li>");
        sb.AppendLine("    <li>ludeon.rimworld.odyssey</li>");
        sb.AppendLine("  </knownExpansions>");
        sb.AppendLine("</ModsConfigData>");
        return sb.ToString();
    }

    public static int RunAll()
    {
        int count = 0;
        void AssertStep(bool ok, string msg) { Check(ok, msg); count++; }

        string hCore = HexHash("core-1.7");
        string hHarmony = HexHash("harmony-2.4");
        string hCoop = HexHash("rimcoop-1.7");
        string hWallLightV1 = HexHash("walllight-v1");
        string hWallLightV2 = HexHash("walllight-v2");
        string hExtraUi = HexHash("extra-local-ui");
        string hMissingBig = HexHash("missing-faction-pack");
        string defsHost = HexHash("defs-host");
        string defsClientDiff = HexHash("defs-client-diff");

        var hostMods = new[]
        {
            new ModEntry("brrainz.harmony", "Harmony", hHarmony),
            new ModEntry("ludeon.rimworld", "Core", hCore),
            new ModEntry("sanguodxj.rimcoop", "RimCoop", hCoop),
            new ModEntry("murmur.walllight", "Wall Light", hWallLightV2)
        };
        var hostManifest = new ModManifest("1.7.5028 rev893", hostMods, defsHost);

        // 1. Auto-alignable case: client has extra mod + inverted load order + locally installed inactive Wall Light
        var clientAutoMods = new[]
        {
            new ModEntry("ludeon.rimworld", "Core", hCore),
            new ModEntry("brrainz.harmony", "Harmony", hHarmony),
            new ModEntry("client.extraui", "Extra UI", hExtraUi),
            new ModEntry("sanguodxj.rimcoop", "RimCoop", hCoop)
        };
        var clientAutoManifest = new ModManifest("1.7.5028 rev893", clientAutoMods, defsClientDiff);
        var localInactive = new Dictionary<string, ModEntry>
        {
            ["murmur.walllight"] = new ModEntry("murmur.walllight", "Wall Light", hWallLightV2)
        };

        var autoPlan = ModSetupAlignmentPlanner.BuildPlan(hostManifest, clientAutoManifest, localInactive);
        AssertStep(autoPlan.CanAutoAlignExactModList && autoPlan.CompatibleModeAvailable && autoPlan.RequiresRestart,
            "Auto-alignable plan flags CanAutoAlignExactModList=true, CompatibleModeAvailable=true, RequiresRestart=true");
        AssertStep(autoPlan.ProposedActivePackageIds.SequenceEqual(
                new[] { "brrainz.harmony", "ludeon.rimworld", "sanguodxj.rimcoop", "murmur.walllight" }),
            "ProposedActivePackageIds matches exact Host load order");

        // 2. Guard against touching live player ModsConfig.xml
        bool blockedLivePath = false;
        try
        {
            ModSetupAlignmentPlanner.EnsureIsolatedConfigPath(
                @"C:\Users\TestUser\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios\Config\ModsConfig.xml");
        }
        catch (InvalidOperationException)
        {
            blockedLivePath = true;
        }
        AssertStep(blockedLivePath, "Safety guard rejects global player ModsConfig.xml path by default");

        // 3. Isolated directory preview -> cancel -> apply -> restart reverify -> rollback
        string tempDir = Path.Combine(Path.GetTempPath(), "rimcoop_t207_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string isolatedCfg = Path.Combine(tempDir, "ModsConfig.xml");
            string initialXml = SampleModsConfigXml("ludeon.rimworld", "brrainz.harmony", "client.extraui", "sanguodxj.rimcoop");
            File.WriteAllText(isolatedCfg, initialXml, new UTF8Encoding(false));
            byte[] originalBytes = File.ReadAllBytes(isolatedCfg);

            // 3a. Preview + Cancel leaves disk bytes 100% untouched
            var cancelledSession = new IsolatedModsConfigSession(isolatedCfg, autoPlan);
            var preview = cancelledSession.Preview();
            AssertStep(preview.PackagesToEnable.SequenceEqual(new[] { "murmur.walllight" }) &&
                       preview.PackagesToDisable.SequenceEqual(new[] { "client.extraui" }) &&
                       preview.ReorderedPackageCount > 0 &&
                       preview.RequiresRestart,
                "Preview accurately reports enable, disable, reorder, and restart requirement without mutating disk");
            cancelledSession.Cancel();
            AssertStep(!cancelledSession.TryApply(out _) && File.ReadAllBytes(isolatedCfg).AsSpan().SequenceEqual(originalBytes),
                "Cancelled session refuses TryApply and preserves exact original ModsConfig.xml bytes");

            // 3b. Apply on isolated config + preserve knownExpansions + verify post-restart + rollback
            var applySession = new IsolatedModsConfigSession(isolatedCfg, autoPlan);
            AssertStep(applySession.TryApply(out string applyMsg) && applySession.IsApplied && applySession.PendingRestartVerification,
                $"TryApply writes aligned load order and sets PendingRestartVerification ({applyMsg})");
            var diskOrder = IsolatedModsConfigSession.ReadActivePackageIdsFromFile(isolatedCfg);
            AssertStep(diskOrder.SequenceEqual(new[] { "brrainz.harmony", "ludeon.rimworld", "sanguodxj.rimcoop", "murmur.walllight" }),
                "Isolated ModsConfig.xml activeMods updated to exact Host sequence");
            AssertStep(File.ReadAllText(isolatedCfg).Contains("ludeon.rimworld.odyssey", StringComparison.Ordinal),
                "Isolated ModsConfig.xml preserves <version> and <knownExpansions>");

            // Simulated restart #1: Mod list matches, yet Mod Settings / DefsHash still differs -> compatible mode ONLY, PassedExactAlignment MUST be false!
            var postRestartSettingsDrift = new ModManifest("1.7.5028 rev893", hostMods, defsClientDiff);
            var settingsVerify = applySession.VerifyPostRestart(postRestartSettingsDrift);
            AssertStep(!settingsVerify.PassedExactAlignment &&
                       settingsVerify.CanEnterCompatibleModeOnly &&
                       settingsVerify.Status == RestartVerificationStatus.DefsOrModSettingsStillDiffer,
                "Post-restart verification does NOT count compatible-mode entry as exact pass when DefsHash still differs");

            // Simulated restart #2: Full alignment including DefsHash -> PassedExactAlignment == true
            var postRestartExact = new ModManifest("1.7.5028 rev893", hostMods, defsHost);
            var exactVerify = applySession.VerifyPostRestart(postRestartExact);
            AssertStep(exactVerify.PassedExactAlignment && exactVerify.Status == RestartVerificationStatus.ExactMatchVerified,
                "Post-restart verification passes when reloaded manifest matches mods, order, and DefsHash");

            // Rollback restores original byte-for-byte file and cleans up backup
            AssertStep(applySession.Rollback() &&
                       !File.Exists(applySession.BackupPath) &&
                       File.ReadAllBytes(isolatedCfg).AsSpan().SequenceEqual(originalBytes),
                "Rollback restores exact original ModsConfig.xml bytes and removes backup file");

            // 4. Missing uninstalled package & version/content mismatch explicitly block auto-apply with clear manual prompts
            var hostWithMissing = new ModManifest(
                "1.7.5028 rev893",
                hostMods.Append(new ModEntry("author.missingpack", "Missing Faction Pack", hMissingBig)).ToArray(),
                defsHost);
            var clientVersionMismatch = new ModManifest(
                "1.7.5028 rev893",
                new[]
                {
                    new ModEntry("brrainz.harmony", "Harmony", hHarmony),
                    new ModEntry("ludeon.rimworld", "Core", hCore),
                    new ModEntry("sanguodxj.rimcoop", "RimCoop", hCoop),
                    new ModEntry("murmur.walllight", "Wall Light", hWallLightV1) // v1 != host v2
                },
                defsClientDiff);

            var blockedPlan = ModSetupAlignmentPlanner.BuildPlan(hostWithMissing, clientVersionMismatch);
            AssertStep(!blockedPlan.CanAutoAlignExactModList &&
                       blockedPlan.HasManualBlockers &&
                       blockedPlan.CompatibleModeAvailable &&
                       blockedPlan.Issues.Any(i => i.Kind == ModAlignmentIssueKind.MissingPackageNotInstalled && i.Handling == ModAlignmentHandling.ManualActionRequired) &&
                       blockedPlan.Issues.Any(i => i.Kind == ModAlignmentIssueKind.PackageVersionOrContentMismatch && i.Handling == ModAlignmentHandling.ManualActionRequired),
                "Missing uninstalled package and content/version mismatch are flagged as ManualActionRequired while preserving compatible mode option");

            var blockedSession = new IsolatedModsConfigSession(isolatedCfg, blockedPlan);
            AssertStep(!blockedSession.TryApply(out string blockedReason) &&
                       blockedReason.Contains("manual", StringComparison.OrdinalIgnoreCase) &&
                       File.ReadAllBytes(isolatedCfg).AsSpan().SequenceEqual(originalBytes),
                "Blocked plan refuses TryApply with explicit manual prompt and leaves isolated ModsConfig.xml untouched");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        return count;
    }
}
