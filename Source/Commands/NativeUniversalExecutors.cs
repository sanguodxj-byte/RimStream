using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Host-side native RimWorld 1.7 executors for M4 Phase-2 universal intent funnels:
/// FloatMenuInvoke (33), GizmoInvoke (34), and DesignatorInvoke (35).
/// Zero per-item or per-mod whitelists: resolves live host Things/Gizmos/Designators generically.
/// </summary>
public static class NativeUniversalExecutors
{
    private static readonly Func<object, object> CloneDesignator =
        AccessTools.MethodDelegate<Func<object, object>>(AccessTools.Method(typeof(object), "MemberwiseClone"));
    private static readonly System.Reflection.FieldInfo? DraftControllerDraftedIntField =
        typeof(Pawn_DraftController).GetField("draftedInt", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    public static void InstallInto(UniversalIntentRouter router)
    {
        ArgumentNullException.ThrowIfNull(router);
        router.FloatMenuExecutor = ExecuteFloatMenu;
        router.GizmoExecutor = ExecuteGizmo;
        router.DesignatorExecutor = ExecuteDesignator;
    }

    internal static UnityEngine.Vector3 ResolveFloatMenuProbePosition(
        Map map,
        IntVec3 fallbackCell,
        int targetThingId,
        float clickX,
        float clickZ)
    {
        if (targetThingId >= 0)
        {
            var t = FindThingOnMap(map, targetThingId);
            if (t != null && t.Spawned && t.Map == map)
            {
                var pos = t.DrawPos;
                return new UnityEngine.Vector3(
                    UnityEngine.Mathf.Clamp(pos.x, 0.01f, map.Size.x - 0.01f),
                    0f,
                    UnityEngine.Mathf.Clamp(pos.z, 0.01f, map.Size.z - 0.01f));
            }
        }
        if (float.IsFinite(clickX) && float.IsFinite(clickZ))
        {
            return new UnityEngine.Vector3(
                UnityEngine.Mathf.Clamp(clickX, 0.01f, map.Size.x - 0.01f),
                0f,
                UnityEngine.Mathf.Clamp(clickZ, 0.01f, map.Size.z - 0.01f));
        }
        return fallbackCell.ToVector3Shifted();
    }

    internal static string LastHostFloatMenuDiagnostic { get; private set; } = string.Empty;

    internal static void ResetFloatMenuDiagnosticForTest() => LastHostFloatMenuDiagnostic = string.Empty;

    internal static FloatMenuOption? ResolveFloatMenuOptionWithFallback(
        Map map,
        List<Pawn> pawns,
        IntVec3 cell,
        int targetThingId,
        float clickX,
        float clickZ,
        string optionLabel,
        long optionKey,
        long languageKey,
        int optionIndex)
    {
        var diagTarget = targetThingId >= 0 ? FindThingOnMap(map, targetThingId) : null;
        LastHostFloatMenuDiagnostic = UniversalIntentPatches.DescribeFloatMenuDiagnosticContext(pawns, diagTarget);

        var primaryPos = ResolveFloatMenuProbePosition(map, cell, targetThingId, clickX, clickZ);
        var options = FloatMenuMakerMap.GetOptions(pawns, primaryPos, out _);
        var matched = options is { Count: > 0 }
            ? IntentIdentity.MatchOption(options, optionLabel, optionKey, languageKey, optionIndex)
            : null;
        if (matched != null)
            return matched;

        if (targetThingId >= 0)
        {
            var fallbackPos = ResolveFloatMenuProbePosition(map, cell, -1, clickX, clickZ);
            if (fallbackPos != primaryPos)
            {
                var fallbackOptions = FloatMenuMakerMap.GetOptions(pawns, fallbackPos, out _);
                matched = fallbackOptions is { Count: > 0 }
                    ? IntentIdentity.MatchOption(fallbackOptions, optionLabel, optionKey, languageKey, optionIndex)
                    : null;
                if (matched != null)
                    return matched;
            }

            // Items stored on multi-cell AdaptiveStorage shelves may visually offset DrawPos into an adjacent cell
            // while clickPos was on another cell of the shelf; probe the item's logical Position center as well.
            if (diagTarget is { Spawned: true } && diagTarget.Map == map)
            {
                var thingCellCenter = diagTarget.Position.ToVector3Shifted();
                if (thingCellCenter != primaryPos && thingCellCenter != fallbackPos)
                {
                    var cellOptions = FloatMenuMakerMap.GetOptions(pawns, thingCellCenter, out _);
                    matched = cellOptions is { Count: > 0 }
                        ? IntentIdentity.MatchOption(cellOptions, optionLabel, optionKey, languageKey, optionIndex)
                        : null;
                    if (matched != null)
                        return matched;
                }
            }
        }

        // Support mods (such as Achtung! with unified drafted/undrafted menus) that expose undrafted options
        // while drafted (or vice versa) and automatically flip Drafted right before executing the option.
        return TryResolveFloatMenuWithAlternateDraftState(
            map, pawns, primaryPos, cell, targetThingId, clickX, clickZ, diagTarget,
            optionLabel, optionKey, languageKey, optionIndex);
    }

    private static FloatMenuOption? TryResolveFloatMenuWithAlternateDraftState(
        Map map,
        List<Pawn> pawns,
        UnityEngine.Vector3 primaryPos,
        IntVec3 cell,
        int targetThingId,
        float clickX,
        float clickZ,
        Thing? diagTarget,
        string optionLabel,
        long optionKey,
        long languageKey,
        int optionIndex)
    {
        if (DraftControllerDraftedIntField == null || pawns.Count == 0)
            return null;

        List<(Pawn_DraftController Drafter, bool OriginalDrafted)>? toggled = null;
        for (int i = 0; i < pawns.Count; i++)
        {
            var p = pawns[i];
            if (p?.drafter == null || !p.IsColonistPlayerControlled)
                continue;
            bool cur = p.drafter.Drafted;
            (toggled ??= new List<(Pawn_DraftController, bool)>(pawns.Count)).Add((p.drafter, cur));
        }
        if (toggled == null || toggled.Count == 0)
            return null;

        FloatMenuOption? matched = null;
        try
        {
            for (int i = 0; i < toggled.Count; i++)
                DraftControllerDraftedIntField.SetValue(toggled[i].Drafter, !toggled[i].OriginalDrafted);

            var altOpts = FloatMenuMakerMap.GetOptions(pawns, primaryPos, out _);
            matched = altOpts is { Count: > 0 }
                ? IntentIdentity.MatchOption(altOpts, optionLabel, optionKey, languageKey, optionIndex)
                : null;
            if (matched == null && targetThingId >= 0)
            {
                var fallbackPos = ResolveFloatMenuProbePosition(map, cell, -1, clickX, clickZ);
                if (fallbackPos != primaryPos)
                {
                    var altFallback = FloatMenuMakerMap.GetOptions(pawns, fallbackPos, out _);
                    matched = altFallback is { Count: > 0 }
                        ? IntentIdentity.MatchOption(altFallback, optionLabel, optionKey, languageKey, optionIndex)
                        : null;
                }
                if (matched == null && diagTarget is { Spawned: true } && diagTarget.Map == map)
                {
                    var thingCellCenter = diagTarget.Position.ToVector3Shifted();
                    if (thingCellCenter != primaryPos && thingCellCenter != fallbackPos)
                    {
                        var altCell = FloatMenuMakerMap.GetOptions(pawns, thingCellCenter, out _);
                        matched = altCell is { Count: > 0 }
                            ? IntentIdentity.MatchOption(altCell, optionLabel, optionKey, languageKey, optionIndex)
                            : null;
                    }
                }
            }
        }
        finally
        {
            // Always restore raw field first so Drafted property setter below runs clean side-effects only when matched.
            for (int i = 0; i < toggled.Count; i++)
                DraftControllerDraftedIntField.SetValue(toggled[i].Drafter, toggled[i].OriginalDrafted);
        }

        if (matched == null || matched.Disabled || matched.action == null)
            return null;

        var innerAction = matched.action;
        var transitions = toggled.ToArray();
        matched.action = () =>
        {
            for (int i = 0; i < transitions.Length; i++)
                transitions[i].Drafter.Drafted = !transitions[i].OriginalDrafted;
            innerAction();
        };
        return matched;
    }

    public static void ExecuteFloatMenu(int peerId, FloatMenuInvokePayload p)
    {
        if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing) return;
        if (p.MapId < 0)
        {
            ExecuteWorldFloatMenu(peerId, p);
            return;
        }
        var map = FindMap(p.MapId);
        if (map == null) return;

        var cell = new IntVec3(p.ClickCellX, 0, p.ClickCellZ);
        if (!cell.InBounds(map)) return;
        if (!MirrorInteractionGuard.CanPeerTargetOnHost(peerId, map.uniqueID, cell.x, cell.z, p.TargetThingId))
            return;

        var pawns = new List<Pawn>(p.SelectedPawnIds.Length);
        for (int i = 0; i < p.SelectedPawnIds.Length; i++)
        {
            if (FindThingOnMap(map, p.SelectedPawnIds[i]) is Pawn pawn && pawn.Spawned)
            {
                if (!MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, pawn))
                {
                    MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                    continue;
                }
                pawns.Add(pawn);
            }
        }
        if (p.SelectedPawnIds.Length > 0 && pawns.Count == 0) return;
        if (pawns.Count != p.SelectedPawnIds.Length && !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId)) return;

        try
        {
            using var possessionScope = PeerPossessionRegistry.Shared.EnterHostPeerContext(peerId, unmaskGizmoQuery: false);
            using var context = RemoteActionContext.Enter(map, pawns, mouseButton: 1);
            if (context == null) return;
            var matched = ResolveFloatMenuOptionWithFallback(
                map, pawns, cell, p.TargetThingId, p.ClickX, p.ClickZ,
                p.OptionLabel, p.OptionKey, p.LanguageKey, p.OptionIndex);
            if (matched != null && !matched.Disabled && matched.action != null)
            {
                var prevJobIds = new int[pawns.Count];
                for (int i = 0; i < pawns.Count; i++)
                    prevJobIds[i] = pawns[i].CurJob?.loadID ?? -1;

                using var remoteTradeScope = ColonyStateSync.EnterRemoteTradeOrderScope(peerId);
                using var queueOrderScope = MirrorCommandPatches.EnterHostQueueOrderScope(p.QueueOrder);
                var captureScope = RemotePromptBridge.EnterHostCapture(peerId, p.HostEpoch, map.uniqueID, p.SelectedPawnIds, sourceFloatMenu: p);
                try
                {
                    matched.action();
                }
                finally
                {
                    RemotePromptBridge.FinishCaptureScope(captureScope);
                }

                if (peerId > 0)
                {
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        var curJob = pawns[i].CurJob;
                        if (curJob != null && curJob.loadID >= 0 && curJob.loadID != prevJobIds[i])
                            ColonyStateSync.TrackRemoteOrderedTradeJob(pawns[i], curJob.loadID, peerId, curJob.def?.defName);
                    }
                }

                if (!RemotePromptBridge.LastCaptureIntercepted)
                {
                    var thingsAtCell = map.thingGrid?.ThingsListAtFast(cell);
                    if (thingsAtCell != null)
                    {
                        for (int i = 0; i < thingsAtCell.Count; i++)
                        {
                            var t = thingsAtCell[i];
                            if (t != null && t.Spawned && t.Map != null && t is not Pawn)
                                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(t, t.Map);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Commands] FloatMenuInvoke from peer {peerId} failed: {ex.Message}");
        }
    }

    internal static FloatMenuOption? ResolveWorldFloatMenuOption(
        int peerId,
        RimWorld.Planet.Caravan caravan,
        RimWorld.Planet.PlanetTile tile,
        RimWorld.Planet.WorldObject? targetWo,
        string optionLabel,
        long optionKey,
        long languageKey,
        int optionIndex)
    {
        FloatMenuOption? matched = null;
        if (tile.Valid && Find.WorldObjects?.AllWorldObjects != null)
        {
            var rawTileOpts = RimWorld.Planet.FloatMenuMakerWorld.ChoicesAtFor(tile, caravan);
            if (rawTileOpts is { Count: > 0 })
            {
                List<FloatMenuOption> filteredTileOpts = rawTileOpts;
                if (peerId > 0 && MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId))
                {
                    filteredTileOpts = new List<FloatMenuOption>(rawTileOpts.Count);
                    for (int i = 0; i < rawTileOpts.Count; i++)
                    {
                        var opt = rawTileOpts[i];
                        if (opt == null) continue;
                        if (opt.revalidateWorldClickTarget != null &&
                            !MirrorInteractionGuard.CanPeerMutateWorldObjectOnHost(peerId, opt.revalidateWorldClickTarget))
                        {
                            continue;
                        }
                        filteredTileOpts.Add(opt);
                    }
                }
                if (filteredTileOpts.Count > 0)
                    matched = IntentIdentity.MatchOption(filteredTileOpts, optionLabel, optionKey, languageKey, optionIndex);
            }
        }

        if (matched == null && targetWo is { Destroyed: false, Spawned: true })
        {
            var directOpts = targetWo.GetFloatMenuOptions(caravan)?.Where(static o => o != null).ToList();
            if (directOpts is { Count: > 0 })
                matched = IntentIdentity.MatchOption(directOpts, optionLabel, optionKey, languageKey, optionIndex);
        }

        return matched;
    }

    private static void ExecuteWorldFloatMenu(int peerId, FloatMenuInvokePayload p)
    {
        if (p.SelectedPawnIds == null || p.SelectedPawnIds.Length == 0)
            return;

        int caravanId = p.SelectedPawnIds[0];
        if (EntityLookup.FindUniqueWorldObject(caravanId) is not RimWorld.Planet.Caravan caravan ||
            caravan.Destroyed || !caravan.Spawned || !caravan.IsPlayerControlled)
        {
            return;
        }
        if (!MirrorInteractionGuard.CanPeerMutateWorldObjectOnHost(peerId, caravan))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
            return;
        }

        RimWorld.Planet.WorldObject? targetWo = p.TargetThingId >= 0
            ? EntityLookup.FindUniqueWorldObject(p.TargetThingId)
            : null;
        if (targetWo != null && !MirrorInteractionGuard.CanPeerMutateWorldObjectOnHost(peerId, targetWo))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
            return;
        }

        var tile = p.ClickCellX >= 0
            ? new RimWorld.Planet.PlanetTile(p.ClickCellX, Math.Max(0, p.ClickCellZ))
            : (targetWo != null && targetWo.Tile.Valid ? targetWo.Tile : RimWorld.Planet.PlanetTile.Invalid);

        var selector = Find.WorldSelector;
        List<RimWorld.Planet.WorldObject>? prevSelected = selector?.SelectedObjects != null
            ? new List<RimWorld.Planet.WorldObject>(selector.SelectedObjects)
            : null;
        try
        {
            using var maplessCtx = RemoteActionContext.EnterMapless();
            if (selector != null)
            {
                selector.ClearSelection();
                selector.Select(caravan, playSound: false);
            }

            var matched = ResolveWorldFloatMenuOption(
                peerId, caravan, tile, targetWo,
                p.OptionLabel, p.OptionKey, p.LanguageKey, p.OptionIndex);
            if (matched == null || matched.Disabled || matched.action == null)
                return;

            using var remoteTradeScope = ColonyStateSync.EnterRemoteTradeOrderScope(peerId);
            var captureScope = RemotePromptBridge.EnterHostCapture(peerId, p.HostEpoch, -1, p.SelectedPawnIds, sourceFloatMenu: p);
            try
            {
                matched.action();
            }
            finally
            {
                RemotePromptBridge.FinishCaptureScope(captureScope);
            }

            if (peerId > 0)
                ColonyStateSync.TrackPendingRemoteWorldTradeFromCaravan(caravan, peerId);

            if (!RemotePromptBridge.LastCaptureIntercepted)
            {
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Commands] World FloatMenuInvoke '{p.OptionLabel}' from peer {peerId} failed: {ex.Message}");
        }
        finally
        {
            if (selector != null && prevSelected != null)
            {
                selector.ClearSelection();
                for (int i = 0; i < prevSelected.Count; i++)
                {
                    if (RemoteActionContext.IsSelectionObjectAlive(prevSelected[i]))
                        selector.Select(prevSelected[i], playSound: false);
                }
            }
        }
    }

    internal static bool HasRightClickMenuOption(in GizmoInvokePayload p) =>
        p.IsRightClick && (p.RightClickOptionIndex >= 0 || !string.IsNullOrEmpty(p.RightClickOptionLabel));

    public static void ExecuteGizmo(int peerId, GizmoInvokePayload p)
    {
        if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing) return;
        if (p.MapId == -1)
        {
            ExecuteWorldObjectGizmo(peerId, p);
            return;
        }
        var map = FindMap(p.MapId);
        if (map == null) return;

        var selectedThingIds = p.SelectedThingIds ?? Array.Empty<int>();
        var things = new List<Thing>(selectedThingIds.Length);
        int compatFilteredOut = 0;
        for (int i = 0; i < selectedThingIds.Length; i++)
        {
            var t = FindThingOnMap(map, selectedThingIds[i]);
            if (t != null && t.Spawned)
            {
                if (!MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, t))
                {
                    compatFilteredOut++;
                    MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                    continue;
                }
                things.Add(t);
            }
        }

        Zone? selectedZone = null;
        if (things.Count == 0 && compatFilteredOut == 0 && p.SelectedZoneId >= 0)
        {
            selectedZone = map.zoneManager?.AllZones?.FirstOrDefault(z => z != null && z.ID == p.SelectedZoneId);
            if (selectedZone == null) return;
        }
        else if (things.Count == 0 || (things.Count + compatFilteredOut != selectedThingIds.Length))
        {
            return;
        }

        var target = LocalTargetInfo.Invalid;
        if (p.HasTarget)
        {
            if (!MirrorInteractionGuard.CanPeerTargetOnHost(peerId, map.uniqueID, p.TargetCellX, p.TargetCellZ, p.TargetThingId))
                return;
            if (p.TargetThingId >= 0)
            {
                var targetThing = FindThingOnMap(map, p.TargetThingId);
                if (targetThing == null || !targetThing.Spawned) return;
                target = new LocalTargetInfo(targetThing);
            }
            else
            {
                var targetCell = new IntVec3(p.TargetCellX, 0, p.TargetCellZ);
                if (!targetCell.InBounds(map)) return;
                target = new LocalTargetInfo(targetCell);
            }
        }

        try
        {
            using var possessionScope = PeerPossessionRegistry.Shared.EnterHostPeerContext(peerId, unmaskGizmoQuery: true);
            IEnumerable<object> selection = selectedZone != null
                ? new object[] { selectedZone }
                : things;
            using var context = RemoteActionContext.Enter(map, selection, mouseButton: p.IsRightClick ? 1 : 0);
            if (context == null) return;

            var matchedCmds = new List<Command>(Math.Max(1, things.Count));
            void Include(Command? command)
            {
                // Target and context-menu paths still consume enabled commands only.
                if (command != null && !HostInteractionBus.OwnsTargetCommand(command) &&
                    (!(p.HasTarget || p.IsRightClick) || !command.Disabled))
                    matchedCmds.Add(command);
            }
            if (selectedZone != null) Include(FindCommand(selectedZone, p));
            else foreach (var thing in things) Include(FindCommand(thing, p));
            if (matchedCmds.Count == 0) return;

            if (HasRightClickMenuOption(p))
            {
                var captureScope = RemotePromptBridge.EnterHostCapture(peerId, p.HostEpoch, map.uniqueID, selectedThingIds, p);
                try
                {
                    ExecuteRightClickGizmoOption(matchedCmds, p);
                }
                finally
                {
                    RemotePromptBridge.FinishCaptureScope(captureScope);
                }
            }
            else if (p.HasTarget)
            {
                var captureScope = RemotePromptBridge.EnterHostCapture(peerId, p.HostEpoch, map.uniqueID, selectedThingIds, p);
                try
                {
                    if (!ReplayGroup(matchedCmds, context.Input)) return;
                    ApplyTarget(Find.Targeter, map, target);
                }
                finally
                {
                    RemotePromptBridge.FinishCaptureScope(captureScope);
                }
            }
            else
            {
                var captureScope = RemotePromptBridge.EnterHostCapture(peerId, p.HostEpoch, map.uniqueID, selectedThingIds, p);
                try
                {
                    if (!ReplayGroup(matchedCmds, context.Input)) return;
                }
                finally
                {
                    RemotePromptBridge.FinishCaptureScope(captureScope);
                }
            }

            // If ProcessInput opened a FloatMenu or Dialog_Slider for the client, hold off on refreshing
            // until the client confirms its choice.
            if (!RemotePromptBridge.LastCaptureIntercepted)
            {
                if (selectedZone != null)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Zones);
                }
                else
                {
                    for (int i = 0; i < things.Count; i++)
                    {
                        var t = things[i];
                        if (t != null && t.Spawned && t.Map != null)
                        {
                            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(t, t.Map);
                        }
                    }
                    if (things.Count > 0)
                        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                }
            }
        }
        catch (Exception ex)
        {
            string topFrame = ex.StackTrace?.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
            Log.Warning($"[RimCoop.Commands] GizmoInvoke '{p.GizmoLabel}' from peer {peerId} failed: {ex.GetType().Name}: {ex.Message} ({topFrame})");
        }
    }

    // Mirrors the ordinary click branch of 1.7 GizmoGridDrawer. Matching callback
    // identities alone cannot distinguish multiple separate groups on the same selection.
    internal static bool ReplayGroup(List<Command> commands, UnityEngine.Event input)
    {
        if (commands.Count == 0) return false;
        if (commands.Count > 1) commands = commands.OrderBy(c => c.Order).ToList();
        var first = commands[0];
        for (int i = 1; i < commands.Count; i++)
        {
            if (!first.GroupsWith(commands[i])) return false;
            first.MergeWith(commands[i]);
        }

        var primary = commands.Find(c => !c.Disabled);
        if (primary == null || !Agent.AgentGameplayActions.IsDirectlyInvokableCommand(primary)) return false;
        if (primary is Command_Toggle toggle && commands.Count > 1 &&
            toggle.isActive() == toggle.activateIfAmbiguous)
        {
            foreach (var member in commands)
            {
                if (member is Command_Toggle { Disabled: false } other &&
                    other.isActive() != toggle.activateIfAmbiguous)
                {
                    primary = other;
                    break;
                }
            }
        }

        var group = new List<Gizmo>(commands);
        foreach (var member in group)
        {
            if (member != primary && !member.Disabled &&
                member is Command memberCmd && Agent.AgentGameplayActions.IsDirectlyInvokableCommand(memberCmd) &&
                primary.InheritInteractionsFrom(member))
                member.ProcessInput(input);
        }
        primary.ProcessInput(input);
        primary.ProcessGroupInput(input, group);
        return true;
    }

    private static void ExecuteRightClickGizmoOption(List<Command> matchedCmds, GizmoInvokePayload p)
    {
        Command primary = matchedCmds[0];
        var combined = new List<FloatMenuOption>();
        foreach (var opt in primary.RightClickFloatMenuOptions)
        {
            if (opt != null) combined.Add(opt);
        }

        for (int i = 1; i < matchedCmds.Count; i++)
        {
            Command other = matchedCmds[i];
            if (!primary.InheritFloatMenuInteractionsFrom(other)) continue;

            foreach (var otherOpt in other.RightClickFloatMenuOptions)
            {
                if (otherOpt == null) continue;
                FloatMenuOption? existing = null;
                for (int j = 0; j < combined.Count; j++)
                {
                    if (string.Equals(combined[j].Label, otherOpt.Label, StringComparison.Ordinal) &&
                        IntentIdentity.OptionKey(combined[j]) == IntentIdentity.OptionKey(otherOpt))
                    {
                        existing = combined[j];
                        break;
                    }
                }

                if (existing == null)
                {
                    combined.Add(otherOpt);
                }
                else if (!otherOpt.Disabled)
                {
                    if (!existing.Disabled && existing.action != null && otherOpt.action != null)
                    {
                        Action prevAction = existing.action;
                        Action nextAction = otherOpt.action;
                        existing.action = () =>
                        {
                            prevAction();
                            nextAction();
                        };
                    }
                    else if (existing.Disabled)
                    {
                        combined[combined.IndexOf(existing)] = otherOpt;
                    }
                }
            }
        }

        var targetOpt = IntentIdentity.MatchOption(combined, p.RightClickOptionLabel, p.OptionKey, p.LanguageKey);
        if (targetOpt != null && !targetOpt.Disabled && targetOpt.action != null)
        {
            targetOpt.action();
        }
    }

    private static void ExecuteWorldObjectGizmo(int peerId, GizmoInvokePayload p)
    {
        var selectedIds = p.SelectedThingIds ?? Array.Empty<int>();
        if (selectedIds.Length == 0)
        {
            if (p.HasTarget && p.TargetCellX >= 0)
                ExecuteWorldTileGizmo(peerId, p);
            return;
        }

        var allWorldObjects = Find.WorldObjects?.AllWorldObjects;
        if (allWorldObjects == null) return;

        var worldObjects = new List<RimWorld.Planet.WorldObject>(selectedIds.Length);
        for (int i = 0; i < selectedIds.Length; i++)
        {
            int wantId = selectedIds[i];
            for (int j = 0; j < allWorldObjects.Count; j++)
            {
                var wo = allWorldObjects[j];
                if (wo != null && wo.ID == wantId && !wo.Destroyed)
                {
                    if (!MirrorInteractionGuard.CanPeerMutateWorldObjectOnHost(peerId, wo))
                    {
                        MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                        return;
                    }
                    worldObjects.Add(wo);
                    break;
                }
            }
        }
        if (worldObjects.Count != selectedIds.Length) return;

        var selector = Find.WorldSelector;
        List<RimWorld.Planet.WorldObject>? prevSelected = selector?.SelectedObjects != null
            ? new List<RimWorld.Planet.WorldObject>(selector.SelectedObjects)
            : null;
        try
        {
            using var maplessCtx = RemoteActionContext.EnterMapless();
            if (selector != null)
            {
                selector.ClearSelection();
                for (int i = 0; i < worldObjects.Count; i++)
                    selector.Select(worldObjects[i], playSound: false);
            }

            var matchedCmds = new List<Command>(worldObjects.Count);
            for (int i = 0; i < worldObjects.Count; i++)
            {
                var cmd = MatchIdentifiedCommand(worldObjects[i].GetGizmos(), p);
                if (cmd != null && (!p.IsRightClick || !cmd.Disabled))
                    matchedCmds.Add(cmd);
            }
            if (matchedCmds.Count == 0) return;

            var input = new UnityEngine.Event
            {
                type = UnityEngine.EventType.MouseDown,
                button = p.IsRightClick ? 1 : 0
            };

            var captureScope = RemotePromptBridge.EnterHostCapture(peerId, p.HostEpoch, -1, selectedIds, p);
            try
            {
                using var remoteTradeScope = ColonyStateSync.EnterRemoteTradeOrderScope(peerId);
                if (HasRightClickMenuOption(p))
                    ExecuteRightClickGizmoOption(matchedCmds, p);
                else
                    ReplayGroup(matchedCmds, input);
            }
            finally
            {
                RemotePromptBridge.FinishCaptureScope(captureScope);
            }

            if (!RemotePromptBridge.LastCaptureIntercepted)
            {
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
        }
        catch (Exception ex)
        {
            string topFrame = ex.StackTrace?.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
            Log.Warning($"[RimCoop.Commands] World GizmoInvoke '{p.GizmoLabel}' from peer {peerId} failed: {ex.GetType().Name}: {ex.Message} ({topFrame})");
        }
        finally
        {
            if (selector != null && prevSelected != null)
            {
                selector.ClearSelection();
                for (int i = 0; i < prevSelected.Count; i++)
                {
                    if (RemoteActionContext.IsSelectionObjectAlive(prevSelected[i]))
                        selector.Select(prevSelected[i], playSound: false);
                }
            }
        }
    }

    private static void ExecuteWorldTileGizmo(int peerId, GizmoInvokePayload p)
    {
        if (Current.Game?.World?.grid == null) return;
        var tile = new RimWorld.Planet.PlanetTile(p.TargetCellX, Math.Max(0, p.TargetCellZ));
        if (!tile.Valid) return;

        RimWorld.Planet.Tile? worldTile;
        try { worldTile = tile.Tile; }
        catch { return; }
        if (worldTile == null) return;

        var selector = Find.WorldSelector;
        List<RimWorld.Planet.WorldObject>? prevSelected = selector?.SelectedObjects != null
            ? new List<RimWorld.Planet.WorldObject>(selector.SelectedObjects)
            : null;
        var prevTile = selector?.SelectedTile ?? RimWorld.Planet.PlanetTile.Invalid;
        try
        {
            using var maplessCtx = RemoteActionContext.EnterMapless();
            if (selector != null)
            {
                selector.ClearSelection();
                selector.SelectedTile = tile;
            }

            var cmd = MatchIdentifiedCommand(worldTile.GetGizmos(), p);
            if (cmd == null || (p.IsRightClick && cmd.Disabled)) return;

            var input = new UnityEngine.Event
            {
                type = UnityEngine.EventType.MouseDown,
                button = p.IsRightClick ? 1 : 0
            };

            var matchedCmds = new List<Command>(1) { cmd };
            var captureScope = RemotePromptBridge.EnterHostCapture(peerId, p.HostEpoch, -1, Array.Empty<int>(), p);
            try
            {
                using var remoteTradeScope = ColonyStateSync.EnterRemoteTradeOrderScope(peerId);
                if (HasRightClickMenuOption(p))
                    ExecuteRightClickGizmoOption(matchedCmds, p);
                else
                    ReplayGroup(matchedCmds, input);
            }
            finally
            {
                RemotePromptBridge.FinishCaptureScope(captureScope);
            }

            if (!RemotePromptBridge.LastCaptureIntercepted)
            {
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Commands] World Tile GizmoInvoke '{p.GizmoLabel}' from peer {peerId} failed: {ex.Message}");
        }
        finally
        {
            if (selector != null)
            {
                selector.ClearSelection();
                if (prevSelected != null)
                {
                    for (int i = 0; i < prevSelected.Count; i++)
                    {
                        if (RemoteActionContext.IsSelectionObjectAlive(prevSelected[i]))
                            selector.Select(prevSelected[i], playSound: false);
                    }
                }
                if (selector.NumSelectedObjects == 0 && prevTile.Valid)
                    selector.SelectedTile = prevTile;
            }
        }
    }

    private static Command? FindCommand(Thing thing, GizmoInvokePayload request)
    {
        return MatchIdentifiedCommand(EnumerateThingGizmos(thing), request);
    }

    private static Command? FindCommand(Zone zone, GizmoInvokePayload request)
    {
        return MatchIdentifiedCommand(zone.GetGizmos(), request);
    }

    /// <summary>
    /// Mirrors Verse.GizmoGridDrawer.DrawGizmoGridFor by collecting both thing.GetGizmos() and
    /// Find.ReverseDesignatorDatabase reverse-designation gizmos (Cancel, Deconstruct, Uninstall,
    /// Claim, Hunt, Harvest, Cut, Upgrade, etc.).
    /// </summary>
    private static IEnumerable<Gizmo?> EnumerateThingGizmos(Thing thing)
    {
        foreach (var gizmo in thing.GetGizmos())
            yield return gizmo;

        var reverseDb = Find.ReverseDesignatorDatabase;
        var allDesignators = reverseDb?.AllDesignators;
        if (allDesignators == null) yield break;

        for (int i = 0; i < allDesignators.Count; i++)
        {
            var des = allDesignators[i];
            if (des == null) continue;
            Command_Action? reverseGizmo = null;
            try
            {
                reverseGizmo = des.CreateReverseDesignationGizmo(thing);
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "NativeUniversalExecutors.Catch2", ex);
            }
            if (reverseGizmo != null)
                yield return reverseGizmo;
        }
    }

    internal static Command? MatchIdentifiedCommand(IEnumerable<Gizmo?> gizmos, GizmoInvokePayload request)
    {
        if (request.CommandKey == 0)
            return MatchCommand(gizmos, request.GizmoTypeName, request.GizmoLabel, request.GizmoOrder);

        var candidates = gizmos.OfType<Command>().Where(c => c.GetType().FullName == request.GizmoTypeName &&
            IntentIdentity.CommandKey(c) == request.CommandKey).ToArray();
        var match = MatchCommand(candidates, request.GizmoTypeName, request.GizmoLabel, request.GizmoOrder);
        if (match != null) return match;
        // A translated label is only dispensable with a unique matching callback and order.
        return candidates.Length == 1 && !HasSemanticQualifier(request.GizmoLabel) &&
            !HasSemanticQualifier(candidates[0].Label) && IntentIdentity.Translated(request.LanguageKey, IntentIdentity.Language) &&
            Math.Abs(candidates[0].Order - request.GizmoOrder) <= 0.01f ? candidates[0] : null;
    }

    internal static Command? MatchCommand(IEnumerable<Gizmo?> gizmos, string gizmoTypeName, string gizmoLabel, float gizmoOrder)
    {
        if (gizmos == null || string.IsNullOrEmpty(gizmoTypeName))
            return null;

        var sameType = new List<Command>();
        foreach (var gizmo in gizmos)
        {
            if (gizmo is not Command command) continue;
            string typeName = command.GetType().FullName ?? command.GetType().Name;
            if (string.Equals(typeName, gizmoTypeName, StringComparison.Ordinal))
                sameType.Add(command);
        }
        if (sameType.Count == 0)
            return null;

        // Tier 1: Exact match on Label or defaultLabel.
        Command? exactMatch = null;
        float exactBestDelta = float.PositiveInfinity;
        bool exactAmbiguous = false;
        for (int i = 0; i < sameType.Count; i++)
        {
            var cmd = sameType[i];
            string label = cmd.Label ?? cmd.defaultLabel ?? string.Empty;
            string defLabel = cmd.defaultLabel ?? string.Empty;
            if (!string.Equals(label, gizmoLabel, StringComparison.Ordinal) &&
                !string.Equals(defLabel, gizmoLabel, StringComparison.Ordinal))
                continue;

            float delta = Math.Abs(cmd.Order - gizmoOrder);
            if (delta < exactBestDelta)
            {
                exactMatch = cmd;
                exactBestDelta = delta;
                exactAmbiguous = false;
            }
            else if (delta == exactBestDelta)
            {
                exactAmbiguous = true;
            }
        }
        if (exactMatch != null)
            return exactAmbiguous ? null : exactMatch;

        // Tier 2: Normalized dynamic label fallback (handles changing counters/cooldowns/percentages
        // between Client click and Host execution, e.g. "Reload (12/20)" vs "Reload (13/20)").
        string reqNorm = NormalizeDynamicGizmoLabel(gizmoLabel);
        if (!string.IsNullOrEmpty(reqNorm))
        {
            Command? normMatch = null;
            float normBestDelta = float.PositiveInfinity;
            bool normAmbiguous = false;
            for (int i = 0; i < sameType.Count; i++)
            {
                var cmd = sameType[i];
                string cmdNorm = NormalizeDynamicGizmoLabel(cmd.Label ?? cmd.defaultLabel ?? string.Empty);
                if (!string.Equals(cmdNorm, reqNorm, StringComparison.Ordinal))
                    continue;

                float delta = Math.Abs(cmd.Order - gizmoOrder);
                if (delta > 0.01f)
                    continue;

                if (delta < normBestDelta)
                {
                    normMatch = cmd;
                    normBestDelta = delta;
                    normAmbiguous = false;
                }
                else if (delta == normBestDelta)
                {
                    normAmbiguous = true;
                }
            }
            if (normMatch != null)
                return normAmbiguous ? null : normMatch;
        }

        // Tier 3: Unique concrete non-generic Command subclass at the exact same Order
        // (e.g. Command_SetPlantToGrow whose entire label is the currently selected plant name).
        if (!IsGenericCommandTypeName(gizmoTypeName))
        {
            Command? uniqueCustom = null;
            for (int i = 0; i < sameType.Count; i++)
            {
                var cmd = sameType[i];
                if (Math.Abs(cmd.Order - gizmoOrder) > 0.01f)
                    continue;
                if (uniqueCustom != null)
                    return null;
                uniqueCustom = cmd;
            }
            if (uniqueCustom != null && !HasSemanticQualifier(gizmoLabel) &&
                !HasSemanticQualifier(uniqueCustom.Label))
                return uniqueCustom;
        }

        return null;
    }

    private static bool HasSemanticQualifier(string? label) =>
        NormalizeDynamicGizmoLabel(label).AsSpan().IndexOfAny("(（[【:：") >= 0;

    internal static string NormalizeDynamicGizmoLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return string.Empty;

        string s = label.Trim();
        int split = s.LastIndexOfAny(new[] { '(', '（', '[', '【', ':', '：' });
        if (split <= 0) return s;
        char close = s[split] switch { '(' => ')', '（' => '）', '[' => ']', '【' => '】', _ => '\0' };
        if (close != '\0' && s[^1] != close) return s;
        var suffix = s.AsSpan(split + 1);
        if (close != '\0') suffix = suffix[..^1];
        suffix = suffix.Trim();
        bool hasDigit = false, counter = false;
        foreach (char ch in suffix)
        {
            if (char.IsAsciiDigit(ch)) hasDigit = true;
            else if (ch is '/' or '%' or '％') counter = true;
            else if (ch is not ('.' or ',' or ' ')) return s;
        }
        // Bare numbers can identify a recipe/tier. Keep them as part of its identity.
        return hasDigit && counter ? s[..split].TrimEnd() : s;
    }

    private static bool IsGenericCommandTypeName(string typeName)
    {
        return string.Equals(typeName, "Verse.Command_Action", StringComparison.Ordinal) ||
               string.Equals(typeName, "Verse.Command_Toggle", StringComparison.Ordinal) ||
               string.Equals(typeName, "Verse.Command_Target", StringComparison.Ordinal) ||
               string.Equals(typeName, "Verse.Command_VerbTarget", StringComparison.Ordinal) ||
               string.Equals(typeName, "Verse.Command_SetTargetFuelLevel", StringComparison.Ordinal);
    }

    internal static bool IsMeleeTargetingSource(ITargetingSource? source)
    {
        if (source == null) return false;
        if (source is Verb_MeleeAttack) return true;
        if (source is Verb verb) return verb.verbProps?.IsMeleeAttack == true;
        try
        {
            return source.IsMeleeAttack;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "NativeUniversalExecutors.Catch3", ex);
            return false;
        }
    }

    internal static LocalTargetInfo ResolveTargetingSourceTarget(ITargetingSource? source, Map? map, LocalTargetInfo target)
    {
        if (source == null || !target.IsValid) return LocalTargetInfo.Invalid;
        if (!IsMeleeTargetingSource(source)) return target;

        if (target.HasThing)
        {
            var t = target.Thing;
            return t != null && !t.Destroyed && t.Spawned && t != source.Caster
                ? target
                : LocalTargetInfo.Invalid;
        }

        if (map?.thingGrid != null && target.Cell.InBounds(map))
        {
            var list = map.thingGrid.ThingsListAtFast(target.Cell);
            if (list != null)
            {
                Thing? fallbackThing = null;
                for (int i = 0; i < list.Count; i++)
                {
                    var candidate = list[i];
                    if (candidate == null || candidate.Destroyed || !candidate.Spawned || candidate == source.Caster)
                        continue;
                    if (candidate.def?.category is not (ThingCategory.Pawn or ThingCategory.Building or ThingCategory.Item or ThingCategory.Plant))
                        continue;
                    var candidateTarget = new LocalTargetInfo(candidate);
                    if (!source.ValidateTarget(candidateTarget))
                        continue;
                    if (candidate is Pawn)
                        return candidateTarget;
                    fallbackThing ??= candidate;
                }
                if (fallbackThing != null)
                    return new LocalTargetInfo(fallbackThing);
            }
        }

        // PLAY-57: Verb.OrderForceTarget creates JobDefOf.AttackMelee whenever IsMeleeAttack is true;
        // a cell-only LocalTargetInfo leaves targetA.Thing == null and crashes FollowAndMeleeAttack.
        return LocalTargetInfo.Invalid;
    }

    private static void ApplyTarget(Targeter targeter, Map map, LocalTargetInfo target) =>
        RemotePromptBridge.ApplyActiveMapTarget(targeter, map, target, ResolveTargetingSourceTarget);

    public static void ExecuteDesignator(int peerId, DesignatorInvokePayload p)
    {
        if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing) return;
        var acceptedCells = new List<IntVec3>();
        bool executionFailed = false;
        var map = FindMap(p.MapId);
        if (map == null) return;

        Area? prevSelectedArea = null;
        bool swappedArea = false;
        (System.Reflection.FieldInfo Field, object? Owner, object? PrevValue)? swappedCustomArea = null;

        try
        {
            var selection = new List<object>();
            foreach (int id in p.SelectedThingIds ?? Array.Empty<int>())
            {
                var thing = FindThingOnMap(map, id);
                if (thing == null || !thing.Spawned) return;
                selection.Add(thing);
            }
            if (p.SelectedZoneId >= 0)
            {
                var zone = map.zoneManager.AllZones.FirstOrDefault(zone => zone.ID == p.SelectedZoneId);
                if (zone == null) return;
                selection.Add(zone);
            }
            using var context = RemoteActionContext.Enter(map, selection);
            if (context == null) return;
            var designator = ResolveDesignator(p);
            if (designator == null) return;
            if (!MirrorInteractionGuard.CanPeerExecuteDesignatorOnHost(peerId, map, designator, p))
                return;
            if (p.TargetThingId < 0 && UniversalIntentPatches.HasUnimplementedCellDesignation(designator.GetType()))
            {
                return;
            }
            bool usesClientOnlyMouse = (p.IsMultiCell || p.TargetThingId >= 0)
                ? UniversalIntentPatches.UsesClientOnlyMousePositionInDesignate(designator.GetType())
                : UniversalIntentPatches.UsesClientOnlyMousePositionInSingleCell(designator.GetType());
            if (usesClientOnlyMouse)
            {
                Log.WarningOnce(
                    $"[RimCoop.Commands] Ignored client-only mouse/selection designator '{p.DesignatorTypeName}' on Host to prevent InvalidOperationException.",
                    unchecked(7841402 ^ (p.DesignatorTypeName?.GetHashCode() ?? 0)));
                return;
            }
            if (p.Sequence > 0 && !Task3Session.TryBeginHostIntent(peerId, p.HostEpoch, p.MapId, p.Sequence,
                    PacketType.DesignatorInvoke, p.DesignatorTypeName, out var cachedResult))
            {
                if (cachedResult != null)
                    RimCoopSession.TrySendToPeer(peerId, PacketType.IntentResult, cachedResult, dropIfFull: false);
                return;
            }
            if (designator is Designator_AreaAllowed)
            {
                var area = map.areaManager?.AllAreas?.FirstOrDefault(a => a.ID == p.SelectedAreaId);
                if (area == null) return;
                prevSelectedArea = Designator_AreaAllowed.selectedArea;
                Designator_AreaAllowed.selectedArea = area;
                swappedArea = true;
            }
            else if (p.SelectedAreaId >= 0 && ThingScribeSerializer.IsNonCoreModType(designator.GetType()))
            {
                var customArea = map.areaManager?.AllAreas?.FirstOrDefault(a => a.ID == p.SelectedAreaId);
                if (customArea != null)
                {
                    var areaFields = UniversalIntentPatches.GetCustomAreaFields(designator.GetType());
                    for (int i = 0; i < areaFields.Length; i++)
                    {
                        var af = areaFields[i];
                        if (af.IsInitOnly || !af.FieldType.IsInstanceOfType(customArea)) continue;
                        object? owner = af.IsStatic ? null : designator;
                        object? prevVal = af.GetValue(owner);
                        af.SetValue(owner, customArea);
                        swappedCustomArea = (af, owner, prevVal);
                        break;
                    }
                }
            }

            if (p.TargetThingId >= 0)
            {
                var target = FindThingOnMap(map, p.TargetThingId);
                if (target != null && designator.CanDesignateThing(target).Accepted)
                {
                    designator.DesignateThing(target);
                    acceptedCells.Add(target.Position);
                    if (target.Spawned && target.Map != null && target is not Pawn)
                    {
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(target, target.Map);
                    }
                }
                return;
            }

            if (p.Cells.Length == 0) return;
            var validCells = acceptedCells;
            for (int i = 0; i < p.Cells.Length; i++)
            {
                var c = new IntVec3(p.Cells[i].X, 0, p.Cells[i].Z);
                if (!c.InBounds(map)) continue;
                if (!MirrorInteractionGuard.CanPeerTargetCellOnHost(peerId, map, c, checkBlockingEntities: true))
                {
                    MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                    continue;
                }
                if (designator.CanDesignateCell(c).Accepted)
                {
                    validCells.Add(c);
                }
            }
            if (validCells.Count == 0) return;

            if (!p.IsMultiCell)
            {
                for (int i = 0; i < validCells.Count; i++)
                    designator.DesignateSingleCell(validCells[i]);
            }
            else
            {
                designator.DesignateMultiCell(validCells);
            }

            if (swappedCustomArea.HasValue || designator is Designator_AreaAllowed)
            {
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Areas);
            }
            else if (designator is Designator_Zone)
            {
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Zones);
            }
            else if (designator is Designator_Plan_Add or Designator_Plan_Remove)
            {
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Plans);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }

            // Generic post-designator refresh for in-place ThingComp mutations across affected cells.
            for (int i = 0; i < validCells.Count; i++)
            {
                var list = map.thingGrid?.ThingsListAtFast(validCells[i]);
                if (list == null) continue;
                for (int j = 0; j < list.Count; j++)
                {
                    if (list[j] is ThingWithComps twc && twc.Spawned && twc.Map != null && twc is not Pawn)
                    {
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(twc, twc.Map);
                    }
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            executionFailed = true;
            Log.WarningOnce(
                $"[RimCoop.Commands] DesignatorInvoke '{p.DesignatorTypeName}' skipped on Host ({ex.Message}).",
                unchecked(7841403 ^ (p.DesignatorTypeName?.GetHashCode() ?? 0)));
        }
        catch (Exception ex)
        {
            executionFailed = true;
            Log.Warning($"[RimCoop.Commands] DesignatorInvoke '{p.DesignatorTypeName}' from peer {peerId} failed: {ex.Message}");
        }
        finally
        {
            if (swappedCustomArea is { } restored)
            {
                try { restored.Field.SetValue(restored.Owner, restored.PrevValue); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "NativeUniversalExecutors.Catch1", ex); }
            }
            if (swappedArea)
            {
                Designator_AreaAllowed.selectedArea = prevSelectedArea;
            }
            Task3Session.PublishDesignatorResult(peerId, p, acceptedCells, executionFailed);
        }
    }

    private static Designator? ResolveDesignator(DesignatorInvokePayload p)
    {
        var designator = FindRegisteredDesignator(p);
        if (string.IsNullOrEmpty(p.BuildDefName))
        {
            if (designator == null)
            {
                // Safe parameterless-ctor fallback for core RimWorld.Designator_* types (e.g. Designator_Forbid,
                // Designator_Unforbid, Designator_Plan_Add/Remove) when a mod replaces the Orders entry or omits it.
                designator = TryCreateCoreParameterlessDesignator(p.DesignatorTypeName);
            }

            if (designator != null && !string.IsNullOrEmpty(p.StuffDefName))
            {
                if (p.StuffDefName.StartsWith(UniversalIntentPatches.CustomDesignatorDefFieldPrefix, StringComparison.Ordinal))
                {
                    designator = ApplyCustomDesignatorDefFields(designator, p.StuffDefName);
                }
                else if (designator is Designator_Paint || designator is Designator_Plan_Add ||
                         (designator is not Designator_Place &&
                          AccessTools.Field(designator.GetType(), "colorDef")?.FieldType == typeof(ColorDef)))
                {
                    var colorDef = DefDatabase<ColorDef>.GetNamedSilentFail(p.StuffDefName);
                    if (colorDef != null)
                    {
                        designator = (Designator)CloneDesignator(designator);
                        Traverse.Create(designator).Field("colorDef").SetValue(colorDef);
                    }
                }
            }
            return designator;
        }
        if (designator == null && p.DesignatorTypeName == typeof(Designator_Build).FullName)
        {
            var buildable = (BuildableDef?)DefDatabase<ThingDef>.GetNamedSilentFail(p.BuildDefName)
                ?? DefDatabase<TerrainDef>.GetNamedSilentFail(p.BuildDefName)
                ?? DefDatabase<BuildableDef>.GetNamedSilentFail(p.BuildDefName);
            if (buildable == null) return null;
            designator = new Designator_Build(buildable);
        }
        else if (designator == null && TryCreateInstallDesignator(p) is { } installDesignator)
        {
            designator = installDesignator;
        }
        else if (designator is Designator_Place)
        {
            designator = (Designator)CloneDesignator(designator);
        }

        if (designator is not Designator_Place placement) return null;
        if (placement is Designator_Build build)
        {
            if (!DebugSettings.godMode && (build.PlacingDef == null || !build.Visible))
                return null;
            if (placement.PlacingDef is ThingDef { MadeFromStuff: true } thingDef)
            {
                var stuff = DefDatabase<ThingDef>.GetNamedSilentFail(p.StuffDefName);
                if (stuff == null || !GenStuff.AllowedStuffsFor(thingDef).Contains(stuff)) return null;
                build.SetStuffDef(stuff);
            }

            build.styleOverridden = p.StyleOverridden;
            build.styleDef = !string.IsNullOrEmpty(p.StyleDefName)
                ? DefDatabase<ThingStyleDef>.GetNamedSilentFail(p.StyleDefName)
                : null;
            build.sourcePrecept = ResolvePreceptBuildingById(p.SourcePreceptId);
            build.glowerColorOverride = p.HasGlowerColorOverride
                ? new ColorInt(p.GlowerColorR, p.GlowerColorG, p.GlowerColorB)
                : null;
        }
        Traverse.Create(placement).Field("placingRot").SetValue(new Rot4(p.Rotation));
        return placement;
    }

    private static Precept_Building? ResolvePreceptBuildingById(int preceptId)
    {
        if (preceptId < 0) return null;
        var ideos = Find.IdeoManager?.IdeosListForReading;
        if (ideos == null) return null;
        for (int i = 0; i < ideos.Count; i++)
        {
            var precepts = ideos[i]?.PreceptsListForReading;
            if (precepts == null) continue;
            for (int j = 0; j < precepts.Count; j++)
            {
                if (precepts[j] is Precept_Building pb && pb.Id == preceptId)
                    return pb;
            }
        }
        return null;
    }

    /// <summary>
    /// PLAY-48: Transient <see cref="Designator_Install"/> (and mod subclasses for installing MinifiedThing or
    /// reinstalling Buildings) are created dynamically by <c>Thing.GetGizmos()</c> rather than registered in
    /// <see cref="ReverseDesignatorDatabase"/> or <see cref="DesignationCategoryDef"/>. When invoked inside
    /// <see cref="RemoteActionContext"/> (which restores the client's selected MinifiedThing/Building into
    /// <c>Find.Selector</c>), instantiating the install designator binds <c>PlacingDef</c> to that selected thing.
    /// </summary>
    internal static bool IsInstallDesignatorType(Type? desType) =>
        desType != null && !desType.IsAbstract && typeof(Designator_Install).IsAssignableFrom(desType);

    internal static Designator_Install? TryCreateInstallDesignator(
        DesignatorInvokePayload p,
        Func<Type, Designator_Install?>? factory = null)
    {
        if (string.IsNullOrEmpty(p.DesignatorTypeName)) return null;
        Type? desType = p.DesignatorTypeName == typeof(Designator_Install).FullName
            ? typeof(Designator_Install)
            : (Type.GetType(p.DesignatorTypeName, throwOnError: false) ?? GenTypes.GetTypeInAnyAssembly(p.DesignatorTypeName));
        if (!IsInstallDesignatorType(desType))
            return null;

        Designator_Install? instance;
        try
        {
            instance = factory != null
                ? factory(desType!)
                : Activator.CreateInstance(desType!, nonPublic: true) as Designator_Install;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "NativeUniversalExecutors.Catch4", ex);
            return null;
        }

        var placingDef = instance?.PlacingDef;
        if (instance == null || placingDef == null)
            return null;
        if (!string.IsNullOrEmpty(p.BuildDefName) &&
            !string.Equals(placingDef.defName, p.BuildDefName, StringComparison.Ordinal))
        {
            return null;
        }

        return instance;
    }

    internal static Designator ApplyCustomDesignatorDefFields(Designator designator, string encoded)
    {
        if (designator == null || string.IsNullOrEmpty(encoded) ||
            !encoded.StartsWith(UniversalIntentPatches.CustomDesignatorDefFieldPrefix, StringComparison.Ordinal))
        {
            return designator!;
        }

        var fields = UniversalIntentPatches.GetCustomDefFields(designator.GetType());
        if (fields.Length == 0)
            return designator;

        ReadOnlySpan<char> body = encoded.AsSpan(UniversalIntentPatches.CustomDesignatorDefFieldPrefix.Length);
        Designator? cloned = null;
        while (!body.IsEmpty)
        {
            int sep = body.IndexOf('|');
            ReadOnlySpan<char> pair = sep >= 0 ? body[..sep] : body;
            body = sep >= 0 ? body[(sep + 1)..] : ReadOnlySpan<char>.Empty;

            int eq = pair.IndexOf('=');
            if (eq <= 0 || eq >= pair.Length - 1)
                continue;

            string fieldName = pair[..eq].ToString();
            string rawValue = pair[(eq + 1)..].ToString();
            for (int i = 0; i < fields.Length; i++)
            {
                if (!string.Equals(fields[i].Name, fieldName, StringComparison.Ordinal))
                    continue;

                var ft = fields[i].FieldType;
                object? parsed = null;
                bool matchedValue = false;
                if (typeof(Def).IsAssignableFrom(ft))
                {
                    var resolvedDef = GenDefDatabase.GetDefSilentFail(ft, rawValue, specialCaseForSoundDefs: false);
                    if (resolvedDef != null && ft.IsInstanceOfType(resolvedDef))
                    {
                        parsed = resolvedDef;
                        matchedValue = true;
                    }
                }
                else if (ft == typeof(bool))
                {
                    if (rawValue is "1" or "True" or "true") { parsed = true; matchedValue = true; }
                    else if (rawValue is "0" or "False" or "false") { parsed = false; matchedValue = true; }
                }
                else if (ft.IsEnum)
                {
                    if (long.TryParse(rawValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long enumNum))
                    {
                        parsed = Enum.GetUnderlyingType(ft) == typeof(ulong)
                            ? Enum.ToObject(ft, unchecked((ulong)enumNum))
                            : Enum.ToObject(ft, enumNum);
                        matchedValue = true;
                    }
                    else if (Enum.TryParse(ft, rawValue, ignoreCase: false, out object? enumNamed))
                    {
                        parsed = enumNamed;
                        matchedValue = true;
                    }
                }
                else if (ft == typeof(int) && int.TryParse(rawValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int iv))
                {
                    parsed = iv; matchedValue = true;
                }
                else if (ft == typeof(short) && short.TryParse(rawValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out short sv))
                {
                    parsed = sv; matchedValue = true;
                }
                else if (ft == typeof(byte) && byte.TryParse(rawValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out byte bv))
                {
                    parsed = bv; matchedValue = true;
                }
                else if (ft == typeof(sbyte) && sbyte.TryParse(rawValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out sbyte sbv))
                {
                    parsed = sbv; matchedValue = true;
                }

                if (matchedValue)
                {
                    cloned ??= (Designator)CloneDesignator(designator);
                    fields[i].SetValue(cloned, parsed);
                }
                break;
            }
        }

        return cloned ?? designator;
    }

    private static Designator? FindRegisteredDesignator(DesignatorInvokePayload p)
    {
        var reverseDb = Find.ReverseDesignatorDatabase;
        if (reverseDb != null)
        {
            foreach (var d in reverseDb.AllDesignators)
            {
                if (MatchDesignator(d, p, exactTypeOnly: true, requestedType: null) is { } match) return match;
            }
        }

        // Search all Architect designation categories
        var categories = DefDatabase<DesignationCategoryDef>.AllDefsListForReading;
        if (categories != null)
        {
            for (int i = 0; i < categories.Count; i++)
            {
                var resolved = categories[i]?.AllResolvedDesignators;
                if (resolved == null) continue;
                for (int j = 0; j < resolved.Count; j++)
                {
                    if (MatchDesignator(resolved[j], p, exactTypeOnly: true, requestedType: null) is { } match) return match;
                }
            }
        }

        // Search transient per-entity Designators yielded by selected Things/Zones' GetGizmos() (e.g. Fortified.Designator_Relocate).
        var selectedObjects = Find.Selector?.SelectedObjectsListForReading;
        if (TryFindDesignatorInSelectedGizmos(selectedObjects, p, exactTypeOnly: true, requestedType: null) is { } selectedExact)
            return selectedExact;

        // Pass 2: IsAssignableFrom subclass fallback (e.g. AllowTool/mod subclass replacing Designator_Forbid/Unforbid).
        var requestedType = ResolveDesignatorType(p.DesignatorTypeName);
        if (requestedType != null && typeof(Designator).IsAssignableFrom(requestedType))
        {
            if (reverseDb != null)
            {
                foreach (var d in reverseDb.AllDesignators)
                {
                    if (MatchDesignator(d, p, exactTypeOnly: false, requestedType) is { } match) return match;
                }
            }
            if (categories != null)
            {
                for (int i = 0; i < categories.Count; i++)
                {
                    var resolved = categories[i]?.AllResolvedDesignators;
                    if (resolved == null) continue;
                    for (int j = 0; j < resolved.Count; j++)
                    {
                        if (MatchDesignator(resolved[j], p, exactTypeOnly: false, requestedType) is { } match) return match;
                    }
                }
            }
            if (TryFindDesignatorInSelectedGizmos(selectedObjects, p, exactTypeOnly: false, requestedType) is { } selectedFallback)
                return selectedFallback;
        }

        return null;
    }

    internal static Designator? TryFindDesignatorInSelectedGizmos(
        IReadOnlyList<object>? selectedObjects,
        in DesignatorInvokePayload p,
        bool exactTypeOnly,
        Type? requestedType)
    {
        if (selectedObjects == null || selectedObjects.Count == 0)
            return null;

        for (int i = 0; i < selectedObjects.Count; i++)
        {
            IEnumerable<Gizmo?>? gizmos = selectedObjects[i] switch
            {
                Thing t when t.Spawned => EnumerateThingGizmos(t),
                Zone z => z.GetGizmos(),
                _ => null
            };
            if (gizmos == null) continue;
            foreach (var g in gizmos)
            {
                if (g is Designator d && MatchDesignator(d, p, exactTypeOnly, requestedType) is { } match)
                    return match;
            }
        }
        return null;
    }

    internal static Type? ResolveDesignatorType(string? typeName)
    {
        if (string.IsNullOrEmpty(typeName)) return null;
        return typeof(Designator_Build).Assembly.GetType(typeName, throwOnError: false)
            ?? typeof(Designator).Assembly.GetType(typeName, throwOnError: false)
            ?? Type.GetType(typeName, throwOnError: false)
            ?? GenTypes.GetTypeInAnyAssembly(typeName);
    }

    internal static Designator? TryCreateCoreParameterlessDesignator(string? typeName)
    {
        var t = ResolveDesignatorType(typeName);
        if (t == null || t.IsAbstract || !typeof(Designator).IsAssignableFrom(t) ||
            typeof(Designator_Place).IsAssignableFrom(t) ||
            ThingScribeSerializer.IsNonCoreModType(t))
            return null;
        if (t.GetConstructor(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, null, Type.EmptyTypes, null) == null)
            return null;
        try
        {
            return Activator.CreateInstance(t, nonPublic: true) as Designator;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "NativeUniversalExecutors.Catch5", ex);
            return null;
        }
    }

    internal static Designator? MatchDesignatorByTypeFallback(IEnumerable<Designator?> candidates, DesignatorInvokePayload p)
    {
        foreach (var d in candidates)
        {
            if (MatchDesignator(d, p, exactTypeOnly: true, requestedType: null) is { } exact) return exact;
        }
        var requestedType = ResolveDesignatorType(p.DesignatorTypeName);
        if (requestedType != null && typeof(Designator).IsAssignableFrom(requestedType))
        {
            foreach (var d in candidates)
            {
                if (MatchDesignator(d, p, exactTypeOnly: false, requestedType) is { } sub) return sub;
            }
        }
        return null;
    }

    private static Designator? MatchDesignator(Designator? candidate, DesignatorInvokePayload p, bool exactTypeOnly, Type? requestedType)
    {
        if (candidate == null) return null;
        bool typeMatch = exactTypeOnly
            ? candidate.GetType().FullName == p.DesignatorTypeName
            : (requestedType != null && (requestedType.IsAssignableFrom(candidate.GetType()) ||
                (candidate.GetType().IsAssignableFrom(requestedType) && candidate.GetType() != typeof(Designator))));
        if (typeMatch &&
            (candidate as Designator_Place)?.PlacingDef?.defName == (p.BuildDefName.Length == 0 ? null : p.BuildDefName))
            return candidate;
        if (candidate is Designator_Dropdown dropdown)
        {
            foreach (var item in dropdown.Elements)
            {
                if (MatchDesignator(item, p, exactTypeOnly, requestedType) is { } match) return match;
            }
        }
        return null;
    }

    private static Map? FindMap(int mapId) => EntityLookup.FindMap(mapId);

    private static Thing? FindThingOnMap(Map map, int thingId) => EntityLookup.FindThingOnMap(map, thingId);
}
