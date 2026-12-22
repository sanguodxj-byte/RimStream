using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop.Commands;

/// <summary>
/// Unified Harmony interception & Host/Client execution for:
/// - Item 38: Global defaults (Dialog_MedicalDefaults, Dialog_RewardPrefsConfig)
/// - Item 31 &amp; 39: Biotech (Dialog_CreateXenogerm, Dialog_RechargeSettings, ITab_Pawn_Feeding / SetAutofeeder)
/// - Item 30 &amp; 40: Ideology (Dialog_ChangeDryadCaste, CompGlower color, Pawn_StyleTracker look change)
/// </summary>
public static class GlobalAndDlcDialogSync
{
    private static readonly FieldInfo? Xenogerm_AssemblerField =
        typeof(Dialog_CreateXenogerm).GetField("geneAssembler", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? Xenogerm_SelectedField =
        typeof(Dialog_CreateXenogerm).GetField("selectedGenepacks", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GeneCreation_ArcField =
        typeof(GeneCreationDialogBase).GetField("arc", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GeneCreation_NameField =
        typeof(GeneCreationDialogBase).GetField("xenotypeName", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GeneCreation_IconField =
        typeof(GeneCreationDialogBase).GetField("iconDef", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo? Recharge_GroupField =
        typeof(Dialog_RechargeSettings).GetField("controlGroup", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo? Dryad_TreeCompField =
        typeof(Dialog_ChangeDryadCaste).GetField("treeConnection", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? Dryad_SelectedModeField =
        typeof(Dialog_ChangeDryadCaste).GetField("selectedMode", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo? StyleTracker_PawnField =
        typeof(Pawn_StyleTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly MethodInfo? CompGlower_SetColorInternal =
        typeof(CompGlower).GetMethod("SetGlowColorInternal", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(ColorInt?) }, null);

    private static ulong _lastMedicalDefaultsHash;
    private static bool _patched;
    private sealed record SpectatorGlobalSnap(
        string? MedicalDefaults,
        (Faction Faction, bool Favor, bool Goodwill)[]? RewardPrefs,
        MechanitorControlGroup? RechargeGroup,
        FloatRange RechargeRange);
    private static readonly ConditionalWeakTable<Window, SpectatorGlobalSnap> SpectatorGlobalSnapshots = new();

    internal static bool HasSpectatorSnapshot(Window? window) =>
        window != null && SpectatorGlobalSnapshots.TryGetValue(window, out _);

    internal static bool TryCaptureSpectatorSnapshot(Window? window)
    {
        if (window == null) return false;
        if (window is Dialog_MedicalDefaults && Find.PlaySettings != null)
        {
            SpectatorGlobalSnapshots.Remove(window);
            SpectatorGlobalSnapshots.Add(window, new SpectatorGlobalSnap(FormatMedicalDefaults(Find.PlaySettings), null, null, default));
            return true;
        }
        if (window is Dialog_RewardPrefsConfig && Find.FactionManager != null)
        {
            var list = new List<(Faction, bool, bool)>();
            foreach (var f in Find.FactionManager.AllFactionsListForReading)
            {
                if (f != null && !f.IsPlayer)
                    list.Add((f, f.allowRoyalFavorRewards, f.allowGoodwillRewards));
            }
            SpectatorGlobalSnapshots.Remove(window);
            SpectatorGlobalSnapshots.Add(window, new SpectatorGlobalSnap(null, list.ToArray(), null, default));
            return true;
        }
        if (window is Dialog_RechargeSettings rechargeDlg &&
            Recharge_GroupField?.GetValue(rechargeDlg) is MechanitorControlGroup group)
        {
            SpectatorGlobalSnapshots.Remove(window);
            SpectatorGlobalSnapshots.Add(window, new SpectatorGlobalSnap(null, null, group, group.mechRechargeThresholds));
            return true;
        }
        return false;
    }

    internal static bool TryRestoreSpectatorSnapshot(Window? window)
    {
        if (window == null || !SpectatorGlobalSnapshots.TryGetValue(window, out var snap))
            return false;
        SpectatorGlobalSnapshots.Remove(window);
        if (snap.MedicalDefaults != null && Find.PlaySettings != null)
        {
            return ApplyMedicalDefaultsPayload(snap.MedicalDefaults);
        }
        if (snap.RewardPrefs != null)
        {
            for (int i = 0; i < snap.RewardPrefs.Length; i++)
            {
                var (f, favor, gw) = snap.RewardPrefs[i];
                f.allowRoyalFavorRewards = favor;
                f.allowGoodwillRewards = gw;
            }
            return true;
        }
        if (snap.RechargeGroup != null)
        {
            snap.RechargeGroup.mechRechargeThresholds = snap.RechargeRange;
            return true;
        }
        return false;
    }

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        // ---- Item 38 & 39: Dialog close sync (MedicalDefaults, RewardPrefsConfig, RechargeSettings) ----
        UniversalConfigDialogRelay.EnsurePatched(harmony);
        UniversalConfigDialogRelay.RegisterCloseHandler("GlobalAndDlcDialogs", HandleGlobalDlcDialogClose);

        // ---- Item 31: Biotech Gene Assembly ----
        var startAssembly = AccessTools.DeclaredMethod(typeof(Dialog_CreateXenogerm), "StartAssembly");
        if (startAssembly != null)
        {
            harmony.Patch(
                startAssembly,
                prefix: new HarmonyMethod(typeof(GlobalAndDlcDialogSync), nameof(CreateXenogerm_StartAssembly_Prefix)),
                postfix: new HarmonyMethod(typeof(GlobalAndDlcDialogSync), nameof(CreateXenogerm_StartAssembly_Postfix)));
        }

        // ---- Item 39: Biotech Baby Feeding (via UniversalActionRelay) ----
        UniversalActionRelay.Register(
            typeof(Pawn_MindState),
            nameof(Pawn_MindState.SetAutofeeder),
            new[] { typeof(Pawn), typeof(AutofeedMode) },
            RelayMode.HostAndBroadcast);

        // ---- Item 30: Ideology Dryad Caste & Styling ----
        var startDryad = AccessTools.DeclaredMethod(typeof(Dialog_ChangeDryadCaste), "StartChange");
        if (startDryad != null)
        {
            harmony.Patch(
                startDryad,
                prefix: new HarmonyMethod(typeof(GlobalAndDlcDialogSync), nameof(DryadCaste_StartChange_Prefix)),
                postfix: new HarmonyMethod(typeof(GlobalAndDlcDialogSync), nameof(DryadCaste_StartChange_Postfix)));
        }

        var setupLook = AccessTools.Method(
            typeof(Pawn_StyleTracker),
            nameof(Pawn_StyleTracker.SetupNextLookChangeData),
            new[] { typeof(HairDef), typeof(BeardDef), typeof(TattooDef), typeof(TattooDef), typeof(Color?) });
        if (setupLook != null)
        {
            harmony.Patch(
                setupLook,
                prefix: new HarmonyMethod(typeof(GlobalAndDlcDialogSync), nameof(StyleTracker_SetupNextLook_Prefix)),
                postfix: new HarmonyMethod(typeof(GlobalAndDlcDialogSync), nameof(StyleTracker_SetupNextLook_Postfix)));
        }

        if (CompGlower_SetColorInternal != null)
        {
            UniversalActionRelay.Register(
                CompGlower_SetColorInternal,
                RelayMode.HostAndBroadcast,
                afterHostExecute: static (target, _) =>
                {
                    if (!MirrorSyncRuntime.IsApplyingRemote &&
                        target is CompGlower glower &&
                        glower.parent is { Spawned: true, Map: not null } parent)
                    {
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(parent, parent.Map);
                    }
                });
        }
    }

    internal static bool TryApplyAction(in ColonyStateActionPayload act, bool isHost)
    {
        switch (act.Kind)
        {
            case ColonyStateActionKind.MedicalDefaultsSync:
                return ApplyMedicalDefaults(act);

            case ColonyStateActionKind.RewardPrefsSync:
                return ApplyRewardPrefs(act);

            case ColonyStateActionKind.GeneAssemblyStart:
                return isHost && ApplyGeneAssemblyOnHost(act);

            case ColonyStateActionKind.MechRechargeThresholds:
                return ApplyMechRechargeThresholds(act);

            case ColonyStateActionKind.DryadCasteChange:
                return ApplyDryadCasteChange(act);

            case ColonyStateActionKind.StylingLookChange:
                return ApplyStylingLookChange(act, isHost);

            default:
                return false;
        }
    }

    // ==================== Dialog Close Hooks (Items 38 & 39) ====================

    internal static void ResetSessionTracking()
    {
        _lastMedicalDefaultsHash = 0;
    }

    private static string FormatMedicalDefaults(PlaySettings ps) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}|{8}|{9}|{10}",
            (int)ps.defaultCareForColonist,
            (int)ps.defaultCareForPrisoner,
            (int)ps.defaultCareForSlave,
            (int)ps.defaultCareForGhouls,
            (int)ps.defaultCareForTamedAnimal,
            (int)ps.defaultCareForFriendlyFaction,
            (int)ps.defaultCareForNeutralFaction,
            (int)ps.defaultCareForHostileFaction,
            (int)ps.defaultCareForNoFaction,
            (int)ps.defaultCareForWildlife,
            (int)ps.defaultCareForEntities);

    private static bool HandleGlobalDlcDialogClose(Window window, bool isClient)
    {
        if (window is Dialog_MedicalDefaults && Find.PlaySettings != null)
        {
            if (isClient && Sync.CoopPresenceManager.IsLocalSpectator)
            {
                TryRestoreSpectatorSnapshot(window);
                return true;
            }
            string data = FormatMedicalDefaults(Find.PlaySettings);
            ulong hash = SyncPerfTuning.ComputeFnv1a64(data);
            if (_lastMedicalDefaultsHash != hash)
            {
                _lastMedicalDefaultsHash = hash;
                ColonyStateSync.EmitStateAction(isClient, -1, ColonyStateActionKind.MedicalDefaultsSync, 0, 0, string.Empty, data);
            }
            return true;
        }

        if (window is Dialog_RewardPrefsConfig && Find.FactionManager != null)
        {
            if (isClient && Sync.CoopPresenceManager.IsLocalSpectator)
            {
                TryRestoreSpectatorSnapshot(window);
                return true;
            }
            var sb = new StringBuilder();
            foreach (var f in Find.FactionManager.AllFactionsListForReading)
            {
                if (f == null || f.IsPlayer) continue;
                if (sb.Length > 0) sb.Append(';');
                sb.Append(f.loadID).Append(':')
                  .Append(f.allowRoyalFavorRewards ? '1' : '0').Append(':')
                  .Append(f.allowGoodwillRewards ? '1' : '0');
            }
            ColonyStateSync.EmitStateAction(isClient, -1, ColonyStateActionKind.RewardPrefsSync, 0, 0, string.Empty, sb.ToString());
            return true;
        }

        if (window is Dialog_RechargeSettings rechargeDlg &&
            Recharge_GroupField?.GetValue(rechargeDlg) is MechanitorControlGroup group &&
            group.Tracker?.Pawn is Pawn mechPawn)
        {
            if (isClient && Sync.CoopPresenceManager.IsLocalSpectator)
            {
                TryRestoreSpectatorSnapshot(window);
                return true;
            }
            string rangeStr = string.Format(
                CultureInfo.InvariantCulture,
                "{0:R}|{1:R}",
                group.mechRechargeThresholds.min,
                group.mechRechargeThresholds.max);
            ColonyStateSync.EmitStateAction(
                isClient,
                mechPawn.MapHeld?.uniqueID ?? -1,
                ColonyStateActionKind.MechRechargeThresholds,
                mechPawn.thingIDNumber,
                group.Index,
                string.Empty,
                rangeStr);
            return true;
        }

        return false;
    }

    // ==================== Item 31: Biotech Gene Assembly ====================

    private static bool CreateXenogerm_StartAssembly_Prefix(Dialog_CreateXenogerm __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (Sync.CoopPresenceManager.IsLocalSpectator)
        {
            __instance.Close(doCloseSound: false);
            return false;
        }
        var assembler = Xenogerm_AssemblerField?.GetValue(__instance) as Building_GeneAssembler;
        var selected = Xenogerm_SelectedField?.GetValue(__instance) as List<Genepack>;
        if (assembler?.Map == null || selected == null) return false;

        int arc = GeneCreation_ArcField?.GetValue(__instance) is int a ? a : 0;
        string name = (GeneCreation_NameField?.GetValue(__instance) as string)?.Trim() ?? string.Empty;
        var iconDef = GeneCreation_IconField?.GetValue(__instance) as XenotypeIconDef;

        var sb = new StringBuilder();
        sb.Append(name.Replace('|', ' ')).Append('|');
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i] == null) continue;
            if (i > 0) sb.Append(',');
            sb.Append(selected[i].thingIDNumber);
        }

        if (Sync.CoopPresenceManager.IsLocalSpectator)
            return false;

        bool sent = ColonyStateSync.SendClientStateAction(
            assembler.Map.uniqueID,
            ColonyStateActionKind.GeneAssemblyStart,
            assembler.thingIDNumber,
            arc,
            iconDef?.defName ?? string.Empty,
            sb.ToString());
        if (sent)
            __instance.Close(doCloseSound: false);
        else
            NotifyClientSendFailed();
        return false;
    }

    private static void NotifyClientSendFailed()
    {
        if (Sync.CoopPresenceManager.IsLocalSpectator || LanguageDatabase.activeLanguage == null)
            return;
        MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
            Messages.Message("RimCoop_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false));
    }

    private static void CreateXenogerm_StartAssembly_Postfix(Dialog_CreateXenogerm __instance)
    {
        if (!ColonyStateSync.CanBroadcastFromHost) return;
        var assembler = Xenogerm_AssemblerField?.GetValue(__instance) as Building_GeneAssembler;
        if (assembler?.Map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(assembler, assembler.Map);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    // ==================== Item 30: Ideology Dryad Caste & Styling ====================

    private static bool DryadCaste_StartChange_Prefix(Dialog_ChangeDryadCaste __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (Sync.CoopPresenceManager.IsLocalSpectator)
            return false;
        var treeComp = Dryad_TreeCompField?.GetValue(__instance) as CompTreeConnection;
        var mode = Dryad_SelectedModeField?.GetValue(__instance) as GauranlenTreeModeDef;
        if (treeComp?.parent?.Map == null || mode == null) return false;

        bool sent = ColonyStateSync.SendClientStateAction(
            treeComp.parent.Map.uniqueID,
            ColonyStateActionKind.DryadCasteChange,
            treeComp.parent.thingIDNumber,
            0,
            mode.defName,
            string.Empty);
        if (sent)
            __instance.Close(doCloseSound: false);
        else
            NotifyClientSendFailed();
        return false;
    }

    private static void DryadCaste_StartChange_Postfix(Dialog_ChangeDryadCaste __instance)
    {
        if (!ColonyStateSync.CanBroadcastFromHost) return;
        var treeComp = Dryad_TreeCompField?.GetValue(__instance) as CompTreeConnection;
        var mode = Dryad_SelectedModeField?.GetValue(__instance) as GauranlenTreeModeDef;
        if (treeComp?.parent?.Map == null || mode == null) return;

        ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
            RimCoopSession.HostEpoch,
            treeComp.parent.Map.uniqueID,
            0,
            ColonyStateActionKind.DryadCasteChange,
            treeComp.parent.thingIDNumber,
            0,
            mode.defName,
            string.Empty));
    }

    private static bool StyleTracker_SetupNextLook_Prefix(
        Pawn_StyleTracker __instance, HairDef? __0, BeardDef? __1, TattooDef? __2, TattooDef? __3, Color? __4)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (StyleTracker_PawnField?.GetValue(__instance) is not Pawn pawn) return false;

        string payload = EncodeLookChange(__0, __1, __2, __3, __4);
        ColonyStateSync.SendClientStateAction(
            pawn.MapHeld?.uniqueID ?? -1,
            ColonyStateActionKind.StylingLookChange,
            pawn.thingIDNumber,
            0,
            string.Empty,
            payload);
        return false;
    }

    private static void StyleTracker_SetupNextLook_Postfix(
        Pawn_StyleTracker __instance, HairDef? __0, BeardDef? __1, TattooDef? __2, TattooDef? __3, Color? __4)
    {
        if (!ColonyStateSync.CanBroadcastFromHost) return;
        if (StyleTracker_PawnField?.GetValue(__instance) is not Pawn pawn) return;

        string payload = EncodeLookChange(__0, __1, __2, __3, __4);
        ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
            RimCoopSession.HostEpoch,
            pawn.MapHeld?.uniqueID ?? -1,
            0,
            ColonyStateActionKind.StylingLookChange,
            pawn.thingIDNumber,
            0,
            string.Empty,
            payload));
    }

