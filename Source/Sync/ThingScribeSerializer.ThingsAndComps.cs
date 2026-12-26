using System.Reflection;
using System.Text;
using System.Xml;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimCoop.Sync;

/// <summary>
/// ThingScribeSerializer Thing, Pawn, Corpse, ThingComp, and Job serialization, in-place KeepComps refresh lifecycle hooks, and pawn allegiance migration.
/// </summary>
public static partial class ThingScribeSerializer
{

    internal interface IThingRefreshLifecycleHook
    {
        void BeforeLoad(Thing existing, Map? spawnedMap, bool keepComps);
        void AfterLoad(Thing existing, Map? spawnedMap, bool keepComps);
    }

    private sealed class RefreshHookState
    {
        public int? DoorTicksSinceOpen;
        public bool? DoorPriorFreePassage;
        public bool? DoorPriorForbidden;
        public Pawn? PriorCorpseInnerPawn;
        public RotStage? PriorCorpseRotStage;
        public Pawn[]? PriorAssignedPawns;
        public List<(CompGlower Glower, bool Glows, ColorInt Color, float Radius)>? PriorGlowerStates;
        public List<(CompForbiddable Comp, bool Forbidden)>? PriorForbiddableStates;
        public List<(CompBiosculpterPod Pod, Pawn? PriorBiotuned)>? PriorBiosculpterBiotuned;
        public List<(CompHackable Comp, bool WasHacked)>? PriorHackableStates;
        public List<(Type CompType, FieldInfo Field, bool Value)>? PriorLocalVisualOverlayBools;
        public UnityEngine.Color PriorDrawColor;
        public UnityEngine.Color PriorDrawColorTwo;
        public ThingStyleDef? PriorStyleDef;
        public ColorDef? PriorPaintColorDef;
        public bool HasPriorAppearance;
    }

    private static readonly IThingRefreshLifecycleHook[] RefreshLifecycleHooks =
    [
        new DoorRefreshLifecycleHook(),
        new CorpseInnerPawnRefreshLifecycleHook(),
        new CompLifecycleRefreshHook()
    ];

    private sealed class DoorRefreshLifecycleHook : IThingRefreshLifecycleHook
    {
        public void BeforeLoad(Thing existing, Map? spawnedMap, bool keepComps)
        {
            if (_activeRefreshHookState == null) return;
            if (spawnedMap != null && existing is Building_Door door)
            {
                _activeRefreshHookState.DoorTicksSinceOpen = DoorTicksSinceOpenField != null
                    ? DoorTicksSinceOpenField.GetValue(door) as int?
                    : null;
                _activeRefreshHookState.DoorPriorFreePassage = door.FreePassage;
                _activeRefreshHookState.DoorPriorForbidden = door.TryGetComp<CompForbiddable>()?.Forbidden;
            }
            else
            {
                _activeRefreshHookState.DoorTicksSinceOpen = null;
                _activeRefreshHookState.DoorPriorFreePassage = null;
                _activeRefreshHookState.DoorPriorForbidden = null;
            }
        }

        public void AfterLoad(Thing existing, Map? spawnedMap, bool keepComps)
        {
            if (existing is not Building_Door doorAfter) return;
            if (_activeRefreshHookState?.DoorTicksSinceOpen is int ticks)
                DoorTicksSinceOpenField?.SetValue(doorAfter, ticks);
            if (spawnedMap != null && doorAfter.Spawned)
            {
                bool freeChanged = _activeRefreshHookState?.DoorPriorFreePassage is bool prevFree &&
                                   prevFree != doorAfter.FreePassage;
                bool forbChanged = _activeRefreshHookState?.DoorPriorForbidden is bool prevForb &&
                                   prevForb != (doorAfter.TryGetComp<CompForbiddable>()?.Forbidden ?? false);
                if (freeChanged || forbChanged)
                {
                    try { BuildingDoorClearReachabilityCacheMethod?.Invoke(doorAfter, new object[] { spawnedMap }); } catch (Exception faultEx1) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch1", faultEx1); }
                }
            }
        }
    }

    private sealed class CorpseInnerPawnRefreshLifecycleHook : IThingRefreshLifecycleHook
    {
        public void BeforeLoad(Thing existing, Map? spawnedMap, bool keepComps)
        {
            if (_activeRefreshHookState == null) return;
            Pawn? prior = existing is Corpse c ? c.InnerPawn : null;
            _activeRefreshHookState.PriorCorpseInnerPawn = prior;
            _activeRefreshHookState.PriorCorpseRotStage = existing is Corpse corpseBefore ? corpseBefore.GetRotStage() : null;
            if (prior != null)
            {
                if (prior.holdingOwner != null)
                {
                    try { prior.holdingOwner.Remove(prior); } catch (Exception faultEx2) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch2", faultEx2); }
                }
                RememberRecentlyDespawnedPawn(prior);
            }
        }

        public void AfterLoad(Thing existing, Map? spawnedMap, bool keepComps)
        {
            if (existing is Corpse corpseAfter)
            {
                if (corpseAfter.InnerPawn == null && _activeRefreshHookState?.PriorCorpseInnerPawn != null)
                    corpseAfter.InnerPawn = _activeRefreshHookState.PriorCorpseInnerPawn;
                if (corpseAfter.InnerPawn != null)
                {
                    try { ForgetRecentlyDespawnedPawn(corpseAfter.InnerPawn.GetUniqueLoadID()); } catch (Exception faultEx3) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch3", faultEx3); }
                    if (_activeRefreshHookState?.PriorCorpseRotStage is RotStage priorRot &&
                        corpseAfter.GetRotStage() != priorRot)
                    {
                        try { corpseAfter.RotStageChanged(); } catch (Exception faultEx4) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch4", faultEx4); }
                    }
                }
            }
        }
    }

    private sealed class CompLifecycleRefreshHook : IThingRefreshLifecycleHook
    {
        public void BeforeLoad(Thing existing, Map? spawnedMap, bool keepComps)
        {
            if (existing is not ThingWithComps twcBefore) return;
            if (_activeRefreshHookState != null &&
                twcBefore.GetComp<CompAssignableToPawn>() is { } priorAssignable &&
                priorAssignable.AssignedPawnsForReading is { Count: > 0 } priorAssigned)
            {
                _activeRefreshHookState.PriorAssignedPawns = priorAssigned.ToArray();
            }

            var oldComps = twcBefore.AllComps;
            if (_activeRefreshHookState != null && oldComps != null)
            {
                for (int i = 0; i < oldComps.Count; i++)
                {
                    var oc = oldComps[i];
                    if (oc is CompSubstructureFootprint && CompSubstructureFootprintDisplayField?.GetValue(oc) is bool subVal)
                    {
                        (_activeRefreshHookState.PriorLocalVisualOverlayBools ??= new List<(Type, FieldInfo, bool)>(2))
                            .Add((typeof(CompSubstructureFootprint), CompSubstructureFootprintDisplayField, subVal));
                    }
                    else if (oc is CompToggleDrawAffectedMeditationFoci && CompToggleMeditationFociEnabledField?.GetValue(oc) is bool medVal)
                    {
                        (_activeRefreshHookState.PriorLocalVisualOverlayBools ??= new List<(Type, FieldInfo, bool)>(2))
                            .Add((typeof(CompToggleDrawAffectedMeditationFoci), CompToggleMeditationFociEnabledField, medVal));
                    }
                }
            }
            if (spawnedMap == null || oldComps == null) return;
            if (keepComps)
            {
                for (int i = 0; i < oldComps.Count; i++)
                {
                    if (oldComps[i] is CompPower keptPower)
                        DetachCompPowerConnectorBeforeKeepRefresh(keptPower, spawnedMap);
                    if (oldComps[i] is CompGlower keptGlower && _activeRefreshHookState != null)
                    {
                        (_activeRefreshHookState.PriorGlowerStates ??= new List<(CompGlower, bool, ColorInt, float)>(2))
                            .Add((keptGlower, keptGlower.Glows, keptGlower.GlowColor, keptGlower.GlowRadius));
                    }
                    if (oldComps[i] is CompForbiddable keptForb && _activeRefreshHookState != null)
                    {
                        (_activeRefreshHookState.PriorForbiddableStates ??= new List<(CompForbiddable, bool)>(1))
                            .Add((keptForb, keptForb.Forbidden));
                    }
                    if (oldComps[i] is CompBiosculpterPod keptPod && _activeRefreshHookState != null)
                    {
                        (_activeRefreshHookState.PriorBiosculpterBiotuned ??= new List<(CompBiosculpterPod, Pawn?)>(1))
                            .Add((keptPod, CompBiosculpterPodBiotunedToField?.GetValue(keptPod) as Pawn));
                    }
                    if (oldComps[i] is CompHackable keptHack && _activeRefreshHookState != null)
                    {
                        (_activeRefreshHookState.PriorHackableStates ??= new List<(CompHackable, bool)>(1))
                            .Add((keptHack, keptHack.IsHacked));
                    }
                }
            }
            else
            {
                for (int i = 0; i < oldComps.Count; i++)
                {
                    var oldComp = oldComps[i];
                    if (oldComp == null) continue;
                    try { oldComp.PostDeSpawn(spawnedMap, DestroyMode.Vanish); } catch (Exception faultEx5) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch5", faultEx5); }
                    if (oldComp is CompPower oldPower)
                        CleanupOldCompPowerBeforeRefresh(oldPower, spawnedMap, existing);
                    if (oldComp is CompFacility oldFacility)
                        CleanupOldCompFacilityBeforeRefresh(oldFacility, existing);
                }
                spawnedMap.overlayDrawer?.DisposeHandle(twcBefore);
            }
        }

        public void AfterLoad(Thing existing, Map? spawnedMap, bool keepComps)
        {
            if (existing is not ThingWithComps twcAfter)
                return;

            var priorOverlays = _activeRefreshHookState?.PriorLocalVisualOverlayBools;
            var newComps = twcAfter.AllComps;
            if (priorOverlays != null && newComps != null)
            {
                for (int p = 0; p < priorOverlays.Count; p++)
                {
                    var (compType, field, priorVal) = priorOverlays[p];
                    for (int c = 0; c < newComps.Count; c++)
                    {
                        var nc = newComps[c];
                        if (nc != null && nc.GetType() == compType)
                        {
                            field.SetValue(nc, priorVal);
                            break;
                        }
                    }
                }
            }

            if (spawnedMap == null || !twcAfter.Spawned || newComps == null)
                return;

            bool hasGravFacility = false;
            if (keepComps)
            {
                var priorGlowers = _activeRefreshHookState?.PriorGlowerStates;
                var priorForbiddables = _activeRefreshHookState?.PriorForbiddableStates;
                var priorBiotuned = _activeRefreshHookState?.PriorBiosculpterBiotuned;
                var priorHackables = _activeRefreshHookState?.PriorHackableStates;
                for (int i = 0; i < newComps.Count; i++)
                {
                    var comp = newComps[i];
                    if (comp == null) continue;
                    if (comp is CompGravshipFacility)
                        hasGravFacility = true;
                    if (comp is CompPower keptPower)
                        ReconcileSpawnedCompPowerConnector(keptPower, spawnedMap);
                    if (comp is CompBreakdownable keptBreakdown)
                    {
                        var bdMgr = spawnedMap.GetComponent<BreakdownManager>();
                        if (bdMgr != null)
                        {
                            try
                            {
                                if (keptBreakdown.BrokenDown)
                                    bdMgr.Notify_BrokenDown(twcAfter);
                                else
                                    bdMgr.Notify_Repaired(twcAfter);
                            }
                            catch (Exception faultEx6) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch6", faultEx6); }
                        }
                    }
                    if (comp is CompPowerTrader keptPowerTrader)
                    {
                        try
                        {
                            if (keptPowerTrader.PowerOn)
                                CompPowerTraderStartSustainerMethod?.Invoke(keptPowerTrader, null);
                            else
                                CompPowerTraderEndSustainerMethod?.Invoke(keptPowerTrader, null);
                        }
                        catch (Exception faultEx7) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch7", faultEx7); }
                    }
                    if (comp is CompPowerPlant keptPowerPlant)
                    {
                        if (comp is CompPowerPlantWind keptWind)
                        {
                            try { CompPowerPlantWindRecalcBlockagesMethod?.Invoke(keptWind, null); } catch (Exception faultEx8) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch8", faultEx8); }
                        }
                        if (comp is CompPowerPlantSteam &&
                            spawnedMap.thingGrid?.ThingAt(twcAfter.Position, ThingDefOf.SteamGeyser) is Building_SteamGeyser geyser &&
                            twcAfter is Building steamBldg)
                        {
                            geyser.harvester = steamBldg;
                        }
                        try { keptPowerPlant.UpdateDesiredPowerOutput(); } catch (Exception faultEx9) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch9", faultEx9); }
                    }
                    if (comp is CompSchedule keptSchedule &&
                        keptSchedule.props != null &&
                        Current.Game?.tickManager != null &&
                        Current.Game.World?.grid != null)
                    {
                        try { keptSchedule.RecalculateAllowed(); } catch (Exception faultEx10) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch10", faultEx10); }
                    }
                    if (comp is CompHackable keptHackAfter)
                    {
                        bool hackChanged = true;
                        if (priorHackables != null)
                        {
                            for (int h = 0; h < priorHackables.Count; h++)
                            {
                                if (ReferenceEquals(priorHackables[h].Comp, keptHackAfter))
                                {
                                    hackChanged = priorHackables[h].WasHacked != keptHackAfter.IsHacked;
                                    break;
                                }
                            }
                        }
                        if (hackChanged)
                        {
                            try { twcAfter.DirtyMapMesh(spawnedMap); } catch (Exception faultEx11) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch11", faultEx11); }
                        }
                    }
                    if (comp is CompGlower keptGlower)
                    {
                        bool glowerChanged = true;
                        if (priorGlowers != null)
                        {
                            for (int g = 0; g < priorGlowers.Count; g++)
                            {
                                if (ReferenceEquals(priorGlowers[g].Glower, keptGlower))
                                {
                                    glowerChanged = priorGlowers[g].Glows != keptGlower.Glows ||
                                                    priorGlowers[g].Color != keptGlower.GlowColor ||
                                                    Math.Abs(priorGlowers[g].Radius - keptGlower.GlowRadius) > 0.001f;
                                    break;
                                }
                            }
                        }
                        if (glowerChanged)
                            ReconcileSpawnedCompGlower(keptGlower, spawnedMap);
                    }
                    if (comp is CompForbiddable keptForb && priorForbiddables != null)
                    {
                        for (int f = 0; f < priorForbiddables.Count; f++)
                        {
                            if (!ReferenceEquals(priorForbiddables[f].Comp, keptForb)) continue;
                            if (priorForbiddables[f].Forbidden != keptForb.Forbidden)
                            {
                                try
                                {
                                    if (keptForb.Forbidden)
                                    {
                                        spawnedMap.listerHaulables?.Notify_Forbidden(twcAfter);
                                        spawnedMap.listerMergeables?.Notify_Forbidden(twcAfter);
                                    }
                                    else
                                    {
                                        spawnedMap.listerHaulables?.Notify_Unforbidden(twcAfter);
                                        spawnedMap.listerMergeables?.Notify_Unforbidden(twcAfter);
                                    }
                                }
                                catch (Exception faultEx12) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch12", faultEx12); }
                            }
                            break;
                        }
                    }
                    if (comp is CompBiosculpterPod keptPod && priorBiotuned != null)
                    {
                        for (int b = 0; b < priorBiotuned.Count; b++)
                        {
                            if (!ReferenceEquals(priorBiotuned[b].Pod, keptPod)) continue;
                            var prevPawn = priorBiotuned[b].PriorBiotuned;
                            var curPawn = CompBiosculpterPodBiotunedToField?.GetValue(keptPod) as Pawn;
                            if (prevPawn != null && !ReferenceEquals(prevPawn, curPawn))
                            {
                                try { CompBiosculpterPod.BiotunedPods(prevPawn)?.Remove(keptPod); } catch (Exception faultEx13) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch13", faultEx13); }
                            }
                            break;
                        }
                    }
                    if (twcAfter is not Building_Bed)
                    {
                        if (comp is CompFacility keptFacility)
                        {
                            try { keptFacility.Notify_ThingChanged(); } catch (Exception faultExKeepFac) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.KeepFacilityRelink", faultExKeepFac); }
                        }
                        else if (comp is CompAffectedByFacilities keptAffected)
                        {
                            try { keptAffected.Notify_ThingChanged(); } catch (Exception faultExKeepAff) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.KeepAffectedRelink", faultExKeepAff); }
                        }
                    }
                    InvokeCompUpdateOverlaysIfPresent(comp);
                }
            }
            else
            {
                for (int i = 0; i < newComps.Count; i++)
                {
                    if (newComps[i] is CompGravshipFacility)
                        hasGravFacility = true;
                    try { newComps[i].PostSpawnSetup(respawningAfterLoad: true); } catch (Exception faultEx14) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch14", faultEx14); }
                    if (newComps[i] is CompPower refreshedPower)
                        ReconcileSpawnedCompPowerConnector(refreshedPower, spawnedMap);
                }
            }

            if (twcAfter is Building_GravEngine || hasGravFacility)
                RefreshMapGravshipFacilities(spawnedMap);
            if (twcAfter is Building_Bed bedAfter && bedAfter.Spawned)
            {
                try { bedAfter.NotifyRoomAssignedPawnsChanged(); } catch (Exception faultEx15) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch15", faultEx15); }
                try { bedAfter.TryGetComp<CompFacility>()?.Notify_ThingChanged(); } catch (Exception faultEx16) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch16", faultEx16); }
                try { bedAfter.TryGetComp<CompAffectedByFacilities>()?.Notify_ThingChanged(); } catch (Exception faultEx17) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch17", faultEx17); }
            }
            if (twcAfter is Building_Bookcase bookcaseAfter && bookcaseAfter.Spawned)
            {
                BuildingBookcaseCachedBeautyField?.SetValue(bookcaseAfter, -1f);
                try { bookcaseAfter.GetRoom()?.Notify_ContainedThingSpawnedOrDespawned(bookcaseAfter); } catch (Exception faultEx18) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch18", faultEx18); }
            }
            if (twcAfter is Building_TurretGun turretAfter && turretAfter.Spawned &&
                turretAfter.Top != null && turretAfter.CurrentTarget.IsValid)
            {
                try { turretAfter.Top.ForceFaceTarget(turretAfter.CurrentTarget); } catch (Exception faultEx19) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch19", faultEx19); }
            }
            if (twcAfter is Building_HoldingPlatform platformAfter)
            {
                RefreshHoldingPlatformVisualsAndHarvesters(platformAfter);
            }
            if (twcAfter is Building_GrowthVat vatAfter)
            {
                BuildingGrowthVatFetusEarlyGraphicField?.SetValue(vatAfter, null);
                BuildingGrowthVatFetusLateGraphicField?.SetValue(vatAfter, null);
            }
        }
    }

    internal static void RefreshHoldingPlatformVisualsAndHarvesters(
        Building_HoldingPlatform? platform,
        IReadOnlyList<Thing>? linkedFacilitiesOverride = null)
    {
        if (platform == null)
            return;

        BuildingHoldingPlatformTargetPointsField?.SetValue(platform, null);
        BuildingHoldingPlatformDefaultPointMappingField?.SetValue(platform, null);

        bool occupied = platform.innerContainer != null && platform.Occupied;
        if (occupied)
        {
            var attachPointsComp = platform.GetComp<CompAttachPoints>();
            if (attachPointsComp != null)
            {
                bool canBuildLiveGraphics =
                    PlayDataLoader.Loaded &&
                    attachPointsComp.points != null &&
                    platform.GetComp<CompEntityHolderPlatform>()?.Props != null &&
                    ShaderTypeDefOf.Cutout?.Shader != null &&
                    ShaderTypeDefOf.CutoutTiling?.Shader != null &&
                    Current.Game != null;
                if (canBuildLiveGraphics)
                {
                    object? targetPoints = BuildingHoldingPlatformTargetPawnAttachPointsProp?.GetValue(platform);
                    var built = targetPoints != null ? platform.BuildTargetPointMapping() : platform.DefaultPointMapping;
                    BuildingHoldingPlatformChainsField?.SetValue(platform, built);
                }
                else if (BuildingHoldingPlatformChainsField?.GetValue(platform) == null)
                {
                    BuildingHoldingPlatformChainsField?.SetValue(platform, new List<Building_HoldingPlatform.Chain>());
                }
            }
        }
        else
        {
            BuildingHoldingPlatformChainsField?.SetValue(platform, null);
        }

        if (platform.innerContainer == null)
            return;

        IReadOnlyList<Thing>? linkedFacilities = linkedFacilitiesOverride ??
            platform.GetComp<CompAffectedByFacilities>()?.LinkedFacilitiesListForReading;
        if (linkedFacilities == null)
            return;

        for (int i = 0; i < linkedFacilities.Count; i++)
        {
            Thing? linked = linkedFacilities[i];
            if (linked is Building_BioferriteHarvester bioHarv && BioferriteHarvesterRebuildCablesMethod != null)
            {
                if (BioferriteHarvesterInitializedField?.GetValue(bioHarv) is true)
                {
                    var rebuild = (Action)Delegate.CreateDelegate(typeof(Action), bioHarv, BioferriteHarvesterRebuildCablesMethod);
                    platform.innerContainer.OnContentsChanged -= rebuild;
                    platform.innerContainer.OnContentsChanged += rebuild;
                    if (bioHarv.CableConnection != null && bioHarv.FacilityComp != null)
                        rebuild();
                }
            }
            else if (linked is Building_Electroharvester electroHarv && ElectroharvesterRebuildCablesMethod != null)
            {
                if (ElectroharvesterInitializedField?.GetValue(electroHarv) is true)
                {
                    var rebuild = (Action)Delegate.CreateDelegate(typeof(Action), electroHarv, ElectroharvesterRebuildCablesMethod);
                    platform.innerContainer.OnContentsChanged -= rebuild;
                    platform.innerContainer.OnContentsChanged += rebuild;
                    if (electroHarv.CableConnection != null && electroHarv.Electroharvester != null)
                        rebuild();
                }
            }
        }
    }

    [ThreadStatic]
    private static ThingWithComps? _keepCompsTarget;

    /// <summary>
    /// Enabled once MirrorSyncPatches installs ThingWithComps_InitializeComps_Prefix so live
    /// TryRefreshThingInPlace preserves existing ThingComp instances in place (KeepComps),
    /// while unpatched standalone unit tests still exercise the full teardown/rebind fallback.
    /// </summary>
    public static bool IsKeepCompsPatchInstalled { get; set; }

    public static bool ThingWithComps_InitializeComps_Prefix(ThingWithComps __instance)
    {
        return !ReferenceEquals(__instance, _keepCompsTarget);
    }

    public static bool CanKeepCompsInPlace(ThingWithComps? twc)
    {
        if (twc == null)
            return false;

        var comps = twc.AllComps;
        var compProps = twc.def?.comps;
        if (comps == null || compProps == null || comps.Count == 0 || comps.Count != compProps.Count)
            return false;

        for (int i = 0; i < comps.Count; i++)
        {
            var comp = comps[i];
            var expectedType = compProps[i]?.compClass;
            if (comp == null || expectedType == null || comp.GetType() != expectedType)
                return false;
        }

        return true;
    }

    private const int MaxRecentlyDespawnedPawns = 256;
    private static readonly Dictionary<string, Pawn> RecentlyDespawnedPawns = new(StringComparer.Ordinal);
    private static readonly Queue<string> RecentlyDespawnedPawnOrder = new();
    private static readonly object RecentlyDespawnedLock = new();

    /// <summary>
    /// FIX-C13: Retains recently despawned Client Pawns so same-frame or next-packet IThingHolder spawns
    /// (such as Corpse.innerContainer, CryptosleepCasket, Grave, or Vehicle containers serialized by LookMode.Reference)
    /// resolve the exact live Pawn instance instead of producing empty/bugged containers.
    /// </summary>
    public static void RememberRecentlyDespawnedPawn(Pawn? pawn)
    {
        if (pawn == null || pawn.Discarded)
            return;

        string loadId;
        try
        {
            loadId = pawn.GetUniqueLoadID();
        }
        catch (Exception faultEx86)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch86", faultEx86);
            return;
        }

        if (string.IsNullOrEmpty(loadId))
            return;

