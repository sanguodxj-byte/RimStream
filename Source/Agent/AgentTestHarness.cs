using System.Reflection;
using System.Text.Json.Nodes;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimCoop.UI;
using RimWorld;
using Verse;

namespace RimCoop.Agent;

/// <summary>
/// R2-ENV-01 / R2-ENV-03: Strictly isolated runtime fault, drift, and RTT simulation harness.
/// Hidden and hard-rejected unless RimWorld was launched with -rimcoop-agent-test
/// (<see cref="AgentPolicy.TestDiagnosticsEnabled"/> == true). Zero hooks or state active in normal gameplay.
/// </summary>
internal static class AgentTestHarness
{
    private sealed class ArmedComponentFault
    {
        public string TargetTypeName = string.Empty;
        public string Capability = "ComponentOnGUI";
        public int RemainingThrows;
        public bool Persistent;
        public int TriggeredCount;
    }

    private static readonly object FaultGate = new();
    private static readonly Dictionary<string, ArmedComponentFault> ArmedFaults = new(StringComparer.Ordinal);

    private static readonly FieldInfo? FlickableSwitchField =
        typeof(CompFlickable).GetField("switchOnInt", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly FieldInfo? RefuelableFuelField =
        typeof(CompRefuelable).GetField("fuel", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly FieldInfo? BatteryStoredEnergyField =
        typeof(CompPowerBattery).GetField("storedEnergy", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly FieldInfo? BreakdownableBrokenField =
        typeof(CompBreakdownable).GetField("brokenDown", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly FieldInfo? AssignablePawnsField =
        typeof(CompAssignableToPawn).GetField("assignedPawns", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly FieldInfo? AffectedFacilitiesField =
        typeof(CompAffectedByFacilities).GetField("linkedFacilities", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    public static JsonObject Handle(JsonObject args, AgentPolicy policy)
    {
        if (!policy.TestDiagnosticsEnabled)
        {
            return AgentHttpMcpServer.ErrorJson(
                "test_fault_harness is disabled unless RimWorld is launched with -rimcoop-agent-test.");
        }

        string action = AgentPerception.ReadString(args, "action", "status").Trim().ToLowerInvariant();
        return action switch
        {
            "status" => CaptureStatusJson(),
            "reset" => ResetAll(args),
            "configure" => Configure(args),
            "inject_client_drift" => InjectClientDrift(args),
            "inject_feature_fault" => InjectFeatureFault(args),
            "clear_feature_fault" => ClearFeatureFault(args),
            "drop_client_socket" => DropClientSocket(),
            "slider_candidates" => ScanSliderGizmoCandidates(args),
            "suppress_inspect" => SuppressClientInspect(args),
            "notify_host_refresh" => NotifyHostRefresh(args),
            "gas_probe" => HandleGasProbe(args),
            "map_vfx_probe" => HandleMapVfxProbe(args),
            "latency_probe" => HandleLatencyProbe(args),
            "possession_probe" => HandlePossessionProbe(args),
            _ => AgentHttpMcpServer.ErrorJson(
                $"Unknown test_fault_harness action '{action}'. Expected: status | reset | configure | inject_client_drift | inject_feature_fault | clear_feature_fault | drop_client_socket | slider_candidates | suppress_inspect | notify_host_refresh | gas_probe | map_vfx_probe | latency_probe | possession_probe.")
        };
    }

    public static JsonObject CaptureStatusJson()
    {
        var armedArr = new JsonArray();
        lock (FaultGate)
        {
            foreach (var f in ArmedFaults.Values)
            {
                armedArr.Add(new JsonObject
                {
                    ["targetTypeName"] = f.TargetTypeName,
                    ["capability"] = f.Capability,
                    ["remainingThrows"] = f.RemainingThrows,
                    ["persistent"] = f.Persistent,
                    ["triggeredCount"] = f.TriggeredCount
                });
            }
        }

        long nowMs = Environment.TickCount64;
        return new JsonObject
        {
            ["ok"] = true,
            ["simulatedRttMs"] = RimCoopSession.TestSimulatedClientRttMs,
            ["simulatedWireRttMs"] = StreamClientConnection.SimulatedWireRttMs,
            ["simulatedWireJitterMs"] = StreamClientConnection.SimulatedWireJitterMs,
            ["enableActionPrediction"] = RimCoopMod.Settings?.EnableActionPrediction ?? true,
            ["enableFeatureFaultIsolation"] = RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true,
            ["enableOperationTracer"] = ModOperationTracer.Shared.Enabled,
            ["activePredictionCount"] = PredictionLedger.Shared.Count,
            ["activeIsolatedFaultCount"] = FeatureFaultRegistry.Shared.ActiveIsolatedCount(nowMs),
            ["totalTrackedFaultCount"] = FeatureFaultRegistry.Shared.Count,
            ["armedFaultHooks"] = armedArr
        };
    }

    private static JsonObject ResetAll(JsonObject args)
    {
        RimCoopSession.SetTestSimulatedClientRttMs(0);
        StreamClientConnection.SetSimulatedWireLatency(0, 0);
        lock (FaultGate)
        {
            ArmedFaults.Clear();
            MirrorClientPatches.TestModeComponentFaultHook = null;
        }

        if (AgentPerception.ReadBool(args, "resetFaultRegistry", false))
        {
            FeatureFaultRegistry.Shared.Reset();
            FeatureFaultOverlay.Clear();
        }
        if (AgentPerception.ReadBool(args, "resetTracer", false))
        {
            ModOperationTracer.Shared.Reset();
        }
        if (RimCoopMod.Settings != null && AgentPerception.ReadBool(args, "restoreDefaultSettings", false))
        {
            RimCoopMod.Settings.EnableActionPrediction = true;
            RimCoopMod.Settings.EnableFeatureFaultIsolation = true;
        }
        if (AgentPerception.ReadBool(args, "resetPerfPeaks", true))
        {
            FrameHitchMonitor.Reset();
            ThingScribeSerializer.ResetScribeTimingDiagnostics();
            ThingScribeSerializer.ResetScribeSaveTimingDiagnostics();
            ClientSyncApplier.MaxGasGridScribeMs = 0;
            ClientSyncApplier.MaxGasGridMeshMs = 0;
            var applier = MirrorSyncRuntime.ClientApplier;
            applier.PeakSubstateApplyMs = 0;
            applier.PeakSubstateApplyKind = string.Empty;
            applier.MaxWorldRefsApplyMs = 0;
            applier.MaxLordsApplyMs = 0;
        }

        var status = CaptureStatusJson();
        status["reset"] = true;
        return status;
    }

    private static JsonObject Configure(JsonObject args)
    {
        if (args.ContainsKey("simulatedRttMs") && args["simulatedRttMs"] != null)
        {
            int rtt = Math.Clamp(AgentPerception.ReadInt(args, "simulatedRttMs", 0), 0, 1_000);
            RimCoopSession.SetTestSimulatedClientRttMs(rtt);
        }
        if ((args.ContainsKey("simulatedWireRttMs") && args["simulatedWireRttMs"] != null) ||
            (args.ContainsKey("simulatedWireJitterMs") && args["simulatedWireJitterMs"] != null))
        {
            int wireRtt = args.ContainsKey("simulatedWireRttMs") && args["simulatedWireRttMs"] != null
                ? Math.Clamp(AgentPerception.ReadInt(args, "simulatedWireRttMs", 0), 0, 2_000)
                : StreamClientConnection.SimulatedWireRttMs;
            int wireJitter = args.ContainsKey("simulatedWireJitterMs") && args["simulatedWireJitterMs"] != null
                ? Math.Clamp(AgentPerception.ReadInt(args, "simulatedWireJitterMs", 0), 0, 500)
                : StreamClientConnection.SimulatedWireJitterMs;
            StreamClientConnection.SetSimulatedWireLatency(wireRtt, wireJitter);
            if (wireRtt > 0 && !(args.ContainsKey("simulatedRttMs") && args["simulatedRttMs"] != null))
                RimCoopSession.SetTestSimulatedClientRttMs(0);
        }
        if (RimCoopMod.Settings != null)
        {
            if (args.ContainsKey("enableActionPrediction") && args["enableActionPrediction"] != null)
                RimCoopMod.Settings.EnableActionPrediction = AgentPerception.ReadBool(args, "enableActionPrediction", true);
            if (args.ContainsKey("enableFeatureFaultIsolation") && args["enableFeatureFaultIsolation"] != null)
                RimCoopMod.Settings.EnableFeatureFaultIsolation = AgentPerception.ReadBool(args, "enableFeatureFaultIsolation", true);
        }
        if (args.ContainsKey("enableOperationTracer") && args["enableOperationTracer"] != null)
        {
            ModOperationTracer.Shared.Enabled = AgentPerception.ReadBool(args, "enableOperationTracer", false);
        }
        if (AgentPerception.ReadBool(args, "clearTracer", false))
        {
            ModOperationTracer.Shared.Reset();
        }

        return CaptureStatusJson();
    }

    private static JsonObject DropClientSocket()
    {
        if (!RimCoopSession.IsMirrorClient || RimCoopSession.ClientConnection == null)
            return AgentHttpMcpServer.ErrorJson("drop_client_socket requires an active Mirror Client connection.");
        int prevGen = RimCoopSession.ClientConnection.ActiveGeneration;
        RimCoopSession.ClientConnection.Reconnect();
        return new JsonObject
        {
            ["ok"] = true,
            ["droppedGeneration"] = prevGen,
            ["resumeKey"] = RimCoopSession.CurrentClientResumeKey.ToString("N")
        };
    }

    private static JsonObject InjectClientDrift(JsonObject args)
    {
        if (!RimCoopSession.IsMirrorClient || !MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorWorldBootstrap.IsMirrorWorldReady)
        {
            return AgentHttpMcpServer.ErrorJson(
                "inject_client_drift is restricted to a ready Mirror Client so Host authoritative state is never mutated.");
        }

        var map = AgentPerception.ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");

        string driftKind = AgentPerception.ReadString(args, "driftKind", "comp_value").Trim().ToLowerInvariant();
        int requestedId = AgentPerception.ReadEntityId(args, "thingId", "pawnId");

        // Ensure current selection does not suppress T2-01 / T2-02 repair on the target
        if (AgentPerception.ReadBool(args, "clearSelection", true))
            Find.Selector?.ClearSelection();

        var beforeMap = SectorIntegrityReconciler.Shared
            .CaptureSectorDigests(map, SectorIntegrityReconciler.AllSectorsIndex)
            .ToDictionary(static d => d.ThingId);

        Thing? mutatedThing = null;
        string detail = string.Empty;

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            switch (driftKind)
            {
                case "pawn_inventory":
                    (mutatedThing, detail) = TryInjectPawnInventoryDrift(map, requestedId);
                    break;
                case "pawn_health":
                    (mutatedThing, detail) = TryInjectPawnHealthDrift(map, requestedId);
                    break;
                case "comp_value":
                    (mutatedThing, detail) = TryInjectCompValueDrift(map, requestedId, beforeMap);
                    break;
                case "comp_ref":
                    (mutatedThing, detail) = TryInjectCompReferenceDrift(map, requestedId, beforeMap);
                    break;
                case "missing_thing":
                    (mutatedThing, detail) = TryInjectMissingThingDrift(map, requestedId);
                    break;
            }
        });

        if (mutatedThing == null)
        {
            return AgentHttpMcpServer.ErrorJson(
                string.IsNullOrEmpty(detail)
                    ? $"Could not find a suitable spawned target on map {map.uniqueID} for driftKind='{driftKind}'."
                    : detail);
        }

        var afterMap = SectorIntegrityReconciler.Shared
            .CaptureSectorDigests(map, SectorIntegrityReconciler.AllSectorsIndex)
            .ToDictionary(static d => d.ThingId);

        beforeMap.TryGetValue(mutatedThing.thingIDNumber, out var beforeDigest);
        bool existsAfter = afterMap.TryGetValue(mutatedThing.thingIDNumber, out var afterDigest);
        bool digestChanged = !existsAfter ||
                             beforeDigest.HoldingHash != afterDigest.HoldingHash ||
                             beforeDigest.HealthHash != afterDigest.HealthHash ||
                             beforeDigest.CompValueHash != afterDigest.CompValueHash ||
                             beforeDigest.ReferenceHash != afterDigest.ReferenceHash;

        return new JsonObject
        {
            ["ok"] = true,
            ["driftKind"] = driftKind,
            ["mapId"] = map.uniqueID,
            ["thingId"] = mutatedThing.thingIDNumber,
            ["defName"] = mutatedThing.def?.defName ?? string.Empty,
            ["detail"] = detail,
            ["digestChangedOnClient"] = digestChanged,
            ["existsAfterOnClient"] = existsAfter,
            ["probesSentBaseline"] = SectorIntegrityReconciler.Shared.ProbesSent,
            ["mismatchesDetectedBaseline"] = SectorIntegrityReconciler.Shared.MismatchesDetected,
            ["repairOpsAppliedBaseline"] = TargetedIntegrityRepairer.Shared.RepairOpsApplied
        };
    }

    private static (Thing? Target, string Detail) TryInjectPawnInventoryDrift(Map map, int requestedId)
    {
        var candidates = new List<Pawn>();
        if (requestedId > 0 && AgentPerception.FindPawn(map, requestedId) is { Spawned: true } explicitPawn)
        {
            candidates.Add(explicitPawn);
        }
        else if (map.mapPawns?.FreeColonistsSpawned != null)
        {
            candidates.AddRange(map.mapPawns.FreeColonistsSpawned);
        }

        foreach (var pawn in candidates)
        {
            var inv = pawn.inventory?.innerContainer;
            if (inv == null) continue;
            if (inv.Count > 0 && inv[0] != null)
            {
                var item = inv[0];
                if (item.stackCount > 1)
                {
                    int before = item.stackCount;
                    item.stackCount = before - 1;
                    return (pawn, $"Decremented client-local inventory item '{item.def?.defName}' ({item.thingIDNumber}) stackCount {before}->{item.stackCount}.");
                }
                inv.Remove(item);
                return (pawn, $"Removed client-local inventory item '{item.def?.defName}' ({item.thingIDNumber}) from pawn {pawn.thingIDNumber}.");
            }

            var silverDef = ThingDefOf.Silver ?? DefDatabase<ThingDef>.GetNamedSilentFail("WoodLog");
            if (silverDef != null)
            {
                var ghostItem = ThingMaker.MakeThing(silverDef);
                ghostItem.thingIDNumber = 1_900_000_000 + (pawn.thingIDNumber % 100_000);
                ghostItem.stackCount = 1;
                if (inv.TryAdd(ghostItem, canMergeWithExistingStacks: false))
                    return (pawn, $"Inserted client-local phantom inventory item '{silverDef.defName}' ({ghostItem.thingIDNumber}) into pawn {pawn.thingIDNumber}.");
            }
        }
        return (null, "No spawned colonist with accessible inventory container found.");
    }

    private static (Thing? Target, string Detail) TryInjectPawnHealthDrift(Map map, int requestedId)
    {
        var candidates = new List<Pawn>();
        if (requestedId > 0 && AgentPerception.FindPawn(map, requestedId) is { Spawned: true, Dead: false } explicitPawn)
        {
            candidates.Add(explicitPawn);
        }
        else if (map.mapPawns?.FreeColonistsSpawned != null)
        {
            candidates.AddRange(map.mapPawns.FreeColonistsSpawned.Where(static p => !p.Dead));
        }

        var bruiseDef = DefDatabase<HediffDef>.GetNamedSilentFail("Bruise")
                        ?? DefDatabase<HediffDef>.GetNamedSilentFail("Cut")
                        ?? HediffDefOf.Anesthetic;
        foreach (var pawn in candidates)
        {
            if (pawn.health?.hediffSet == null || bruiseDef == null) continue;
            var part = pawn.RaceProps?.body?.corePart;
            var hediff = HediffMaker.MakeHediff(bruiseDef, pawn, part);
            hediff.Severity = 1.5f;
            pawn.health.hediffSet.hediffs.Add(hediff);
            pawn.health.hediffSet.DirtyCache();
            return (pawn, $"Added client-local benign hediff '{bruiseDef.defName}' (severity=1.5) to pawn {pawn.thingIDNumber} without Host mutation.");
        }
        return (null, "No spawned living colonist found for pawn_health drift.");
    }

    private static (Thing? Target, string Detail) TryInjectCompValueDrift(
        Map map,
        int requestedId,
        Dictionary<int, EntityIntegrityDigest> beforeDigests)
    {
        var all = map.listerThings?.AllThings;
        if (all == null) return (null, "Map listerThings unavailable.");

        IEnumerable<Thing> pool = requestedId > 0
            ? all.Where(t => t != null && t.Spawned && t.thingIDNumber == requestedId)
            : all.Where(static t => t is Building { Spawned: true }).Concat(all.Where(static t => t is ThingWithComps { Spawned: true } and not Pawn));

        foreach (var thing in pool)
        {
            if (thing is not ThingWithComps twc || twc.AllComps == null) continue;

            if (twc.GetComp<CompFlickable>() is { } flick && FlickableSwitchField != null)
            {
                bool cur = (bool)(FlickableSwitchField.GetValue(flick) ?? true);
                FlickableSwitchField.SetValue(flick, !cur);
                if (DidCompDigestChange(map, twc.thingIDNumber, beforeDigests))
                    return (twc, $"Flipped client-local CompFlickable.switchOnInt {cur}->{!cur} on {twc.def?.defName} ({twc.thingIDNumber}).");
                FlickableSwitchField.SetValue(flick, cur);
            }
            if (twc.GetComp<CompBreakdownable>() is { } bd && BreakdownableBrokenField != null)
            {
                bool cur = (bool)(BreakdownableBrokenField.GetValue(bd) ?? false);
                BreakdownableBrokenField.SetValue(bd, !cur);
                if (DidCompDigestChange(map, twc.thingIDNumber, beforeDigests))
                    return (twc, $"Flipped client-local CompBreakdownable.brokenDown {cur}->{!cur} on {twc.def?.defName} ({twc.thingIDNumber}).");
                BreakdownableBrokenField.SetValue(bd, cur);
            }
            if (twc.GetComp<CompRefuelable>() is { } refuel && RefuelableFuelField != null)
            {
                float cur = (float)(RefuelableFuelField.GetValue(refuel) ?? 0f);
                float next = cur > 5f ? Math.Max(0f, cur - 5f) : cur + 5f;
                RefuelableFuelField.SetValue(refuel, next);
                if (DidCompDigestChange(map, twc.thingIDNumber, beforeDigests))
                    return (twc, $"Perturbed client-local CompRefuelable.fuel {cur:F2}->{next:F2} on {twc.def?.defName} ({twc.thingIDNumber}).");
                RefuelableFuelField.SetValue(refuel, cur);
            }
            if (twc.GetComp<CompPowerBattery>() is { } bat && BatteryStoredEnergyField != null)
            {
                float cur = (float)(BatteryStoredEnergyField.GetValue(bat) ?? 0f);
                float next = cur > 20f ? cur - 20f : cur + 20f;
                BatteryStoredEnergyField.SetValue(bat, next);
                if (DidCompDigestChange(map, twc.thingIDNumber, beforeDigests))
                    return (twc, $"Perturbed client-local CompPowerBattery.storedEnergy {cur:F2}->{next:F2} on {twc.def?.defName} ({twc.thingIDNumber}).");
                BatteryStoredEnergyField.SetValue(bat, cur);
            }

            // Universal fallback: reflect directly over SectorIntegrityReconciler's Scribe-persisted FieldInfo[] for any mod/vanilla ThingComp
            for (int ci = 0; ci < twc.AllComps.Count; ci++)
            {
                var comp = twc.AllComps[ci];
                if (comp == null) continue;
                var persistedFields = SectorIntegrityReconciler.GetPersistedDigestFields(comp.GetType());
                for (int fi = 0; fi < persistedFields.Length; fi++)
                {
                    var field = persistedFields[fi];
                    if (TryPerturbPersistedValueField(comp, field, out object? prevVal, out string changeDesc))
                    {
                        if (DidCompDigestChange(map, twc.thingIDNumber, beforeDigests))
                            return (twc, $"Perturbed client-local {comp.GetType().Name}.{field.Name} ({changeDesc}) on {twc.def?.defName} ({twc.thingIDNumber}).");
                        field.SetValue(comp, prevVal);
                    }
                }
            }
        }
        return (null, "No spawned ThingWithComps with a mutable Scribe-persisted value field found.");
    }

    private static bool TryPerturbPersistedValueField(ThingComp comp, FieldInfo field, out object? previousValue, out string changeDesc)
    {
        previousValue = null;
        changeDesc = string.Empty;
        Type ft = field.FieldType;
        if (typeof(Thing).IsAssignableFrom(ft) ||
            (typeof(ILoadReferenceable).IsAssignableFrom(ft) && !typeof(Def).IsAssignableFrom(ft)))
        {
            return false;
        }
        try
        {
            previousValue = field.GetValue(comp);
            switch (previousValue)
            {
                case bool b:
                    field.SetValue(comp, !b);
                    changeDesc = $"{b}->{!b}";
                    return true;
                case int iv:
                    int nextI = iv == 0 ? 7 : iv + 7;
                    field.SetValue(comp, nextI);
                    changeDesc = $"{iv}->{nextI}";
                    return true;
                case long lv:
                    long nextL = lv == 0 ? 7L : lv + 7L;
                    field.SetValue(comp, nextL);
                    changeDesc = $"{lv}->{nextL}";
                    return true;
                case float fv:
                    float nextF = fv > 10f ? fv - 5.5f : fv + 5.5f;
                    field.SetValue(comp, nextF);
                    changeDesc = $"{fv:F2}->{nextF:F2}";
                    return true;
                case string sv:
                    string nextS = sv + "_drift";
                    field.SetValue(comp, nextS);
                    changeDesc = $"'{sv}'->'{nextS}'";
                    return true;
                case Enum ev:
                    var values = Enum.GetValues(ft);
                    if (values.Length > 1)
                    {
                        for (int i = 0; i < values.Length; i++)
                        {
                            object? candidate = values.GetValue(i);
                            if (candidate != null && !Equals(candidate, ev))
                            {
                                field.SetValue(comp, candidate);
                                changeDesc = $"{ev}->{candidate}";
                                return true;
                            }
                        }
                    }
                    return false;
                default:
                    if (ft == typeof(string) && previousValue == null)
                    {
                        field.SetValue(comp, "drift");
                        changeDesc = "null->'drift'";
                        return true;
                    }
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static (Thing? Target, string Detail) TryInjectCompReferenceDrift(
        Map map,
        int requestedId,
        Dictionary<int, EntityIntegrityDigest> beforeDigests)
    {
        var all = map.listerThings?.AllThings;
        if (all == null) return (null, "Map listerThings unavailable.");
        var anyColonist = map.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();

        IEnumerable<Thing> pool = requestedId > 0
            ? all.Where(t => t != null && t.Spawned && t.thingIDNumber == requestedId)
            : all.Where(static t => t is Building { Spawned: true });

        foreach (var thing in pool)
        {
            if (thing is not ThingWithComps twc || twc.AllComps == null) continue;

            if (twc.GetComp<CompAssignableToPawn>() is { } assignable &&
                AssignablePawnsField?.GetValue(assignable) is List<Pawn> assigned)
            {
                if (assigned.Count > 0)
                {
                    var removed = assigned[0];
                    assigned.Clear();
                    if (DidRefDigestChange(map, twc.thingIDNumber, beforeDigests))
                        return (twc, $"Cleared client-local CompAssignableToPawn reference (was pawn {removed?.thingIDNumber}) on {twc.def?.defName} ({twc.thingIDNumber}).");
                    if (removed != null) assigned.Add(removed);
                }
                else if (anyColonist != null)
                {
                    assigned.Add(anyColonist);
                    if (DidRefDigestChange(map, twc.thingIDNumber, beforeDigests))
                        return (twc, $"Added client-local CompAssignableToPawn bogus reference to pawn {anyColonist.thingIDNumber} on {twc.def?.defName} ({twc.thingIDNumber}).");
                    assigned.Clear();
                }
            }

            if (twc.GetComp<CompAffectedByFacilities>() is { } fac &&
                AffectedFacilitiesField?.GetValue(fac) is List<Thing> linked &&
                linked.Count > 0)
            {
                var snapshot = linked.ToList();
                linked.Clear();
                if (DidRefDigestChange(map, twc.thingIDNumber, beforeDigests))
                    return (twc, $"Cleared {snapshot.Count} client-local CompAffectedByFacilities reference(s) on {twc.def?.defName} ({twc.thingIDNumber}).");
                linked.AddRange(snapshot);
            }

            // Universal fallback: reflect over any Scribe-persisted Thing / List<Thing> reference field on any mod/vanilla ThingComp
            for (int ci = 0; ci < twc.AllComps.Count; ci++)
            {
                var comp = twc.AllComps[ci];
                if (comp == null) continue;
                var persistedFields = SectorIntegrityReconciler.GetPersistedDigestFields(comp.GetType());
                for (int fi = 0; fi < persistedFields.Length; fi++)
                {
                    var field = persistedFields[fi];
                    if (typeof(Thing).IsAssignableFrom(field.FieldType))
                    {
                        object? prevRef = field.GetValue(comp);
                        if (prevRef is Thing oldThing)
                        {
                            field.SetValue(comp, null);
                            if (DidRefDigestChange(map, twc.thingIDNumber, beforeDigests))
                                return (twc, $"Cleared client-local {comp.GetType().Name}.{field.Name} Thing reference (was {oldThing.thingIDNumber}) on {twc.def?.defName} ({twc.thingIDNumber}).");
                            field.SetValue(comp, prevRef);
                        }
                        else
                        {
                            var match = all.FirstOrDefault(t => t != null && t.Spawned && t != twc && field.FieldType.IsInstanceOfType(t));
                            if (match != null)
                            {
                                field.SetValue(comp, match);
                                if (DidRefDigestChange(map, twc.thingIDNumber, beforeDigests))
                                    return (twc, $"Assigned bogus client-local {comp.GetType().Name}.{field.Name} reference to {match.thingIDNumber} on {twc.def?.defName} ({twc.thingIDNumber}).");
                                field.SetValue(comp, null);
                            }
                        }
                    }
                }
            }
        }
        return (null, "No spawned building with a mutable Scribe-persisted Thing reference found.");
    }

    private static (Thing? Target, string Detail) TryInjectMissingThingDrift(Map map, int requestedId)
    {
        var all = map.listerThings?.AllThings;
        if (all == null) return (null, "Map listerThings unavailable.");

        Thing? candidate = null;
        if (requestedId > 0)
        {
            candidate = all.FirstOrDefault(t => t != null && t.Spawned && t is not Pawn && t.thingIDNumber == requestedId);
        }
        else
        {
            candidate = all.FirstOrDefault(static t =>
                t != null && t.Spawned && t is not Pawn &&
                t.def?.category == ThingCategory.Item)
                ?? all.FirstOrDefault(static t =>
                    t != null && t.Spawned && t is Building && t is not Building_Door);
        }

        if (candidate == null)
            return (null, "No suitable non-pawn spawned item/building found to locally despawn.");

        IntVec3 pos = candidate.Position;
        candidate.DeSpawn(DestroyMode.Vanish);
        return (candidate, $"DeSpawned '{candidate.def?.defName}' ({candidate.thingIDNumber}) locally on Client at [{pos.x},{pos.z}] without notifying Host.");
    }

    private static bool DidCompDigestChange(Map map, int thingId, Dictionary<int, EntityIntegrityDigest> before)
    {
        if (!before.TryGetValue(thingId, out var prev)) return false;
        var cur = SectorIntegrityReconciler.Shared
            .CaptureSectorDigests(map, SectorIntegrityReconciler.AllSectorsIndex)
            .FirstOrDefault(d => d.ThingId == thingId);
        return cur.ThingId == thingId && cur.CompValueHash != prev.CompValueHash;
    }

    private static bool DidRefDigestChange(Map map, int thingId, Dictionary<int, EntityIntegrityDigest> before)
    {
        if (!before.TryGetValue(thingId, out var prev)) return false;
        var cur = SectorIntegrityReconciler.Shared
            .CaptureSectorDigests(map, SectorIntegrityReconciler.AllSectorsIndex)
            .FirstOrDefault(d => d.ThingId == thingId);
        return cur.ThingId == thingId && cur.ReferenceHash != prev.ReferenceHash;
    }

    private static JsonObject InjectFeatureFault(JsonObject args)
    {
        string mode = AgentPerception.ReadString(args, "mode", "component_ongui").Trim().ToLowerInvariant();
        int throwCount = Math.Clamp(AgentPerception.ReadInt(args, "throwCount", 3), 1, 20);
        bool persistent = AgentPerception.ReadBool(args, "persistent", false);

        if (mode == "side_effect_guard")
        {
            long nowMs = Environment.TickCount64;
            string session = Math.Max(1L, RimCoopSession.HostEpoch).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var key = new FeatureFaultKey(
                session,
                RimCoopSession.IsHost ? FeatureFaultRole.Host : FeatureFaultRole.Client,
                "rimcoop.agent.test",
                "RimCoop.Agent.SyntheticSideEffectFeature",
                "MutatingOrder",
                "command-apply");

            int executions = 0;
            bool firstOk = FeatureFaultRegistry.Shared.Execute(
                key,
                FeatureFaultOperation.MayHaveExecuted,
                nowMs,
                () =>
                {
                    executions++;
                    throw new InvalidOperationException("[RimCoop.AgentTest] Simulated mid-mutation failure");
                },
                out string? firstRejection);

            bool secondAttempted = false;
            bool secondOk = FeatureFaultRegistry.Shared.Execute(
                key,
                FeatureFaultOperation.MayHaveExecuted,
                nowMs + 5_000,
                () => { secondAttempted = true; executions++; },
                out string? secondRejection);

            return new JsonObject
            {
                ["ok"] = true,
                ["mode"] = mode,
                ["executions"] = executions,
                ["firstOk"] = firstOk,
                ["firstRejection"] = firstRejection ?? string.Empty,
                ["replayedOnSecondCallAfterCooldown"] = secondAttempted,
                ["secondOk"] = secondOk,
                ["secondRejection"] = secondRejection ?? string.Empty,
                ["activeIsolatedFaultCount"] = FeatureFaultRegistry.Shared.ActiveIsolatedCount(nowMs)
            };
        }

        string capability = mode == "component_update" ? "ComponentUpdate" : "ComponentOnGUI";
        string targetTypeName = AgentPerception.ReadString(args, "targetTypeName", "").Trim();
        if (string.IsNullOrEmpty(targetTypeName))
        {
            targetTypeName = ResolveLiveComponentTypeName(capability == "ComponentUpdate");
        }
        if (string.IsNullOrEmpty(targetTypeName))
        {
            return AgentHttpMcpServer.ErrorJson(
                $"No active component found for capability='{capability}'. Pass targetTypeName explicitly or use mode='component_ongui'.");
        }

        string hookKey = $"{targetTypeName}|{capability}";
        lock (FaultGate)
        {
            ArmedFaults[hookKey] = new ArmedComponentFault
            {
                TargetTypeName = targetTypeName,
                Capability = capability,
                RemainingThrows = throwCount,
                Persistent = persistent,
                TriggeredCount = 0
            };
            MirrorClientPatches.TestModeComponentFaultHook = OnMirrorComponentHook;
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["mode"] = mode,
            ["targetTypeName"] = targetTypeName,
            ["capability"] = capability,
            ["throwCount"] = throwCount,
            ["persistent"] = persistent
        };
    }

    private static JsonObject ClearFeatureFault(JsonObject args)
    {
        string targetTypeName = AgentPerception.ReadString(args, "targetTypeName", "").Trim();
        int removed = 0;
        lock (FaultGate)
        {
            if (string.IsNullOrEmpty(targetTypeName))
            {
                removed = ArmedFaults.Count;
                ArmedFaults.Clear();
            }
            else
            {
                foreach (string k in ArmedFaults.Keys.Where(k => k.StartsWith(targetTypeName + "|", StringComparison.Ordinal)).ToArray())
                {
                    if (ArmedFaults.Remove(k)) removed++;
                }
            }
            if (ArmedFaults.Count == 0)
                MirrorClientPatches.TestModeComponentFaultHook = null;
        }

        if (AgentPerception.ReadBool(args, "resetRegistry", false))
        {
            FeatureFaultRegistry.Shared.Reset();
            FeatureFaultOverlay.Clear();
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["disarmedCount"] = removed,
            ["activeIsolatedFaultCount"] = FeatureFaultRegistry.Shared.ActiveIsolatedCount(Environment.TickCount64)
        };
    }

    private static void OnMirrorComponentHook(Type compType, string capability)
    {
        string typeName = compType.FullName ?? compType.Name;
        string hookKey = $"{typeName}|{capability}";
        bool shouldThrow = false;
        lock (FaultGate)
        {
            if (ArmedFaults.TryGetValue(hookKey, out var armed))
            {
                if (armed.Persistent || armed.RemainingThrows > 0)
                {
                    if (!armed.Persistent)
                        armed.RemainingThrows--;
                    armed.TriggeredCount++;
                    shouldThrow = true;
                }
                if (!armed.Persistent && armed.RemainingThrows <= 0)
                {
                    ArmedFaults.Remove(hookKey);
                    if (ArmedFaults.Count == 0)
                        MirrorClientPatches.TestModeComponentFaultHook = null;
                }
            }
        }

        if (shouldThrow)
        {
            throw new InvalidOperationException($"[RimCoop.AgentTest] Injected {capability} fault on {typeName}");
        }
    }

    private static string ResolveLiveComponentTypeName(bool requireNonCoreModType)
    {
        var mapComps = Find.CurrentMap?.components;
        if (mapComps != null)
        {
            for (int i = 0; i < mapComps.Count; i++)
            {
                var c = mapComps[i];
                if (c == null) continue;
                var ct = c.GetType();
                if (!requireNonCoreModType || ThingScribeSerializer.IsNonCoreModType(ct))
                    return ct.FullName ?? ct.Name;
            }
        }

        var gameComps = Current.Game?.components;
        if (gameComps != null)
        {
            for (int i = 0; i < gameComps.Count; i++)
            {
                var c = gameComps[i];
                if (c == null) continue;
                var ct = c.GetType();
                if (!requireNonCoreModType || ThingScribeSerializer.IsNonCoreModType(ct))
                    return ct.FullName ?? ct.Name;
            }
        }
        return string.Empty;
    }

    public static JsonObject ScanSliderGizmoCandidates(JsonObject args)
    {
        var map = AgentPerception.ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");

        int limit = Math.Clamp(AgentPerception.ReadInt(args, "limit", 16), 1, 64);
        var items = new JsonArray();

        if (map.mapPawns?.AllPawnsSpawned != null)
        {
            foreach (var p in map.mapPawns.AllPawnsSpawned)
            {
                if (items.Count >= limit) break;
                if (p == null || !p.Spawned || p.Faction != Faction.OfPlayer) continue;
                AppendIfHasSliderGizmo(p, "pawn", items);
            }
        }

        if (items.Count < limit && map.listerBuildings?.allBuildingsColonist != null)
        {
            foreach (var b in map.listerBuildings.allBuildingsColonist)
            {
                if (items.Count >= limit) break;
                if (b == null || !b.Spawned) continue;
                AppendIfHasSliderGizmo(b, "building", items);
            }
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["mapId"] = map.uniqueID,
            ["count"] = items.Count,
            ["candidates"] = items
        };
    }

    private static void AppendIfHasSliderGizmo(Thing thing, string kind, JsonArray output)
    {
        try
        {
            foreach (var g in thing.GetGizmos())
            {
                if (g is Gizmo_Slider ||
                    (g != null && (g.GetType().Name.Contains("Slider", StringComparison.OrdinalIgnoreCase) ||
                                   g.GetType().Name.Contains("Entropy", StringComparison.OrdinalIgnoreCase) ||
                                   g.GetType().Name.Contains("Carrier", StringComparison.OrdinalIgnoreCase))))
                {
                    output.Add(new JsonObject
                    {
                        ["kind"] = kind,
                        ["thingId"] = thing.thingIDNumber,
                        ["defName"] = thing.def?.defName ?? string.Empty,
                        ["label"] = thing.LabelShortCap,
                        ["gizmoType"] = g.GetType().FullName ?? g.GetType().Name,
                        ["isGizmoSlider"] = g is Gizmo_Slider
                    });
                    return;
                }
            }
        }
        catch
        {
            // Ignore third-party GetGizmos faults during read-only scan
        }
    }

    private static readonly FieldInfo? GasGridDensityField =
        typeof(GasGrid).GetField("gasDensity", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GasGridEverAddedField =
        typeof(GasGrid).GetField("anyGasEverAdded", BindingFlags.Instance | BindingFlags.NonPublic);

    private static JsonObject SuppressClientInspect(JsonObject args)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            return AgentHttpMcpServer.ErrorJson("suppress_inspect is only valid on Mirror Client.");
        int thingId = AgentPerception.ReadInt(args, "thingId", -1);
        int durationMs = Math.Clamp(AgentPerception.ReadInt(args, "durationMs", 350), 50, 5000);
        if (thingId <= 0)
            return AgentHttpMcpServer.ErrorJson("thingId > 0 is required for suppress_inspect.");
        MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(thingId, durationMs);
        long nowMs = Environment.TickCount64;
        return new JsonObject
        {
            ["ok"] = true,
            ["thingId"] = thingId,
            ["durationMs"] = durationMs,
            ["isSuppressed"] = MirrorSyncRuntime.ClientApplier.IsInspectSuppressed(thingId, nowMs),
            ["deferredSuppressedCount"] = MirrorSyncRuntime.ClientApplier.DeferredSuppressedCount
        };
    }

    private static JsonObject NotifyHostRefresh(JsonObject args)
    {
        if (!RimCoopSession.IsHost)
            return AgentHttpMcpServer.ErrorJson("notify_host_refresh is only valid on Host.");
        var map = AgentPerception.ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");
        int thingId = AgentPerception.ReadInt(args, "thingId", -1);
        if (thingId <= 0)
            return AgentHttpMcpServer.ErrorJson("thingId > 0 is required.");
        Thing? target = null;
        var all = map.listerThings?.AllThings;
        if (all != null)
        {
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] != null && all[i].thingIDNumber == thingId)
                {
                    target = all[i];
                    break;
                }
            }
        }
        if (target == null || !target.Spawned)
            return AgentHttpMcpServer.ErrorJson($"Spawned Thing {thingId} not found on map {map.uniqueID}.");
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(target, map);
        return new JsonObject
        {
            ["ok"] = true,
            ["mapId"] = map.uniqueID,
            ["thingId"] = thingId,
            ["defName"] = target.def?.defName ?? string.Empty
        };
    }

    private static JsonObject HandleGasProbe(JsonObject args)
    {
        var map = AgentPerception.ResolveMap(args);
        if (map?.gasGrid is not { } grid)
            return AgentHttpMcpServer.ErrorJson("No active map with gasGrid.");

        string mode = AgentPerception.ReadString(args, "mode", "status").Trim().ToLowerInvariant();
        int cx = Math.Clamp(AgentPerception.ReadInt(args, "centerX", 128), 2, map.Size.x - 3);
        int cz = Math.Clamp(AgentPerception.ReadInt(args, "centerZ", 128), 2, map.Size.z - 3);

        if (mode is "add_sparse" or "add_dense" or "clear")
        {
            if (!RimCoopSession.IsHost)
                return AgentHttpMcpServer.ErrorJson($"gas_probe mode='{mode}' is only valid on Host.");

            if (mode == "clear")
            {
                if (GasGridDensityField?.GetValue(grid) is uint[] arr)
                    Array.Clear(arr, 0, arr.Length);
                GasGridEverAddedField?.SetValue(grid, false);
                grid.RecalculateEverHadGas();
                map.mapDrawer?.WholeMapChanged(MapMeshFlagDefOf.Gas);
            }
            else
            {
                int half = mode == "add_sparse" ? 1 : 9; // 3x3 = 9 cells (<=256 sparse) vs 19x19 = 361 cells (>256 dense)
                uint[]? arr = GasGridDensityField?.GetValue(grid) as uint[];
                for (int dz = -half; dz <= half; dz++)
                {
                    for (int dx = -half; dx <= half; dx++)
                    {
                        var cell = new IntVec3(cx + dx, 0, cz + dz);
                        if (!cell.InBounds(map) || cell.Impassable(map)) continue;
                        if (arr != null)
                        {
                            int idx = map.cellIndices.CellToIndex(cell);
                            if ((uint)idx < (uint)arr.Length)
                                arr[idx] = (arr[idx] & ~0xFFu) | 220u; // BlindSmoke byte
                        }
                        map.mapDrawer?.MapMeshDirty(cell, MapMeshFlagDefOf.Gas);
                    }
                }
                GasGridEverAddedField?.SetValue(grid, true);
                grid.RecalculateEverHadGas();
            }
        }

        int totalCells = map.cellIndices.NumGridCells;
        int nonZeroCells = 0;
        long densitySum = 0;
        for (int i = 0; i < totalCells; i++)
        {
            uint val = grid.GetDirect(i);
            if (val != 0)
            {
                nonZeroCells++;
                densitySum += val & 0xFFu;
            }
        }
        var boundary = new JsonObject();
        foreach (var (bx, bz) in new[] { (cx - 1, cz - 1), (cx, cz - 1), (cx - 1, cz), (cx, cz) })
        {
            var bc = new IntVec3(bx, 0, bz);
            if (bc.InBounds(map))
                boundary[$"{bx}_{bz}"] = grid.DensityAt(bc, GasType.BlindSmoke);
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["mode"] = mode,
            ["mapId"] = map.uniqueID,
            ["centerX"] = cx,
            ["centerZ"] = cz,
            ["nonZeroGasCells"] = nonZeroCells,
            ["blindSmokeDensitySum"] = densitySum,
            ["boundarySmokeDensities"] = boundary
        };
    }

    private static JsonObject HandleMapVfxProbe(JsonObject args)
    {
        var map = AgentPerception.ResolveMap(args);
        if (map == null || map.Disposed)
            return AgentHttpMcpServer.ErrorJson("No active map.");

        string mode = AgentPerception.ReadString(args, "mode", "status").Trim().ToLowerInvariant();
        int pawnId = AgentPerception.ReadInt(args, "pawnId", -1);
        string spellDefName = AgentPerception.ReadString(args, "spellDefName", string.Empty).Trim();

        const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        if (mode == "align_camera")
        {
            int cx = Math.Clamp(AgentPerception.ReadInt(args, "x", map.Size.x / 2), 1, map.Size.x - 2);
            int cz = Math.Clamp(AgentPerception.ReadInt(args, "z", map.Size.z / 2), 1, map.Size.z - 2);
            float rootSize = Math.Clamp(AgentPerception.ReadInt(args, "rootSize", 16), 8, 48);
            bool clearSelection = AgentPerception.ReadBool(args, "clearSelection", true);

            if (clearSelection)
                Find.Selector?.ClearSelection();

            if (Find.CameraDriver is { } cam)
            {
                cam.SetRootPosAndSize(new UnityEngine.Vector3(cx + 0.5f, 0f, cz + 0.5f), rootSize);
                if (cam.shaker != null)
                {
                    typeof(CameraShaker).GetField("curShakeMag", BF)?.SetValue(cam.shaker, 0f);
                }
            }

            return new JsonObject
            {
                ["ok"] = true,
                ["mode"] = "align_camera",
                ["x"] = cx,
                ["z"] = cz,
                ["rootSize"] = rootSize,
                ["selectionCleared"] = clearSelection
            };
        }

        if (mode == "teleport_pawn")
        {
            if (!RimCoopSession.IsHost)
                return AgentHttpMcpServer.ErrorJson("map_vfx_probe mode='teleport_pawn' is only valid on Host.");
            if (EntityLookup.FindThingOnMap(map, pawnId) is not Pawn tpPawn || !tpPawn.Spawned)
                return AgentHttpMcpServer.ErrorJson($"Spawned Pawn {pawnId} not found on map {map.uniqueID}.");
            int tx = Math.Clamp(AgentPerception.ReadInt(args, "x", tpPawn.Position.x), 2, map.Size.x - 3);
            int tz = Math.Clamp(AgentPerception.ReadInt(args, "z", tpPawn.Position.z), 2, map.Size.z - 3);
            var dest = new IntVec3(tx, 0, tz);
            if (!dest.Walkable(map))
                dest = CellFinder.StandableCellNear(dest, map, 5f);
            if (dest.IsValid && dest.InBounds(map))
            {
                tpPawn.pather?.StopDead();
                tpPawn.Position = dest;
                tpPawn.Notify_Teleported(endCurrentJob: true, resetTweenedPos: true);
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(tpPawn, map);
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["mode"] = "teleport_pawn",
                ["pawnId"] = pawnId,
                ["x"] = tpPawn.Position.x,
                ["z"] = tpPawn.Position.z
            };
        }

        if (mode is "refill_mana" or "grant_temp_spell" or "revoke_temp_spell")
        {
            if (!RimCoopSession.IsHost)
                return AgentHttpMcpServer.ErrorJson($"map_vfx_probe mode='{mode}' is only valid on Host.");
            if (EntityLookup.FindThingOnMap(map, pawnId) is not Pawn pawn)
                return AgentHttpMcpServer.ErrorJson($"Pawn {pawnId} not found on map {map.uniqueID}.");

            bool changed = false;
            bool wasNewlyAdded = false;
            float maxMana = 0f;

            if (pawn.AllComps != null)
            {
                foreach (var comp in pawn.AllComps)
                {
                    if (comp == null) continue;
                    var ct = comp.GetType();
                    if (ct.FullName == "ManaOdyssey.CompManaCast")
                    {
                        var maxProp = ct.GetProperty("MaxMana", BF);
                        var setMana = ct.GetMethod("SetMana", BF, null, [typeof(float)], null);
                        if (maxProp?.GetValue(comp) is float mm && setMana != null)
                        {
                            maxMana = mm;
                            setMana.Invoke(comp, [mm]);
                            changed = true;
                        }
                        if (ct.GetField("ready", BF)?.GetValue(comp) is System.Collections.IDictionary readyDict && readyDict.Count > 0)
                        {
                            readyDict.Clear();
                            changed = true;
                        }
                    }
                    else if (ct.FullName == "ManaOdyssey.Core.CompManaCore" &&
                             !string.IsNullOrEmpty(spellDefName) &&
                             mode is "grant_temp_spell" or "revoke_temp_spell")
                    {
                        var spellType = ct.Assembly.GetType("ManaOdyssey.SpellDef", throwOnError: false);
                        var spellDef = spellType != null ? GenDefDatabase.GetDefSilentFail(spellType, spellDefName) : null;
                        if (spellDef != null && ct.GetField("spells", BF)?.GetValue(comp) is System.Collections.IDictionary spellsDict)
                        {
                            if (mode == "grant_temp_spell")
                            {
                                wasNewlyAdded = !spellsDict.Contains(spellDef);
                                spellsDict[spellDef] = 5;
                                changed = true;
                            }
                            else if (spellsDict.Contains(spellDef))
                            {
                                spellsDict.Remove(spellDef);
                                changed = true;
                            }
                            ct.GetField("castable", BF)?.SetValue(comp, null);
                            ct.GetField("bonuses", BF)?.SetValue(comp, null);
                            ct.GetField("battle", BF)?.SetValue(comp, null);
                        }
                    }
                }
            }

            if (changed)
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, map);

            return new JsonObject
            {
                ["ok"] = true,
                ["mode"] = mode,
                ["pawnId"] = pawnId,
                ["spellDefName"] = spellDefName,
                ["wasNewlyAdded"] = wasNewlyAdded,
                ["maxMana"] = maxMana,
                ["changed"] = changed
            };
        }

        var channelsArr = new JsonArray();
        int totalActiveCustomVfx = 0;

        foreach (var adapter in MapVisualRegistry.All)
        {
            var comp = adapter.Resolve(map);
            var chObj = new JsonObject
            {
                ["channel"] = adapter.Channel,
                ["version"] = adapter.Version,
                ["typeName"] = adapter.Type.FullName ?? adapter.Type.Name,
                ["faulted"] = MapVisualRegistry.IsFaulted(adapter.Channel),
                ["presentOnMap"] = comp != null
            };

            var instancesArr = new JsonArray();
            if (comp != null)
            {
                var compType = comp.GetType();
                // Inspect primary List<T> field(s) on registered MapVisualAdapter components via reflection
                foreach (var lf in compType.GetFields(BF))
                {
                    if (!typeof(System.Collections.IList).IsAssignableFrom(lf.FieldType))
                        continue;
                    if (lf.Name is "delayed")
                        continue;
                    if (lf.GetValue(comp) is not System.Collections.IList list)
                        continue;

                    for (int i = 0; i < list.Count; i++)
                    {
                        var item = list[i];
                        if (item == null) continue;
                        var it = item.GetType();
                        bool dead = it.GetField("dead", BF)?.GetValue(item) is true;
                        bool over = it.GetField("over", BF)?.GetValue(item) is true;
                        bool unpaused = it.GetField("unpaused", BF)?.GetValue(item) is true;
                        if (dead || over || unpaused) continue;

                        var instObj = new JsonObject { ["listField"] = lf.Name };
                        if (it.GetField("id", BF)?.GetValue(item) is int idVal)
                            instObj["id"] = idVal;
                        if (it.GetField("def", BF)?.GetValue(item) is Def d)
                        {
                            instObj["defName"] = d.defName;
                            instObj["hasGround"] = d.GetType().GetField("ground", BF)?.GetValue(d) != null;
                            instObj["hasForm"] = d.GetType().GetField("form", BF)?.GetValue(d) != null;
                        }
                        if (it.GetField("pos", BF)?.GetValue(item) is UnityEngine.Vector3 pos)
                        {
                            instObj["x"] = Math.Round(pos.x, 2);
                            instObj["z"] = Math.Round(pos.z, 2);
                        }
                        if (it.GetField("attachedTo", BF)?.GetValue(item) is Thing anchor)
                            instObj["attachedToId"] = anchor.thingIDNumber;
                        if (it.GetField("standing", BF)?.GetValue(item) is bool st)
                            instObj["standing"] = st;
                        if (it.GetField("tinted", BF)?.GetValue(item) is bool ti)
                            instObj["tinted"] = ti;
                        if (it.GetField("fade", BF)?.GetValue(item) is float fd)
                            instObj["fade"] = Math.Round(fd, 3);
                        if (it.GetField("cuts", BF)?.GetValue(item) is System.Collections.ICollection cutsCol)
                            instObj["cutsCount"] = cutsCol.Count;
                        if (it.GetField("state", BF)?.GetValue(item) is { } stateObj)
                        {
                            var stType = stateObj.GetType();
                            if (stType.GetField("age", BF)?.GetValue(stateObj) is double age)
                                instObj["age"] = Math.Round(age, 3);
                            if (stType.GetField("scale", BF)?.GetValue(stateObj) is double sc)
                                instObj["scale"] = Math.Round(sc, 3);
                            if (stType.GetField("rot", BF)?.GetValue(stateObj) is double rot)
                                instObj["rot"] = Math.Round(rot, 2);
                            if (stType.GetField("level", BF)?.GetValue(stateObj) is int lvl)
                                instObj["level"] = lvl;
                        }
                        // ManaPresentationAdapter speeches / senses
                        if (it.GetField("run", BF)?.GetValue(item) is { } runObj)
                        {
                            var rt = runObj.GetType();
                            if (rt.GetField("spell", BF)?.GetValue(runObj) is Def sp)
                                instObj["spellDefName"] = sp.defName;
                            if (rt.GetField("caster", BF)?.GetValue(runObj) is Pawn cp)
                                instObj["casterId"] = cp.thingIDNumber;
                        }
                        instancesArr.Add(instObj);
                        totalActiveCustomVfx++;
                    }
                }
            }

            chObj["activeCount"] = instancesArr.Count;
            chObj["instances"] = instancesArr;
            channelsArr.Add(chObj);
        }

        int spawnedMotes = 0;
        int spawnedProjectiles = 0;
        var allThings = map.listerThings?.AllThings;
        if (allThings != null)
        {
            for (int i = 0; i < allThings.Count; i++)
            {
                var t = allThings[i];
                if (t is Mote) spawnedMotes++;
                else if (t is Projectile) spawnedProjectiles++;
            }
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["mode"] = "status",
            ["mapId"] = map.uniqueID,
            ["tick"] = Current.Game?.tickManager?.TicksGame ?? 0,
            ["totalActiveCustomVfx"] = totalActiveCustomVfx,
            ["spawnedMotes"] = spawnedMotes,
            ["spawnedProjectiles"] = spawnedProjectiles,
            ["channels"] = channelsArr
        };
    }

    private sealed class ActiveLatencyProbe
    {
        public int PawnId;
        public int MapId;
        public bool ExpectedDrafted;
        public long SentTimestamp;
        public long PrevSocketTimestamp;
        public long PrevPoseSocketTimestamp;
        public double LocalDispatchElapsedMs;
        public bool OptimisticPredictionArmed;
        public string TriggeredLabel = string.Empty;
        public int ClientFramesElapsed;
        public double? SocketInteractiveReplyMs;
        public string SocketReplyPacketType = string.Empty;
        public double? SocketAuthoritativePoseReplyMs;
        public double? IntentResolvedMainThreadMs;
        public double? StateConvergedMainThreadMs;
        public bool Completed;
        public bool TimedOut;
    }

    private static ActiveLatencyProbe? _activeLatencyProbe;

    internal static void OnMainThreadAfterNetworkPump()
    {
        var probe = _activeLatencyProbe;
        if (probe == null || probe.Completed)
            return;

        long nowTs = NetClock.Timestamp;
        probe.ClientFramesElapsed++;

        var conn = RimCoopSession.ClientConnection;
        if (conn != null && probe.SocketInteractiveReplyMs == null)
        {
            long sockTs = conn.LastInteractiveSocketReceiveTimestamp;
            if (sockTs > probe.PrevSocketTimestamp && sockTs >= probe.SentTimestamp)
            {
                probe.SocketInteractiveReplyMs = NetClock.ElapsedMs(probe.SentTimestamp, sockTs);
                probe.SocketReplyPacketType = conn.LastInteractiveSocketReceiveType.ToString();
            }
        }

        if (probe.IntentResolvedMainThreadMs == null && PredictionLedger.Shared.Count == 0)
        {
            probe.IntentResolvedMainThreadMs = NetClock.ElapsedMs(probe.SentTimestamp, nowTs);
        }

        if (probe.StateConvergedMainThreadMs == null)
        {
            var map = EntityLookup.FindMap(probe.MapId);
            if (map != null && EntityLookup.FindThingOnMap(map, probe.PawnId) is Pawn pawn &&
                pawn.drafter != null && pawn.drafter.Drafted == probe.ExpectedDrafted)
            {
                probe.StateConvergedMainThreadMs = NetClock.ElapsedMs(probe.SentTimestamp, nowTs);
                if (conn != null)
                {
                    long poseTs = conn.LastPawnPoseSocketReceiveTimestamp;
                    if (poseTs > probe.PrevPoseSocketTimestamp && poseTs >= probe.SentTimestamp)
                    {
                        probe.SocketAuthoritativePoseReplyMs = NetClock.ElapsedMs(probe.SentTimestamp, poseTs);
                    }
                }
            }
        }

        if (probe.StateConvergedMainThreadMs != null)
        {
            if (probe.SocketInteractiveReplyMs == null && conn != null)
            {
                long sockTs = conn.LastInteractiveSocketReceiveTimestamp;
                if (sockTs > probe.PrevSocketTimestamp && sockTs >= probe.SentTimestamp)
                {
                    probe.SocketInteractiveReplyMs = NetClock.ElapsedMs(probe.SentTimestamp, sockTs);
                    probe.SocketReplyPacketType = conn.LastInteractiveSocketReceiveType.ToString();
                }
            }
            probe.Completed = true;
            return;
        }

        if (NetClock.ElapsedMs(probe.SentTimestamp, nowTs) >= 3_000.0)
        {
            probe.TimedOut = true;
            probe.Completed = true;
        }
    }

    private static JsonObject HandleLatencyProbe(JsonObject args)
    {
        string mode = AgentPerception.ReadString(args, "mode", "collect").Trim().ToLowerInvariant();
        if (mode == "ping")
        {
            double beforeMs = RimCoopSession.ClientRttPreciseMs;
            bool sent = RimCoopSession.SendImmediateClientPing();
            return new JsonObject
            {
                ["ok"] = sent,
                ["mode"] = "ping",
                ["sent"] = sent,
                ["prevWireRttPreciseMs"] = Math.Round(beforeMs, 4),
                ["wireRttPreciseMs"] = Math.Round(RimCoopSession.ClientRttPreciseMs, 4),
                ["wireRttRoundedMs"] = RimCoopSession.ClientRttMs
            };
        }

        if (mode == "arm_draft_toggle")
        {
            if (!RimCoopSession.IsMirrorClient || RimCoopSession.ClientConnection == null || !MirrorWorldBootstrap.IsMirrorWorldReady)
                return AgentHttpMcpServer.ErrorJson("latency_probe arm_draft_toggle requires a ready Mirror Client.");

            var map = AgentPerception.ResolveMap(args);
            if (map == null)
                return AgentHttpMcpServer.ErrorJson("No active map.");

            int pawnId = AgentPerception.ReadEntityId(args, "pawnId", "thingId");
            if (EntityLookup.FindThingOnMap(map, pawnId) is not Pawn pawn || pawn.drafter == null)
                return AgentHttpMcpServer.ErrorJson($"Colonist Pawn {pawnId} with drafter not found on map.");

            Command_Toggle? draftCmd = null;
            foreach (var g in pawn.GetGizmos())
            {
                if (g is not Command_Toggle ct || ct.Disabled)
                    continue;
                if (ct.hotKey == KeyBindingDefOf.Command_ColonistDraft)
                {
                    draftCmd = ct;
                    break;
                }
                string lbl = (ct.defaultLabel ?? ct.Label ?? string.Empty).Trim();
                string dsc = (ct.defaultDesc ?? ct.Desc ?? string.Empty).Trim();
                if (lbl is "征召" or "解散" or "Draft" or "Undraft" ||
                    dsc.Contains("切换征召", StringComparison.OrdinalIgnoreCase) ||
                    dsc.Contains("Draft", StringComparison.OrdinalIgnoreCase))
                {
                    draftCmd = ct;
                    break;
                }
            }

            if (draftCmd == null)
                return AgentHttpMcpServer.ErrorJson($"Enabled Draft Command_Toggle not found on Pawn {pawnId}.");

            AgentPerception.EnsureActiveCurrentMap(map);
            Find.Selector?.ClearSelection();
            Find.Selector?.Select(pawn, playSound: false, forceDesignatorDeselect: false);

            bool beforeDrafted = pawn.drafter.Drafted;
            bool expectedDrafted = !beforeDrafted;
            var conn = RimCoopSession.ClientConnection;
            long prevSocketTs = conn.LastInteractiveSocketReceiveTimestamp;
            long prevPoseSocketTs = conn.LastPawnPoseSocketReceiveTimestamp;
            RimCoopSession.SendImmediateClientPing();

            long sentTs = NetClock.Timestamp;
            draftCmd.ProcessInput(new UnityEngine.Event { type = UnityEngine.EventType.MouseDown, button = 0 });
            double localDispatchMs = NetClock.ElapsedMs(sentTs, NetClock.Timestamp);
            bool optimisticArmed = PredictionLedger.Shared.Count > 0;

            var probe = new ActiveLatencyProbe
            {
                PawnId = pawn.thingIDNumber,
                MapId = map.uniqueID,
                ExpectedDrafted = expectedDrafted,
                SentTimestamp = sentTs,
                PrevSocketTimestamp = prevSocketTs,
                PrevPoseSocketTimestamp = prevPoseSocketTs,
                LocalDispatchElapsedMs = localDispatchMs,
                OptimisticPredictionArmed = optimisticArmed,
                TriggeredLabel = (draftCmd.defaultLabel ?? draftCmd.Label ?? string.Empty).Trim()
            };
            _activeLatencyProbe = probe;

            return new JsonObject
            {
                ["ok"] = true,
                ["mode"] = "arm_draft_toggle",
                ["pawnId"] = probe.PawnId,
                ["beforeDrafted"] = beforeDrafted,
                ["expectedDrafted"] = expectedDrafted,
                ["triggeredLabel"] = probe.TriggeredLabel,
                ["localDispatchElapsedMs"] = Math.Round(localDispatchMs, 4),
                ["optimisticPredictionArmed"] = optimisticArmed
            };
        }

        var cur = _activeLatencyProbe;
        if (cur == null)
        {
            return new JsonObject
            {
                ["ok"] = true,
                ["mode"] = "collect",
                ["armed"] = false,
                ["wireRttPreciseMs"] = Math.Round(RimCoopSession.ClientRttPreciseMs, 4),
                ["wireRttRoundedMs"] = RimCoopSession.ClientRttMs
            };
        }

        bool? actualDrafted = null;
        var curMap = EntityLookup.FindMap(cur.MapId);
        if (curMap != null && EntityLookup.FindThingOnMap(curMap, cur.PawnId) is Pawn curPawn && curPawn.drafter != null)
            actualDrafted = curPawn.drafter.Drafted;

        return new JsonObject
        {
            ["ok"] = true,
            ["mode"] = "collect",
            ["armed"] = true,
            ["completed"] = cur.Completed,
            ["timedOut"] = cur.TimedOut,
            ["pawnId"] = cur.PawnId,
            ["triggeredLabel"] = cur.TriggeredLabel,
            ["expectedDrafted"] = cur.ExpectedDrafted,
            ["actualDrafted"] = actualDrafted,
            ["simulatedRttMs"] = RimCoopSession.TestSimulatedClientRttMs,
            ["wireRttPreciseMs"] = Math.Round(RimCoopSession.ClientRttPreciseMs, 4),
            ["wireRttRoundedMs"] = RimCoopSession.ClientRttMs,
            ["localDispatchElapsedMs"] = Math.Round(cur.LocalDispatchElapsedMs, 4),
            ["optimisticPredictionArmed"] = cur.OptimisticPredictionArmed,
            ["socketInteractiveReplyMs"] = cur.SocketInteractiveReplyMs is double sMs ? Math.Round(sMs, 4) : null,
            ["socketReplyPacketType"] = cur.SocketReplyPacketType,
            ["socketAuthoritativePoseReplyMs"] = cur.SocketAuthoritativePoseReplyMs is double pMs ? Math.Round(pMs, 4) : null,
            ["intentResolvedMainThreadMs"] = cur.IntentResolvedMainThreadMs is double iMs ? Math.Round(iMs, 4) : null,
            ["stateConvergedMainThreadMs"] = cur.StateConvergedMainThreadMs is double cMs ? Math.Round(cMs, 4) : null,
            ["clientFramesElapsed"] = cur.ClientFramesElapsed
        };
    }

    private static JsonObject HandlePossessionProbe(JsonObject args)
    {
        string mode = AgentPerception.ReadString(args, "mode", "status").Trim().ToLowerInvariant();
        string moveDetail = string.Empty;
        bool moveOk = true;

        if (mode == "move")
        {
            float dx = args["dirX"] != null && float.TryParse(args["dirX"]!.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float px) ? px : 0f;
            float dz = args["dirZ"] != null && float.TryParse(args["dirZ"]!.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float pz) ? pz : 0f;
            int durationMs = AgentPerception.ReadInt(args, "durationMs", 1000);
            moveOk = DeclarativeStaticPossessionProvider.TryArmTestMoveInput(
                new UnityEngine.Vector3(dx, 0f, dz),
                durationMs,
                out moveDetail);
        }
        else if (mode == "stop")
        {
            moveOk = DeclarativeStaticPossessionProvider.TryArmTestMoveInput(
                UnityEngine.Vector3.zero,
                0L,
                out moveDetail);
        }

        bool active = DeclarativeStaticPossessionProvider.TryCaptureActiveAvatarDiagnostics(
            out int pawnId,
            out string pawnLabel,
            out IntVec3 cell,
            out UnityEngine.Vector3 drawPos,
            out int interactingDoorId,
            out UnityEngine.Rect gizmoBounds);

        UnityEngine.Rect pill = RimCoopStatusHud.ActivePillScreenRect;
        float topClearanceRight = RimCoopStatusHud.GetTopCornerClearanceY(isRightCorner: true);

        return new JsonObject
        {
            ["ok"] = moveOk,
            ["mode"] = mode,
            ["detail"] = moveDetail,
            ["hasActiveAvatar"] = active,
            ["pawnId"] = pawnId,
            ["pawnLabel"] = pawnLabel,
            ["cellX"] = active ? cell.x : null,
            ["cellZ"] = active ? cell.z : null,
            ["drawX"] = active ? Math.Round(drawPos.x, 3) : null,
            ["drawZ"] = active ? Math.Round(drawPos.z, 3) : null,
            ["interactingDoorId"] = interactingDoorId,
            ["screenWidthLogical"] = Verse.UI.screenWidth,
            ["screenHeightLogical"] = Verse.UI.screenHeight,
            ["uiScale"] = Math.Round((double)Prefs.UIScale, 3),
            ["topClearanceRightY"] = Math.Round((double)topClearanceRight, 2),
            ["statusPillRect"] = new JsonObject
            {
                ["x"] = Math.Round(pill.x, 2),
                ["y"] = Math.Round(pill.y, 2),
                ["width"] = Math.Round(pill.width, 2),
                ["height"] = Math.Round(pill.height, 2),
                ["xMax"] = Math.Round(pill.xMax, 2),
                ["yMax"] = Math.Round(pill.yMax, 2)
            },
            ["gizmoBounds"] = new JsonObject
            {
                ["x"] = Math.Round(gizmoBounds.x, 2),
                ["y"] = Math.Round(gizmoBounds.y, 2),
                ["width"] = Math.Round(gizmoBounds.width, 2),
                ["height"] = Math.Round(gizmoBounds.height, 2),
                ["xMax"] = Math.Round(gizmoBounds.xMax, 2),
                ["yMax"] = Math.Round(gizmoBounds.yMax, 2)
            }
        };
    }
}