    // ==================== Apply Handlers ====================

    private static bool ApplyMedicalDefaults(in ColonyStateActionPayload act) =>
        ApplyMedicalDefaultsPayload(act.XmlPayload);

    private static bool ApplyMedicalDefaultsPayload(string? payload)
    {
        var ps = Find.PlaySettings;
        if (ps == null || string.IsNullOrEmpty(payload)) return false;
        var p = payload.Split('|');
        if (p.Length < 11) return false;
        if (!int.TryParse(p[0], out int v0) || !int.TryParse(p[1], out int v1) || !int.TryParse(p[2], out int v2) ||
            !int.TryParse(p[3], out int v3) || !int.TryParse(p[4], out int v4) || !int.TryParse(p[5], out int v5) ||
            !int.TryParse(p[6], out int v6) || !int.TryParse(p[7], out int v7) || !int.TryParse(p[8], out int v8) ||
            !int.TryParse(p[9], out int v9) || !int.TryParse(p[10], out int v10))
            return false;

        ps.defaultCareForColonist = (MedicalCareCategory)v0;
        ps.defaultCareForPrisoner = (MedicalCareCategory)v1;
        ps.defaultCareForSlave = (MedicalCareCategory)v2;
        ps.defaultCareForGhouls = (MedicalCareCategory)v3;
        ps.defaultCareForTamedAnimal = (MedicalCareCategory)v4;
        ps.defaultCareForFriendlyFaction = (MedicalCareCategory)v5;
        ps.defaultCareForNeutralFaction = (MedicalCareCategory)v6;
        ps.defaultCareForHostileFaction = (MedicalCareCategory)v7;
        ps.defaultCareForNoFaction = (MedicalCareCategory)v8;
        ps.defaultCareForWildlife = (MedicalCareCategory)v9;
        ps.defaultCareForEntities = (MedicalCareCategory)v10;
        _lastMedicalDefaultsHash = SyncPerfTuning.ComputeFnv1a64(FormatMedicalDefaults(ps));
        return true;
    }