        lock (RecentlyDespawnedLock)
        {
            if (!RecentlyDespawnedPawns.ContainsKey(loadId))
            {
                while (RecentlyDespawnedPawns.Count >= MaxRecentlyDespawnedPawns && RecentlyDespawnedPawnOrder.Count > 0)
                {
                    string oldest = RecentlyDespawnedPawnOrder.Dequeue();
                    RecentlyDespawnedPawns.Remove(oldest);
                }
                RecentlyDespawnedPawnOrder.Enqueue(loadId);
            }
            RecentlyDespawnedPawns[loadId] = pawn;
        }
        RegisterLiveCrossRefObject(pawn);
    }

    public static void ForgetRecentlyDespawnedPawn(string? loadId)
    {
        if (string.IsNullOrEmpty(loadId))
            return;

        lock (RecentlyDespawnedLock)
        {
            RecentlyDespawnedPawns.Remove(loadId);
        }
    }

    internal static bool TryConsumeRecentlyDespawnedDifferentPawn(string? loadId, Pawn? replacement)
    {
        if (string.IsNullOrEmpty(loadId) || replacement == null)
            return false;

        lock (RecentlyDespawnedLock)
        {
            if (RecentlyDespawnedPawns.TryGetValue(loadId, out var prior))
            {
                RecentlyDespawnedPawns.Remove(loadId);
                return prior != null && !ReferenceEquals(prior, replacement);
            }
        }
        return false;
    }

    public static void ClearRecentlyDespawnedPawns()
    {
        lock (RecentlyDespawnedLock)
        {
            RecentlyDespawnedPawns.Clear();
            RecentlyDespawnedPawnOrder.Clear();
        }
    }

    internal static bool ShouldInitializePawnWorkSettings(Pawn? pawn)
    {
        if (pawn?.workSettings == null)
            return false;
        if (pawn.Faction is { IsPlayer: true })
            return true;
        try
        {
            if (pawn.IsColonist || pawn.IsSlaveOfColony || pawn.IsColonyMech)
                return true;
        }
        catch (Exception faultEx20) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch20", faultEx20); }
        try
        {
            if (pawn.IsQuestLodger())
                return true;
        }
        catch (Exception faultEx21) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch21", faultEx21); }
        return false;
    }

    internal static void EnsurePlayerPawnWorkSettingsInitialized(Pawn? pawn)
    {
        if (ShouldInitializePawnWorkSettings(pawn))
        {
            try
            {
                pawn!.workSettings.EnableAndInitializeIfNotAlreadyInitialized();
            }
            catch (Exception faultEx22) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch22", faultEx22); }
        }
    }

    private static bool TrySerializeEmbeddedInnerPawn(Pawn innerPawn, out string xmlFragment)
    {
        if (innerPawn == null)
        {
            xmlFragment = string.Empty;
            return false;
        }
        return TrySaveXml(_ =>
        {
            Pawn targetPawn = innerPawn;
            Scribe_Deep.Look(ref targetPawn, saveDestroyedThings: true, "rimCoopInnerPawn");
        }, out xmlFragment, initialCapacity: 1024, fragment: true, forceExplicitValues: true);
    }

    private static Pawn? FindFirstEmbeddedUnspawnedPawn(Thing? root)
    {
        if (root is Corpse { Bugged: false, InnerPawn: { } corpsePawn })
            return corpsePawn;
        if (root is Pawn { carryTracker.CarriedThing: Corpse { Bugged: false, InnerPawn: { } carriedCorpsePawn } })
            return carriedCorpsePawn;

        var visitedHolders = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<IThingHolder>();
        if (root is IThingHolder directHolder)
            queue.Enqueue(directHolder);
        if (root is ThingWithComps twc && twc.AllComps != null)
        {
            for (int i = 0; i < twc.AllComps.Count; i++)
            {
                if (twc.AllComps[i] is IThingHolder ch)
                    queue.Enqueue(ch);
            }
        }

        var children = new List<IThingHolder>(4);
        while (queue.Count > 0)
        {
            var h = queue.Dequeue();
            if (h == null || !visitedHolders.Add(h)) continue;

            var held = h.GetDirectlyHeldThings();
            if (held != null && GetThingOwnerContentsLookMode(held) == LookMode.Reference)
            {
                // Only emit <rimCoopInnerPawn> fallback when the ThingOwner serializes items by LookMode.Reference
                // (such as Corpse.innerContainer). LookMode.Deep containers (Pawn_CarryTracker, CompTransporter,
                // CryptosleepCasket) still descend into GetChildHolders so nested Reference holders (like a carried
                // Corpse) are discovered.
                for (int i = 0; i < held.Count; i++)
                {
                    if (held[i] is Pawn p && !p.Spawned && !p.Discarded)
                        return p;
                }
            }

            children.Clear();
            h.GetChildHolders(children);
            for (int i = 0; i < children.Count; i++)
            {
                if (children[i] != null && !visitedHolders.Contains(children[i]))
                    queue.Enqueue(children[i]);
            }
        }
        return null;
    }

    private static string? ExtractEmbeddedInnerPawnLoadId(XmlElement? root)
    {
        var list = root?["thing"]?.SelectNodes(".//innerList/li");
        if (list != null)
        {
            for (int i = 0; i < list.Count; i++)
            {
                string text = list[i]?.InnerText?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(text) && !string.Equals(text, "null", StringComparison.OrdinalIgnoreCase))
                    return text;
            }
        }
        return null;
    }

    private static Pawn? FindExistingPawnByLoadId(string loadId, Map? targetMap)
    {
        if (string.IsNullOrEmpty(loadId))
            return null;

        lock (RecentlyDespawnedLock)
        {
            if (RecentlyDespawnedPawns.TryGetValue(loadId, out Pawn? cached) && cached != null && !cached.Discarded)
                return cached;
        }

        static Pawn? FindOnMap(Map? map, string id)
        {
            var things = map?.listerThings?.AllThings;
            if (things == null) return null;
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i] is Pawn p && !p.Discarded)
                {
                    try
                    {
                        if (string.Equals(p.GetUniqueLoadID(), id, StringComparison.Ordinal))
                            return p;
                    }
                    catch (Exception faultEx23) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch23", faultEx23); }
                }
            }
            return null;
        }

        Pawn? onTarget = FindOnMap(targetMap, loadId);
        if (onTarget != null)
            return onTarget;

        var maps = Current.Game?.Maps;
        if (maps != null)
        {
            for (int m = 0; m < maps.Count; m++)
            {
                if (ReferenceEquals(maps[m], targetMap)) continue;
                Pawn? onOther = FindOnMap(maps[m], loadId);
                if (onOther != null)
                    return onOther;
            }
        }

        var worldPawns = Current.Game?.World?.worldPawns?.AllPawnsAliveOrDead;
        if (worldPawns != null)
        {
            for (int i = 0; i < worldPawns.Count; i++)
            {
                var wp = worldPawns[i];
                if (wp == null || wp.Discarded) continue;
                try
                {
                    if (string.Equals(wp.GetUniqueLoadID(), loadId, StringComparison.Ordinal))
                        return wp;
                }
                catch (Exception faultEx24) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch24", faultEx24); }
            }
        }

        return null;
    }

    private static readonly FieldInfo? PawnHealthStateField =
        typeof(Pawn_HealthTracker).GetField("healthState", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    // GetPosture and BodyAngle both read health.State directly. Changing jobs.posture
    // alone cannot wake a downed snapshot. Never run health transitions or revive a corpse.
    internal static bool MirrorLivingMobility(Pawn_HealthTracker? health, bool downed)
    {
        if (health == null || health.Dead || health.Downed == downed || PawnHealthStateField == null)
            return false;
        PawnHealthStateField.SetValue(health, downed ? PawnHealthState.Down : PawnHealthState.Mobile);
        return true;
    }

    /// <summary>
    /// PLAY-33: Guarantees a Corpse's inner Pawn is marked <see cref="PawnHealthState.Dead"/> on the Mirror Client
    /// even when a mod Harmony Prefix on <see cref="Pawn_HealthTracker.SetDead"/> (such as SuperSword Life-Support
    /// shields) vetoes <c>SetDead()</c> locally, preventing duplicate undead entries in <see cref="ColonistBar"/>.
    /// </summary>
    public static void ForceCorpseInnerPawnDead(Pawn? pawn)
    {
        if (pawn?.health == null)
            return;

        if (!pawn.Dead)
        {
            try { pawn.health.SetDead(); } catch (Exception faultEx25) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch25", faultEx25); }
        }

        if (!pawn.Dead && PawnHealthStateField != null)
        {
            try { PawnHealthStateField.SetValue(pawn.health, PawnHealthState.Dead); } catch (Exception faultEx26) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch26", faultEx26); }
        }
    }

    private static void PrepareExistingCorpseInnerPawn(Pawn pawn, Corpse targetCorpse)
    {
        if (pawn.Spawned)
        {
            try { pawn.DeSpawn(DestroyMode.Vanish); } catch (Exception faultEx27) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch27", faultEx27); }
        }

        var worldPawns = Current.Game?.World?.worldPawns;
        if (worldPawns != null)
        {
            try
            {
                if (worldPawns.Contains(pawn))
                    worldPawns.RemovePawn(pawn);
            }
            catch (Exception faultEx28) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch28", faultEx28); }
        }

        if (pawn.holdingOwner != null && !ReferenceEquals(pawn.holdingOwner.Owner, targetCorpse))
        {
            var oldOwner = pawn.holdingOwner.Owner;
            try { pawn.holdingOwner.Remove(pawn); } catch (Exception faultEx29) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch29", faultEx29); }
            RetireHollowedCorpse(oldOwner, targetCorpse);
        }

        ForceCorpseInnerPawnDead(pawn);

        RememberRecentlyDespawnedPawn(pawn);
    }

    /// <summary>
    /// When a Corpse's InnerPawn transfers to a newly spawned/loaded Corpse (e.g. Host dropped a carried
    /// Corpse onto the map and ThingSpawn arrived before the carrier's ThingRefresh cleared carryTracker),
    /// retire the hollowed-out previous Corpse immediately so no Corpse with InnerPawn == null can ever
    /// remain in a Pawn_CarryTracker or on a Map (which crashes RimWorld's ColonistBar.CheckRecacheEntries).
    /// </summary>
    private static void RetireHollowedCorpse(IThingHolder? oldOwner, Corpse? replacementCorpse)
    {
        if (oldOwner is not Corpse oldCorpse || ReferenceEquals(oldCorpse, replacementCorpse))
            return;
        if (oldCorpse.InnerPawn != null)
            return;

        if (oldCorpse.holdingOwner != null)
        {
            try { oldCorpse.holdingOwner.Remove(oldCorpse); } catch (Exception faultEx30) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch30", faultEx30); }
        }
        if (oldCorpse.Spawned)
        {
            try { oldCorpse.DeSpawn(DestroyMode.Vanish); } catch (Exception faultEx31) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch31", faultEx31); }
        }
        if (replacementCorpse is { Bugged: false })
        {
            RebindReplacedThingInPawnJobs(replacementCorpse, replacementCorpse.MapHeld ?? oldCorpse.MapHeld);
        }
    }

    private static readonly FieldInfo? JobQueueRawListField =
        typeof(Verse.AI.JobQueue).GetField("jobs", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static int RebindReplacedThingInPawnJobs(Thing? replacement, Map? preferredMap = null)
    {
        if (replacement == null || replacement.Destroyed || replacement is Corpse { Bugged: true })
            return 0;
        int targetId = replacement.thingIDNumber;
        if (targetId <= 0)
            return 0;

        int rebound = 0;
        if (preferredMap != null)
        {
            rebound += RebindOnMap(preferredMap);
        }
        else if (Current.Game?.Maps is { } maps)
        {
            for (int m = 0; m < maps.Count; m++)
            {
                if (maps[m] != null)
                    rebound += RebindOnMap(maps[m]);
            }
        }
        return rebound;

        int RebindOnMap(Map map)
        {
            int local = 0;
            var pawns = map.mapPawns?.AllPawnsSpawned;
            if (pawns == null) return 0;
            for (int i = 0; i < pawns.Count; i++)
            {
                var p = pawns[i];
                if (p?.jobs == null) continue;
                local += RebindJob(p.jobs.curJob);
                if (p.jobs.jobQueue != null && JobQueueRawListField?.GetValue(p.jobs.jobQueue) is List<Verse.AI.QueuedJob> qList)
                {
                    for (int qi = 0; qi < qList.Count; qi++)
                        local += RebindJob(qList[qi]?.job);
                }
            }
            return local;
        }

        int RebindJob(Verse.AI.Job? job)
        {
            if (job == null) return 0;
            int c = 0;
            if (RebindSlot(ref job.targetA)) c++;
            if (RebindSlot(ref job.targetB)) c++;
            if (RebindSlot(ref job.targetC)) c++;
            c += RebindList(job.targetQueueA);
            c += RebindList(job.targetQueueB);
            return c;
        }

        bool RebindSlot(ref LocalTargetInfo slot)
        {
            if (!slot.HasThing || slot.Thing is not { } cur || cur.thingIDNumber != targetId || ReferenceEquals(cur, replacement))
                return false;
            slot = new LocalTargetInfo(replacement);
            return true;
        }

        int RebindList(List<LocalTargetInfo>? list)
        {
            if (list == null) return 0;
            int c = 0;
            for (int li = 0; li < list.Count; li++)
            {
                var item = list[li];
                if (RebindSlot(ref item))
                {
                    list[li] = item;
                    c++;
                }
            }
            return c;
        }
    }

    public static bool TrySerializeThing(Thing thing, out string xml) =>
        TrySerializeThing(thing, out xml, includeEmbeddedInnerPawn: true);

    public static bool TrySerializeThing(Thing thing, out string xml, bool includeEmbeddedInnerPawn)
    {
        xml = string.Empty;
        if (thing == null) return false;

        if (thing is Pawn hostPawnToSerialize)
        {
            EnsurePlayerPawnWorkSettingsInitialized(hostPawnToSerialize);
            NormalizeAuthoritativePawnForSyncOnHost(hostPawnToSerialize, hostPawnToSerialize.MapHeld);
        }
        else if (thing is ThingWithComps { compForbiddable: { } canonicalForbid } twcForbid)
        {
            // Some modded defs (e.g. Ratkin hardtack with stacked XML patches) carry duplicate
            // CompForbiddable comps. ForbidUtility.IsForbidden only reads twc.compForbiddable,
            // while ExposeData serializes every comp into the same flat <forbidden> element.
            // Keep duplicates aligned with the canonical comp so the serialized <forbidden> flag
            // always matches Host's authoritative IsForbidden state.
            var comps = twcForbid.AllComps;
            bool canonicalVal = canonicalForbid.Forbidden;
            for (int i = 0; i < comps.Count; i++)
            {
                if (comps[i] is CompForbiddable dup && !ReferenceEquals(dup, canonicalForbid) && dup.Forbidden != canonicalVal)
                    dup.Forbidden = canonicalVal;
            }
        }

        string embeddedInnerPawnXml = string.Empty;
        if (includeEmbeddedInnerPawn && FindFirstEmbeddedUnspawnedPawn(thing) is { } embeddedInnerPawn)
        {
            TrySerializeEmbeddedInnerPawn(embeddedInnerPawn, out embeddedInnerPawnXml);
        }

        return TrySaveXml(writer =>
        {
            Scribe.saver.EnterNode("RimCoopThing");
            Thing target = thing;
            Scribe_Deep.Look(ref target, "thing");
            WriteDuplicateTypeCompsSidecar(thing);
            if (!string.IsNullOrEmpty(embeddedInnerPawnXml))
            {
                writer.WriteRaw(embeddedInnerPawnXml);
            }
            Scribe.saver.ExitNode();
        }, out xml, initialCapacity: 1024 + embeddedInnerPawnXml.Length, fragment: false, warnLabel: $"Thing {thing.ThingID}", forceExplicitValues: true);
    }

    public static bool TryDeserializeThing(string xml, Map? targetMap, out Thing? thing)
    {
        Thing? loadedThing = null;
        string? embeddedInnerLoadId = null;
        Pawn? existingEmbeddedPawn = null;
        Pawn? synthesizedEmbeddedPawn = null;

        bool ok = TryLoadXml(
            xml,
            sanitize: true,
            useMirrorScope: true,
            forceMapInitState: true,
            targetMap,
            warnLabel: "Thing XML",
            root =>
            {
                Scribe.loader.curXmlParent = root;
                Scribe.loader.curParent = null;
                Scribe.loader.curPathRelToParent = null;
                Scribe.mode = LoadSaveMode.LoadingVars;

                Scribe_Deep.Look(ref loadedThing, "thing");
                if (loadedThing == null)
                    return false;
                ApplyDuplicateTypeCompsSidecar(loadedThing, root, targetMap, insideActiveLoadingVars: true);

                if (loadedThing is Corpse || loadedThing is IThingHolder)
                {
                    embeddedInnerLoadId = ExtractEmbeddedInnerPawnLoadId(root);
                    if (!string.IsNullOrEmpty(embeddedInnerLoadId))
                        existingEmbeddedPawn = FindExistingPawnByLoadId(embeddedInnerLoadId, targetMap);

                    if (existingEmbeddedPawn != null && loadedThing is Corpse loadingCorpse)
                    {
                        PrepareExistingCorpseInnerPawn(existingEmbeddedPawn, loadingCorpse);
                    }
                    else if (existingEmbeddedPawn == null &&
                             !IsLoadIdAlreadyInCurrentCrossRefs(embeddedInnerLoadId) &&
                             root["rimCoopInnerPawn"] is XmlElement innerPawnEl)
                    {
                        Type pawnType = typeof(Pawn);
                        string classAttr = innerPawnEl.GetAttribute("Class");
                        if (!string.IsNullOrEmpty(classAttr))
                        {
                            var resolvedPawnType = ResolveTypeInLoadedAssemblies(classAttr);
                            if (resolvedPawnType != null && !resolvedPawnType.IsAbstract && typeof(Pawn).IsAssignableFrom(resolvedPawnType))
                                pawnType = resolvedPawnType;
                        }

                        synthesizedEmbeddedPawn = Activator.CreateInstance(pawnType, nonPublic: true) as Pawn;
                        if (synthesizedEmbeddedPawn != null)
                        {
                            XmlNode? savedXmlParent = Scribe.loader.curXmlParent;
                            IExposable? savedCurParent = Scribe.loader.curParent;
                            string? savedRelPath = Scribe.loader.curPathRelToParent;
                            try
                            {
                                Scribe.loader.curXmlParent = innerPawnEl;
                                Scribe.loader.curParent = synthesizedEmbeddedPawn;
                                Scribe.loader.curPathRelToParent = null;
                                synthesizedEmbeddedPawn.ExposeData();
                                Scribe.loader.crossRefs.RegisterForCrossRefResolve(synthesizedEmbeddedPawn);
                                Scribe.loader.initer.RegisterForPostLoadInit(synthesizedEmbeddedPawn);
                            }
                            finally
                            {
                                Scribe.loader.curXmlParent = savedXmlParent;
                                Scribe.loader.curParent = savedCurParent;
                                Scribe.loader.curPathRelToParent = savedRelPath;
                            }
                        }
                    }
                }
                return true;
            },
            _ =>
            {
                Pawn? fallbackPawn = existingEmbeddedPawn ?? synthesizedEmbeddedPawn;
                if (loadedThing is Corpse resolvedCorpse)
                {
                    if (resolvedCorpse.InnerPawn == null && fallbackPawn != null)
                    {
                        if (fallbackPawn.holdingOwner != null && !ReferenceEquals(fallbackPawn.holdingOwner.Owner, resolvedCorpse))
                        {
                            var oldOwner = fallbackPawn.holdingOwner.Owner;
                            try { fallbackPawn.holdingOwner.Remove(fallbackPawn); } catch (Exception faultEx32) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch32", faultEx32); }
                            RetireHollowedCorpse(oldOwner, resolvedCorpse);
                        }
                        resolvedCorpse.InnerPawn = fallbackPawn;
                    }

                    if (resolvedCorpse.InnerPawn is { } finalInnerPawn)
                    {
                        ForceCorpseInnerPawnDead(finalInnerPawn);
                        ForgetRecentlyDespawnedPawn(embeddedInnerLoadId);
                    }
                }
                else if (loadedThing is IThingHolder resolvedHolder && fallbackPawn != null)
                {
                    var held = resolvedHolder.GetDirectlyHeldThings();
                    if (held != null && held.Count == 0)
                    {
                        if (fallbackPawn.holdingOwner != null && !ReferenceEquals(fallbackPawn.holdingOwner.Owner, resolvedHolder))
                        {
                            try { fallbackPawn.holdingOwner.Remove(fallbackPawn); } catch (Exception faultEx33) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch33", faultEx33); }
                        }
                        try { held.TryAdd(fallbackPawn); } catch (Exception faultEx34) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch34", faultEx34); }
                    }
                }

                WarmUpDeserializedPawnLifeStages(loadedThing);
                if (loadedThing is Pawn deserializedPawn)
                    EnsurePlayerPawnWorkSettingsInitialized(deserializedPawn);
                RegisterLiveCrossRefObject(loadedThing);
            },
            beforeFinalize: root => ReconcileAssignableBuildingPawnOwnershipBeforeFinalize(loadedThing, root["thing"], targetMap));

        thing = ok ? loadedThing : null;
        return ok;
    }

    public static bool TryRefreshThingInPlace(Thing existing, string xml, Map? targetMap)
    {
        if (existing == null || existing is Pawn || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        ThingDef? savedDef = existing.def;
        object? savedMapIndex = ThingMapIndexField?.GetValue(existing);
        object? savedPos = ThingPositionField?.GetValue(existing);
        Faction? prevFaction = existing.Faction;
        Map? spawnedMap = existing.Spawned ? existing.Map : null;
        bool keepComps = IsKeepCompsPatchInstalled && CanKeepCompsInPlace(existing as ThingWithComps);
        ThingComp[]? oldCompsSnapshot = !keepComps && existing is ThingWithComps twcSnap && twcSnap.AllComps != null
            ? twcSnap.AllComps.ToArray()
            : null;

        long totalStart = System.Diagnostics.Stopwatch.GetTimestamp();
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        long buildsBefore = LiveCrossRefFullRebuildCount;
        double xmlParseMs = 0, loadVarsMs = 0, dirSeedMs = 0, sanitizeMs = 0, finalizeMs = 0;

        var prevHookState = _activeRefreshHookState;
        _activeRefreshHookState = new RefreshHookState();
        if (spawnedMap != null)
        {
            try
            {
                _activeRefreshHookState.PriorDrawColor = existing.DrawColor;
                _activeRefreshHookState.PriorDrawColorTwo = existing.DrawColorTwo;
                _activeRefreshHookState.PriorStyleDef = existing.StyleDef;
                _activeRefreshHookState.PriorPaintColorDef = (existing as Building)?.PaintColorDef;
                _activeRefreshHookState.HasPriorAppearance = true;
            }
            catch (Exception faultEx35) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch35", faultEx35); }
        }
        try
        {
            for (int i = 0; i < RefreshLifecycleHooks.Length; i++)
                RefreshLifecycleHooks[i].BeforeLoad(existing, spawnedMap, keepComps);

            using var postLongEventScope = BeginDeferredPostLongEventScope();
            using var mirrorScope = ClientScribeScopeHook?.Invoke();
            try
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                xml = ClientXmlSanitizerHook?.Invoke(xml) ?? xml;
                var doc = LoadXmlSafe(xml);
                xmlParseMs = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                XmlNode? thingNode = doc.DocumentElement?["thing"] ??
                    (doc.DocumentElement?.Name == "thing" ? doc.DocumentElement : null);
                if (thingNode == null) return false;

                Scribe.loader.curXmlParent = thingNode;
                Scribe.loader.curParent = existing;
                Scribe.loader.curPathRelToParent = null;
                Scribe.mode = LoadSaveMode.LoadingVars;

                ProgramState prevProgramState = Current.ProgramState;
                ThingWithComps? prevKeepTarget = _keepCompsTarget;
                if (keepComps)
                    _keepCompsTarget = existing as ThingWithComps;
                var candidateLivePawns = HarvestReusableHeldAndRecentPawns(existing);
                var strippedForReuse = PrepareDeepHeldPawnStubsInXml(thingNode, candidateLivePawns);

                try
                {
                    if (prevProgramState == ProgramState.Playing)
                        Current.ProgramState = ProgramState.MapInitializing;

                    long tLoad = System.Diagnostics.Stopwatch.GetTimestamp();
                    existing.ExposeData();
                    ApplyDuplicateTypeCompsSidecar(existing, doc.DocumentElement, targetMap, insideActiveLoadingVars: true);
                    loadVarsMs = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - tLoad) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (strippedForReuse.Count > 0)
                        RebindReusedHeldPawnsBeforeFinalize(existing, strippedForReuse);

                    if (savedMapIndex != null)
                        ThingMapIndexField?.SetValue(existing, savedMapIndex);
                    if (savedPos != null)
                        ThingPositionField?.SetValue(existing, savedPos);
                    Scribe.loader.crossRefs.RegisterForCrossRefResolve(existing);
                    Scribe.loader.initer.RegisterForPostLoadInit(existing);

                    long tSeed = System.Diagnostics.Stopwatch.GetTimestamp();
                    SeedLiveCrossReferenceDirectory(targetMap);
                    dirSeedMs = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - tSeed) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    long tSan = System.Diagnostics.Stopwatch.GetTimestamp();
                    PrepareCrossReferencingExposablesBeforeFinalize(Scribe.loader.crossRefs);
                    sanitizeMs = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - tSan) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    ReconcileAssignableBuildingPawnOwnershipBeforeFinalize(
                        existing,
                        thingNode,
                        spawnedMap ?? targetMap,
                        _activeRefreshHookState?.PriorAssignedPawns);
                    long tFin = System.Diagnostics.Stopwatch.GetTimestamp();
                    Scribe.loader.FinalizeLoading();
                    finalizeMs = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - tFin) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if ((spawnedMap ?? targetMap) is { } refBindMap && existing is ThingWithComps)
                    {
                        TryRebindUnresolvedCompThingReferences(
                            refBindMap,
                            existing,
                            thingNode,
                            out _,
                            clearOmittedNullPersistedRefs: keepComps,
                            out _);
                    }
                    WarmUpDeserializedPawnLifeStages(existing);
                }
                finally
                {
                    _keepCompsTarget = prevKeepTarget;
                    if (Current.ProgramState != prevProgramState)
                        Current.ProgramState = prevProgramState;
                }

                if (savedMapIndex != null)
                    ThingMapIndexField?.SetValue(existing, savedMapIndex);
                if (savedPos != null)
                    ThingPositionField?.SetValue(existing, savedPos);

                if (!keepComps && existing is ThingWithComps twcRebind)
                {
                    RebindCachedThingCompFields(twcRebind, oldCompsSnapshot);
                }

                if (spawnedMap != null)
                {
                    MigrateSpawnedThingFactionIfChanged(existing, spawnedMap, prevFaction);
                }

                for (int i = 0; i < RefreshLifecycleHooks.Length; i++)
                    RefreshLifecycleHooks[i].AfterLoad(existing, spawnedMap, keepComps);

                if (existing is Plant refreshedPlant)
                {
                    refreshedPlant.Growth = refreshedPlant.Growth;
                }
                else if (existing is Building_FermentingBarrel refreshedBarrel)
                {
                    float p = refreshedBarrel.Progress;
                    refreshedBarrel.Progress = -1f;
                    refreshedBarrel.Progress = p;
                }
                else if (existing is Building_OutfitStand refreshedStand)
                {
                    RefreshOutfitStandVisualCache(refreshedStand);
                }
                else if (spawnedMap != null && existing is Building_Storage refreshedStorage && refreshedStorage.Spawned)
                {
                    TryReinitializeSpawnedStorageBuildingAfterInPlaceRefresh(refreshedStorage, spawnedMap);
                }
                if (spawnedMap != null && existing is ThingWithComps twcAfter)
                {
                    if (twcAfter.GetComp<CompGenepackContainer>() is { } refreshedGpContainer)
                    {
                        ReconcileGenepackTargetContainers(spawnedMap, refreshedGpContainer);
                    }
                    if (twcAfter is Building_HoldingPlatform || twcAfter.TryGetComp<CompStudiable>() != null)
                    {
                        Find.StudyManager?.UpdateStudiableCache(twcAfter, spawnedMap);
                    }
                }
                if (spawnedMap != null && existing.Spawned)
                {
                    try { existing.GetRoom()?.Notify_ContainedThingSpawnedOrDespawned(existing); } catch (Exception faultEx36) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch36", faultEx36); }
                }

                if (spawnedMap != null && existing.Spawned && _activeRefreshHookState.HasPriorAppearance)
                {
                    try
                    {
                        bool appearanceChanged =
                            existing.DrawColor != _activeRefreshHookState.PriorDrawColor ||
                            existing.DrawColorTwo != _activeRefreshHookState.PriorDrawColorTwo ||
                            !ReferenceEquals(existing.StyleDef, _activeRefreshHookState.PriorStyleDef) ||
                            !ReferenceEquals((existing as Building)?.PaintColorDef, _activeRefreshHookState.PriorPaintColorDef);
                        if (appearanceChanged)
                            existing.Notify_ColorChanged();
                    }
                    catch (Exception faultEx37) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch37", faultEx37); }
                }

                if (spawnedMap != null && existing.Spawned && existing.def != null && existing.def.drawerType != DrawerType.RealtimeOnly)
                {
                    spawnedMap.mapDrawer?.MapMeshDirty(existing.Position, MapMeshFlagDefOf.Things);
                    if (MapMeshFlagDefOf.Buildings != null)
                        spawnedMap.mapDrawer?.MapMeshDirty(existing.Position, MapMeshFlagDefOf.Buildings);
                }
                postLongEventScope.MarkSucceeded();
                return true;
            }
            catch (Exception ex)
            {
                InvalidateLiveCrossReferenceCache();
                if (existing.def == null && savedDef != null)
                    existing.def = savedDef;
                Log.Warning($"[RimCoop.Sync] Failed to refresh Thing {existing.ThingID} in place: {ex.Message}");
                if (savedMapIndex != null)
                    ThingMapIndexField?.SetValue(existing, savedMapIndex);
                if (savedPos != null)
                    ThingPositionField?.SetValue(existing, savedPos);
                if (_activeRefreshHookState.DoorTicksSinceOpen.HasValue && existing is Building_Door doorRecover)
                    DoorTicksSinceOpenField?.SetValue(doorRecover, _activeRefreshHookState.DoorTicksSinceOpen.Value);
                if (!keepComps && existing is ThingWithComps twcRecoverRebind)
                    RebindCachedThingCompFields(twcRecoverRebind, oldCompsSnapshot);
                if (spawnedMap != null)
                    MigrateSpawnedThingFactionIfChanged(existing, spawnedMap, prevFaction);
                if (!keepComps && spawnedMap != null && existing is ThingWithComps twcRecover && twcRecover.Spawned)
                {
                    var recoverComps = twcRecover.AllComps;
                    for (int i = 0; i < recoverComps.Count; i++)
                    {
                        try { recoverComps[i].PostSpawnSetup(respawningAfterLoad: true); } catch (Exception faultEx38) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch38", faultEx38); }
                    }
                }
                Scribe.ForceStop();
                return false;
            }
        }
        finally
        {
            double totalMs = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - totalStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            long allocDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocStart);
            RecordScribeTiming(
                isElementRefresh: false,
                xmlParseMs,
                loadVarsMs,
                dirSeedMs,
                sanitizeMs,
                finalizeMs,
                totalMs,
                allocDelta,
                LiveCrossRefFullRebuildCount - buildsBefore);
            ScribeLoadObservedHook?.Invoke(totalMs, $"Thing {existing.def?.defName ?? existing.GetType().Name} in place");
            _activeRefreshHookState = prevHookState;
        }
    }
    private static XmlNode? FindCompFieldXmlNodeForRebind(XmlNode thingNode, string fieldName)
    {
        var exact = thingNode[fieldName];
        if (exact != null) return exact;

        string trimmed = fieldName.TrimStart('_');
        if (trimmed.Length > 1 && trimmed[0] == 'm' && trimmed[1] == '_')
            trimmed = trimmed[2..];
        if (trimmed.Length == 0) return null;

        if (char.IsUpper(trimmed[0]))
        {
            string camel = char.ToLowerInvariant(trimmed[0]) + trimmed[1..];
            var camelNode = thingNode[camel];
            if (camelNode != null) return camelNode;
        }

        XmlNode? ciMatch = null;
        for (XmlNode? child = thingNode.FirstChild; child != null; child = child.NextSibling)
        {
            if (child.NodeType != XmlNodeType.Element) continue;
            if (string.Equals(child.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                if (ciMatch != null) return null;
                ciMatch = child;
            }
        }
        return ciMatch;
    }

    private static Thing? FindLiveThingOnMapById(Map map, int thingIdNumber)
    {
        var all = map.listerThings?.AllThings;
        if (all == null) return null;
        for (int i = 0; i < all.Count; i++)
        {
            var t = all[i];
            if (t != null && t.thingIDNumber == thingIdNumber)
                return t;
        }
        return null;
    }

    public static bool TryRebindUnresolvedCompThingReferences(Map? map, Thing? existing, string xml, out string diagnostic)
        => TryRebindUnresolvedCompThingReferences(map, existing, xml, out diagnostic, clearOmittedNullPersistedRefs: false);

    public static bool TryRebindUnresolvedCompThingReferences(
        Map? map,
        Thing? existing,
        string xml,
        out string diagnostic,
        bool clearOmittedNullPersistedRefs)
        => TryRebindUnresolvedCompThingReferences(
            map,
            existing,
            xml,
            out diagnostic,
            clearOmittedNullPersistedRefs,
            out _);

    public static bool TryRebindUnresolvedCompThingReferences(
        Map? map,
        Thing? existing,
        string xml,
        out string diagnostic,
        bool clearOmittedNullPersistedRefs,
        out int unresolvedReferenceCount)
    {
        diagnostic = string.Empty;
        unresolvedReferenceCount = 0;
        if (map == null || existing is not ThingWithComps { AllComps: { Count: > 0 } components } || string.IsNullOrWhiteSpace(xml))
            return true;

        var document = LoadXmlSafe(xml);
        var thingNode = document.DocumentElement?["thing"] ?? document.DocumentElement;
        return TryRebindUnresolvedCompThingReferences(
            map,
            existing,
            thingNode,
            out diagnostic,
            clearOmittedNullPersistedRefs,
            out unresolvedReferenceCount);
    }

    internal static bool TryRebindUnresolvedCompThingReferences(
        Map? map,
        Thing? existing,
        XmlNode? thingNode,
        out string diagnostic,
        bool clearOmittedNullPersistedRefs,
        out int unresolvedReferenceCount)
    {
        diagnostic = string.Empty;
        unresolvedReferenceCount = 0;
        if (map == null || existing is not ThingWithComps { AllComps: { Count: > 0 } components })
            return true;
        if (thingNode == null)
        {
            unresolvedReferenceCount = 1;
            return false;
        }

        bool complete = true;
        int requested = 0, repaired = 0, cleared = 0, rejected = 0, unprovableOmitted = 0;
        string lastBound = string.Empty;
        HashSet<XmlNode>? matchedFieldNodes = null;
        for (int cIdx = 0; cIdx < components.Count; cIdx++)
        {
            var comp = components[cIdx];
            if (comp == null) continue;
            Type compType = comp.GetType();
            bool isCustomAppearanceColorComp = IsCustomAppearanceColorCompType(compType);
            HashSet<FieldInfo>? persistedRefFields = null;
            FieldInfo[]? persistedFields = null;
            if (clearOmittedNullPersistedRefs)
            {
                persistedFields = ResolvePersistedCompDigestFields(compType);
                for (int pIdx = 0; pIdx < persistedFields.Length; pIdx++)
                {
                    var pf = persistedFields[pIdx];
                    if (pf.Name == "parent") continue;
                    bool isPersistedLoadRef =
                        typeof(ILoadReferenceable).IsAssignableFrom(pf.FieldType) &&
                        !typeof(Def).IsAssignableFrom(pf.FieldType);
                    if (typeof(Thing).IsAssignableFrom(pf.FieldType) ||
                        isPersistedLoadRef ||
                        IsThingReferenceListFieldType(pf.FieldType))
                        (persistedRefFields ??= new HashSet<FieldInfo>()).Add(pf);
                }

                // General omitted-node reset for non-ref persisted fields (scalars, Enum, IntRange,
                // FloatRange, plain non-Nullable structs, string, Def) so Host=default (omitted by Scribe)
                // symmetrically resets Client's stale non-default value during KeepComps in-place refresh.
                // T6-05a: Match by Scribe XML label alias when provable, reset to the provable Scribe default
                // (e.g. -1 rather than CLR 0), and fail safe (preserve known value) if unprovable/ambiguous.
                if (!isCustomAppearanceColorComp)
                {
                    var scribeBindings = SectorIntegrityReconciler.GetCachedCompScribeFieldBindings(compType);
                    for (int pIdx = 0; pIdx < persistedFields.Length; pIdx++)
                    {
                        var pf = persistedFields[pIdx];
                        if (pf.Name == "parent") continue;
                        if (persistedRefFields != null && persistedRefFields.Contains(pf)) continue;
                        if (!IsOmittedDefaultResetEligibleFieldType(pf.FieldType)) continue;

                        CompScribeFieldBinding binding = default;
                        bool hasBinding = scribeBindings != null &&
                                          scribeBindings.TryGetValue((pf.Module, pf.MetadataToken), out binding);
                        if (hasBinding && (binding.IsAmbiguous || !binding.HasProvableLabel))
                        {
                            // Dynamic/ambiguous Scribe label: preserve known value and signal full refresh.
                            unprovableOmitted++;
                            complete = false;
                            lastBound = $"{pf.Name}: preserved(unprovableLabel)";
                            continue;
                        }

                        string xmlTag = (hasBinding && binding.HasProvableLabel && !string.IsNullOrEmpty(binding.XmlLabel))
                            ? binding.XmlLabel!
                            : pf.Name;
                        if (FindCompFieldXmlNodeForRebind(thingNode, xmlTag) != null)
                            continue;
                        if (!string.Equals(xmlTag, pf.Name, StringComparison.Ordinal) &&
                            FindCompFieldXmlNodeForRebind(thingNode, pf.Name) != null)
                            continue;
                        if (!hasBinding || !binding.HasProvableDefault)
                        {
                            // Unprovable Scribe default: preserve known value and signal full refresh rather than corrupting with CLR zero.
                            unprovableOmitted++;
                            complete = false;
                            lastBound = $"{pf.Name}: preserved(unprovableDefault:{xmlTag})";
                            continue;
                        }

                        object? defaultVal = binding.DefaultValue;
                        object? currentVal;
                        try { currentVal = pf.GetValue(comp); }
                        catch { continue; }
                        if (Equals(currentVal, defaultVal)) continue;

                        try
                        {
                            pf.SetValue(comp, defaultVal);
                            cleared++;
                            lastBound = $"{pf.Name}: reset->{defaultVal?.ToString() ?? "null"}(omitted:{xmlTag})";
                        }
                        catch (Exception ex)
                        {
                            rejected++;
                            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.ResetOmittedCompValue", ex);
                            complete = false;
                        }
                    }
                }
            }

            var refScribeBindings = SectorIntegrityReconciler.GetCachedCompScribeFieldBindings(compType);
            for (Type? t = comp.GetType(); t != null && t != typeof(ThingComp) && t != typeof(object); t = t.BaseType)
            {
                var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int fIdx = 0; fIdx < fields.Length; fIdx++)
                {
                    var field = fields[fIdx];
                    if (field.Name == "parent") continue;
                    bool isDirectThingField = typeof(Thing).IsAssignableFrom(field.FieldType);
                    bool isNonThingLoadRefField =
                        !isDirectThingField &&
                        typeof(ILoadReferenceable).IsAssignableFrom(field.FieldType) &&
                        !typeof(Def).IsAssignableFrom(field.FieldType);
                    bool isThingListField = !isDirectThingField && !isNonThingLoadRefField && IsThingReferenceListFieldType(field.FieldType);
                    if (!isDirectThingField && !isNonThingLoadRefField && !isThingListField) continue;

                    var node = FindCompFieldXmlNodeForRebind(thingNode, field.Name);
                    if (node == null &&
                        refScribeBindings != null &&
                        refScribeBindings.TryGetValue((field.Module, field.MetadataToken), out var refBinding) &&
                        !refBinding.IsAmbiguous &&
                        refBinding.HasProvableLabel &&
                        !string.IsNullOrEmpty(refBinding.XmlLabel))
                    {
                        node = FindCompFieldXmlNodeForRebind(thingNode, refBinding.XmlLabel!);
                    }
                    bool isPersistedRef = persistedRefFields != null && persistedRefFields.Contains(field);

                    if (isThingListField)
                    {
                        if (comp is CompAffectedByFacilities or CompAssignableToPawn)
                            continue;

                        if (node == null)
                        {
                            if (isPersistedRef &&
                                field.GetValue(comp) is System.Collections.IList { Count: > 0 } staleList)
                            {
                                matchedFieldNodes ??= BuildMatchedThingAndCompFieldNodes(thingNode, (ThingWithComps)existing, components);
                                if (!HasUnmatchedContainerListReference(thingNode, matchedFieldNodes, staleList))
                                {
                                    try
                                    {
                                        staleList.Clear();
                                        cleared++;
                                        lastBound = $"{field.Name}: clearedList->empty(omitted)";
                                    }
                                    catch (Exception ex)
                                    {
                                        rejected++;
                                        SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.ClearCompRefList", ex);
                                        complete = false;
                                    }
                                }
                            }
                            continue;
                        }

                        bool listExplicitNull = string.Equals(node.Attributes?["IsNull"]?.Value, "true", StringComparison.OrdinalIgnoreCase);
                        if (listExplicitNull)
                        {
                            if (isPersistedRef && field.GetValue(comp) is System.Collections.IList { Count: > 0 } nullList)
                            {
                                try
                                {
                                    nullList.Clear();
                                    cleared++;
                                    lastBound = $"{field.Name}: clearedList->null";
                                }
                                catch (Exception ex)
                                {
                                    rejected++;
                                    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.ClearCompRefList", ex);
                                    complete = false;
                                }
                            }
                            continue;
                        }

                        Type elemType = field.FieldType.GetGenericArguments()[0];
                        List<Thing>? desiredList = null;
                        bool sawRefElement = false;
                        bool sawNonRefElement = false;
                        bool listAllResolved = true;
                        foreach (XmlNode child in node.ChildNodes)
                        {
                            if (child is not XmlElement liEl) continue;
                            if (liEl.HasChildNodes && liEl.FirstChild is XmlElement)
                            {
                                // Deep-serialized inner Thing list rather than LookMode.Reference IDs
                                sawNonRefElement = true;
                                break;
                            }
                            string liText = liEl.InnerText.Trim();
                            if (string.IsNullOrEmpty(liText) || liText.Equals("null", StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (!liText.StartsWith("Thing_", StringComparison.Ordinal))
                            {
                                sawNonRefElement = true;
                                break;
                            }

                            sawRefElement = true;
                            requested++;
                            int liTargetId;
                            try { liTargetId = Thing.IDNumberFromThingID(liText); }
                            catch (FormatException) { rejected++; complete = false; listAllResolved = false; continue; }
                            if (liTargetId <= 0)
                            {
                                rejected++;
                                complete = false;
                                listAllResolved = false;
                                continue;
                            }

                            var liCandidate = FindLiveThingOnMapById(map, liTargetId);
                            bool liOnSameMap = liCandidate != null && !liCandidate.Destroyed &&
                                               (ReferenceEquals(liCandidate.Map, map) || map.listerThings?.Contains(liCandidate) == true);
                            if (liCandidate == null || !liOnSameMap || !elemType.IsInstanceOfType(liCandidate))
                            {
                                rejected++;
                                complete = false;
                                listAllResolved = false;
                                continue;
                            }
                            (desiredList ??= new List<Thing>()).Add(liCandidate);
                        }

                        if (!sawNonRefElement && (sawRefElement || !node.HasChildNodes))
                        {
                            int desiredCount = desiredList?.Count ?? 0;
                            var curList = field.GetValue(comp) as System.Collections.IList;
                            bool matches = curList != null && curList.Count == desiredCount;
                            if (matches && desiredCount > 0)
                            {
                                for (int k = 0; k < desiredCount; k++)
                                {
                                    if (!ReferenceEquals(curList![k], desiredList![k]))
                                    {
                                        matches = false;
                                        break;
                                    }
                                }
                            }

                            if (!matches && (desiredCount > 0 || (isPersistedRef && listAllResolved)))
                            {
                                try
                                {
                                    if (curList == null)
                                    {
                                        curList = Activator.CreateInstance(field.FieldType) as System.Collections.IList;
                                        if (curList != null)
                                            field.SetValue(comp, curList);
                                    }
                                    if (curList != null)
                                    {
                                        curList.Clear();
                                        for (int k = 0; k < desiredCount; k++)
                                            curList.Add(desiredList![k]);
                                        if (desiredCount > 0)
                                            repaired += desiredCount;
                                        else
                                            cleared++;
                                        lastBound = $"{field.Name}: boundList[{desiredCount}]";
                                    }
                                }
                                catch (Exception ex)
                                {
                                    rejected++;
                                    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.BindCompRefList", ex);
                                    complete = false;
                                }
                            }
                        }
                        continue;
                    }

                    if (node == null)
                    {
                        if (isPersistedRef && field.GetValue(comp) is ILoadReferenceable staleRef && staleRef is not Def)
                        {
                            string? staleLoadId = null;
                            try { staleLoadId = staleRef.GetUniqueLoadID(); } catch { }
                            matchedFieldNodes ??= BuildMatchedThingAndCompFieldNodes(thingNode, (ThingWithComps)existing, components);
                            bool presentUnderCustomLeafTag =
                                !string.IsNullOrEmpty(staleLoadId) &&
                                HasUnmatchedDirectLeafReference(thingNode, matchedFieldNodes, staleLoadId);
                            if (!presentUnderCustomLeafTag)
                            {
                                try
                                {
                                    field.SetValue(comp, null);
                                    cleared++;
                                    lastBound = $"{field.Name}: cleared->null(omitted)";
                                }
                                catch (Exception ex)
                                {
                                    rejected++;
                                    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.ClearCompReference", ex);
                                    complete = false;
                                }
                            }
                        }
                        continue;
                    }

                    if (node.HasChildNodes && node.FirstChild is XmlElement) continue;
                    string id = node.InnerText.Trim();
                    bool explicitNullAttr = string.Equals(node.Attributes?["IsNull"]?.Value, "true", StringComparison.OrdinalIgnoreCase);
                    if (explicitNullAttr || id.Equals("null", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(id))
                    {
                        if (isPersistedRef && field.GetValue(comp) != null)
                        {
                            try
                            {
                                field.SetValue(comp, null);
                                cleared++;
                                lastBound = $"{field.Name}: cleared->null";
                            }
                            catch (Exception ex)
                            {
                                rejected++;
                                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.ClearCompReference", ex);
                                complete = false;
                            }
                        }
                        continue;
                    }

                    if (!id.StartsWith("Thing_", StringComparison.Ordinal))
                        continue;
                    requested++;
                    int targetId;
                    try { targetId = Thing.IDNumberFromThingID(id); }
                    catch (FormatException) { rejected++; complete = false; continue; }
                    if (targetId <= 0)
                    {
                        rejected++;
                        complete = false;
                        continue;
                    }
                    var candidate = FindLiveThingOnMapById(map, targetId);
                    if (ReferenceEquals(field.GetValue(comp), candidate) && candidate != null) continue;
                    bool onSameMap = candidate != null && !candidate.Destroyed &&
                                     (ReferenceEquals(candidate.Map, map) || map.listerThings?.Contains(candidate) == true);
                    if (candidate == null || !onSameMap || !field.FieldType.IsInstanceOfType(candidate))
                    {
                        rejected++;
                        complete = false;
                        continue;
                    }
                    try
                    {
                        field.SetValue(comp, candidate);
                        if (field.GetValue(comp) is Thing boundThing && ReferenceEquals(boundThing, candidate))
                        {
                            repaired++;
                            lastBound = $"{field.Name}: bound->{boundThing.GetUniqueLoadID()}, spawn={boundThing.Spawned}";
                        }
                        else
                        {
                            rejected++;
                            complete = false;
                        }
                    }
                    catch (Exception ex)
                    {
                        rejected++;
                        SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.BindCompReference", ex);
                        complete = false;
                    }
                }
            }
        }
        unresolvedReferenceCount = rejected;
        diagnostic = $"{lastBound}; net complete={complete}, requested={requested}, repaired={repaired}, cleared={cleared}, rejected={rejected}, unprovableOmitted={unprovableOmitted}";
        return complete;
    }

    private static bool IsThingReferenceListFieldType(Type fieldType) =>
        CompSchemaRegistry.IsThingReferenceListFieldType(fieldType);

    private static bool IsOmittedDefaultResetEligibleFieldType(Type fieldType) =>
        CompSchemaRegistry.IsOmittedDefaultResetEligibleFieldType(fieldType);

    private static object? GetPersistedFieldDefaultValue(Type compType, FieldInfo field) =>
        CompSchemaRegistry.GetPersistedFieldDefaultValue(compType, field);

    private static object? GetPersistedFieldDefaultValue(Type fieldType) =>
        CompSchemaRegistry.GetPersistedFieldDefaultValue(fieldType);

    private static HashSet<XmlNode> BuildMatchedThingAndCompFieldNodes(
        XmlNode thingNode,
        ThingWithComps existing,
        IReadOnlyList<ThingComp> components)
    {
        var matched = new HashSet<XmlNode>(ReferenceEqualityComparer.Instance);
        for (Type? t = existing.GetType(); t != null && t != typeof(object); t = t.BaseType)
        {
            var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                var n = FindCompFieldXmlNodeForRebind(thingNode, fields[i].Name);
                if (n != null) matched.Add(n);
            }
        }
        for (int c = 0; c < components.Count; c++)
        {
            var comp = components[c];
            if (comp == null) continue;
            var scribeBindings = SectorIntegrityReconciler.GetCachedCompScribeFieldBindings(comp.GetType());
            for (Type? t = comp.GetType(); t != null && t != typeof(ThingComp) && t != typeof(object); t = t.BaseType)
            {
                var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < fields.Length; i++)
                {
                    var n = FindCompFieldXmlNodeForRebind(thingNode, fields[i].Name);
                    if (n != null) matched.Add(n);
                    if (scribeBindings != null &&
                        scribeBindings.TryGetValue((fields[i].Module, fields[i].MetadataToken), out var b) &&
                        !b.IsAmbiguous && b.HasProvableLabel && !string.IsNullOrEmpty(b.XmlLabel))
                    {
                        var aliasedNode = FindCompFieldXmlNodeForRebind(thingNode, b.XmlLabel!);
                        if (aliasedNode != null) matched.Add(aliasedNode);
                    }
                }
            }
        }
        return matched;
    }

    private static bool HasUnmatchedDirectLeafReference(
        XmlNode thingNode,
        HashSet<XmlNode> matchedFieldNodes,
        string staleLoadId)
    {
        for (XmlNode? child = thingNode.FirstChild; child != null; child = child.NextSibling)
        {
            if (child.NodeType != XmlNodeType.Element) continue;
            if (child.HasChildNodes && child.FirstChild is XmlElement) continue;
            if (matchedFieldNodes.Contains(child)) continue;
            if (string.Equals(child.InnerText.Trim(), staleLoadId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool HasUnmatchedContainerListReference(
        XmlNode thingNode,
        HashSet<XmlNode> matchedFieldNodes,
        System.Collections.IList staleList)
    {
        HashSet<string>? ids = null;
        for (int i = 0; i < staleList.Count; i++)
        {
            if (staleList[i] is Thing t)
            {
                try
                {
                    string id = t.GetUniqueLoadID();
                    if (!string.IsNullOrEmpty(id))
                        (ids ??= new HashSet<string>(StringComparer.Ordinal)).Add(id);
                }
                catch { }
            }
        }
        if (ids == null || ids.Count == 0)
            return false;

        for (XmlNode? child = thingNode.FirstChild; child != null; child = child.NextSibling)
        {
            if (child.NodeType != XmlNodeType.Element || matchedFieldNodes.Contains(child))
                continue;
            for (XmlNode? li = child.FirstChild; li != null; li = li.NextSibling)
            {
                if (li.NodeType == XmlNodeType.Element &&
                    string.Equals(li.Name, "li", StringComparison.Ordinal) &&
                    ids.Contains(li.InnerText.Trim()))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// PLAY-53: Pre-reconciles reciprocal <see cref="Pawn_Ownership"/> pointers on Client before
    /// <see cref="ScribeLoader.FinalizeLoading"/> executes <c>PostLoadInit</c>. Vanilla
    /// <see cref="CompAssignableToPawn_Bed"/> (and throne/grave/meditation/casket subclasses) prune any
    /// resolved <c>assignedPawns</c> entry whose <c>pawn.ownership.OwnedBed != parent</c> during
    /// <c>PostLoadInit</c>. Because live pawns stream via lightweight <c>PawnPose</c> deltas rather than
    /// full Scribe refreshes when auto-claiming a bed on Host, pre-linking <see cref="Pawn_Ownership"/>
    /// from <c>&lt;assignedPawns&gt;</c> keeps both <c>Building_Bed.OwnersForReading</c> and
    /// <c>pawn.ownership.OwnedBed</c> bit-exact across Host and Client without new Harmony patches.
    /// </summary>
    internal static void ReconcileAssignableBuildingPawnOwnershipBeforeFinalize(
        Thing? thing,
        XmlNode? thingNode,
        Map? targetMap,
        IReadOnlyList<Pawn>? priorAssignedPawns = null)
    {
        if (thing is not ThingWithComps twc || thingNode == null)
            return;

        CompAssignableToPawn? assignable = twc.GetComp<CompAssignableToPawn>();
        if (assignable == null)
            return;

        var desiredOwners = new List<Pawn>(4);
        if (thingNode["assignedPawns"] is XmlElement assignedEl)
        {
            for (XmlNode? child = assignedEl.FirstChild; child != null; child = child.NextSibling)
            {
                if (!string.Equals(child.Name, "li", StringComparison.Ordinal))
                    continue;
                string loadId = child.InnerText?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(loadId) || string.Equals(loadId, "null", StringComparison.OrdinalIgnoreCase))
                    continue;
                Pawn? resolved = ResolvePawnForOwnershipSync(loadId, targetMap);
                if (resolved != null && !desiredOwners.Contains(resolved))
                    desiredOwners.Add(resolved);
            }
        }

        var candidatePawns = new List<Pawn>(16);
        void AddCandidate(Pawn? p)
        {
            if (p != null && !p.Discarded && !candidatePawns.Contains(p))
                candidatePawns.Add(p);
        }

        if (priorAssignedPawns != null)
        {
            for (int i = 0; i < priorAssignedPawns.Count; i++)
                AddCandidate(priorAssignedPawns[i]);
        }
        if (assignable.AssignedPawnsForReading is { } curAssigned)
        {
            for (int i = 0; i < curAssigned.Count; i++)
                AddCandidate(curAssigned[i]);
        }
        var mapThings = targetMap?.listerThings?.AllThings;
        if (mapThings != null)
        {
            for (int i = 0; i < mapThings.Count; i++)
            {
                if (mapThings[i] is Pawn mp)
                    AddCandidate(mp);
            }
        }
        if (Scribe.loader?.crossRefs is { } crossRefs &&
            CrossRefDirField?.GetValue(crossRefs) is LoadedObjectDirectory dir &&
            DirByLoadIdField?.GetValue(dir) is Dictionary<string, ILoadReferenceable> byLoadId)
        {
            foreach (var obj in byLoadId.Values)
            {
                if (obj is Pawn dp)
                    AddCandidate(dp);
            }
        }

        for (int i = 0; i < desiredOwners.Count; i++)
            desiredOwners[i].ownership ??= new Pawn_Ownership(desiredOwners[i]);

        string compTypeName = assignable.GetType().Name;
        bool isDeathrestCasket = twc is Building_Bed maybeCasket &&
            (string.Equals(compTypeName, "CompAssignableToPawn_DeathrestCasket", StringComparison.Ordinal) ||
             (ModsConfig.BiotechActive && maybeCasket.def != null && maybeCasket.def == ThingDefOf.DeathrestCasket));

        if (isDeathrestCasket && twc is Building_Bed casketBed)
        {
            for (int i = 0; i < candidatePawns.Count; i++)
            {
                var cp = candidatePawns[i];
                if (cp.ownership != null &&
                    ReferenceEquals(cp.ownership.AssignedDeathrestCasket, casketBed) &&
                    !desiredOwners.Contains(cp))
                {
                    PawnOwnershipSetAssignedDeathrestCasketMethod?.Invoke(cp.ownership, new object?[] { null });
                }
            }
            for (int i = 0; i < desiredOwners.Count; i++)
            {
                var p = desiredOwners[i];
                var own = p.ownership!;
                if (own.AssignedDeathrestCasket is { } prevCasket && !ReferenceEquals(prevCasket, casketBed))
                    prevCasket.TryGetComp<CompAssignableToPawn>()?.ForceRemovePawn(p);
                if (!ReferenceEquals(own.AssignedDeathrestCasket, casketBed))
                    PawnOwnershipSetAssignedDeathrestCasketMethod?.Invoke(own, new object?[] { casketBed });
            }
            return;
        }

        if (twc is Building_Bed bed)
        {
            for (int i = 0; i < candidatePawns.Count; i++)
            {
                var cp = candidatePawns[i];
                if (cp.ownership != null &&
                    ReferenceEquals(cp.ownership.OwnedBed, bed) &&
                    (bed.Medical || !desiredOwners.Contains(cp)))
                {
                    PawnOwnershipIntOwnedBedField?.SetValue(cp.ownership, null);
                }
            }
            if (!bed.Medical)
            {
                for (int i = 0; i < desiredOwners.Count; i++)
                {
                    var p = desiredOwners[i];
                    var own = p.ownership!;
                    if (own.OwnedBed is { } prevBed && !ReferenceEquals(prevBed, bed))
                        prevBed.TryGetComp<CompAssignableToPawn>()?.ForceRemovePawn(p);
                    if (!ReferenceEquals(own.OwnedBed, bed))
                        PawnOwnershipIntOwnedBedField?.SetValue(own, bed);
                }
            }
            return;
        }

        if (twc is Building_Throne throne)
        {
            for (int i = 0; i < candidatePawns.Count; i++)
            {
                var cp = candidatePawns[i];
                if (cp.ownership != null &&
                    ReferenceEquals(cp.ownership.AssignedThrone, throne) &&
                    !desiredOwners.Contains(cp))
                {
                    PawnOwnershipSetAssignedThroneMethod?.Invoke(cp.ownership, new object?[] { null });
                }
            }
            for (int i = 0; i < desiredOwners.Count; i++)
            {
                var p = desiredOwners[i];
                var own = p.ownership!;
                if (own.AssignedThrone is { } prevThrone && !ReferenceEquals(prevThrone, throne))
                    prevThrone.TryGetComp<CompAssignableToPawn>()?.ForceRemovePawn(p);
                if (!ReferenceEquals(own.AssignedThrone, throne))
                    PawnOwnershipSetAssignedThroneMethod?.Invoke(own, new object?[] { throne });
            }
            return;
        }

        if (twc is Building_Grave grave)
        {
            for (int i = 0; i < candidatePawns.Count; i++)
            {
                var cp = candidatePawns[i];
                if (cp.ownership != null &&
                    ReferenceEquals(cp.ownership.AssignedGrave, grave) &&
                    !desiredOwners.Contains(cp))
                {
                    PawnOwnershipSetAssignedGraveMethod?.Invoke(cp.ownership, new object?[] { null });
                }
            }
            for (int i = 0; i < desiredOwners.Count; i++)
            {
                var p = desiredOwners[i];
                var own = p.ownership!;
                if (own.AssignedGrave is { } prevGrave && !ReferenceEquals(prevGrave, grave))
                    prevGrave.TryGetComp<CompAssignableToPawn>()?.ForceRemovePawn(p);
                if (!ReferenceEquals(own.AssignedGrave, grave))
                    PawnOwnershipSetAssignedGraveMethod?.Invoke(own, new object?[] { grave });
            }
            return;
        }

        if (twc is Building spot && string.Equals(compTypeName, "CompAssignableToPawn_MeditationSpot", StringComparison.Ordinal))
        {
            for (int i = 0; i < candidatePawns.Count; i++)
            {
                var cp = candidatePawns[i];
                if (cp.ownership != null &&
                    ReferenceEquals(cp.ownership.AssignedMeditationSpot, spot) &&
                    !desiredOwners.Contains(cp))
                {
                    PawnOwnershipSetAssignedMeditationSpotMethod?.Invoke(cp.ownership, new object?[] { null });
                }
            }
            for (int i = 0; i < desiredOwners.Count; i++)
            {
                var p = desiredOwners[i];
                var own = p.ownership!;
                if (own.AssignedMeditationSpot is { } prevSpot && !ReferenceEquals(prevSpot, spot))
                    prevSpot.TryGetComp<CompAssignableToPawn>()?.ForceRemovePawn(p);
                if (!ReferenceEquals(own.AssignedMeditationSpot, spot))
                    PawnOwnershipSetAssignedMeditationSpotMethod?.Invoke(own, new object?[] { spot });
            }
        }
    }

    private static Pawn? ResolvePawnForOwnershipSync(string loadId, Map? targetMap)
    {
        if (string.IsNullOrEmpty(loadId))
            return null;

        if (Scribe.loader?.crossRefs is { } crossRefs &&
            CrossRefDirField?.GetValue(crossRefs) is LoadedObjectDirectory dir &&
            DirByLoadIdField?.GetValue(dir) is Dictionary<string, ILoadReferenceable> byLoadId &&
            byLoadId.TryGetValue(loadId, out var directObj) &&
            directObj is Pawn dirPawn &&
            !dirPawn.Discarded)
        {
            return dirPawn;
        }

        return FindExistingPawnByLoadId(loadId, targetMap);
    }

    private static Dictionary<string, Pawn> HarvestReusableHeldAndRecentPawns(Thing existing)
    {
        var map = new Dictionary<string, Pawn>(StringComparer.Ordinal);

        void AddPawnKeys(Pawn? p)
        {
            if (p == null || p.Discarded || p.Spawned) return;
            if (!string.IsNullOrEmpty(p.ThingID))
                map[p.ThingID] = p;
            try
            {
                string uid = p.GetUniqueLoadID();
                if (!string.IsNullOrEmpty(uid))
                    map[uid] = p;
            }
            catch (Exception faultEx39) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch39", faultEx39); }
            if (p.thingIDNumber > 0)
                map[p.thingIDNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)] = p;
        }

        lock (RecentlyDespawnedLock)
        {
            foreach (var kv in RecentlyDespawnedPawns)
                AddPawnKeys(kv.Value);
        }

        if (existing is not Corpse)
        {
            var visited = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
            var queue = new Queue<IThingHolder>();
            if (existing is IThingHolder direct) queue.Enqueue(direct);
            if (existing is ThingWithComps twc && twc.AllComps != null)
            {
                for (int i = 0; i < twc.AllComps.Count; i++)
                    if (twc.AllComps[i] is IThingHolder ch) queue.Enqueue(ch);
            }

            var children = new List<IThingHolder>(4);
            while (queue.Count > 0)
            {
                var h = queue.Dequeue();
                if (h == null || !visited.Add(h)) continue;
                ThingOwner? held = null;
                try { held = h.GetDirectlyHeldThings(); } catch (Exception faultEx40) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch40", faultEx40); }
                if (held != null && GetThingOwnerContentsLookMode(held) == LookMode.Deep)
                {
                    for (int i = 0; i < held.Count; i++)
                    {
                        if (held[i] is Pawn hp && !hp.Discarded)
                            AddPawnKeys(hp);
                    }
                }

                children.Clear();
                try { h.GetChildHolders(children); } catch (Exception faultEx41) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch41", faultEx41); }
                for (int i = 0; i < children.Count; i++)
                    if (children[i] != null && !visited.Contains(children[i])) queue.Enqueue(children[i]);
            }
        }

        return map;
    }

    private static readonly Dictionary<Type, ThingDef> ReusedPawnStubDefByType = new();

    internal static ThingDef EnsureReusedPawnStubDef(Type? concretePawnType = null)
    {
        Type targetType = concretePawnType != null && typeof(Pawn).IsAssignableFrom(concretePawnType)
            ? concretePawnType
            : typeof(Pawn);

        if (ReusedPawnStubDefByType.TryGetValue(targetType, out ThingDef? cached))
            return cached;

        string stubDefName = targetType == typeof(Pawn)
            ? "__RimCoop_ReusedPawnStub__"
            : $"__RimCoop_ReusedPawnStub_{targetType.Name}__";
        var existing = DefDatabase<ThingDef>.GetNamedSilentFail(stubDefName);
        if (existing != null && existing.thingClass == targetType)
        {
            ReusedPawnStubDefByType[targetType] = existing;
            return existing;
        }

        var stubDef = new ThingDef
        {
            defName = stubDefName,
            label = string.Empty,
            thingClass = targetType,
            category = ThingCategory.Pawn,
            comps = new List<CompProperties>(),
            race = new RaceProperties { intelligence = Intelligence.ToolUser }
        };
        stubDef.ResolveDefNameHash();
        // Register ONLY in defsByName so Scribe_Defs / GetNamedSilentFail resolve it in O(1)
        // without polluting DefDatabase<ThingDef>.AllDefs (Dialog_AutoSlaughter, ITab_PenAnimals, ThingFilter, etc.).
        if (ThingDefDatabaseByNameField?.GetValue(null) is Dictionary<string, ThingDef> defsByName)
            defsByName[stubDefName] = stubDef;
        ReusedPawnStubDefByType[targetType] = stubDef;
        return stubDef;
    }

    internal static Dictionary<int, Pawn> PrepareDeepHeldPawnStubsInXml(
        XmlNode thingNode,
        Dictionary<string, Pawn> candidateLivePawns)
    {
        var reusedByThingId = new Dictionary<int, Pawn>();
        if (candidateLivePawns.Count == 0)
            return reusedByThingId;

        var innerLists = thingNode.SelectNodes(".//innerList");
        if (innerLists == null || innerLists.Count == 0)
            return reusedByThingId;

        for (int l = 0; l < innerLists.Count; l++)
        {
            if (innerLists[l] is not XmlElement listEl) continue;
            for (XmlNode? child = listEl.FirstChild; child != null; child = child.NextSibling)
            {
                if (child is not XmlElement li) continue;
                XmlElement? idEl = li["id"];
                if (idEl == null) continue;

                string classAttr = li.GetAttribute("Class");
                bool looksLikePawn =
                    li["ageTracker"] != null ||
                    li["kindDef"] != null ||
                    li["healthTracker"] != null ||
                    (!string.IsNullOrEmpty(classAttr) && classAttr.Contains("Pawn", StringComparison.Ordinal));
                if (!looksLikePawn) continue;

                string rawId = idEl.InnerText.Trim();
                if (string.IsNullOrEmpty(rawId)) continue;

                if (!candidateLivePawns.TryGetValue(rawId, out Pawn? livePawn) &&
                    !candidateLivePawns.TryGetValue("Thing_" + rawId, out livePawn))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(classAttr))
                {
                    var reqType = ResolveTypeInLoadedAssemblies(classAttr);
                    if (reqType != null && !reqType.IsInstanceOfType(livePawn))
                        continue;
                }

                // Strip heavy tracker sub-elements AND swap <def> to a zero-comp Pawn stub ThingDef so
                // Scribe_Deep instantiates only a bare Pawn placeholder without running modded race
                // ThingComp.PostExposeData() (e.g. Axolotl.Comp_Cultivation / HAR AlienComp) on an uninitialized stub.
                ThingDef stubDef = EnsureReusedPawnStubDef(livePawn.GetType());
                for (XmlNode? sub = li.FirstChild; sub != null;)
                {
                    XmlNode? next = sub.NextSibling;
                    if (sub.Name is not ("def" or "id"))
                        li.RemoveChild(sub);
                    sub = next;
                }
                XmlElement? defEl = li["def"];
                if (defEl == null)
                {
                    defEl = li.OwnerDocument!.CreateElement("def");
                    li.PrependChild(defEl);
                }
                defEl.InnerText = stubDef.defName;

                reusedByThingId[livePawn.thingIDNumber] = livePawn;
            }
        }

        return reusedByThingId;
    }

    private static void RebindReusedHeldPawnsBeforeFinalize(Thing existing, Dictionary<int, Pawn> reusedByThingId)
    {
        var saveables = PostLoadSaveablesField?.GetValue(Scribe.loader.initer) as HashSet<IExposable>;
        var crossRefList = Scribe.loader.crossRefs.crossReferencingExposables;
        HashSet<object>? detachedStubObjects = null;

        var visited = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<IThingHolder>();
        if (existing is IThingHolder direct) queue.Enqueue(direct);
        if (existing is ThingWithComps twc && twc.AllComps != null)
        {
            for (int i = 0; i < twc.AllComps.Count; i++)
                if (twc.AllComps[i] is IThingHolder ch) queue.Enqueue(ch);
        }

        var children = new List<IThingHolder>(4);
        while (queue.Count > 0)
        {
            var h = queue.Dequeue();
            if (h == null || !visited.Add(h)) continue;

            ThingOwner? held = null;
            try { held = h.GetDirectlyHeldThings(); } catch (Exception faultEx42) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch42", faultEx42); }
            if (held != null && GetThingOwnerInnerList(held) is System.Collections.IList innerList)
            {
                for (int i = 0; i < innerList.Count; i++)
                {
                    if (innerList[i] is not Pawn stub) continue;
                    if (!reusedByThingId.TryGetValue(stub.thingIDNumber, out Pawn? livePawn) ||
                        ReferenceEquals(stub, livePawn))
                    {
                        continue;
                    }

                    detachedStubObjects ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
                    detachedStubObjects.Add(stub);
                    saveables?.Remove(stub);
                    crossRefList?.Remove(stub);
                    if (stub.AllComps != null)
                    {
                        for (int c = 0; c < stub.AllComps.Count; c++)
                        {
                            if (stub.AllComps[c] is IExposable sc)
                            {
                                detachedStubObjects.Add(sc);
                                saveables?.Remove(sc);
                                crossRefList?.Remove(sc);
                            }
                        }
                    }
                    ThingHoldingOwnerField?.SetValue(stub, null);

                    if (livePawn.holdingOwner != null && !ReferenceEquals(livePawn.holdingOwner, held))
                    {
                        try { livePawn.holdingOwner.Remove(livePawn); } catch (Exception faultEx43) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch43", faultEx43); }
                    }

                    innerList[i] = livePawn;
                    ThingHoldingOwnerField?.SetValue(livePawn, held);
                    try { ForgetRecentlyDespawnedPawn(livePawn.GetUniqueLoadID()); } catch (Exception faultEx44) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch44", faultEx44); }
                }
            }

            children.Clear();
            try { h.GetChildHolders(children); } catch (Exception faultEx45) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch45", faultEx45); }
            for (int i = 0; i < children.Count; i++)
                if (children[i] != null && !visited.Contains(children[i])) queue.Enqueue(children[i]);
        }

        if (detachedStubObjects != null && detachedStubObjects.Count > 0)
        {
            PurgeWantedLoadIdsForDetachedObjects(Scribe.loader.crossRefs?.loadIDs, detachedStubObjects);
        }
    }

    private static System.Collections.IList? GetThingOwnerInnerList(ThingOwner owner)
    {
        Type type = owner.GetType();
        FieldInfo? field;
        lock (CompFieldCacheLock)
        {
            if (!CachedThingOwnerInnerListFieldByType.TryGetValue(type, out field))
            {
                for (Type? t = type; t != null && t != typeof(ThingOwner) && t != typeof(object); t = t.BaseType)
                {
                    field = t.GetField("innerList", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    if (field != null) break;
                }
                CachedThingOwnerInnerListFieldByType[type] = field;
            }
        }
        return field?.GetValue(owner) as System.Collections.IList;
    }

    private static LookMode GetThingOwnerContentsLookMode(ThingOwner owner)
    {
        Type type = owner.GetType();
        FieldInfo? field;
        lock (CompFieldCacheLock)
        {
            if (!CachedThingOwnerLookModeFieldByType.TryGetValue(type, out field))
            {
                for (Type? t = type; t != null && t != typeof(object); t = t.BaseType)
                {
                    field = t.GetField("contentsLookMode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    if (field != null) break;
                }
                CachedThingOwnerLookModeFieldByType[type] = field;
            }
        }
        return field?.GetValue(owner) is LookMode lm ? lm : LookMode.Deep;
    }


    private static void RebindCachedThingCompFields(ThingWithComps twc, ThingComp[]? oldComps)
    {
        if (oldComps == null || oldComps.Length == 0)
            return;

        FieldInfo[] fields = GetCachedThingCompFields(twc.GetType());
        if (fields.Length == 0)
            return;

        var newComps = twc.AllComps;
        for (int i = 0; i < fields.Length; i++)
        {
            FieldInfo field = fields[i];
            if (field.GetValue(twc) is not ThingComp curComp)
                continue;
            if (newComps != null && newComps.Contains(curComp))
                continue;

            int oldIndex = -1;
            for (int j = 0; j < oldComps.Length; j++)
            {
                if (ReferenceEquals(oldComps[j], curComp))
                {
                    oldIndex = j;
                    break;
                }
            }
            if (oldIndex < 0)
                continue;

            ThingComp? replacement = null;
            if (newComps != null)
            {
                if (oldIndex < newComps.Count &&
                    newComps[oldIndex] is { } positional &&
                    positional.GetType() == curComp.GetType() &&
                    field.FieldType.IsInstanceOfType(positional))
                {
                    replacement = positional;
                }
                else
                {
                    for (int j = 0; j < newComps.Count; j++)
                    {
                        var candidate = newComps[j];
                        if (candidate != null &&
                            candidate.GetType() == curComp.GetType() &&
                            field.FieldType.IsInstanceOfType(candidate))
                        {
                            replacement = candidate;
                            break;
                        }
                    }
                    if (replacement == null)
                    {
                        for (int j = 0; j < newComps.Count; j++)
                        {
                            var candidate = newComps[j];
                            if (candidate != null && field.FieldType.IsInstanceOfType(candidate))
                            {
                                replacement = candidate;
                                break;
                            }
                        }
                    }
                }
            }

            field.SetValue(twc, replacement);
        }
    }

    private static FieldInfo[] GetCachedThingCompFields(Type type)
    {
        lock (CompFieldCacheLock)
        {
            if (CachedThingCompFieldsByType.TryGetValue(type, out var cached))
                return cached;

            var list = new List<FieldInfo>();
            for (Type? t = type; t != null && t != typeof(Thing) && t != typeof(object); t = t.BaseType)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < declared.Length; i++)
                {
                    if (typeof(ThingComp).IsAssignableFrom(declared[i].FieldType))
                        list.Add(declared[i]);
                }
            }

            var arr = list.Count == 0 ? Array.Empty<FieldInfo>() : list.ToArray();
            CachedThingCompFieldsByType[type] = arr;
            return arr;
        }
    }

    private static void MigrateSpawnedThingFactionIfChanged(Thing existing, Map spawnedMap, Faction? prevFaction)
    {
        Faction? newFaction = existing.Faction;
        if (ReferenceEquals(newFaction, prevFaction))
        {
            if (existing is Building sameFacBuilding && sameFacBuilding.Spawned)
            {
                try { spawnedMap.listerBuildingsRepairable?.Notify_BuildingSpawned(sameFacBuilding); }
                catch (Exception faultEx45) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch45", faultEx45); }
            }
            return;
        }

        if (existing is Building b)
        {
            try
            {
                ThingFactionField?.SetValue(b, prevFaction);
                try { spawnedMap.listerBuildingsRepairable?.Notify_BuildingDeSpawned(b); } catch (Exception faultEx46) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch46", faultEx46); }
                try { spawnedMap.listerBuildingWithTagInProximity?.Notify_BuildingDeSpawned(b); } catch (Exception faultEx47) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch47", faultEx47); }
                spawnedMap.listerBuildings?.Remove(b);
            }
            finally
            {
                ThingFactionField?.SetValue(b, newFaction);
            }

            try { spawnedMap.listerBuildingsRepairable?.Notify_BuildingSpawned(b); } catch (Exception faultEx48) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch48", faultEx48); }
            try { spawnedMap.listerArtificialBuildingsForMeditation?.Notify_BuildingSpawned(b); } catch (Exception faultEx49) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch49", faultEx49); }
            try { spawnedMap.listerBuildingWithTagInProximity?.Notify_BuildingSpawned(b); } catch (Exception faultEx50) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch50", faultEx50); }
            spawnedMap.listerBuildings?.Add(b);

            try
            {
                spawnedMap.mapDrawer?.MapMeshDirty(
                    b.Position,
                    MapMeshFlagDefOf.PowerGrid,
                    regenAdjacentCells: true,
                    regenAdjacentSections: false);
            }
            catch (Exception faultEx51) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch51", faultEx51); }

            if (b is Building_GravEngine ge)
            {
                ge.ForceSubstructureDirty();
            }
        }

        if (existing is IAttackTarget attackTarget)
        {
            try { spawnedMap.attackTargetsCache?.UpdateTarget(attackTarget); } catch (Exception faultEx52) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch52", faultEx52); }
        }

        try { spawnedMap.events?.Notify_ThingFactionChanged(prevFaction, newFaction); } catch (Exception faultEx53) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch53", faultEx53); }
    }

    public static void RefreshMapGravshipFacilities(Map? map)
    {
        if (map?.listerBuildings == null)
            return;

        var engines = new List<Building_GravEngine>(2);
        var colonistBuildings = map.listerBuildings.allBuildingsColonist;
        if (colonistBuildings != null)
        {
            for (int i = 0; i < colonistBuildings.Count; i++)
            {
                if (colonistBuildings[i] is Building_GravEngine ge && !engines.Contains(ge))
                    engines.Add(ge);
            }
        }

        var nonColonistBuildings = map.listerBuildings.allBuildingsNonColonist;
        if (nonColonistBuildings != null)
        {
            for (int i = 0; i < nonColonistBuildings.Count; i++)
            {
                if (nonColonistBuildings[i] is Building_GravEngine ge && !engines.Contains(ge))
                    engines.Add(ge);
            }
        }

        for (int i = 0; i < engines.Count; i++)
        {
            var ge = engines[i];
            ge.ForceSubstructureDirty();
            try { ge.AffectedByFacilities?.Notify_ThingChanged(); } catch (Exception faultEx54) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch54", faultEx54); }
            ge.ForceSubstructureDirty();
        }

        ResetGravshipFacilityCachesInList(colonistBuildings);
        ResetGravshipFacilityCachesInList(nonColonistBuildings);
    }

    private static void ResetGravshipFacilityCachesInList(List<Building>? buildings)
    {
        if (buildings == null)
            return;

        for (int i = 0; i < buildings.Count; i++)
        {
            var comps = buildings[i]?.AllComps;
            if (comps == null) continue;
            for (int j = 0; j < comps.Count; j++)
            {
                if (comps[j] is not CompGravshipFacility cgf)
                    continue;

                GravFacilityLastGotEnginesTickField?.SetValue(cgf, -1);
                if (cgf.engine == null && cgf.LinkedBuildings != null)
                {
                    for (int k = 0; k < cgf.LinkedBuildings.Count; k++)
                    {
                        if (cgf.LinkedBuildings[k] is Building_GravEngine linkedGe)
                        {
                            cgf.engine = linkedGe;
                            linkedGe.AddComponent(cgf);
                            break;
                        }
                    }
                }
            }
        }
    }

    internal static void DetachCompPowerConnectorBeforeKeepRefresh(CompPower? power, Map? spawnedMap)
    {
        if (power == null || power.parent?.def == null || !power.parent.def.ConnectToPower)
            return;
        if (power.Props != null && power.Props.transmitsPower)
            return;

        try
        {
            PurgeConnectorFromPowerStructures(power, spawnedMap, preserveParent: null);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Sync] KeepComps PowerNet connector detach failed for {power.parent?.ThingID}: {ex.Message}");
        }
    }

    /// <summary>
    /// PLAY-51 / PLAY-54: Reconciles a connector <see cref="CompPower"/> after runtime Scribe load or in-place refresh.
    /// Purges stale memberships left in old <see cref="PowerNet.connectors"/> or despawned transmitters queued in
    /// <c>PowerNetManager.delayedActions</c> (where vanilla <c>CompPower.LostConnectParent()</c> cleared
    /// <c>connectParent</c> without removing the connector from the old net or old transmitter's <c>connectChildren</c>),
    /// preventing duplicate <c>PowerNet.RegisterConnector</c> errors during same-tick conduit replacement.
    /// </summary>
    internal static void ReconcileSpawnedCompPowerConnector(CompPower? power, Map? spawnedMap)
    {
        if (power == null || power.parent?.def == null || !power.parent.def.ConnectToPower)
            return;
        if (power.Props != null && power.Props.transmitsPower)
            return;

        var pnm = spawnedMap?.powerNetManager;
        try
        {
            var parentTransmitter = power.connectParent;
            PurgeConnectorFromPowerStructures(power, spawnedMap, preserveParent: parentTransmitter);

            if (parentTransmitter != null)
            {
                bool parentHasLiveNet =
                    parentTransmitter.parent is { Spawned: true } pt &&
                    (spawnedMap == null || pt.Map == spawnedMap) &&
                    parentTransmitter.PowerNet != null &&
                    !IsTransmitterQueuedForDeregister(pnm, parentTransmitter);

                if (parentHasLiveNet)
                {
                    if (parentTransmitter.PowerNet!.connectors != null &&
                        !parentTransmitter.PowerNet.connectors.Contains(power))
                    {
                        parentTransmitter.PowerNet.RegisterConnector(power);
                    }
                    return;
                }

                PurgeConnectorFromPowerStructures(power, spawnedMap, preserveParent: null);
            }

            if (spawnedMap != null && power.parent.Spawned)
                pnm?.Notify_ConnectorWantsConnect(power);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Sync] PowerNet connector reconcile failed for {power.parent?.ThingID}: {ex.Message}");
        }
    }

    private static void PurgeConnectorFromPowerStructures(CompPower power, Map? spawnedMap, CompPower? preserveParent)
    {
        if (preserveParent == null)
        {
            DeduplicateConnectParentChildren(power);
            if (power.connectParent != null)
            {
                PowerConnectionMaker.DisconnectFromPowerNet(power);
                power.connectParent = null;
            }
        }
        else
        {
            DeduplicateTransmitterChild(preserveParent, power);
        }

        var pnm = spawnedMap?.powerNetManager;
        if (pnm == null)
            return;

        var preserveNet = preserveParent?.PowerNet;
        var allNets = pnm.AllNetsListForReading;
        if (allNets != null)
        {
            for (int n = 0; n < allNets.Count; n++)
            {
                var net = allNets[n];
                if (net == null) continue;

                if (ReferenceEquals(net, preserveNet))
                {
                    if (net.connectors is { Count: > 1 } netCons)
                    {
                        bool seen = false;
                        for (int c = netCons.Count - 1; c >= 0; c--)
                        {
                            if (ReferenceEquals(netCons[c], power))
                            {
                                if (seen) netCons.RemoveAt(c);
                                else seen = true;
                            }
                        }
                    }
                }
                else if (net.connectors != null)
                {
                    int guard = net.connectors.Count;
                    while (guard-- > 0 && net.connectors.Contains(power))
                    {
                        net.DeregisterConnector(power);
                    }
                }

                if (net.transmitters != null)
                {
                    for (int t = 0; t < net.transmitters.Count; t++)
                    {
                        var trans = net.transmitters[t];
                        if (trans == null) continue;
                        if (ReferenceEquals(trans, preserveParent))
                            DeduplicateTransmitterChild(trans, power);
                        else
                            RemoveTransmitterChild(trans, power);
                    }
                }
            }
        }

        if (PowerNetManagerDelayedActionsField?.GetValue(pnm) is System.Collections.IList delayedActions &&
            DelayedActionCompPowerField != null)
        {
            for (int j = delayedActions.Count - 1; j >= 0; j--)
            {
                object? entry = delayedActions[j];
                if (entry == null) continue;
                var entryComp = DelayedActionCompPowerField.GetValue(entry) as CompPower;
                if (ReferenceEquals(entryComp, power))
                {
                    delayedActions.RemoveAt(j);
                }
                else if (entryComp != null && !ReferenceEquals(entryComp, preserveParent))
                {
                    RemoveTransmitterChild(entryComp, power);
                }
            }
        }
    }

    private static bool IsTransmitterQueuedForDeregister(PowerNetManager? pnm, CompPower transmitter)
    {
        if (pnm == null ||
            PowerNetManagerDelayedActionsField?.GetValue(pnm) is not System.Collections.IList delayedActions ||
            DelayedActionCompPowerField == null ||
            DelayedActionTypeField == null)
        {
            return false;
        }

        for (int j = delayedActions.Count - 1; j >= 0; j--)
        {
            object? entry = delayedActions[j];
            if (entry == null || !ReferenceEquals(DelayedActionCompPowerField.GetValue(entry), transmitter))
                continue;
            if (Convert.ToInt32(DelayedActionTypeField.GetValue(entry)) == 1) // DelayedActionType.DeregisterTransmitter
                return true;
        }
        return false;
    }

    private static void RemoveTransmitterChild(CompPower transmitter, CompPower child)
    {
        if (transmitter.connectChildren is not { } children)
            return;

        for (int i = children.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(children[i], child))
                children.RemoveAt(i);
        }
        if (children.Count == 0)
            transmitter.connectChildren = null;
    }

    private static void DeduplicateTransmitterChild(CompPower transmitter, CompPower child)
    {
        if (transmitter.connectChildren is not { Count: > 1 } children)
            return;

        bool seen = false;
        for (int i = children.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(children[i], child))
            {
                if (seen)
                    children.RemoveAt(i);
                else
                    seen = true;
            }
        }
    }

    private static void DeduplicateConnectParentChildren(CompPower power)
    {
        if (power.connectParent != null)
            DeduplicateTransmitterChild(power.connectParent, power);
    }

    private static readonly FieldInfo? CompAutoPoweredPowerCachedField =
        typeof(CompAutoPowered).GetField("compPowerCached", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    internal static int InvokeCompUpdateOverlaysIfPresent(ThingComp comp)
    {
        if (comp == null) return 0;

        Type type = comp.GetType();
        MethodInfo[] methods;
        lock (CompFieldCacheLock)
        {
            if (!CachedUpdateOverlaysMethodsByCompType.TryGetValue(type, out methods!))
            {
                List<MethodInfo>? found = null;
                bool seenUpdateOverlays = false;
                bool seenUpdateOverlayHandle = false;
                for (Type? t = type; t != null && t != typeof(ThingComp) && t != typeof(object); t = t.BaseType)
                {
                    if (!seenUpdateOverlays)
                    {
                        var m = t.GetMethod(
                            "UpdateOverlays",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                            null,
                            Type.EmptyTypes,
                            null);
                        if (m != null)
                        {
                            seenUpdateOverlays = true;
                            (found ??= new List<MethodInfo>(2)).Add(m);
                        }
                    }

                    if (!seenUpdateOverlayHandle)
                    {
                        var mHandle = t.GetMethod(
                            "UpdateOverlayHandle",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                            null,
                            Type.EmptyTypes,
                            null);
                        if (mHandle != null)
                        {
                            seenUpdateOverlayHandle = true;
                            (found ??= new List<MethodInfo>(2)).Add(mHandle);
                        }
                    }

                    if (seenUpdateOverlays && seenUpdateOverlayHandle)
                        break;
                }

                methods = found != null ? found.ToArray() : Array.Empty<MethodInfo>();
                CachedUpdateOverlaysMethodsByCompType[type] = methods;
            }
        }

        if (methods.Length == 0)
            return 0;

        var parentThing = comp.parent;
        if (parentThing == null)
        {
            // Core comps always dereference parent.Spawned; preserve detached non-core headless test fakes only when no live Game is active.
            if (!IsNonCoreModType(type) || (Current.ProgramState == ProgramState.Playing && Current.Game != null))
                return 0;
        }
        else
        {
            if (parentThing.Destroyed ||
                !parentThing.Spawned ||
                parentThing.def == null ||
                parentThing.Map is not { Disposed: false, overlayDrawer: not null })
            {
                return 0;
            }

            if (comp.props == null && comp is not CompBreakdownable and not CompForbiddable)
                return 0;

            if (comp is CompAutoPowered autoPowered)
            {
                // Vanilla CompAutoPowered.UpdateOverlays() dereferences Flickable.SwitchIsOn without a null check
                // (e.g. CompLightball / CompLoudspeaker / modded CompAutoPowered buildings without CompFlickable).
                if (autoPowered.Flickable == null)
                    return 0;
                if (parentThing.MapHeld?.gameConditionManager == null)
                    return 0;
                if (CompAutoPoweredPowerCachedField != null && CompAutoPoweredPowerCachedField.GetValue(autoPowered) == null)
                {
                    CompAutoPoweredPowerCachedField.SetValue(autoPowered, parentThing.TryGetComp<CompPowerTrader>());
                }
            }
        }

        int invoked = 0;
        for (int i = 0; i < methods.Length; i++)
        {
            try
            {
                methods[i].Invoke(comp, null);
                invoked++;
            }
            catch (Exception faultEx87)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch87", faultEx87);
            }
        }
        return invoked;
    }

    private static void CleanupOldCompPowerBeforeRefresh(CompPower oldPower, Map spawnedMap, Thing existing)
    {
        var pnm = spawnedMap.powerNetManager;
        if (pnm == null) return;

        try
        {
            if (oldPower.parent?.def?.ConnectToPower == true &&
                (oldPower.Props == null || !oldPower.Props.transmitsPower))
            {
                PurgeConnectorFromPowerStructures(oldPower, spawnedMap, preserveParent: null);
            }
            else
            {
                if (PowerNetManagerDelayedActionsField?.GetValue(pnm) is System.Collections.IList delayedActions &&
                    DelayedActionCompPowerField != null)
                {
                    for (int j = delayedActions.Count - 1; j >= 0; j--)
                    {
                        object? entry = delayedActions[j];
                        if (entry != null && ReferenceEquals(DelayedActionCompPowerField.GetValue(entry), oldPower))
                        {
                            delayedActions.RemoveAt(j);
                        }
                    }
                }

                if (oldPower.connectParent != null)
                {
                    PowerConnectionMaker.DisconnectFromPowerNet(oldPower);
                }
            }

            if (oldPower.Props != null && oldPower.Props.transmitsPower)
            {
                var net = oldPower.transNet ?? spawnedMap.powerNetGrid?.TransmittedPowerNetAt(existing.Position);
                if (net != null)
                    pnm.DeletePowerNet(net);
                PowerConnectionMaker.DisconnectAllFromTransmitterAndSetWantConnect(oldPower, spawnedMap);
                oldPower.ResetPowerVars();
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Sync] PowerNet cleanup failed for {existing.ThingID}: {ex.Message}");
        }
    }

    private static void CleanupOldCompFacilityBeforeRefresh(CompFacility oldFacility, Thing existing)
    {
        try
        {
            if (oldFacility.LinkedBuildings.Count > 0)
            {
                var linkedTargets = oldFacility.LinkedBuildings.ToArray();
                for (int i = 0; i < linkedTargets.Length; i++)
                {
                    linkedTargets[i]?.TryGetComp<CompAffectedByFacilities>()?.Notify_LinkRemoved(existing);
                }
                oldFacility.LinkedBuildings.Clear();
            }

            if (oldFacility is CompGravshipFacility oldGrav && oldGrav.engine != null)
            {
                oldGrav.engine.RemoveComponent(oldGrav);
                oldGrav.engine = null;
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Sync] Facility cleanup failed for {existing.ThingID}: {ex.Message}");
        }
    }

    internal sealed class ThingCompExposableProxy(ThingComp comp) : IExposable
    {
        public void ExposeData() => comp.PostExposeData();
    }

    private const int MaxNormalizedAuthoritativeEntityCacheEntries = 65_536;
    private static readonly HashSet<int> NormalizedAuthoritativePawnRenderIds = new();
    private static readonly HashSet<int> NormalizedAuthoritativeHeldThingIds = new();

    internal static void ResetAuthoritativePawnSyncNormalizationCache()
    {
        NormalizedAuthoritativePawnRenderIds.Clear();
        NormalizedAuthoritativeHeldThingIds.Clear();
    }

    /// <summary>
    /// R611: Ensures authoritative Host Pawns execute lazy one-time render-tree initialization
    /// (<see cref="PawnRenderer.EnsureGraphicsInitialized"/> -&gt; <see cref="ThingComp.CompRenderNodes"/>)
    /// and unspawned held mod item <see cref="ThingComp.PostLoadInit"/> idempotence before replication,
    /// preventing off-screen vs on-screen lazy initialization asymmetry and procedurally generated
    /// held-gear <c>PostLoadInit</c> drift across all mods.
    /// </summary>
    public static void NormalizeAuthoritativePawnForSyncOnHost(
        Pawn? pawn,
        Map? map = null,
        bool allowHeadlessForTest = false)
    {
        if (pawn == null || pawn.Destroyed || Scribe.mode != LoadSaveMode.Inactive)
            return;

        bool isLiveHost = AuthoritativeHostActiveHook?.Invoke() == true;
        if (!isLiveHost && !allowHeadlessForTest)
            return;

        if (!allowHeadlessForTest &&
            (!UnityData.IsInMainThread ||
             Current.ProgramState != ProgramState.Playing ||
             LongEventHandler.AnyEventNowOrWaiting))
        {
            return;
        }

        if (!allowHeadlessForTest && PlayDataLoader.Loaded && pawn.thingIDNumber >= 0)
        {
            if (NormalizedAuthoritativePawnRenderIds.Count >= MaxNormalizedAuthoritativeEntityCacheEntries)
                NormalizedAuthoritativePawnRenderIds.Clear();

            if (NormalizedAuthoritativePawnRenderIds.Add(pawn.thingIDNumber))
            {
                try
                {
                    pawn.Drawer?.renderer?.EnsureGraphicsInitialized();
                }
                catch (Exception ex)
                {
                    SyncFaultTracker.RecordRecoverable(
                        SyncFaultCategory.Serialization,
                        "ThingScribeSerializer.NormalizePawnRenderTree",
                        ex,
                        $"pawn={pawn.ThingID}");
                }
            }
        }

        Map? contextMap = map ?? pawn.MapHeld;
        NormalizeUnspawnedHeldThingListOnHost<ThingWithComps>(pawn.equipment?.AllEquipmentListForReading, contextMap);
        NormalizeUnspawnedHeldThingListOnHost<Apparel>(pawn.apparel?.WornApparel, contextMap);
        NormalizeUnspawnedHeldThingListOnHost<Thing>(pawn.inventory?.innerContainer, contextMap);
        if (pawn.carryTracker?.CarriedThing is ThingWithComps carriedTwc)
            NormalizeSingleUnspawnedHeldItemOnHost(carriedTwc, contextMap);
    }

    public static void NormalizeAllAuthoritativePawnsForSyncOnHost()
    {
        if (AuthoritativeHostActiveHook?.Invoke() != true ||
            !UnityData.IsInMainThread ||
            Current.ProgramState != ProgramState.Playing ||
            Scribe.mode != LoadSaveMode.Inactive ||
            LongEventHandler.AnyEventNowOrWaiting)
        {
            return;
        }

        var game = Current.Game;
        if (game == null)
            return;

        var maps = game.Maps;
        if (maps != null)
        {
            for (int m = 0; m < maps.Count; m++)
            {
                var map = maps[m];
                if (map == null || map.Disposed) continue;
                var pawns = map.mapPawns?.AllPawns;
                if (pawns == null) continue;
                for (int i = 0; i < pawns.Count; i++)
                    NormalizeAuthoritativePawnForSyncOnHost(pawns[i], map);
            }
        }

        var worldObjects = game.World?.worldObjects?.AllWorldObjects;
        if (worldObjects != null)
        {
            for (int w = 0; w < worldObjects.Count; w++)
            {
                if (worldObjects[w] is Caravan caravan && caravan.PawnsListForReading is { } caravanPawns)
                {
                    for (int p = 0; p < caravanPawns.Count; p++)
                        NormalizeAuthoritativePawnForSyncOnHost(caravanPawns[p], null);
                }
            }
        }
    }

    private static void NormalizeUnspawnedHeldThingListOnHost<T>(IList<T>? items, Map? map) where T : Thing
    {
        if (items == null || items.Count == 0)
            return;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is ThingWithComps twc)
                NormalizeSingleUnspawnedHeldItemOnHost(twc, map);
        }
    }

    private static void NormalizeSingleUnspawnedHeldItemOnHost(ThingWithComps item, Map? map)
    {
        if (item == null || item.Destroyed || item.Spawned || Scribe.mode != LoadSaveMode.Inactive)
            return;

        var comps = item.AllComps;
        if (comps == null || comps.Count == 0)
            return;

        bool hasNonCoreComp = false;
        for (int i = 0; i < comps.Count; i++)
        {
            var c = comps[i];
            if (c != null && IsNonCoreModType(c.GetType()))
            {
                hasNonCoreComp = true;
                break;
            }
        }
        if (!hasNonCoreComp)
            return;

        if (item.thingIDNumber >= 0)
        {
            if (NormalizedAuthoritativeHeldThingIds.Count >= MaxNormalizedAuthoritativeEntityCacheEntries)
                NormalizedAuthoritativeHeldThingIds.Clear();
            if (!NormalizedAuthoritativeHeldThingIds.Add(item.thingIDNumber))
                return;
        }

        for (int i = 0; i < comps.Count; i++)
        {
            var comp = comps[i];
            if (comp == null || !IsNonCoreModType(comp.GetType()))
                continue;
            try
            {
                if (TrySerializeThingComp(comp, out string compXml) && !string.IsNullOrWhiteSpace(compXml))
                    TryRefreshExposableInPlace(new ThingCompExposableProxy(comp), compXml, map);
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(
                    SyncFaultCategory.Serialization,
                    "ThingScribeSerializer.NormalizeHeldModComp",
                    ex,
                    $"item={item.ThingID},comp={comp.GetType().FullName}");
            }
        }
    }

    public static bool TrySerializeThingComp(ThingComp comp, out string xml)
    {
        xml = string.Empty;
        if (comp == null) return false;
        return TrySerializeExposable(new ThingCompExposableProxy(comp), out xml);
    }

    internal static void ReconcileSpawnedCompGlower(CompGlower? glower, Map? map)
    {
        if (glower == null || map?.glowGrid == null) return;
        try
        {
            map.glowGrid.DeRegisterGlower(glower);
            if (glower.Glows)
                map.glowGrid.RegisterGlower(glower);
        }
        catch (Exception faultEx55) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch55", faultEx55); }
    }

    public static bool TryRefreshThingCompInPlace(ThingComp comp, string xml, Map? targetMap)
    {
        if (comp == null || comp.parent is Pawn || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        var parent = comp.parent;
        var parentMap = parent != null && parent.Spawned ? parent.Map : null;
        bool hasPriorColor = false;
        UnityEngine.Color prevColor = default, prevColorTwo = default;
        ThingStyleDef? prevStyle = null;
        ColorDef? prevPaint = null;
        if (parent != null && parentMap != null)
        {
            try
            {
                prevColor = parent.DrawColor;
                prevColorTwo = parent.DrawColorTwo;
                prevStyle = parent.StyleDef;
                prevPaint = (parent as Building)?.PaintColorDef;
                hasPriorColor = true;
            }
            catch (Exception faultEx56) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch56", faultEx56); }
        }

        if (!TryRefreshExposableInPlace(new ThingCompExposableProxy(comp), xml, targetMap))
            return false;

        if (comp is CompGlower refreshedGlower && parentMap != null)
            ReconcileSpawnedCompGlower(refreshedGlower, parentMap);

        if (hasPriorColor && parent != null && parent.Spawned)
        {
            try
            {
                if (parent.DrawColor != prevColor ||
                    parent.DrawColorTwo != prevColorTwo ||
                    !ReferenceEquals(parent.StyleDef, prevStyle) ||
                    !ReferenceEquals((parent as Building)?.PaintColorDef, prevPaint))
                {
                    parent.Notify_ColorChanged();
                }
            }
            catch (Exception faultEx57) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch57", faultEx57); }
        }

        if (parent != null && parent.Spawned && parentMap != null &&
            parent.def != null && parent.def.drawerType != DrawerType.RealtimeOnly)
        {
            parentMap.mapDrawer?.MapMeshDirty(parent.Position, MapMeshFlagDefOf.Things);
        }
        return true;
    }

    public static bool TryRefreshThingCompInPlace(
        Thing existing,
        int compIndex,
        string compTypeFullName,
        string xml,
        Map? targetMap)
    {
        if (existing is not ThingWithComps twc || existing is Pawn || string.IsNullOrWhiteSpace(compTypeFullName))
            return false;
        var comp = ComponentIdentity.Resolve(twc, compTypeFullName, compIndex);
        if (comp == null)
            return false;

        return TryRefreshThingCompInPlace(comp, xml, targetMap);
    }

    internal static void RefreshOutfitStandVisualCache(Building_OutfitStand stand)
    {
        if (stand == null) return;
        bool hasWeapon = false;
        var held = stand.HeldItems;
        if (held != null)
        {
            for (int i = 0; i < held.Count; i++)
            {
                if (held[i] is { } item && item is not Apparel && item.def?.IsWeapon == true)
                {
                    hasWeapon = true;
                    break;
                }
            }
        }
        BuildingOutfitStandHoldingWeaponField?.SetValue(stand, hasWeapon);
        BuildingOutfitStandCachedBeautyField?.SetValue(stand, -1f);
        try { BuildingOutfitStandRecacheGraphicsMethod?.Invoke(stand, null); } catch (Exception faultEx58) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch58", faultEx58); }
    }

    internal static void ReconcileGenepackTargetContainers(
        Map? map,
        CompGenepackContainer? container,
        Action<Genepack>? onChanged = null)
    {
        if (map?.listerThings == null || container?.parent == null) return;
        var wanted = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
        if (container.leftToLoad != null)
        {
            for (int i = 0; i < container.leftToLoad.Count; i++)
            {
                if (container.leftToLoad[i] != null)
                    wanted.Add(container.leftToLoad[i]);
            }
        }
        var packs = map.listerThings.ThingsOfDef(ThingDefOf.Genepack);
        if (packs == null) return;
        for (int i = 0; i < packs.Count; i++)
        {
            if (packs[i] is not Genepack gp) continue;
            Thing? desired = wanted.Contains(gp)
                ? container.parent
                : (ReferenceEquals(gp.targetContainer, container.parent) ? null : gp.targetContainer);
            if (!ReferenceEquals(gp.targetContainer, desired))
            {
                gp.targetContainer = desired;
                onChanged?.Invoke(gp);
            }
        }
    }

    internal static bool IsSyncablePawnInspectComp(ThingComp? comp)
    {
        if (comp == null) return false;
        return IsNonCoreModType(comp.GetType()) ||
               comp is CompHasGatherableBodyResource
                    or CompEggLayer
                    or CompActivity
                    or CompStudiable
                    or CompShield
                    or CompProjectileInterceptor
                    or CompOverseerSubject
                    or CompMechPowerCell
                    or CompMechCarrier
                    or CompInteractable
                    or CompCanBeDormant;
    }

    /// <summary>
    /// Refreshes a syncable <see cref="ThingComp"/> (third-party Mod comp or stateful vanilla comp such as
    /// milkable/shearable/egg/activity/studiable) attached to a <see cref="Pawn"/> in place
    /// without invoking <c>Pawn.ExposeData</c> or tearing down sibling comps.
    /// </summary>
    public static bool TryRefreshPawnCustomCompInPlace(
        Pawn pawn,
        int compIndex,
        string compTypeFullName,
        string xml,
        Map? targetMap)
    {
        if (pawn == null || string.IsNullOrWhiteSpace(compTypeFullName) ||
            string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        var comp = ComponentIdentity.Resolve(pawn, compTypeFullName, compIndex);
        if (!IsSyncablePawnInspectComp(comp))
            return false;

        return TryRefreshExposableInPlace(new ThingCompExposableProxy(comp!), xml, targetMap);
    }

    /// <summary>
    /// R5-04: Serializes or refreshes a single uniquely-identified <see cref="ThingComp"/> on any <see cref="ThingWithComps"/>
    /// (Building, Item, or Pawn) without touching <c>Pawn.health.hediffSet</c> or sibling components.
    /// Returns false if <paramref name="compKey"/> matches 0 or >= 2 components on <paramref name="owner"/> (ambiguous identity).
    /// </summary>
    internal static bool TryResolveUniqueCompByKey(Thing? owner, string compKey, out ThingComp? resolvedComp, out bool isAmbiguous)
    {
        resolvedComp = null;
        isAmbiguous = false;
        if (owner is not ThingWithComps { AllComps: { Count: > 0 } comps } || string.IsNullOrWhiteSpace(compKey))
            return false;

        for (int i = 0; i < comps.Count; i++)
        {
            var c = comps[i];
            if (c == null) continue;
            if (!string.Equals(ComponentIdentity.Key(c), compKey, StringComparison.Ordinal))
                continue;
            if (resolvedComp != null)
            {
                resolvedComp = null;
                isAmbiguous = true;
                return false;
            }
            resolvedComp = c;
        }
        return resolvedComp != null;
    }

    internal static bool TrySerializeSingleComp(Thing owner, string compKey, out string xml)
    {
        xml = string.Empty;
        if (!TryResolveUniqueCompByKey(owner, compKey, out var comp, out _) || comp == null)
            return false;
        if (owner is Pawn && !IsSyncablePawnInspectComp(comp))
            return false;
        return TrySerializeExposable(new ThingCompExposableProxy(comp), out xml);
    }

    internal static bool TryRefreshSingleCompInPlace(
        Thing owner,
        string compKey,
        string compXml,
        Map? targetMap) =>
        TryRefreshSingleCompInPlace(owner, compKey, compXml, targetMap, out _, out _, out _);

    internal static bool TryRefreshSingleCompInPlace(
        Thing owner,
        string compKey,
        string compXml,
        Map? targetMap,
        out int unresolvedRefCount,
        out string firstMissingField,
        out int firstMissingTargetId)
    {
        unresolvedRefCount = 0;
        firstMissingField = string.Empty;
        firstMissingTargetId = -1;
        if (!TryResolveUniqueCompByKey(owner, compKey, out var comp, out _) || comp == null ||
            string.IsNullOrWhiteSpace(compXml) || Scribe.mode != LoadSaveMode.Inactive)
        {
            return false;
        }
        if (owner is Pawn && !IsSyncablePawnInspectComp(comp))
            return false;

        bool ok = TryRefreshExposableInPlace(new ThingCompExposableProxy(comp), compXml, targetMap);
        if (!ok) return false;

        if (targetMap != null)
        {
            // Rebind/clear omitted null persisted Thing references strictly on this single ThingComp
            XmlElement? targetNode = null;
            try
            {
                var doc = LoadXmlSafe(compXml);
                targetNode = doc.DocumentElement?["target"] ?? doc.DocumentElement;
            }
            catch { }
            if (targetNode != null)
            {
                var fields = ResolvePersistedCompDigestFields(comp.GetType());
                var bindings = SectorIntegrityReconciler.GetCachedCompScribeFieldBindings(comp.GetType());
                for (int f = 0; f < fields.Length; f++)
                {
                    var fi = fields[f];
                    string xmlLabel = fi.Name;
                    bool hasNonZeroDefault = false;
                    object? defaultVal = null;
                    if (bindings != null &&
                        bindings.TryGetValue((fi.Module, fi.MetadataToken), out var b))
                    {
                        if (!b.IsAmbiguous && b.HasProvableLabel && !string.IsNullOrEmpty(b.XmlLabel))
                            xmlLabel = b.XmlLabel!;
                        if (b.HasProvableDefault)
                        {
                            hasNonZeroDefault = true;
                            defaultVal = b.DefaultValue;
                        }
                    }
                    var childEl = targetNode[xmlLabel] ?? targetNode[fi.Name];
                    if (typeof(Thing).IsAssignableFrom(fi.FieldType))
                    {
                        string rawRef = (childEl?.InnerText ?? string.Empty).Trim();
                        if (childEl == null ||
                            string.Equals(childEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(rawRef, "null", StringComparison.OrdinalIgnoreCase))
                        {
                            fi.SetValue(comp, null);
                        }
                        else if (rawRef.StartsWith("Thing_", StringComparison.Ordinal))
                        {
                            int tid = 0;
                            try { tid = Thing.IDNumberFromThingID(rawRef); }
                            catch (FormatException) { tid = 0; }
                            if (tid > 0)
                            {
                                var resolved = FindLiveThingOnMapById(targetMap, tid);
                                if (resolved != null && !resolved.Destroyed && fi.FieldType.IsInstanceOfType(resolved))
                                {
                                    fi.SetValue(comp, resolved);
                                }
                                else
                                {
                                    unresolvedRefCount++;
                                    if (firstMissingTargetId < 0)
                                    {
                                        firstMissingField = xmlLabel;
                                        firstMissingTargetId = tid;
                                    }
                                }
                            }
                        }
                    }
                    else if (childEl == null && hasNonZeroDefault && IsOmittedDefaultResetEligibleFieldType(fi.FieldType))
                    {
                        try { fi.SetValue(comp, defaultVal); } catch { }
                    }
                }
            }
            if (comp is CompGlower glower && glower.parent != null && glower.props != null)
            {
                try { glower.UpdateLit(targetMap); } catch { }
            }
            if (comp is CompColorable && owner.def != null)
            {
                try { owner.Notify_ColorChanged(); } catch { }
            }
            if (owner.Spawned && ReferenceEquals(owner.Map, targetMap) && !targetMap.Disposed)
            {
                try { owner.DirtyMapMesh(targetMap); } catch { }
            }
        }
        return true;
    }

    private static readonly FieldInfo? PawnDrawerBackingField =
        typeof(Pawn).GetField("drawer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    /// <summary>
    /// Refreshes all syncable persisted <see cref="ThingComp"/> instances attached to a <see cref="Pawn"/>
    /// directly from a <c>&lt;thing&gt;</c> XML element (covering <see cref="TryRefreshPawnAllegianceInPlace"/>,
    /// short-disconnect catchup <c>ThingRefreshScribe</c>, and <see cref="TargetedIntegrityRepairer"/>),
    /// while skipping local visual render-node comps and clearing omitted <c>null</c> persisted <see cref="Thing"/> references.
    /// </summary>
    internal static void RefreshSyncablePawnCompsFromThingElement(
        Pawn? existingPawn,
        XmlElement? thingEl,
        string fullXml,
        Map? map)
    {
        if (existingPawn?.AllComps is not { Count: > 0 } comps || thingEl == null)
            return;

        WarmUpDeserializedPawnLifeStages(existingPawn);
        bool hasLiveRenderer = PawnDrawerBackingField?.GetValue(existingPawn) is Pawn_DrawTracker { renderer: not null };

        for (int i = 0; i < comps.Count; i++)
        {
            var comp = comps[i];
            if (!IsSyncablePawnInspectComp(comp))
                continue;

            Type compType = comp!.GetType();
            if (ResolvePersistedCompDigestFields(compType).Length == 0)
                continue;

            if (!hasLiveRenderer && IsCustomAppearanceColorCompType(compType))
            {
                EnsureCustomAppearanceCompCoreStateFromXml(comp, thingEl);
                continue;
            }

            TryRefreshExposableElementInPlace(new ThingCompExposableProxy(comp), thingEl, map);
            if (HasNullableColorCompFields(compType))
            {
                EnsureCompNullableColorsInitializedFromXml(comp, thingEl);
            }
        }

        ApplyDuplicateTypeCompsSidecar(existingPawn, thingEl.ParentNode as XmlElement, map, insideActiveLoadingVars: false);

        if (map != null)
        {
            TryRebindUnresolvedCompThingReferences(
                map,
                existingPawn,
                fullXml,
                out _,
                clearOmittedNullPersistedRefs: true);
        }
    }

    private static void EnsureCustomAppearanceCompCoreStateFromXml(ThingComp comp, XmlElement thingEl)
    {
        try
        {
            Type compType = comp.GetType();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            // Populate non-renderer persisted scalar/Color/Color?/Vector2/string fields directly from XML
            // when the pawn does not yet have a live PawnRenderer.
            foreach (var field in compType.GetFields(flags))
            {
                if (field.IsInitOnly || field.IsLiteral || field.Name == "parent")
                    continue;
                var node = FindCompFieldXmlNodeForRebind(thingEl, field.Name);
                if (node == null ||
                    (node.HasChildNodes && node.FirstChild is XmlElement) ||
                    string.Equals(node.Attributes?["IsNull"]?.Value, "true", StringComparison.OrdinalIgnoreCase))
                    continue;

                string raw = node.InnerText?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(raw))
                    continue;

                Type ft = field.FieldType;
                Type underlying = Nullable.GetUnderlyingType(ft) ?? ft;
                if (underlying == typeof(UnityEngine.Color))
                {
                    try
                    {
                        var parsed = ParseHelper.FromString<UnityEngine.Color>(raw);
                        field.SetValue(comp, parsed);
                    }
                    catch { }
                }
                else if (underlying == typeof(UnityEngine.Vector2))
                {
                    try
                    {
                        var parsed = ParseHelper.FromString<UnityEngine.Vector2>(raw);
                        field.SetValue(comp, parsed);
                    }
                    catch { }
                }
                else if (underlying == typeof(float) && float.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float fv))
                {
                    field.SetValue(comp, fv);
                }
                else if (underlying == typeof(int) && int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int iv))
                {
                    field.SetValue(comp, iv);
                }
                else if (underlying == typeof(bool) && bool.TryParse(raw, out bool bv))
                {
                    field.SetValue(comp, bv);
                }
                else if (ft == typeof(string))
                {
                    field.SetValue(comp, raw);
                }
            }

            EnsureCompNullableColorsInitializedFromXml(comp, thingEl);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(
                SyncFaultCategory.OptionalReflection,
                "ThingScribeSerializer.EnsureCustomAppearanceCompCoreStateFromXml",
                ex);
        }
    }

    internal static bool IsCustomAppearanceColorCompType(Type? type) =>
        type != null && CompSchemaRegistry.Get(type).IsCustomAppearanceColorComp;

    internal static bool HasNullableColorCompFields(Type? type) =>
        type != null && CompSchemaRegistry.Get(type).HasNullableColorFields;

    private static bool HasCustomAppearanceColorComp(Pawn pawn)
    {
        if (pawn.AllComps is not { Count: > 0 } comps)
            return false;
        for (int i = 0; i < comps.Count; i++)
        {
            if (IsCustomAppearanceColorCompType(comps[i]?.GetType()))
                return true;
        }
        return false;
    }

    internal static void EnsureCompNullableColorsInitializedFromXml(ThingComp comp, XmlElement? thingEl)
    {
        try
        {
            if (thingEl == null)
                return;

            var schema = CompSchemaRegistry.Get(comp.GetType());

            // T7-03b (generalized): Hydrate top-level Nullable<Color> fields on any ThingComp strictly
            // from authoritative XML when currently null. Legal null values are preserved when XML omits
            // the field or marks IsNull="true" instead of forcing white.
            for (int fi = 0; fi < schema.NullableColorFields.Length; fi++)
            {
                var field = schema.NullableColorFields[fi];
                if (field.GetValue(comp) != null)
                    continue;

                var node = FindCompFieldXmlNodeForRebind(thingEl, field.Name);
                if (node == null || string.IsNullOrWhiteSpace(node.InnerText))
                    continue;
                if (string.Equals(node.Attributes?["IsNull"]?.Value, "true", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    var parsed = ParseHelper.FromString<UnityEngine.Color>(node.InnerText.Trim());
                    field.SetValue(comp, (UnityEngine.Color?)parsed);
                }
                catch { }
            }

            // Hydrate null slots in any List<Color?> / Color?[] field from matching XML entries when present;
            // preserve legal nulls otherwise (covers HAR addonColors and any other custom cosmetic comp).
            for (int li = 0; li < schema.NullableColorListFields.Length; li++)
            {
                var listField = schema.NullableColorListFields[li];
                if (listField.GetValue(comp) is not System.Collections.IList colorList)
                    continue;

                var listNode = FindCompFieldXmlNodeForRebind(thingEl, listField.Name);
                if (listNode == null)
                    continue;

                int idx = 0;
                foreach (XmlNode child in listNode.ChildNodes)
                {
                    if (child is not XmlElement liEl || idx >= colorList.Count)
                        continue;
                    if (colorList[idx] == null &&
                        !string.Equals(liEl.GetAttribute("IsNull"), "true", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(liEl.InnerText))
                    {
                        try
                        {
                            var parsed = ParseHelper.FromString<UnityEngine.Color>(liEl.InnerText.Trim());
                            colorList[idx] = (UnityEngine.Color?)parsed;
                        }
                        catch { }
                    }
                    idx++;
                }
            }
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(
                SyncFaultCategory.OptionalReflection,
                "ThingScribeSerializer.EnsureCompNullableColorsInitializedFromXml",
                ex);
        }
    }

    private static FieldInfo[] ResolvePersistedCompDigestFields(Type compType) =>
        CompSchemaRegistry.Get(compType).PersistedFields;

    public static bool TrySerializeJob(Job job, out string xml)
    {
        if (job?.def == null)
        {
            xml = string.Empty;
            return false;
        }
        return TrySaveXml(_ =>
        {
            Scribe.saver.EnterNode("RimCoopJob");
            Job target = job;
            Scribe_Deep.Look(ref target, "job");
            Scribe.saver.ExitNode();
        }, out xml, initialCapacity: 512, fragment: false, warnLabel: $"Job {job.def.defName}");
    }

    public static bool TryDeserializeJob(string xml, Map? targetMap, out Job? job)
    {
        Job? loaded = null;
        bool ok = TryLoadXml(
            xml,
            sanitize: false,
            useMirrorScope: true,
            forceMapInitState: true,
            targetMap,
            warnLabel: "Job XML",
            root =>
            {
                if (root["job"] is not XmlElement jobEl) return false;
                Type jobType = typeof(Job);
                string classAttr = jobEl.GetAttribute("Class");
                if (!string.IsNullOrEmpty(classAttr))
                {
                    var resolved = ResolveTypeInLoadedAssemblies(classAttr);
                    if (resolved == null || resolved.IsAbstract || !typeof(Job).IsAssignableFrom(resolved))
                        return false;
                    jobType = resolved;
                }

                loaded = Activator.CreateInstance(jobType, nonPublic: true) as Job;
                if (loaded == null) return false;

                Scribe.loader.curXmlParent = jobEl;
                Scribe.loader.curParent = loaded;
                Scribe.loader.curPathRelToParent = null;
                Scribe.mode = LoadSaveMode.LoadingVars;

                ((IExposable)loaded).ExposeData();
                Scribe.loader.crossRefs.RegisterForCrossRefResolve(loaded);
                Scribe.loader.initer.RegisterForPostLoadInit(loaded);
                return true;
            });

        job = ok && loaded?.def != null ? loaded : null;
        return job != null;
    }

    private sealed record StorageInPlaceReinitAccess(
        MethodInfo? InitializeStoredThingsMethod,
        PropertyInfo? ContentsPackedProp,
        PropertyInfo? OccupiedRectProp,
        PropertyInfo? BottomLeftCellProp);

    private static readonly Dictionary<Type, StorageInPlaceReinitAccess> StorageReinitAccessCache = new();
    private static readonly object StorageReinitAccessLock = new();

    /// <summary>
    /// Non-core storage frameworks (e.g. <c>AdaptiveStorage.ThingClass</c>) re-run <c>PostInitialize()</c>
    /// inside <c>ExposeData()</c> during <see cref="LoadSaveMode.LoadingVars"/>, replacing their internal item
    /// collection and custom renderer with fresh empty instances that normally rely on <c>SpawnSetup()</c> to
    /// call <c>InitializeStoredThings()</c>. During an in-place <see cref="TryRefreshThingInPlace"/> on an
    /// already-spawned storage building (when <c>ContentsPacked == false</c>), <c>SpawnSetup</c> is not called,
    /// which would otherwise leave the container visually empty on Mirror Clients upon selection/inspect refresh.
    /// </summary>
    internal static bool TryReinitializeSpawnedStorageBuildingAfterInPlaceRefresh(Building_Storage? storage, Map? spawnedMap)
    {
        if (storage == null || spawnedMap == null || !storage.Spawned)
            return false;

        var type = storage.GetType();
        if (!IsNonCoreModType(type))
            return false;

        StorageInPlaceReinitAccess access;
        lock (StorageReinitAccessLock)
        {
            if (!StorageReinitAccessCache.TryGetValue(type, out access!))
            {
                const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var initMethod = type.GetMethod("InitializeStoredThings", Flags, null, Type.EmptyTypes, null);
                var packedProp = type.GetProperty("ContentsPacked", Flags);
                var occProp = type.GetProperty("OccupiedRect", Flags);
                var blProp = type.GetProperty("BottomLeftCell", Flags);
                access = new StorageInPlaceReinitAccess(initMethod, packedProp, occProp, blProp);
                StorageReinitAccessCache[type] = access;
            }
        }

        if (access.InitializeStoredThingsMethod == null)
            return false;

        try
        {
            if (access.ContentsPackedProp != null && access.ContentsPackedProp.GetValue(storage) is true)
                return false;

            CellRect occ = GenAdj.OccupiedRect(storage);
            if (access.OccupiedRectProp?.CanWrite == true && access.OccupiedRectProp.PropertyType == typeof(CellRect))
                access.OccupiedRectProp.SetValue(storage, occ);
            if (access.BottomLeftCellProp?.CanWrite == true && access.BottomLeftCellProp.PropertyType == typeof(IntVec3))
                access.BottomLeftCellProp.SetValue(storage, occ.Min);

            access.InitializeStoredThingsMethod.Invoke(storage, null);

            if (spawnedMap.mapDrawer != null)
            {
                foreach (IntVec3 cell in occ)
                {
                    if (!cell.InBounds(spawnedMap)) continue;
                    spawnedMap.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Things);
                    if (MapMeshFlagDefOf.Buildings != null)
                        spawnedMap.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Buildings);
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ThingScribeSerializer.StorageReinit", ex);
            return false;
        }
    }

    /// <summary>
    /// FIX-C16: Warms up <see cref="Pawn_AgeTracker.CurLifeStageIndex"/> on freshly deserialized
    /// <see cref="Pawn"/>s (both standalone and nested inside <see cref="IThingHolder"/> containers such as
    /// <c>CompTransporter.innerContainer</c>) while <see cref="Current.ProgramState"/> is
    /// <see cref="ProgramState.MapInitializing"/>. Because <see cref="Pawn_AgeTracker.ExposeData"/> resets
    /// <c>cachedLifeStageIndex = -1</c> during <c>PostLoadInit</c>, warming it up before returning to
    /// <see cref="ProgramState.Playing"/> prevents <see cref="LifeStageWorker_HumanlikeAdult.Notify_LifeStageStarted"/>
    /// from dereferencing a null <c>previousLifeStage</c> during live mirror sync.
    /// </summary>
    private static readonly FieldInfo? PawnAgeCachedLifeStageIndexField =
        typeof(Pawn_AgeTracker).GetField("cachedLifeStageIndex", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnAgeLockedLifeStageIndexField =
        typeof(Pawn_AgeTracker).GetField("lockedLifeStageIndex", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnAgeGrowthField =
        typeof(Pawn_AgeTracker).GetField("growth", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnAgeNextGrowthCheckTickField =
        typeof(Pawn_AgeTracker).GetField("nextGrowthCheckTick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    internal static void WarmUpDeserializedPawnLifeStages(object? root)
    {
        if (root == null)
            return;

        static void WarmSingle(Pawn? pawn)
        {
            if (pawn == null || pawn.Destroyed)
                return;
            var ageTracker = pawn.ageTracker;
            var lifeStageAges = pawn.def?.race?.lifeStageAges;
            if (ageTracker == null || lifeStageAges is not { Count: > 0 })
                return;
            for (int i = 0; i < lifeStageAges.Count; i++)
            {
                if (lifeStageAges[i]?.def == null)
                    return;
            }
            try
            {
                if (PawnAgeCachedLifeStageIndexField != null &&
                    PawnAgeCachedLifeStageIndexField.GetValue(ageTracker) is int curCached &&
                    curCached < 0)
                {
                    int lockedIdx = PawnAgeLockedLifeStageIndexField?.GetValue(ageTracker) is int li ? li : -1;
                    float growthVal = PawnAgeGrowthField?.GetValue(ageTracker) is float gv ? gv : -1f;
                    int resolved = -1;
                    if (lockedIdx >= 0 && lockedIdx < lifeStageAges.Count)
                    {
                        resolved = lockedIdx;
                    }
                    else
                    {
                        float maxMinAge = lifeStageAges[lifeStageAges.Count - 1].minAge;
                        if (growthVal < 0f)
                        {
                            growthVal = maxMinAge > 0f
                                ? UnityEngine.Mathf.Clamp01(ageTracker.AgeBiologicalYearsFloat / maxMinAge)
                                : 1f;
                            PawnAgeGrowthField?.SetValue(ageTracker, growthVal);
                            if (Current.Game?.tickManager != null)
                            {
                                PawnAgeNextGrowthCheckTickField?.SetValue(ageTracker, (long)Current.Game.tickManager.TicksGame + 240L);
                            }
                        }

                        float effectiveAge = !pawn.RaceProps.Humanlike
                            ? UnityEngine.Mathf.Lerp(0f, maxMinAge, growthVal)
                            : ageTracker.AgeBiologicalYears;
                        for (int k = lifeStageAges.Count - 1; k >= 0; k--)
                        {
                            if (lifeStageAges[k].minAge <= effectiveAge + 1e-6f)
                            {
                                resolved = k;
                                break;
                            }
                        }
                    }

                    if (resolved < 0)
                        resolved = 0;
                    PawnAgeCachedLifeStageIndexField.SetValue(ageTracker, resolved);
                }

                _ = ageTracker.CurLifeStageIndex;
            }
            catch (Exception faultEx88)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch88", faultEx88);
            }
        }

        // Enforce ProgramState.MapInitializing inside WarmUpDeserializedPawnLifeStages itself so ALL callers
        // (including TryRefreshPawnAllegianceInPlace, WorldReferenceBatch, and TryRefreshExposableInPlace)
        // never enter LifeStageWorker_HumanlikeAdult.Notify_LifeStageStarted(pawn, previousLifeStage: null)
        // or HAR RecalculateLifeStageIndex playing-only hooks while cachedLifeStageIndex == -1.
        ProgramState prevProgramState = Current.ProgramState;
        if (prevProgramState == ProgramState.Playing)
            Current.ProgramState = ProgramState.MapInitializing;
        try
        {
            if (root is Pawn directPawn)
                WarmSingle(directPawn);

            if (root is WorldPawns worldPawns && worldPawns.AllPawnsAliveOrDead != null)
            {
                var allWp = worldPawns.AllPawnsAliveOrDead;
                for (int i = 0; i < allWp.Count; i++)
                    WarmSingle(allWp[i]);
            }

            Queue<IThingHolder>? queue = null;
            HashSet<IThingHolder>? visited = null;

            void EnqueueHolder(IThingHolder? h)
            {
                if (h == null) return;
                visited ??= new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
                if (!visited.Add(h)) return;
                queue ??= new Queue<IThingHolder>(4);
                queue.Enqueue(h);
            }

            void EnqueueFromObject(object? obj)
            {
                if (obj is IThingHolder h)
                    EnqueueHolder(h);
                if (obj is ThingWithComps twc && twc.AllComps != null)
                {
                    var comps = twc.AllComps;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        if (comps[i] is IThingHolder ch)
                            EnqueueHolder(ch);
                    }
                }
            }

            EnqueueFromObject(root);
            if (root is WorldObjectsHolder woh && woh.AllWorldObjects != null)
            {
                var wos = woh.AllWorldObjects;
                for (int i = 0; i < wos.Count; i++)
                    EnqueueFromObject(wos[i]);
            }

            if (queue == null)
                return;

            List<IThingHolder>? children = null;
            int steps = 0;
            const int MaxSteps = 1024;
            while (queue.Count > 0 && steps++ < MaxSteps)
            {
                var holder = queue.Dequeue();
                ThingOwner? held = null;
                try { held = holder.GetDirectlyHeldThings(); } catch (Exception faultEx59) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch59", faultEx59); }
                if (held != null)
                {
                    for (int i = 0; i < held.Count; i++)
                    {
                        var item = held[i];
                        if (item is Pawn heldPawn)
                            WarmSingle(heldPawn);
                        EnqueueFromObject(item);
                    }
                }

                children ??= new List<IThingHolder>(4);
                children.Clear();
                try { holder.GetChildHolders(children); } catch (Exception faultEx60) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch60", faultEx60); }
                for (int i = 0; i < children.Count; i++)
                    EnqueueHolder(children[i]);
            }
        }
        finally
        {
            if (Current.ProgramState != prevProgramState)
                Current.ProgramState = prevProgramState;
        }
    }

    internal static bool RefreshCarriedThing(Pawn carrier, XmlElement carry, Map? map, XmlElement? docRoot = null)
    {
        if (carrier.carryTracker is not { } tracker || carry["innerContainer"]?["innerList"] is not { } list)
            return false;
        var previous = tracker.CarriedThing;
        var entry = list["li"];
        if (entry == null && previous == null) return true;

        // Pickup follows ThingDespawn. Keep the original pawn so existing quest and social
        // references remain valid. A split stack or previously unseen pawn needs a deep load.
        string? id = entry?["id"]?.InnerText.Trim();
        if (entry != null && !string.IsNullOrEmpty(id) && entry["kindDef"] != null)
        {
            var pawn = previous is Pawn current && current.ThingID == id ? current :
                FindExistingPawnByLoadId("Thing_" + id, map);
            if (pawn is { Spawned: false, Destroyed: false } && pawn != carrier &&
                (pawn.holdingOwner == null || pawn.holdingOwner == tracker.innerContainer))
            {
                if (previous != pawn)
                {
                    tracker.innerContainer.Clear();
                    if (!tracker.innerContainer.TryAdd(pawn, false)) return false;
                }
                ForgetRecentlyDespawnedPawn(pawn.GetUniqueLoadID());
                RegisterLiveCrossRefObject(pawn);
                if (TryRefreshExposableElementInPlace(pawn.health?.hediffSet, entry["healthTracker"]?["hediffSet"], map))
                    pawn.health!.hediffSet.DirtyCache();
                if (TryRefreshExposableElementInPlace(pawn.abilities, entry["abilities"], map))
                    pawn.abilities!.Notify_TemporaryAbilitiesChanged();
                return true;
            }
        }

        // Fast-path: if already carrying this exact Corpse with a valid InnerPawn, preserve it in place
        // rather than reloading a LookMode.Reference innerContainer from scratch.
        if (entry != null && previous is Corpse prevCorpse && !string.IsNullOrEmpty(id) &&
            prevCorpse.ThingID == id && prevCorpse.InnerPawn != null)
        {
            return true;
        }

        // Resolve/prepare any Corpse innerPawn before loading Pawn_CarryTracker so Corpse.innerContainer
        // (LookMode.Reference) resolves cleanly and never yields a null-InnerPawn Corpse (which crashes
        // RimWorld's ColonistBar.CheckRecacheEntries on carried corpses).
        string? carriedCorpseInnerLoadId = entry?["innerContainer"]?["innerList"]?["li"]?.InnerText?.Trim();
        Pawn? existingCorpseInnerPawn = null;
        if (!string.IsNullOrEmpty(carriedCorpseInnerLoadId) &&
            !string.Equals(carriedCorpseInnerLoadId, "null", StringComparison.OrdinalIgnoreCase))
        {
            existingCorpseInnerPawn = FindExistingPawnByLoadId(carriedCorpseInnerLoadId, map);
            if (existingCorpseInnerPawn != null)
            {
                if (existingCorpseInnerPawn.Spawned)
                    try { existingCorpseInnerPawn.DeSpawn(DestroyMode.Vanish); } catch (Exception faultEx61) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch61", faultEx61); }
                ForceCorpseInnerPawnDead(existingCorpseInnerPawn);
                RememberRecentlyDespawnedPawn(existingCorpseInnerPawn);
                RegisterLiveCrossRefObject(existingCorpseInnerPawn);
            }
        }

        var incoming = new Pawn_CarryTracker(carrier);
        if (!TryRefreshExposableElementInPlace(incoming, carry, map)) return false;
        var item = incoming.CarriedThing;
        if (entry != null && item == null) return false;

        if (item is Corpse carriedCorpse)
        {
            if (carriedCorpse.InnerPawn == null)
            {
                Pawn? fallbackInner = existingCorpseInnerPawn;
                if (fallbackInner == null && docRoot?["rimCoopInnerPawn"] is XmlElement innerPawnEl)
                    fallbackInner = TryDeserializeEmbeddedPawnElement(innerPawnEl, map);

                if (fallbackInner != null)
                {
                    if (fallbackInner.holdingOwner != null && !ReferenceEquals(fallbackInner.holdingOwner.Owner, carriedCorpse))
                    {
                        var oldOwner = fallbackInner.holdingOwner.Owner;
                        try { fallbackInner.holdingOwner.Remove(fallbackInner); } catch (Exception faultEx62) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch62", faultEx62); }
                        RetireHollowedCorpse(oldOwner, carriedCorpse);
                    }
                    carriedCorpse.InnerPawn = fallbackInner;
                }
            }

            if (carriedCorpse.InnerPawn == null)
                return false;

            ForceCorpseInnerPawnDead(carriedCorpse.InnerPawn);
            ForgetRecentlyDespawnedPawn(carriedCorpseInnerLoadId);
        }

        tracker.innerContainer.Clear();
        if (item != null)
        {
            incoming.innerContainer.Remove(item);
            if (!tracker.innerContainer.TryAdd(item, false)) return false;
            RegisterLiveCrossRefObject(item);
        }
        return true;
    }

    private static Pawn? TryDeserializeEmbeddedPawnElement(XmlElement innerPawnEl, Map? targetMap)
    {
        if (innerPawnEl == null || Scribe.mode != LoadSaveMode.Inactive)
            return null;

        Type pawnType = typeof(Pawn);
        string classAttr = innerPawnEl.GetAttribute("Class");
        if (!string.IsNullOrEmpty(classAttr))
        {
            var resolved = ResolveTypeInLoadedAssemblies(classAttr);
            if (resolved != null && !resolved.IsAbstract && typeof(Pawn).IsAssignableFrom(resolved))
                pawnType = resolved;
        }

        var pawn = Activator.CreateInstance(pawnType, nonPublic: true) as Pawn;
        if (pawn == null) return null;

        if (!TryRefreshExposableElementInPlace(pawn, innerPawnEl, targetMap))
            return null;
        return pawn;
    }

    [Flags]
    internal enum PawnRefreshStepFlags : byte
    {
        None = 0,
        XmlParsed = 1 << 0,
        HealthApplied = 1 << 1,
        HoldingsApplied = 1 << 2,
        CompsApplied = 1 << 3,
        GraphicsInvalidated = 1 << 4,
        Initialized = 1 << 5
    }

    internal readonly record struct PawnRefreshResult(
        bool Succeeded,
        PawnRefreshStepFlags CompletedSteps,
        PawnRefreshStepFlags FailedSteps,
        PawnRefreshStepFlags RetryableSteps,
        int XmlParseCount,
        int HealthLoadCount,
        int CacheInvalidationCount,
        int InitCount,
        string Diagnostic = "");

    public static bool TryRefreshPawnAllegianceInPlace(Pawn existingPawn, string xml, Map? targetMap) =>
        TryRefreshPawnAllegianceInPlaceDetailed(existingPawn, xml, targetMap).Succeeded;

    internal static PawnRefreshResult TryRefreshPawnAllegianceInPlaceDetailed(Pawn existingPawn, string xml, Map? targetMap)
    {
        if (existingPawn == null || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return new PawnRefreshResult(false, PawnRefreshStepFlags.None, PawnRefreshStepFlags.XmlParsed, PawnRefreshStepFlags.None, 0, 0, 0, 0, "InvalidInputOrScribeBusy");

        PawnRefreshStepFlags completed = PawnRefreshStepFlags.None;
        PawnRefreshStepFlags failed = PawnRefreshStepFlags.None;
        PawnRefreshStepFlags retryable = PawnRefreshStepFlags.None;
        int xmlParseCount = 0;
        int healthLoadCount = 0;
        int cacheInvalidationCount = 0;
        int initCount = 0;

        using var mirrorScope = ClientScribeScopeHook?.Invoke();
        try
        {
            xml = ClientXmlSanitizerHook?.Invoke(xml) ?? xml;
            xmlParseCount++;
            var doc = LoadXmlSafe(xml);
            if (doc.DocumentElement?["thing"] is not XmlElement thingEl)
                return new PawnRefreshResult(false, completed, PawnRefreshStepFlags.XmlParsed, PawnRefreshStepFlags.None, xmlParseCount, healthLoadCount, cacheInvalidationCount, initCount, "MissingThingElement");
            completed |= PawnRefreshStepFlags.XmlParsed | PawnRefreshStepFlags.HoldingsApplied;

            Map? map = existingPawn.Spawned ? existingPawn.Map : targetMap;
            Faction? prevFaction = existingPawn.Faction;
            Ideo? prevIdeo = existingPawn.ideo?.Ideo;
            PawnKindDef? prevKind = existingPawn.kindDef;

            if (existingPawn.Spawned && map?.mapPawns != null)
            {
                try { map.mapPawns.DeRegisterPawn(existingPawn); } catch (Exception faultEx63) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch63", faultEx63); }
            }

            XmlNode? factionNode = thingEl["faction"];
            Faction? nextFaction = factionNode != null
                ? ResolveFactionByLoadId(factionNode.InnerText)
                : null;
            ThingFactionField?.SetValue(existingPawn, nextFaction);

            string? kindDefName = thingEl["kindDef"]?.InnerText?.Trim();
            if (!string.IsNullOrEmpty(kindDefName))
            {
                var nextKind = DefDatabase<PawnKindDef>.GetNamedSilentFail(kindDefName);
                if (nextKind != null)
                    existingPawn.kindDef = nextKind;
            }

            XmlElement? mentalHandlerEl = thingEl["mindState"]?["mentalStateHandler"];
            XmlElement? curMentalEl = mentalHandlerEl?["curState"];
            bool hostHasMentalState = curMentalEl != null &&
                !string.Equals(curMentalEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase);
            if (hostHasMentalState)
            {
                TryRefreshExposableElementInPlace(existingPawn.mindState?.mentalStateHandler, mentalHandlerEl, map);
            }
            else if (existingPawn.mindState?.mentalStateHandler?.CurStateDef != null)
            {
                try { existingPawn.mindState?.mentalStateHandler?.Reset(); } catch (Exception faultEx64) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch64", faultEx64); }
            }

            XmlElement? inspHandlerEl = thingEl["mindState"]?["inspirationHandler"];
            XmlElement? curInspEl = inspHandlerEl?["curState"];
            bool hostHasInspiration = curInspEl != null &&
                !string.Equals(curInspEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase);
            if (hostHasInspiration)
            {
                TryRefreshExposableElementInPlace(existingPawn.mindState?.inspirationHandler, inspHandlerEl, map);
            }
            else if (existingPawn.mindState?.inspirationHandler?.CurState is { } existingInsp)
            {
                try { existingPawn.mindState.inspirationHandler.EndInspiration(existingInsp); } catch (Exception faultEx65) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch65", faultEx65); }
            }

            XmlElement? shamblerEl = thingEl["shambler"];
            bool hostHasMutant = shamblerEl != null &&
                !string.Equals(shamblerEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase);
            if (hostHasMutant)
            {
                existingPawn.mutant ??= new Pawn_MutantTracker(existingPawn);
                TryRefreshExposableElementInPlace(existingPawn.mutant, shamblerEl, map);
            }
            else if (existingPawn.mutant != null)
            {
                existingPawn.mutant = null;
            }

            if (existingPawn.mindState != null && thingEl["mindState"] is XmlElement mindStateEl &&
                !string.Equals(mindStateEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                bool hostWantsTrade = string.Equals(
                    mindStateEl["wantsToTradeWithColony"]?.InnerText?.Trim(),
                    "True",
                    StringComparison.OrdinalIgnoreCase);
                existingPawn.mindState.wantsToTradeWithColony = hostWantsTrade;

                int prevRotTick = existingPawn.mindState.lastRotStinkTick;
                int prevDrugTick = existingPawn.mindState.lastTakeRecreationalDrugTick;
                int prevHumanMeatTick = existingPawn.mindState.lastHumanMeatIngestedTick;

                existingPawn.mindState.lastRotStinkTick = ParseXmlIntChild(mindStateEl, "lastRotStinkTick", -99999);
                existingPawn.mindState.lastTakeRecreationalDrugTick = ParseXmlIntChild(mindStateEl, "lastTakeRecreationalDrugTick", -60000);
                existingPawn.mindState.lastHumanMeatIngestedTick = ParseXmlIntChild(mindStateEl, "lastHumanMeatIngestedTick", -99999);

                if (existingPawn.mindState.lastRotStinkTick != prevRotTick ||
                    existingPawn.mindState.lastTakeRecreationalDrugTick != prevDrugTick ||
                    existingPawn.mindState.lastHumanMeatIngestedTick != prevHumanMeatTick)
                {
                    RefreshSituationalThoughts(existingPawn);
                }
            }

            if (thingEl["name"] is XmlElement nameEl &&
                !string.Equals(nameEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                ProgramState prevState = Current.ProgramState;
                using var postLongEventScope = BeginDeferredPostLongEventScope();
                try
                {
                    if (prevState == ProgramState.Playing)
                        Current.ProgramState = ProgramState.MapInitializing;

                    Scribe.loader.curXmlParent = thingEl;
                    Scribe.loader.curParent = existingPawn;
                    Scribe.loader.curPathRelToParent = null;
                    Scribe.mode = LoadSaveMode.LoadingVars;

                    Name? loadedName = existingPawn.Name;
                    Scribe_Deep.Look(ref loadedName, "name");
                    Scribe.loader.FinalizeLoading();
                    if (loadedName != null)
                        existingPawn.Name = loadedName;
                    postLongEventScope.MarkSucceeded();
                }
                catch (Exception ex)
                {
                    SyncFaultTracker.RecordRecoverable(
                        SyncFaultCategory.Serialization,
                        "ThingScribeSerializer.PawnAllegianceName",
                        ex,
                        $"pawn={existingPawn.ThingID}");
                    Scribe.ForceStop();
                }
                finally
                {
                    Current.ProgramState = prevState;
                }
            }
            else if (existingPawn.Name != null)
            {
                existingPawn.Name = null;
            }

            // PLAY-47: Refresh guest tracker BEFORE AddAndRemoveDynamicComponents & EnsurePlayerPawnWorkSettingsInitialized
            // so a visitor/prisoner joining Faction.OfPlayer clears GuestStatus first and IsColonist evaluates true immediately.
            TryRefreshExposableElementInPlace(existingPawn.guest, thingEl["guest"], map);

            try
            {
                if (existingPawn.RaceProps != null)
                    PawnComponentsUtility.AddAndRemoveDynamicComponents(existingPawn);
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(
                    SyncFaultCategory.RemoteApply,
                    "ThingScribeSerializer.AddAndRemoveDynamicComponents",
                    ex,
                    $"pawn={existingPawn.ThingID}");
            }

            EnsurePlayerPawnWorkSettingsInitialized(existingPawn);

            if (existingPawn.drafter != null)
            {
                bool hostDrafted = string.Equals(thingEl["drafter"]?["drafted"]?.InnerText?.Trim(), "True", StringComparison.OrdinalIgnoreCase);
                if (existingPawn.Drafted != hostDrafted)
                {
                    try { existingPawn.drafter.Drafted = hostDrafted; } catch (Exception faultEx66) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch66", faultEx66); }
                }
                bool hostFireAtWill = !string.Equals(thingEl["drafter"]?["fireAtWill"]?.InnerText?.Trim(), "False", StringComparison.OrdinalIgnoreCase);
                if (existingPawn.drafter.FireAtWill != hostFireAtWill)
                {
                    try { existingPawn.drafter.FireAtWill = hostFireAtWill; } catch (Exception faultEx67) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch67", faultEx67); }
                }
            }

            if (existingPawn.playerSettings != null && thingEl["playerSettings"] is XmlElement psEl &&
                !string.Equals(psEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                TryRefreshExposableElementInPlace(existingPawn.playerSettings, psEl, map);
                existingPawn.playerSettings.selfTend = string.Equals(
                    psEl["selfTend"]?.InnerText?.Trim(), "True", StringComparison.OrdinalIgnoreCase);
                string? medCareText = psEl["medCare"]?.InnerText?.Trim();
                existingPawn.playerSettings.medCare = !string.IsNullOrEmpty(medCareText) &&
                    Enum.TryParse(medCareText, ignoreCase: true, out MedicalCareCategory parsedMedCare)
                    ? parsedMedCare
                    : MedicalCareCategory.NoCare;
                string? hostilityText = psEl["hostilityResponse"]?.InnerText?.Trim();
                existingPawn.playerSettings.hostilityResponse = !string.IsNullOrEmpty(hostilityText) &&
                    Enum.TryParse(hostilityText, ignoreCase: true, out HostilityResponseMode parsedHostility)
                    ? parsedHostility
                    : HostilityResponseMode.Flee;
            }
            bool refreshedWorkSettings = TryRefreshExposableElementInPlace(existingPawn.workSettings, thingEl["workSettings"], map);
            EnsurePlayerPawnWorkSettingsInitialized(existingPawn);
            if (refreshedWorkSettings && existingPawn.workSettings is { EverWork: true })
            {
                try { existingPawn.workSettings.Notify_UseWorkPrioritiesChanged(); }
                catch (Exception faultExWs) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.WorkGiversDirty", faultExWs); }
            }
            TryRefreshExposableElementInPlace(existingPawn.relations, thingEl["relations"], map);
            TryRefreshExposableElementInPlace(existingPawn.mechanitor, thingEl["mechanitor"], map);
            TryRefreshExposableElementInPlace(existingPawn.training, thingEl["training"], map);
            TryRefreshExposableElementInPlace(existingPawn.royalty, thingEl["royalty"], map);
            if (existingPawn.carryTracker != null && thingEl["carryTracker"] is { } carry)
                RefreshCarriedThing(existingPawn, carry, map, doc.DocumentElement);

            if (thingEl["trader"] is XmlElement traderEl &&
                !string.Equals(traderEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                existingPawn.trader ??= new Pawn_TraderTracker(existingPawn);
                TryRefreshExposableElementInPlace(existingPawn.trader, traderEl, map);
            }

            if (existingPawn.inventory != null && thingEl["inventory"] is XmlElement invEl &&
                !string.Equals(invEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                var oldHeld = existingPawn.inventory.innerContainer;
                if (_cachedLiveValid && oldHeld != null)
                {
                    for (int i = 0; i < oldHeld.Count; i++)
                    {
                        var oldItem = oldHeld[i];
                        if (oldItem == null || oldItem.Spawned) continue;
                        try
                        {
                            string oldId = oldItem.GetUniqueLoadID();
                            if (!string.IsNullOrEmpty(oldId))
                                CachedLiveByLoadId.Remove(oldId);
                        }
                        catch (Exception faultEx68) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch68", faultEx68); }
                        CachedLiveByThingId.Remove(oldItem.thingIDNumber);
                    }
                }

                if (TryRefreshExposableElementInPlace(existingPawn.inventory, invEl, map) &&
                    _cachedLiveValid && existingPawn.inventory.innerContainer != null)
                {
                    var visitedHolders = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
                    var tmpChildren = new List<IThingHolder>();
                    var holderQueue = new Queue<IThingHolder>();
                    CacheLiveHolderTree(existingPawn.inventory, visitedHolders, tmpChildren, holderQueue, domainKeys: null, overwriteExisting: true);
                }
            }

            if (existingPawn.equipment != null && thingEl["equipment"] is XmlElement eqEl &&
                !string.Equals(eqEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase) &&
                !EquipmentMatchesXml(existingPawn.equipment, eqEl))
            {
                var oldEq = existingPawn.equipment.AllEquipmentListForReading;
                if (_cachedLiveValid && oldEq != null)
                {
                    for (int i = 0; i < oldEq.Count; i++)
                    {
                        var oldItem = oldEq[i];
                        if (oldItem == null || oldItem.Spawned) continue;
                        try
                        {
                            string oldId = oldItem.GetUniqueLoadID();
                            if (!string.IsNullOrEmpty(oldId))
                                CachedLiveByLoadId.Remove(oldId);
                        }
                        catch (Exception faultEx69) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch69", faultEx69); }
                        CachedLiveByThingId.Remove(oldItem.thingIDNumber);
                    }
                }

                if (TryRefreshExposableElementInPlace(existingPawn.equipment, eqEl, map) &&
                    _cachedLiveValid && existingPawn.equipment.GetDirectlyHeldThings() != null)
                {
                    var visitedHolders = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
                    var tmpChildren = new List<IThingHolder>();
                    var holderQueue = new Queue<IThingHolder>();
                    CacheLiveHolderTree(existingPawn.equipment, visitedHolders, tmpChildren, holderQueue, domainKeys: null, overwriteExisting: true);
                }
            }

            if (existingPawn.apparel != null && thingEl["apparel"] is XmlElement apEl &&
                !string.Equals(apEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase) &&
                !ApparelMatchesXml(existingPawn.apparel, apEl))
            {
                var oldAp = existingPawn.apparel.WornApparel;
                if (_cachedLiveValid && oldAp != null)
                {
                    for (int i = 0; i < oldAp.Count; i++)
                    {
                        var oldItem = oldAp[i];
                        if (oldItem == null || oldItem.Spawned) continue;
                        try
                        {
                            string oldId = oldItem.GetUniqueLoadID();
                            if (!string.IsNullOrEmpty(oldId))
                                CachedLiveByLoadId.Remove(oldId);
                        }
                        catch (Exception faultEx70) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch70", faultEx70); }
                        CachedLiveByThingId.Remove(oldItem.thingIDNumber);
                    }
                }

                if (TryRefreshExposableElementInPlace(existingPawn.apparel, apEl, map) &&
                    _cachedLiveValid && existingPawn.apparel.GetDirectlyHeldThings() != null)
                {
                    var visitedHolders = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
                    var tmpChildren = new List<IThingHolder>();
                    var holderQueue = new Queue<IThingHolder>();
                    CacheLiveHolderTree(existingPawn.apparel, visitedHolders, tmpChildren, holderQueue, domainKeys: null, overwriteExisting: true);
                }
            }

            if (existingPawn.outfits != null && thingEl["outfits"] is XmlElement outfitsEl &&
                !string.Equals(outfitsEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                ApparelPolicy? prevPolicy = Current.Game?.outfitDatabase != null ? existingPawn.outfits.CurrentApparelPolicy : null;
                if (TryRefreshExposableElementInPlace(existingPawn.outfits, outfitsEl, map) &&
                    prevPolicy != null && Current.Game?.outfitDatabase != null &&
                    existingPawn.outfits.CurrentApparelPolicy == null)
                {
                    existingPawn.outfits.CurrentApparelPolicy = prevPolicy;
                }
            }

            if (existingPawn.timetable != null && thingEl["timetable"] is XmlElement timetableEl &&
                !string.Equals(timetableEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                TryRefreshExposableElementInPlace(existingPawn.timetable, timetableEl, map);
            }

            if (existingPawn.foodRestriction != null && thingEl["foodRestriction"] is XmlElement foodEl &&
                !string.Equals(foodEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                FoodPolicy? prevFood = FoodRestrictionCurPolicyField?.GetValue(existingPawn.foodRestriction) as FoodPolicy;
                if (TryRefreshExposableElementInPlace(existingPawn.foodRestriction, foodEl, map) &&
                    prevFood != null && FoodRestrictionCurPolicyField?.GetValue(existingPawn.foodRestriction) == null)
                {
                    FoodRestrictionCurPolicyField?.SetValue(existingPawn.foodRestriction, prevFood);
                }
            }

            if (existingPawn.drugs != null && thingEl["drugs"] is XmlElement drugsEl &&
                !string.Equals(drugsEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                DrugPolicy? prevDrug = DrugPolicyCurPolicyField?.GetValue(existingPawn.drugs) as DrugPolicy;
                if (TryRefreshExposableElementInPlace(existingPawn.drugs, drugsEl, map) &&
                    prevDrug != null && DrugPolicyCurPolicyField?.GetValue(existingPawn.drugs) == null)
                {
                    DrugPolicyCurPolicyField?.SetValue(existingPawn.drugs, prevDrug);
                }
            }

            if (existingPawn.reading != null && thingEl["reading"] is XmlElement readingEl &&
                !string.Equals(readingEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                ReadingPolicy? prevReading = ReadingCurPolicyField?.GetValue(existingPawn.reading) as ReadingPolicy;
                if (TryRefreshExposableElementInPlace(existingPawn.reading, readingEl, map) &&
                    prevReading != null && ReadingCurPolicyField?.GetValue(existingPawn.reading) == null)
                {
                    ReadingCurPolicyField?.SetValue(existingPawn.reading, prevReading);
                }
            }

            bool hasCustomAppearanceComp = HasCustomAppearanceColorComp(existingPawn);
            object? previousSkinColorBase = existingPawn.story != null
                ? PawnStoryTrackerSkinColorBaseField?.GetValue(existingPawn.story)
                : null;
            bool genesRefreshed = false;
            bool storyRefreshed = false;
            bool storyNodePresent = existingPawn.story != null && thingEl["story"] is XmlElement;
            bool appearanceNeedsTargetedRefresh = false;

            if (existingPawn.genes != null && thingEl["genes"] is XmlElement genesEl)
            {
                ResetPawnGeneTrackerCaches(existingPawn.genes);
                if (TryRefreshExposableElementInPlace(existingPawn.genes, genesEl, map))
                {
                    genesRefreshed = true;
                    ResetPawnGeneTrackerCaches(existingPawn.genes);
                    if (existingPawn.story != null && !hasCustomAppearanceComp)
                        PawnStoryTrackerSkinColorBaseField?.SetValue(existingPawn.story, null);
                    if (existingPawn.RaceProps?.body != null)
                    {
                        try { existingPawn.health?.hediffSet?.DirtyCache(); }
                        catch (Exception faultExGenesDirty) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.GenesDirtyCache", faultExGenesDirty); }
                    }
                    if (_cachedLiveValid)
                        TryRefreshLiveCrossRefDomainInPlace(existingPawn.genes);
                }
                else
                {
                    appearanceNeedsTargetedRefresh = true;
                }
            }

            if (existingPawn.story != null && thingEl["story"] is XmlElement storyEl)
            {
                PawnStoryTrackerBackstoriesCacheField?.SetValue(existingPawn.story, null);
                PawnStoryTrackerSkinColorBaseField?.SetValue(existingPawn.story, null);
                if (TryRefreshExposableElementInPlace(existingPawn.story, storyEl, map))
                {
                    storyRefreshed = true;
                    PawnStoryTrackerBackstoriesCacheField?.SetValue(existingPawn.story, null);
                    if (PawnStoryTrackerSkinColorBaseField?.GetValue(existingPawn.story) == null &&
                        hasCustomAppearanceComp)
                    {
                        // T7-03a (generalized): For pawns with custom color-channel/nullable-color appearance comps
                        // whose skinColorBase is missing, IsNull, or unparseable after story refresh, preserve prior
                        // valid appearance first, then authoritative melanin gene skin color. Never fabricate genes
                        // or force Color.white. Vanilla/Biotech pawns intentionally stay null for lazy recompute (#436-R1).
                        object? recoveredSkin = previousSkinColorBase
                            ?? existingPawn.genes?.GetMelaninGene()?.skinColorBase;
                        if (recoveredSkin != null)
                            PawnStoryTrackerSkinColorBaseField?.SetValue(existingPawn.story, recoveredSkin);
                        else
                            appearanceNeedsTargetedRefresh = true;
                    }
                }
                else
                {
                    if (previousSkinColorBase != null)
                        PawnStoryTrackerSkinColorBaseField?.SetValue(existingPawn.story, previousSkinColorBase);
                    appearanceNeedsTargetedRefresh = true;
                }
            }
            else if (hasCustomAppearanceComp && genesRefreshed && existingPawn.story != null && !storyNodePresent)
            {
                object? recoveredSkin = previousSkinColorBase
                    ?? existingPawn.genes?.GetMelaninGene()?.skinColorBase;
                if (recoveredSkin != null)
                    PawnStoryTrackerSkinColorBaseField?.SetValue(existingPawn.story, recoveredSkin);
                else
                    appearanceNeedsTargetedRefresh = true;
            }

            if (hasCustomAppearanceComp && (genesRefreshed || storyRefreshed))
            {
                try { existingPawn.Drawer?.renderer?.SetAllGraphicsDirty(); }
                catch (Exception faultExStoryDirty) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ThingScribeSerializer.Things.StoryGraphicsDirty", faultExStoryDirty); }
            }
            if (appearanceNeedsTargetedRefresh)
            {
                SyncFaultTracker.RecordRecoverable(
                    SyncFaultCategory.VisualFallback,
                    "ThingScribeSerializer.Things.AppearancePartialRefresh",
                    new InvalidOperationException(
                        $"Partial pawn appearance refresh for {existingPawn.ThingID} (customAppearance={hasCustomAppearanceComp}, genes={genesRefreshed}, story={storyRefreshed}, hasPriorSkin={previousSkinColorBase != null})."));
            }

            if (existingPawn.style != null && thingEl["style"] is XmlElement styleEl)
                TryRefreshExposableElementInPlace(existingPawn.style, styleEl, map);

            if (existingPawn.styleObserver != null && thingEl["styleObserver"] is XmlElement styleObsEl)
                TryRefreshExposableElementInPlace(existingPawn.styleObserver, styleObsEl, map);

            if (existingPawn.guilt != null && thingEl["guilt"] is XmlElement guiltEl)
                TryRefreshExposableElementInPlace(existingPawn.guilt, guiltEl, map);

            if (existingPawn.ideo != null && thingEl["ideo"] is XmlElement ideoEl)
                TryRefreshExposableElementInPlace(existingPawn.ideo, ideoEl, map);

            Ideo? nextIdeo = existingPawn.ideo?.Ideo;
            if (!ReferenceEquals(prevFaction, existingPawn.Faction) || !ReferenceEquals(prevIdeo, nextIdeo))
            {
                TryRecacheIdeoBelieverCount(prevIdeo, isHost: false);
                if (!ReferenceEquals(nextIdeo, prevIdeo))
                    TryRecacheIdeoBelieverCount(nextIdeo, isHost: false);
            }

            if (existingPawn.skills != null && thingEl["skills"] is XmlElement skillsEl)
                TryRefreshExposableElementInPlace(existingPawn.skills, skillsEl, map);

            if (existingPawn.ageTracker != null && thingEl["ageTracker"] is XmlElement ageEl)
            {
                bool hasLifeStages = existingPawn.def?.race?.lifeStageAges is { Count: > 0 };
                int prevLifeStageIndex = hasLifeStages ? existingPawn.ageTracker.CurLifeStageIndex : -1;
                if (TryRefreshExposableElementInPlace(existingPawn.ageTracker, ageEl, map))
                {
                    WarmUpDeserializedPawnLifeStages(existingPawn);
                    if (hasLifeStages && existingPawn.ageTracker.CurLifeStageIndex != prevLifeStageIndex)
                    {
                        try { existingPawn.Drawer?.renderer?.SetAllGraphicsDirty(); } catch (Exception faultEx71) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch71", faultEx71); }
                        try { PortraitsCache.SetDirty(existingPawn); } catch (Exception faultEx72) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch72", faultEx72); }
                    }
                }
            }

            if (existingPawn.learning != null && thingEl["learning"] is XmlElement learningEl)
                TryRefreshExposableElementInPlace(existingPawn.learning, learningEl, map);

            if (existingPawn.records != null && thingEl["records"] is XmlElement recordsEl)
                TryRefreshExposableElementInPlace(existingPawn.records, recordsEl, map);

            if (existingPawn.flight != null && thingEl["flight"] is XmlElement flightEl &&
                !string.Equals(flightEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                if (TryRefreshExposableElementInPlace(existingPawn.flight, flightEl, map))
                {
                    try
                    {
                        if (existingPawn.Drawer?.renderer != null)
                            PawnFlightCheckFlyAnimationMethod?.Invoke(existingPawn.flight, null);
                    }
                    catch (Exception faultEx73) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch73", faultEx73); }
                }
            }

            if (existingPawn.creepjoiner != null && thingEl["creepjoiner"] is XmlElement creepEl &&
                !string.Equals(creepEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                TryRefreshExposableElementInPlace(existingPawn.creepjoiner, creepEl, map);
            }

            if (existingPawn.health != null && thingEl["healthTracker"] is XmlElement healthEl &&
                !string.Equals(healthEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                // R5-02: Missing/unparseable <healthState> must preserve the existing value rather than forcing Mobile.
                string? hsText = healthEl["healthState"]?.InnerText?.Trim();
                if (!string.IsNullOrEmpty(hsText) &&
                    Enum.TryParse<PawnHealthState>(hsText, ignoreCase: true, out var parsedHs))
                {
                    PawnAllegianceHealthStateField?.SetValue(existingPawn.health, parsedHs);
                }

                if (existingPawn.health.hediffSet != null &&
                    healthEl["hediffSet"] is XmlElement hediffSetEl &&
                    !string.Equals(hediffSetEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
                {
                    healthLoadCount++;
                    if (TryRefreshExposableElementInPlace(existingPawn.health.hediffSet, hediffSetEl, map))
                    {
                        completed |= PawnRefreshStepFlags.HealthApplied;
                        if (existingPawn.RaceProps?.body != null)
                        {
                            cacheInvalidationCount++;
                            try { existingPawn.health.hediffSet.DirtyCache(); }
                            catch (Exception faultExHealthDirty) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "ThingScribeSerializer.Things.PawnHealthDirtyCache", faultExHealthDirty); }
                        }
                    }
                    else
                    {
                        failed |= PawnRefreshStepFlags.HealthApplied;
                        retryable |= PawnRefreshStepFlags.HealthApplied;
                    }
                }
                else
                {
                    completed |= PawnRefreshStepFlags.HealthApplied;
                }
            }
            else
            {
                completed |= PawnRefreshStepFlags.HealthApplied;
            }

            RefreshSyncablePawnCompsFromThingElement(existingPawn, thingEl, xml, map);
            completed |= PawnRefreshStepFlags.CompsApplied;
            initCount++;
            completed |= PawnRefreshStepFlags.Initialized;

            RefreshSituationalThoughts(existingPawn);

            try { existingPawn.Notify_DisabledWorkTypesChanged(); } catch (Exception faultEx74) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch74", faultEx74); }

            if (existingPawn.Spawned && map != null)
            {
                try { map.mapPawns?.UpdateRegistryForPawn(existingPawn); } catch (Exception faultEx75) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch75", faultEx75); }
                try { map.attackTargetsCache?.UpdateTarget(existingPawn); } catch (Exception faultEx76) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch76", faultEx76); }
                try { map.autoSlaughterManager?.Notify_PawnChangedFaction(); } catch (Exception faultEx77) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch77", faultEx77); }
                try { ReachabilityUtility.ClearCacheFor(existingPawn); } catch (Exception faultEx78) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch78", faultEx78); }
                if (!ReferenceEquals(prevFaction, existingPawn.Faction))
                {
                    try { map.events?.Notify_ThingFactionChanged(prevFaction, existingPawn.Faction); } catch (Exception faultEx79) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch79", faultEx79); }
                }
                try
                {
                    if ((existingPawn.Faction == Faction.OfPlayer || existingPawn.IsPlayerControlled) &&
                        existingPawn.Position.InBounds(map) &&
                        existingPawn.Position.Fogged(map))
                    {
                        FloodFillerFog.FloodUnfog(existingPawn.Position, map);
                    }
                }
                catch (Exception faultEx80) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch80", faultEx80); }
            }

            if (!ReferenceEquals(prevFaction, existingPawn.Faction) || !ReferenceEquals(prevKind, existingPawn.kindDef))
            {
                if (PawnDrawerBackingField?.GetValue(existingPawn) is Pawn_DrawTracker { renderer: { } changedRenderer })
                {
                    try { changedRenderer.SetAllGraphicsDirty(); } catch (Exception faultEx81) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch81", faultEx81); }
                }
            }

            InvalidateAllMainButtonCaches();
            try { MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged(); } catch (Exception faultEx82) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch82", faultEx82); }
            try
            {
                if (Find.UIRoot is UIRoot_Play)
                    Find.ColonistBar?.MarkColonistsDirty();
            }
            catch (Exception faultEx83) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch83", faultEx83); }
            if (PawnDrawerBackingField?.GetValue(existingPawn) is Pawn_DrawTracker { renderer: { } liveRenderer })
            {
                try { liveRenderer.SetAllGraphicsDirty(); } catch (Exception faultEx81b) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch81b", faultEx81b); }
            }
            cacheInvalidationCount++;
            completed |= PawnRefreshStepFlags.GraphicsInvalidated;
            try { PortraitsCache.SetDirty(existingPawn); } catch (Exception faultEx84) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch84", faultEx84); }
            bool ok = failed == PawnRefreshStepFlags.None;
            return new PawnRefreshResult(ok, completed, failed, retryable, xmlParseCount, healthLoadCount, cacheInvalidationCount, initCount);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Sync] Failed to refresh Pawn allegiance for {existingPawn.ThingID}: {ex.Message}");
            Scribe.ForceStop();
            return new PawnRefreshResult(false, completed, failed | PawnRefreshStepFlags.Initialized, retryable, xmlParseCount, healthLoadCount, cacheInvalidationCount, initCount, ex.Message);
        }
    }

    internal static void RefreshSituationalThoughts(Pawn? pawn)
    {
        var sit = pawn?.needs?.mood?.thoughts?.situational;
        if (sit == null) return;
        sit.Notify_SituationalThoughtsDirty();
        if (pawn!.Destroyed || !pawn.Spawned || pawn.Map == null || Current.Game?.tickManager == null)
            return;
        if (SituationalCachedThoughtsField?.GetValue(sit) is not List<Thought_Situational> cached)
            return;

        try
        {
            SituationalUpdateAllMoodThoughtsMethod?.Invoke(sit, null);
        }
        catch (Exception faultEx89)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch89", faultEx89);
            sit.Notify_SituationalThoughtsDirty();
            return;
        }

        // Precept.SituationThoughtsToAdd (Thought_IdeoMissingBuilding, Thought_IdeoRoleEmpty, etc.)
        // appends freshly constructed Thought_Situational instances with curStageIndex == -1 without
        // calling RecalculateState(). Recalculate newly added inactive entries immediately so Mirror
        // Client activates them on the first pass without waiting for a second Pawn.Tick().
        RecalculateInactiveSituationalThoughts(sit);
    }

    internal static int RecalculateInactiveSituationalThoughts(SituationalThoughtHandler? sit)
    {
        if (sit == null || SituationalCachedThoughtsField?.GetValue(sit) is not List<Thought_Situational> cached)
            return 0;

        int recalculated = 0;
        for (int i = 0; i < cached.Count; i++)
        {
            var thought = cached[i];
            if (thought == null || thought.Active) continue;
            try
            {
                thought.RecalculateState();
                recalculated++;
            }
            catch (Exception faultEx85) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.Things.Catch85", faultEx85); }
        }
        return recalculated;
    }

    internal static void ResetPawnGeneTrackerCaches(Pawn_GeneTracker? genes)
    {
        if (genes == null) return;
        PawnGeneTrackerCachedGenesField?.SetValue(genes, null);
        PawnGeneTrackerCachedCustomXenoField?.SetValue(genes, null);
        PawnGeneTrackerCachedHasCustomXenoField?.SetValue(genes, null);
        PawnGeneTrackerCachedGenesAffectAgeField?.SetValue(genes, null);
        PawnGeneTrackerCachedTattoosVisibleField?.SetValue(genes, null);
        PawnGeneTrackerCachedWaterCellCostField?.SetValue(genes, null);
        PawnGeneTrackerHasCachedWaterCostField?.SetValue(genes, false);
        (PawnGeneTrackerCachedDamageFactorsField?.GetValue(genes) as System.Collections.IDictionary)?.Clear();
        (PawnGeneTrackerCachedAddictionFactorsField?.GetValue(genes) as System.Collections.IDictionary)?.Clear();
    }

    private static readonly System.Reflection.FieldInfo? PawnAllegianceHealthStateField =
        typeof(Pawn_HealthTracker).GetField("healthState", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    private static bool EquipmentMatchesXml(Pawn_EquipmentTracker eq, XmlElement eqEl)
    {
        var inner = eqEl["equipment"]?["innerList"];
        var cur = eq.AllEquipmentListForReading;
        return ThingListMatchesInnerListXml(cur, inner);
    }

    private static bool ApparelMatchesXml(Pawn_ApparelTracker ap, XmlElement apEl)
    {
        var inner = apEl["wornApparel"]?["innerList"];
        var cur = ap.WornApparel;
        return ThingListMatchesInnerListXml(cur, inner);
    }

    private static bool HasStatefulGearComp(Thing item)
    {
        if (item is not ThingWithComps { AllComps: { } comps }) return false;
        for (int i = 0; i < comps.Count; i++)
        {
            var c = comps[i];
            if (c != null &&
                (c is CompShield or RimWorld.Utility.ICompWithCharges or CompBiocodable ||
                 IsNonCoreModType(c.GetType())))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool ThingListMatchesInnerListXml<T>(IReadOnlyList<T>? cur, XmlElement? innerListEl) where T : Thing
    {
        int curCount = cur?.Count ?? 0;
        if (innerListEl == null || string.Equals(innerListEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            return curCount == 0;

        int xmlCount = 0;
        foreach (XmlNode child in innerListEl.ChildNodes)
        {
            if (child is not XmlElement li) continue;
            if (xmlCount >= curCount) return false;
            var item = cur![xmlCount];
            string? id = li["id"]?.InnerText?.Trim();
            if (item == null || !string.Equals(item.ThingID, id, StringComparison.Ordinal))
                return false;
            if (item.def?.useHitPoints == true &&
                li["health"] is XmlElement healthEl &&
                int.TryParse(healthEl.InnerText?.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int xmlHp) &&
                xmlHp != item.HitPoints)
            {
                return false;
            }
            if (item.def is { stackLimit: > 1 })
            {
                int xmlStack = li["stackCount"] is XmlElement stackEl &&
                               int.TryParse(stackEl.InnerText?.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsedStack)
                    ? parsedStack
                    : 1;
                if (xmlStack != item.stackCount)
                    return false;
            }
            if (HasStatefulGearComp(item))
                return false;
            xmlCount++;
        }
        return xmlCount == curCount;
    }

    /// <summary>
    /// R627: Vanilla <see cref="ThingWithComps.ExposeData"/> flattens all <c>comps[i].PostExposeData()</c>
    /// elements into a single <c>&lt;thing&gt;</c> node, so when a race or entity mounts multiple
    /// <see cref="ThingComp"/> instances of the same concrete class (e.g. duplicate FacialAnimation
    /// <c>*ControllerComp</c> entries on <c>Ratkin</c>), <c>curXmlParent[tag]</c> during Scribe loading
    /// otherwise binds the first comp's XML values into every duplicate comp slot.
    /// Emitting an ordinal-isolated sidecar ONLY when duplicate comp types exist preserves 100% vanilla
    /// <c>&lt;thing&gt;</c> compatibility while converging every duplicate slot on first spawn.
    /// </summary>
    private static void WriteDuplicateTypeCompsSidecar(Thing? thing)
    {
        if (thing is not ThingWithComps { AllComps: { Count: > 1 } comps })
            return;

        bool isPawn = thing is Pawn;
        Dictionary<Type, int>? typeCounts = null;
        bool hasAnyDup = false;
        for (int i = 0; i < comps.Count; i++)
        {
            var c = comps[i];
            if (c == null || (isPawn && !IsSyncablePawnInspectComp(c)))
                continue;
            Type ct = c.GetType();
            typeCounts ??= new Dictionary<Type, int>(comps.Count);
            if (typeCounts.TryGetValue(ct, out int prev))
            {
                typeCounts[ct] = prev + 1;
                hasAnyDup = true;
            }
            else
            {
                typeCounts[ct] = 1;
            }
        }
        if (!hasAnyDup || typeCounts == null)
            return;

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        Scribe.saver.EnterNode("rimCoopDupComps");
        int totalComps = comps.Count;
        Scribe_Values.Look(ref totalComps, "totalComps", 0, forceSave: true);
        for (int i = 0; i < comps.Count; i++)
        {
            var comp = comps[i];
            if (comp == null || (isPawn && !IsSyncablePawnInspectComp(comp)))
                continue;
            Type ct = comp.GetType();
            if (!typeCounts.TryGetValue(ct, out int cnt) || cnt <= 1)
                continue;
            if (ResolvePersistedCompDigestFields(ct).Length == 0)
                continue;

            Scribe.saver.EnterNode("rcDup_" + i.ToString(inv));
            string typeName = ct.FullName ?? ct.Name;
            Scribe_Values.Look(ref typeName, "rcCompType", string.Empty, forceSave: true);
            comp.PostExposeData();
            Scribe.saver.ExitNode();
        }
        Scribe.saver.ExitNode();
    }

    private static void ApplyDuplicateTypeCompsSidecar(
        Thing? target,
        XmlElement? rootEl,
        Map? map,
        bool insideActiveLoadingVars)
    {
        if (target is not ThingWithComps { AllComps: { Count: > 1 } comps } ||
            rootEl?["rimCoopDupComps"] is not XmlElement dupRoot)
        {
            return;
        }

        int expectedTotal = ParseXmlIntChild(dupRoot, "totalComps", -1);
        if (expectedTotal > 0 && expectedTotal != comps.Count)
            return;

        bool isPawn = target is Pawn;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        for (int i = 0; i < comps.Count; i++)
        {
            var comp = comps[i];
            if (comp == null || (isPawn && !IsSyncablePawnInspectComp(comp)))
                continue;
            if (dupRoot["rcDup_" + i.ToString(inv)] is not XmlElement slotEl)
                continue;

            Type ct = comp.GetType();
            string expectedType = ct.FullName ?? ct.Name;
            string? actualType = slotEl["rcCompType"]?.InnerText?.Trim();
            if (!string.IsNullOrEmpty(actualType) && !string.Equals(actualType, expectedType, StringComparison.Ordinal))
                continue;

            if (insideActiveLoadingVars)
            {
                var proxy = new ThingCompExposableProxy(comp);
                XmlNode? savedXmlParent = Scribe.loader.curXmlParent;
                IExposable? savedCurParent = Scribe.loader.curParent;
                string? savedRelPath = Scribe.loader.curPathRelToParent;
                try
                {
                    Scribe.loader.curXmlParent = slotEl;
                    Scribe.loader.curParent = proxy;
                    Scribe.loader.curPathRelToParent = null;
                    proxy.ExposeData();
                    Scribe.loader.crossRefs.RegisterForCrossRefResolve(proxy);
                    Scribe.loader.initer.RegisterForPostLoadInit(proxy);
                }
                finally
                {
                    Scribe.loader.curXmlParent = savedXmlParent;
                    Scribe.loader.curParent = savedCurParent;
                    Scribe.loader.curPathRelToParent = savedRelPath;
                }
            }
            else
            {
                TryRefreshExposableElementInPlace(new ThingCompExposableProxy(comp), slotEl, map);
            }

            if (HasNullableColorCompFields(ct))
            {
                EnsureCompNullableColorsInitializedFromXml(comp, slotEl);
            }
        }
    }
}