    private static bool ApplyRewardPrefs(in ColonyStateActionPayload act)
    {
        var fm = Find.FactionManager;
        if (fm == null || string.IsNullOrEmpty(act.XmlPayload)) return false;
        var entries = act.XmlPayload.Split(';');
        for (int i = 0; i < entries.Length; i++)
        {
            var kv = entries[i].Split(':');
            if (kv.Length != 3 || !int.TryParse(kv[0], out int loadId)) continue;
            var faction = fm.AllFactionsListForReading.Find(f => f != null && f.loadID == loadId);
            if (faction == null) continue;
            faction.allowRoyalFavorRewards = kv[1] == "1";
            faction.allowGoodwillRewards = kv[2] == "1";
        }
        return true;
    }

    private static bool ApplyGeneAssemblyOnHost(in ColonyStateActionPayload act)
    {
        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null || ColonyStateSync.FindThingOnMap(map, act.TargetId) is not Building_GeneAssembler assembler)
            return false;

        int sep = act.XmlPayload.IndexOf('|');
        string xenotypeName = sep >= 0 ? act.XmlPayload.Substring(0, sep) : string.Empty;
        string idsPart = sep >= 0 ? act.XmlPayload.Substring(sep + 1) : string.Empty;

        var wantedIds = new HashSet<int>();
        if (!string.IsNullOrEmpty(idsPart))
        {
            foreach (var tok in idsPart.Split(','))
            {
                if (int.TryParse(tok, out int id)) wantedIds.Add(id);
            }
        }

        var available = assembler.GetGenepacks(includePowered: true, includeUnpowered: true);
        var selected = new List<Genepack>();
        if (available != null)
        {
            foreach (var gp in available)
            {
                if (gp != null && wantedIds.Contains(gp.thingIDNumber))
                    selected.Add(gp);
            }
        }
        if (selected.Count == 0) return false;

        var iconDef = string.IsNullOrEmpty(act.DefName)
            ? XenotypeIconDefOf.Basic
            : DefDatabase<XenotypeIconDef>.GetNamedSilentFail(act.DefName) ?? XenotypeIconDefOf.Basic;

        assembler.Start(selected, act.IntParam, xenotypeName, iconDef);
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(assembler, map);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        return true;
    }

    private static bool ApplyMechRechargeThresholds(in ColonyStateActionPayload act)
    {
        var pawn = ColonyStateSync.FindPawn(act.MapId, act.TargetId);
        var groups = pawn?.mechanitor?.controlGroups;
        if (groups == null || string.IsNullOrEmpty(act.XmlPayload)) return false;

        var parts = act.XmlPayload.Split('|');
        if (parts.Length != 2 ||
            !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float min) ||
            !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float max))
            return false;

        for (int i = 0; i < groups.Count; i++)
        {
            if (groups[i].Index == act.IntParam)
            {
                groups[i].mechRechargeThresholds = new FloatRange(Mathf.Clamp01(min), Mathf.Clamp01(max));
                return true;
            }
        }
        return false;
    }

    private static bool ApplyDryadCasteChange(in ColonyStateActionPayload act)
    {
        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null) return false;
        var comp = ColonyStateSync.FindThingOnMap(map, act.TargetId)?.TryGetComp<CompTreeConnection>();
        var mode = DefDatabase<GauranlenTreeModeDef>.GetNamedSilentFail(act.DefName);
        if (comp == null || mode == null) return false;
        comp.desiredMode = mode;
        return true;
    }

    internal static bool ApplyStylingLookChange(in ColonyStateActionPayload act, bool isHost)
    {
        var pawn = ColonyStateSync.FindPawn(act.MapId, act.TargetId);
        if (pawn?.style == null || pawn.Dead || pawn.Downed || !pawn.Spawned || pawn.Drafted || pawn.Map == null || string.IsNullOrEmpty(act.XmlPayload))
            return false;
        var p = act.XmlPayload.Split('|');
        if (p.Length < 5) return false;

        var hair = string.IsNullOrEmpty(p[0]) ? null : DefDatabase<HairDef>.GetNamedSilentFail(p[0]);
        var beard = string.IsNullOrEmpty(p[1]) ? null : DefDatabase<BeardDef>.GetNamedSilentFail(p[1]);
        var faceTattoo = string.IsNullOrEmpty(p[2]) ? null : DefDatabase<TattooDef>.GetNamedSilentFail(p[2]);
        var bodyTattoo = string.IsNullOrEmpty(p[3]) ? null : DefDatabase<TattooDef>.GetNamedSilentFail(p[3]);
        Color? hairColor = null;
        if (!string.IsNullOrEmpty(p[4]))
        {
            var rgba = p[4].Split(',');
            if (rgba.Length == 4 &&
                float.TryParse(rgba[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r) &&
                float.TryParse(rgba[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float g) &&
                float.TryParse(rgba[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float b) &&
                float.TryParse(rgba[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float a))
            {
                hairColor = new Color(r, g, b, a);
            }
        }

        pawn.style.SetupNextLookChangeData(hair, beard, faceTattoo, bodyTattoo, hairColor);
        if (isHost && pawn.Map != null)
        {
            var station = GenClosest.ClosestThingReachable(
                pawn.Position, pawn.Map, ThingRequest.ForDef(ThingDefOf.StylingStation),
                PathEndMode.InteractionCell, TraverseParms.For(pawn));
            if (station != null)
                pawn.jobs?.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.UseStylingStation, station), JobTag.Misc);
        }
        return true;
    }

    // ==================== Helpers ====================

    private static string EncodeLookChange(HairDef? hair, BeardDef? beard, TattooDef? faceTattoo, TattooDef? bodyTattoo, Color? hairColor)
    {
        string colorStr = hairColor.HasValue
            ? string.Format(CultureInfo.InvariantCulture, "{0:R},{1:R},{2:R},{3:R}", hairColor.Value.r, hairColor.Value.g, hairColor.Value.b, hairColor.Value.a)
            : string.Empty;
        return $"{hair?.defName ?? string.Empty}|{beard?.defName ?? string.Empty}|{faceTattoo?.defName ?? string.Empty}|{bodyTattoo?.defName ?? string.Empty}|{colorStr}";
    }
}
