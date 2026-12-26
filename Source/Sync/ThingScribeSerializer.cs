using System.Reflection;
using System.Text;
using System.Xml;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimCoop.Sync;

/// <summary>
/// ThingScribeSerializer core Scribe XML save/load engine, ResetSessionState lifecycle, top-level XML diff/merge, and generic IExposable serialization.
/// </summary>
public static partial class ThingScribeSerializer
{
    /// <summary>
    /// Optional client-side hooks injected at runtime by TolerantMirrorScribePatches so
    /// SyncChecks can compile ThingScribeSerializer standalone without RimCoop.Mirror/Harmony.
    /// </summary>
    public static Func<string, string>? ClientXmlSanitizerHook { get; set; }
    public static Func<IDisposable?>? ClientScribeScopeHook { get; set; }
    public static Func<bool>? AuthoritativeHostActiveHook { get; set; }

    private static readonly FieldInfo? SaverWriterField =
        typeof(ScribeSaver).GetField("writer", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ThingMapIndexField =
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ThingPositionField =
        typeof(Thing).GetField("positionInt", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ThingFactionField =
        typeof(Thing).GetField("factionInt", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? WorldObjectFactionField =
        typeof(WorldObject).GetField("factionInt", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GravFacilityLastGotEnginesTickField =
        typeof(CompGravshipFacility).GetField("lastGotEnginesTick", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DoorTicksSinceOpenField =
        typeof(Building_Door).GetField("ticksSinceOpen", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? MechTabLastCheckTickField =
        typeof(MainButtonWorker_ToggleMechTab).GetField("lastDisabledCheckTick", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? MechTabLastCheckMapIdField =
        typeof(MainButtonWorker_ToggleMechTab).GetField("lastDisabledCheckMapId", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnOwnershipIntOwnedBedField =
        typeof(Pawn_Ownership).GetField("intOwnedBed", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly MethodInfo? PawnOwnershipSetAssignedGraveMethod =
        typeof(Pawn_Ownership).GetProperty("AssignedGrave", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true);
    private static readonly MethodInfo? PawnOwnershipSetAssignedThroneMethod =
        typeof(Pawn_Ownership).GetProperty("AssignedThrone", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true);
    private static readonly MethodInfo? PawnOwnershipSetAssignedMeditationSpotMethod =
        typeof(Pawn_Ownership).GetProperty("AssignedMeditationSpot", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true);
    private static readonly MethodInfo? PawnOwnershipSetAssignedDeathrestCasketMethod =
        typeof(Pawn_Ownership).GetProperty("AssignedDeathrestCasket", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true);
    private static readonly FieldInfo? PawnRelationsDirectListField =
        typeof(Pawn_RelationsTracker).GetField("directRelations", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnGeneTrackerCachedGenesField =
        typeof(Pawn_GeneTracker).GetField("cachedGenes", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnGeneTrackerCachedCustomXenoField =
        typeof(Pawn_GeneTracker).GetField("cachedCustomXenotype", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnGeneTrackerCachedHasCustomXenoField =
        typeof(Pawn_GeneTracker).GetField("cachedHasCustomXenotype", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnGeneTrackerCachedGenesAffectAgeField =
        typeof(Pawn_GeneTracker).GetField("cachedGenesAffectAge", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnGeneTrackerCachedTattoosVisibleField =
        typeof(Pawn_GeneTracker).GetField("cachedTattoosVisible", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnGeneTrackerCachedWaterCellCostField =
        typeof(Pawn_GeneTracker).GetField("cachedWaterCellCost", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnGeneTrackerHasCachedWaterCostField =
        typeof(Pawn_GeneTracker).GetField("hasCachedWaterCost", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnGeneTrackerCachedDamageFactorsField =
        typeof(Pawn_GeneTracker).GetField("cachedDamageFactors", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnGeneTrackerCachedAddictionFactorsField =
        typeof(Pawn_GeneTracker).GetField("cachedAddictionChanceFactors", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnStoryTrackerBackstoriesCacheField =
        typeof(Pawn_StoryTracker).GetField("backstoriesCache", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly FieldInfo? PawnStoryTrackerSkinColorBaseField =
        typeof(Pawn_StoryTracker).GetField("skinColorBase", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? CompPowerTraderStartSustainerMethod =
        typeof(CompPowerTrader).GetMethod("StartSustainerPoweredIfInactive", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? CompPowerTraderEndSustainerMethod =
        typeof(CompPowerTrader).GetMethod("EndSustainerPoweredIfActive", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly MethodInfo? BuildingDoorClearReachabilityCacheMethod =
        typeof(Building_Door).GetMethod("ClearReachabilityCache", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(Map) }, null);
    internal static readonly FieldInfo? CompBiosculpterPodBiotunedToField =
        typeof(CompBiosculpterPod).GetField("biotunedTo", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly FieldInfo? BuildingBookcaseCachedBeautyField =
        typeof(Building_Bookcase).GetField("cachedBeauty", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BuildingOutfitStandHoldingWeaponField =
        typeof(Building_OutfitStand).GetField("holdingWeaponCached", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BuildingOutfitStandCachedBeautyField =
        typeof(Building_OutfitStand).GetField("cachedBeauty", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? BuildingOutfitStandRecacheGraphicsMethod =
        typeof(Building_OutfitStand).GetMethod("RecacheGraphics", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
    internal static readonly FieldInfo? CompSubstructureFootprintDisplayField =
        typeof(CompSubstructureFootprint).GetField("displaySubstructureOverlay", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    internal static readonly FieldInfo? CompToggleMeditationFociEnabledField =
        typeof(CompToggleDrawAffectedMeditationFoci).GetField("enabled", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    internal static readonly FieldInfo? BuildingHoldingPlatformChainsField =
        typeof(Building_HoldingPlatform).GetField("chains", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly FieldInfo? BuildingHoldingPlatformDefaultPointMappingField =
        typeof(Building_HoldingPlatform).GetField("defaultPointMapping", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BuildingHoldingPlatformTargetPointsField =
        typeof(Building_HoldingPlatform).GetField("targetPoints", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly PropertyInfo? BuildingHoldingPlatformTargetPawnAttachPointsProp =
        typeof(Building_HoldingPlatform).GetProperty("TargetPawnAttachPoints", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BioferriteHarvesterInitializedField =
        typeof(Building_BioferriteHarvester).GetField("initalized", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? BioferriteHarvesterRebuildCablesMethod =
        typeof(Building_BioferriteHarvester).GetMethod("RebuildCables", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
    private static readonly FieldInfo? ElectroharvesterInitializedField =
        typeof(Building_Electroharvester).GetField("initalized", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? ElectroharvesterRebuildCablesMethod =
        typeof(Building_Electroharvester).GetMethod("RebuildCables", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
    internal static readonly FieldInfo? BuildingGrowthVatFetusEarlyGraphicField =
        typeof(Building_GrowthVat).GetField("fetusEarlyStageGraphic", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly FieldInfo? BuildingGrowthVatFetusLateGraphicField =
        typeof(Building_GrowthVat).GetField("fetusLateStageGraphic", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? CompPowerPlantWindRecalcBlockagesMethod =
        typeof(CompPowerPlantWind).GetMethod("RecalculateBlockages", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
    private static readonly FieldInfo? GravshipPawnsDictField =
        typeof(Gravship).GetField("pawns", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GravshipThingsDictField =
        typeof(Gravship).GetField("things", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FoodRestrictionCurPolicyField =
        typeof(Pawn_FoodRestrictionTracker).GetField("curPolicy", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DrugPolicyCurPolicyField =
        typeof(Pawn_DrugPolicyTracker).GetField("curPolicy", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ReadingCurPolicyField =
        typeof(Pawn_ReadingTracker).GetField("curPolicy", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly FieldInfo? IdeoColonistBelieverCountCachedField =
        typeof(Ideo).GetField("colonistBelieverCountCached", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? PawnFlightCheckFlyAnimationMethod =
        typeof(Pawn_FlightTracker).GetMethod("CheckFlyAnimation", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
    private static readonly FieldInfo? ThingDefDatabaseByNameField =
        typeof(DefDatabase<ThingDef>).GetField("defsByName", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly FieldInfo? SituationalCachedThoughtsField =
        typeof(SituationalThoughtHandler).GetField("cachedThoughts", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? SituationalUpdateAllMoodThoughtsMethod =
        typeof(SituationalThoughtHandler).GetMethod("UpdateAllMoodThoughts", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly Dictionary<Type, FieldInfo[]> CachedThingCompFieldsByType = new();
    private static readonly Dictionary<Type, MethodInfo[]> CachedUpdateOverlaysMethodsByCompType = new();
    private static readonly Dictionary<Type, FieldInfo?> CachedMainButtonTickFieldByType = new();
    private static readonly Dictionary<Type, (FieldInfo[] DirectPaths, (FieldInfo SubTracker, FieldInfo[] Paths)[] SubTrackers)> CachedWorldPathFieldsByType = new();
    private static readonly Dictionary<Type, FieldInfo?> SingletonFieldCache = new();
    private static readonly object CompFieldCacheLock = new();
    private static int _inPlaceExposableRefreshDepth;

    internal static bool IsInPlaceExposableRefreshActive => Volatile.Read(ref _inPlaceExposableRefreshDepth) > 0;

    /// <summary>
    /// Resets transient session state (live cross-reference directory cache, diagnostics, recently-despawned pawn cache,
    /// unresolved warning dedup set, and in-place refresh depth) on session close, disconnect, or reconnect.
    /// Preserves immutable type/reflection metadata caches.
    /// </summary>
    public static void ResetSessionState()
    {
        ClearRecentlyDespawnedPawns();
        InvalidateLiveCrossReferenceCache();
        ResetLiveCrossReferenceDiagnostics();
        LoggedUnresolvedCrossRefParentTypes.Clear();
        ClearCrossRefSanitizationStamp();
        ResetCrossRefSanitizationDiagnostics();
        ResetScribeTimingDiagnostics();
        ResetScribeSaveTimingDiagnostics();
        ResetLordRefreshState();
        ResetAuthoritativePawnSyncNormalizationCache();
        _keepCompsTarget = null;
        Volatile.Write(ref _inPlaceExposableRefreshDepth, 0);
    }

    [ThreadStatic]
    private static RefreshHookState? _activeRefreshHookState;
    private static readonly FieldInfo? PowerNetManagerDelayedActionsField =
        typeof(PowerNetManager).GetField("delayedActions", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DelayedActionCompPowerField =
        typeof(PowerNetManager).GetNestedType("DelayedAction", BindingFlags.NonPublic)
            ?.GetField("compPower", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? DelayedActionTypeField =
        typeof(PowerNetManager).GetNestedType("DelayedAction", BindingFlags.NonPublic)
            ?.GetField("type", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? ThingHoldingOwnerField =
        typeof(Thing).GetField("holdingOwner", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? PostLoadSaveablesField =
        typeof(PostLoadIniter).GetField("saveablesToPostLoad", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? LongEventCurrentField =
        typeof(LongEventHandler).GetField("currentEvent", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly FieldInfo? LongEventExecutingFinishedField =
        typeof(LongEventHandler).GetField("executingToExecuteWhenFinished", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly FieldInfo? LongEventToExecuteFinishedField =
        typeof(LongEventHandler).GetField("toExecuteWhenFinished", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly PropertyInfo? QueuedLongEventShouldWaitUntilDisplayedProp =
        typeof(LongEventHandler).GetNestedType("QueuedLongEvent", BindingFlags.NonPublic)
            ?.GetProperty("ShouldWaitUntilDisplayed", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    /// <summary>
    /// Defers <see cref="LongEventHandler.ExecuteWhenFinished"/> callbacks scheduled during live
    /// main-thread Scribe deserialization until <see cref="ScribeLoader.FinalizeLoading"/> completes,
    /// matching vanilla <see cref="GameDataSaveLoader.LoadGame"/> semantics where an active LongEvent
    /// prevents post-load callbacks from running mid-LoadingVars against half-constructed objects.
    /// </summary>
    internal struct DeferredPostLongEventScope : IDisposable
    {
        private readonly bool _ownsDeferral;
        private readonly int _initialQueueCount;
        private bool _succeeded;

        internal DeferredPostLongEventScope(bool ownsDeferral, int initialQueueCount)
        {
            _ownsDeferral = ownsDeferral;
            _initialQueueCount = initialQueueCount;
            _succeeded = false;
        }

        public void MarkSucceeded() => _succeeded = true;

        public void Dispose()
        {
            if (!_ownsDeferral)
                return;

            try
            {
                LongEventExecutingFinishedField?.SetValue(null, false);
            }
            catch
            {
                return;
            }

            if (LongEventToExecuteFinishedField?.GetValue(null) is not List<Action> list || list.Count <= _initialQueueCount)
                return;

            if (!_succeeded)
            {
                int removeStart = Math.Max(0, Math.Min(_initialQueueCount, list.Count));
                int removeCount = list.Count - removeStart;
                if (removeCount > 0)
                    list.RemoveRange(removeStart, removeCount);
                return;
            }

            object? curEvent = LongEventCurrentField?.GetValue(null);
            bool shouldFlushNow = curEvent == null;
            if (!shouldFlushNow && QueuedLongEventShouldWaitUntilDisplayedProp != null)
            {
                try
                {
                    shouldFlushNow = QueuedLongEventShouldWaitUntilDisplayedProp.GetValue(curEvent) is true;
                }
                catch { }
            }

            if (shouldFlushNow)
                LongEventHandler.ForceExecuteToExecuteWhenFinished();
        }
    }

    internal static DeferredPostLongEventScope BeginDeferredPostLongEventScope()
    {
        if (LongEventExecutingFinishedField == null || LongEventToExecuteFinishedField == null)
            return default;

        try
        {
            if (LongEventExecutingFinishedField.GetValue(null) is true)
                return default;

            var list = LongEventToExecuteFinishedField.GetValue(null) as List<Action>;
            int initialCount = list?.Count ?? 0;
            LongEventExecutingFinishedField.SetValue(null, true);
            return new DeferredPostLongEventScope(ownsDeferral: true, initialQueueCount: initialCount);
        }
        catch
        {
            return default;
        }
    }
    private static readonly Dictionary<Type, FieldInfo?> CachedThingOwnerInnerListFieldByType = new();
    private static readonly Dictionary<Type, FieldInfo?> CachedThingOwnerLookModeFieldByType = new();

    [ThreadStatic] private static StringBuilder? saveBuffer;
    [ThreadStatic] internal static int ForceExplicitScribeValuesDepth;
    internal const int MaxReusableSaveBufferCapacity = 8 * 1024 * 1024;

    internal static Action<double, int, string>? ScribeSaveObservedHook { get; set; }
    internal static Action<double, string>? ScribeLoadObservedHook { get; set; }

    internal readonly record struct ScribeSaveTimingSnapshot(
        long SaveCalls,
        double LastSaveMs,
        double MaxSaveMs,
        int MaxSaveChars,
        string MaxSaveLabel,
        long PeakSaveAllocBytes);

    private static long _scribeSaveCalls;
    private static double _lastScribeSaveMs;
    private static double _maxScribeSaveMs;
    private static int _maxScribeSaveChars;
    private static string _maxScribeSaveLabel = string.Empty;
    private static long _peakScribeSaveAllocBytes;

    internal static ScribeSaveTimingSnapshot GetScribeSaveTimingSnapshot() =>
        new(_scribeSaveCalls, _lastScribeSaveMs, _maxScribeSaveMs, _maxScribeSaveChars, _maxScribeSaveLabel, _peakScribeSaveAllocBytes);

    internal static void ResetScribeSaveTimingDiagnostics()
    {
        _scribeSaveCalls = 0;
        _lastScribeSaveMs = 0;
        _maxScribeSaveMs = 0;
        _maxScribeSaveChars = 0;
        _maxScribeSaveLabel = string.Empty;
        _peakScribeSaveAllocBytes = 0;
    }

    private static bool TrySaveXml(
        Action<XmlWriter> writeBody,
        out string xml,
        int initialCapacity = 512,
        bool fragment = false,
        string warnLabel = "",
        bool forceExplicitValues = false)
    {
        xml = string.Empty;
        if (Scribe.mode != LoadSaveMode.Inactive || SaverWriterField == null || LongEventHandler.AnyEventNowOrWaiting)
            return false;

        long saveStart = System.Diagnostics.Stopwatch.GetTimestamp();
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        var sb = saveBuffer ?? new StringBuilder(Math.Max(512, initialCapacity));
        saveBuffer = null;
        sb.Clear();
        XmlWriter? writer = null;
        if (forceExplicitValues)
            ForceExplicitScribeValuesDepth++;
        try
        {
            var settings = new XmlWriterSettings
            {
                Indent = false,
                OmitXmlDeclaration = true,
                NewLineHandling = NewLineHandling.None,
                ConformanceLevel = fragment ? ConformanceLevel.Fragment : ConformanceLevel.Document
            };
            writer = XmlWriter.Create(sb, settings);
            Scribe.mode = LoadSaveMode.Saving;
            Scribe.saver.savingForDebug = true;
            SaverWriterField.SetValue(Scribe.saver, writer);

            if (!fragment)
                writer.WriteStartDocument();
            writeBody(writer);
            if (!fragment)
                writer.WriteEndDocument();
            writer.Flush();

            xml = sb.ToString();
            return !string.IsNullOrEmpty(xml);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordCritical(
                SyncFaultCategory.Serialization,
                string.IsNullOrEmpty(warnLabel) ? "ThingScribeSerializer.TrySaveXml" : $"ThingScribeSerializer.TrySaveXml.{warnLabel}",
                ex);
            xml = string.Empty;
            return false;
        }
        finally
        {
            if (forceExplicitValues)
                ForceExplicitScribeValuesDepth = Math.Max(0, ForceExplicitScribeValuesDepth - 1);
            try { writer?.Dispose(); } catch { }
            if (sb.Capacity <= MaxReusableSaveBufferCapacity) saveBuffer = sb;
            SaverWriterField.SetValue(Scribe.saver, null);
            Scribe.saver.savingForDebug = false;
            Scribe.saver.ForceStop();
            Scribe.mode = LoadSaveMode.Inactive;

            double saveMs = System.Diagnostics.Stopwatch.GetElapsedTime(saveStart).TotalMilliseconds;
            long allocDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocStart);
            int xmlChars = xml.Length;
            _scribeSaveCalls++;
            _lastScribeSaveMs = saveMs;
            if (saveMs > _maxScribeSaveMs)
            {
                _maxScribeSaveMs = saveMs;
                _maxScribeSaveChars = xmlChars;
                _maxScribeSaveLabel = warnLabel ?? string.Empty;
            }
            if (allocDelta > _peakScribeSaveAllocBytes)
                _peakScribeSaveAllocBytes = allocDelta;
            ScribeSaveObservedHook?.Invoke(saveMs, xmlChars, warnLabel ?? string.Empty);
        }
    }

    private static bool TryLoadXml(
        string xml,
        bool sanitize,
        bool useMirrorScope,
        bool forceMapInitState,
        Map? targetMap,
        string warnLabel,
        Func<XmlElement, bool> loadVars,
        Action<XmlElement>? postFinalize = null,
        Action<XmlElement>? beforeFinalize = null)
    {
        if (string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        ProgramState prevState = Current.ProgramState;
        long totalStart = System.Diagnostics.Stopwatch.GetTimestamp();
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        long buildsBefore = LiveCrossRefFullRebuildCount;
        double xmlParseMs = 0, loadVarsMs = 0, dirSeedMs = 0, sanitizeMs = 0, finalizeMs = 0;

        using var postLongEventScope = BeginDeferredPostLongEventScope();
        using var mirrorScope = useMirrorScope ? ClientScribeScopeHook?.Invoke() : null;
        using var batchScope = BeginCrossRefBatchScope(useMirrorScope ? CrossRefBatchMode.MirrorIncremental : CrossRefBatchMode.NormalLoad);
        try
        {
            if (forceMapInitState && prevState == ProgramState.Playing)
                Current.ProgramState = ProgramState.MapInitializing;

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (sanitize)
                xml = ClientXmlSanitizerHook?.Invoke(xml) ?? xml;

            var doc = LoadXmlSafe(xml);
            var root = doc.DocumentElement;
            if (root == null) return false;
            if (sanitize)
            {
                if (xml.IndexOf("Thing_", StringComparison.Ordinal) >= 0)
                    SanitizeUnnumberedThingRefsInXml(root);
                if (xml.IndexOf("<keys>", StringComparison.Ordinal) >= 0)
                    PruneNullDictionaryKeyEntriesInXml(root);
            }
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            xmlParseMs = (double)(t1 - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            if (!loadVars(root))
            {
                Scribe.ForceStop();
                return false;
            }
            long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
            loadVarsMs = (double)(t2 - t1) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            SeedLiveCrossReferenceDirectory(targetMap);
            long t3 = System.Diagnostics.Stopwatch.GetTimestamp();
            dirSeedMs = (double)(t3 - t2) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            PrepareCrossReferencingExposablesBeforeFinalize(Scribe.loader.crossRefs);
            beforeFinalize?.Invoke(root);
            SanitizeCrossRefsBatchBeforeFinalize(
                Scribe.loader.crossRefs,
                includeMirrorPolicies: useMirrorScope,
                mode: useMirrorScope ? CrossRefBatchMode.MirrorIncremental : CrossRefBatchMode.NormalLoad);
            long t4 = System.Diagnostics.Stopwatch.GetTimestamp();
            sanitizeMs = (double)(t4 - t3) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            Scribe.loader.FinalizeLoading();
            postFinalize?.Invoke(root);
            long t5 = System.Diagnostics.Stopwatch.GetTimestamp();
            finalizeMs = (double)(t5 - t4) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            batchScope.MarkSucceeded();
            postLongEventScope.MarkSucceeded();
            return true;
        }
        catch (Exception ex)
        {
            ClearCrossRefSanitizationStamp();
            InvalidateLiveCrossReferenceCache();
            SyncFaultTracker.RecordCritical(
                SyncFaultCategory.Serialization,
                string.IsNullOrEmpty(warnLabel) ? "ThingScribeSerializer.TryLoadXml" : $"ThingScribeSerializer.TryLoadXml.{warnLabel}",
                ex);
            Scribe.ForceStop();
            return false;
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
            ScribeLoadObservedHook?.Invoke(totalMs, warnLabel ?? string.Empty);
            if (Current.ProgramState != prevState)
                Current.ProgramState = prevState;
        }
    }

    private static long _syntheticLoadIdSeq;

    /// <summary>
    /// Replaces unresolved transient <see cref="LogEntry"/> cross-references (such as
    /// <c>Hediff.combatLogEntry</c> referencing Host-only wild-animal <c>LogEntry_*</c> battle logs
    /// during <c>ApplyPawnInspectSync</c>) with <c>"null"</c> before <c>FinalizeLoading</c>.
    /// Preserves every <see cref="LogEntry"/> that actually exists in the live directory or current load batch,
    /// while eliminating thousands of redundant stack-trace <c>WARN</c> logs per session.
    /// </summary>
    internal static long UnresolvedCrossRefsSanitizedCount { get; private set; }

    // Classification is immutable. Never cache per-session fault state here.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, ModAssembly> ModAssemblies = new();
    private sealed record ModAssembly(bool IsMod);

    public static bool IsNonCoreModType(Type? type)
    {
        if (type == null) return false;
        var asm = type.Assembly;
        if (asm == typeof(Thing).Assembly || asm == typeof(object).Assembly)
            return false;
        return ModAssemblies.GetValue(asm, static a => new ModAssembly(ClassifyAssembly(a))).IsMod;
    }

    private static bool ClassifyAssembly(Assembly asm)
    {
        string name = asm.GetName().Name ?? string.Empty;
        if (name is "mscorlib" or "netstandard" or "0Harmony" ||
            name.StartsWith("System", StringComparison.Ordinal) ||
            name.StartsWith("Microsoft", StringComparison.Ordinal) ||
            name.StartsWith("UnityEngine", StringComparison.Ordinal) ||
            name.StartsWith("Unity.", StringComparison.Ordinal))
        {
            return false;
        }
        return true;
    }

    internal static bool IsSyncableComponentType(Type? type)
    {
        if (type == null) return false;
        return IsNonCoreModType(type) ||
               type == typeof(GameComponent_Anomaly) ||
               type == typeof(GameComponent_PsychicRitualManager) ||
               type == typeof(GameComponent_Bossgroup) ||
               type == typeof(GameComponent_PawnDuplicator) ||
               type == typeof(RimWorld.Planet.OrbitalScannerWorldComponent) ||
               type == typeof(RimWorld.Planet.TilePollutionComp);
    }

    public static Type? ResolveTypeInLoadedAssemblies(string typeFullName)
    {
        if (string.IsNullOrWhiteSpace(typeFullName)) return null;
        var found = GenTypes.GetTypeInAnyAssembly(typeFullName);
        if (found != null) return found;

        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            var t = assemblies[i].GetType(typeFullName, throwOnError: false);
            if (t != null) return t;
        }
        return null;
    }

    /// <summary>
    /// Builds a guarded Scribe edit. Named record fields are independent, collections are atomic,
    /// and removal of a field restores its Scribe default.
    /// </summary>
    public static bool TryBuildExposableTopLevelDiff(string baselineXml, string currentXml, out string diffXml)
        => TryBuildXmlDelta(baselineXml, currentXml, true, out diffXml);

    // An authoritative snapshot is allowed to replace a divergent mirror value.
    internal static bool TryBuildSnapshotDiff(string baselineXml, string currentXml, out string diffXml)
        => TryBuildXmlDelta(baselineXml, currentXml, false, out diffXml);

    private static bool TryBuildXmlDelta(string baselineXml, string currentXml, bool guardEdits, out string diffXml)
    {
        diffXml = string.Empty;
        if (string.IsNullOrWhiteSpace(baselineXml) || string.IsNullOrWhiteSpace(currentXml) || baselineXml == currentXml)
            return false;
        try
        {
            var before = LoadXmlSafe(baselineXml).DocumentElement;
            var after = LoadXmlSafe(currentXml).DocumentElement;
            if (before == null || after == null || before.Name != after.Name) return false;
            var doc = new XmlDocument { XmlResolver = null };
            var patch = doc.CreateElement(after.Name);
            if (!BuildFieldChanges(before, after, patch, guardEdits, 0)) return false;
            diffXml = patch.OuterXml;
            return true;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordCritical(SyncFaultCategory.Serialization, "ThingScribeSerializer.TryBuildXmlDelta", ex);
            return false;
        }
    }

    // Scribe writes records as named children. Lists and parallel keys/values must
    // remain atomic, even when a list currently contains only one element.
    private static bool IsRecord(XmlElement node)
    {
        if (node.HasAttributes && (node.Attributes.Count != 1 || !node.HasAttribute("Class"))) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (XmlNode child in node.ChildNodes)
            if (child is not XmlElement el || el.Name is "li" or "keys" or "values" || !names.Add(el.Name))
                return false;
        return true;
    }

    private static string GroupValue(List<XmlElement>? elements) =>
        elements == null ? string.Empty : string.Concat(elements.Select(e => e.OuterXml));

    private static string VersionOf(string value) => SyncPerfTuning.ComputeFnv1a64(value).ToString("X16");

    private static bool BuildFieldChanges(XmlElement before, XmlElement after, XmlElement patch, bool guard, int depth)
    {
        var oldFields = GroupChildElementsByName(before);
        var fields = GroupChildElementsByName(after);
        var removed = new List<string>();
        var expected = new List<string>();
        foreach (var name in oldFields.Keys.Union(fields.Keys, StringComparer.Ordinal))
        {
            oldFields.TryGetValue(name, out var old);
            fields.TryGetValue(name, out var updated);
            string previous = GroupValue(old);
            if (previous == GroupValue(updated)) continue;
            if (guard && depth < 24 && old?.Count == 1 && updated?.Count == 1 &&
                old[0].GetAttribute("Class") == updated[0].GetAttribute("Class") &&
                IsRecord(old[0]) && IsRecord(updated[0]))
            {
                var nested = patch.OwnerDocument!.CreateElement(name);
                nested.SetAttribute("rimcoop_record", "1");
                if (old[0].HasAttribute("Class")) nested.SetAttribute("Class", old[0].GetAttribute("Class"));
                if (BuildFieldChanges(old[0], updated[0], nested, guard, depth + 1))
                    patch.AppendChild(nested);
                continue;
            }

            if (guard) expected.Add(name + "=" + VersionOf(previous));
            if (updated == null) removed.Add(name);
            else foreach (var node in updated)
                patch.AppendChild(patch.OwnerDocument!.ImportNode(node, true));
        }
        if (removed.Count != 0) patch.SetAttribute("rimcoop_removed", string.Join(",", removed));
        if (expected.Count != 0) patch.SetAttribute("rimcoop_before", string.Join(",", expected));
        return patch.HasChildNodes || removed.Count != 0;
    }

    public static bool TryMergeExposableTopLevelDiff(string liveXml, string diffXml, out string mergedXml)
        => TryMergeFields(liveXml, diffXml, true, out mergedXml);

    internal static bool TryMergeFields(string liveXml, string diffXml, bool checkVersions,
        out string mergedXml, bool preserveHediffIdentity = false)
    {
        mergedXml = string.Empty;
        if (string.IsNullOrWhiteSpace(liveXml) || string.IsNullOrWhiteSpace(diffXml)) return false;
        try
        {
            var doc = LoadXmlSafe(liveXml);
            var live = doc.DocumentElement;
            var patch = LoadXmlSafe(diffXml).DocumentElement;
            if (live == null || patch == null || live.Name != patch.Name) return false;
            // Edits to a live status cannot migrate its identity or body-part binding.
            var identity = preserveHediffIdentity ? HediffIdentity(live) : default;
            if (!ApplyFieldChanges(live, patch, checkVersions, 0) ||
                (preserveHediffIdentity && identity != HediffIdentity(live)))
                return false;
            mergedXml = doc.OuterXml;
            return true;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordCritical(SyncFaultCategory.Serialization, "ThingScribeSerializer.TryMergeFields", ex);
            return false;
        }
    }

    private static (string? Id, string? Def, string? Part) HediffIdentity(XmlElement root) =>
        (root["loadID"]?.OuterXml, root["def"]?.OuterXml, root["part"]?.OuterXml);

    private static bool ApplyFieldChanges(XmlElement live, XmlElement patch, bool checkVersions, int depth)
    {
        if (depth > 24) return false;
        var fields = GroupChildElementsByName(live);
        var changes = GroupChildElementsByName(patch);
        var removed = patch.GetAttribute("rimcoop_removed").Split(',', StringSplitOptions.RemoveEmptyEntries);
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in patch.GetAttribute("rimcoop_before").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0 || !expected.TryAdd(pair[..eq], pair[(eq + 1)..])) return false;
        }

        foreach (string name in changes.Keys.Concat(removed))
        {
            fields.TryGetValue(name, out var old);
            changes.TryGetValue(name, out var updated);
            if (updated?.Count == 1 && updated[0].GetAttribute("rimcoop_record") == "1")
            {
                if (old?.Count != 1 || !IsRecord(old[0]) ||
                    old[0].GetAttribute("Class") != updated[0].GetAttribute("Class") ||
                    !ApplyFieldChanges(old[0], updated[0], checkVersions, depth + 1))
                    return false;
                continue;
            }
            if (checkVersions && expected.TryGetValue(name, out var version))
            {
                string current = GroupValue(old);
                if (current == GroupValue(updated)) continue; // echo of an optimistic edit
                if (VersionOf(current) != version) return false;
            }

            // Work on a private DOM. A later conflict discards the whole edit.
            if (updated != null)
                foreach (var node in updated)
                    live.InsertBefore(live.OwnerDocument!.ImportNode(node, true), old?[0]);
            if (old != null)
                foreach (var node in old) live.RemoveChild(node);
        }
        return true;
    }

    internal static XmlDocument LoadXmlSafe(string xml)
    {
        var doc = new XmlDocument { XmlResolver = null };
        using var sr = new StringReader(xml);
        using var xr = XmlReader.Create(sr, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        doc.Load(xr);
        return doc;
    }

    private static Dictionary<string, List<XmlElement>> GroupChildElementsByName(XmlElement root)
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

    internal static bool IsBulkSubstateContainer(IExposable target) =>
        target is QuestSnapshot
            or HistoryStatsSyncProxy
            or ZoneManager
            or AreaManager
            or StorageGroupManager
            or PlanManager
            or ResearchManager
            or WeatherManager
            or GameConditionManager
            or RimWorld.Planet.WorldPawns
            or RimWorld.Planet.WorldObjectsHolder
            or Verse.AI.Group.LordManager
            or PassingShipManager
            or GasGrid
            or IdeoManager
            or EntityCodex
            or AnalysisManager
            or HiddenItemsManager
            or History
            or StoryWatcher;

    public static bool TrySerializeExposable(IExposable target, out string xml) =>
        TrySerializeExposableCore(target, out xml, forceExplicitValues: !IsBulkSubstateContainer(target));

    public static bool TrySerializeCompactSubstate(IExposable target, out string xml) =>
        TrySerializeExposableCore(target, out xml, forceExplicitValues: false);

    private static bool TrySerializeExposableCore(IExposable target, out string xml, bool forceExplicitValues)
    {
        if (target == null)
        {
            xml = string.Empty;
            return false;
        }
        // R625 + R627: Force explicit scalar Scribe values across individual Things, ThingComps, Hediffs,
        // Game/World/MapComponents, and settings exposables (converging asymmetric ModSettings defaults),
        // while keeping bulk planet/map substate containers compact.
        return TrySaveXml(_ =>
        {
            Scribe.saver.EnterNode("RimCoopExposable");
            target.ExposeData();
            Scribe.saver.ExitNode();
        }, out xml, initialCapacity: 1024, fragment: false, warnLabel: target.GetType().Name, forceExplicitValues: forceExplicitValues);
    }

    internal static bool TryResolveLiveSingletonExposable(Type? type, object[]? ctorArgs, out IExposable? existing)
    {
        existing = null;
        if (type == null || type.IsAbstract || type.IsValueType || !typeof(IExposable).IsAssignableFrom(type))
            return false;
        if (ctorArgs != null && ctorArgs.Length > 0)
            return false;

        if (typeof(Thing).IsAssignableFrom(type) ||
            typeof(ThingComp).IsAssignableFrom(type) ||
            typeof(Hediff).IsAssignableFrom(type) ||
            typeof(Gene).IsAssignableFrom(type) ||
            typeof(Verb).IsAssignableFrom(type) ||
            typeof(WorldObject).IsAssignableFrom(type) ||
            typeof(Bill).IsAssignableFrom(type) ||
            typeof(Verse.AI.Group.Lord).IsAssignableFrom(type) ||
            typeof(Quest).IsAssignableFrom(type) ||
            typeof(Letter).IsAssignableFrom(type) ||
            typeof(Map).IsAssignableFrom(type) ||
            typeof(Faction).IsAssignableFrom(type) ||
            typeof(Ideo).IsAssignableFrom(type) ||
            typeof(Ability).IsAssignableFrom(type) ||
            typeof(Trait).IsAssignableFrom(type) ||
            typeof(GameComponent).IsAssignableFrom(type) ||
            typeof(WorldComponent).IsAssignableFrom(type) ||
            typeof(MapComponent).IsAssignableFrom(type))
        {
            return false;
        }

        FieldInfo? singletonField;
        lock (CompFieldCacheLock)
        {
            if (!SingletonFieldCache.TryGetValue(type, out singletonField))
            {
                singletonField = FindSingletonInstanceField(type);
                SingletonFieldCache[type] = singletonField;
            }
        }

        if (singletonField == null)
            return false;

        try
        {
            object? val = singletonField.GetValue(null);
            if (val != null && type.IsInstanceOfType(val) && val is IExposable exp)
            {
                existing = exp;
                return true;
            }
        }
        catch { }

        return false;
    }

    private static FieldInfo? FindSingletonInstanceField(Type type)
    {
        const BindingFlags Flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var fields = type.GetFields(Flags);
        FieldInfo? fallback = null;
        for (int i = 0; i < fields.Length; i++)
        {
            var f = fields[i];
            if (f.FieldType == typeof(object) || !f.FieldType.IsAssignableFrom(type))
                continue;

            string norm = NormalizeSingletonFieldName(f.Name);
            if (!string.Equals(norm, "instance", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(norm, "current", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (f.FieldType == type)
                return f;
            fallback ??= f;
        }
        return fallback;
    }

    private static string NormalizeSingletonFieldName(string name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        if (name.StartsWith('<'))
        {
            int gt = name.IndexOf('>');
            if (gt > 1) name = name.Substring(1, gt - 1);
        }
        if (name.StartsWith("s_", StringComparison.OrdinalIgnoreCase))
            name = name.Substring(2);
        else if (name.StartsWith('_'))
            name = name.Substring(1);
        return name;
    }

    public static bool TryRefreshExposableInPlace(IExposable target, string xml, Map? targetMap)
    {
        if (target == null) return false;
        Interlocked.Increment(ref _inPlaceExposableRefreshDepth);
        try
        {
            bool ok = TryLoadXml(
                xml,
                sanitize: true,
                useMirrorScope: true,
                forceMapInitState: true,
                targetMap,
                warnLabel: $"{target.GetType().Name} in place",
                root =>
                {
                    if (target is GameComponent or WorldComponent or MapComponent)
                        SnapshotPawnCollections.PruneRefresh(Current.Game, target, root);
                    Scribe.loader.curXmlParent = root;
                    Scribe.loader.curParent = target;
                    Scribe.loader.curPathRelToParent = null;
                    Scribe.mode = LoadSaveMode.LoadingVars;

                    target.ExposeData();
                    Scribe.loader.crossRefs.RegisterForCrossRefResolve(target);
                    Scribe.loader.initer.RegisterForPostLoadInit(target);
                    return true;
                },
                _ => WarmUpDeserializedPawnLifeStages(target is QuestSnapshot { IncludesPawns: true }
                    ? Find.WorldPawns : target));

            if (ok && ShouldInvalidateLiveCrossRefCacheAfterRefresh(target) &&
                !TryRefreshLiveCrossRefDomainInPlace(target))
            {
                InvalidateLiveCrossReferenceCache();
            }

            return ok;
        }
        finally
        {
            Interlocked.Decrement(ref _inPlaceExposableRefreshDepth);
        }
    }

    public static bool TrySerializeDeepExposable(IExposable? target, out string xml)
    {
        if (target == null)
        {
            xml = string.Empty;
            return false;
        }
        return TrySaveXml(_ =>
        {
            Scribe.saver.EnterNode("RimCoopDeep");
            IExposable copy = target;
            Scribe_Deep.Look(ref copy, "item");
            Scribe.saver.ExitNode();
        }, out xml, initialCapacity: 512, fragment: false, warnLabel: $"deep {target.GetType().Name}", forceExplicitValues: true);
    }

    public static bool TryDeserializeDeepExposable<T>(string xml, Map? targetMap, out T? result) where T : class, IExposable
    {
        T? item = null;
        bool ok = TryLoadXml(
            xml,
            sanitize: true,
            useMirrorScope: true,
            forceMapInitState: true,
            targetMap,
            warnLabel: $"deep {typeof(T).Name}",
            root =>
            {
                var itemEl = root["item"];
                string classAttr = itemEl?.GetAttribute("Class") ?? string.Empty;
                if (itemEl != null && !string.IsNullOrEmpty(classAttr))
                {
                    var concreteType = ResolveTypeInLoadedAssemblies(classAttr);
                    if (concreteType != null && !concreteType.IsAbstract && typeof(T).IsAssignableFrom(concreteType))
                    {
                        item = Activator.CreateInstance(concreteType, nonPublic: true) as T;
                        if (item != null)
                        {
                            Scribe.loader.curXmlParent = itemEl;
                            Scribe.loader.curParent = item;
                            Scribe.loader.curPathRelToParent = null;
                            Scribe.mode = LoadSaveMode.LoadingVars;
                            item.ExposeData();
                            Scribe.loader.crossRefs.RegisterForCrossRefResolve(item);
                            Scribe.loader.initer.RegisterForPostLoadInit(item);
                        }
                    }
                }
                if (item == null)
                {
                    Scribe.loader.curXmlParent = root;
                    Scribe.loader.curParent = null;
                    Scribe.loader.curPathRelToParent = null;
                    Scribe.mode = LoadSaveMode.LoadingVars;
                    Scribe_Deep.Look(ref item, "item");
                }
                return item != null;
            });

        result = ok ? item : null;
        return ok && result != null;
    }

    internal static bool TryRefreshExposableElementInPlace(IExposable? target, XmlElement? node, Map? targetMap)
    {
        if (target == null || node == null || Scribe.mode != LoadSaveMode.Inactive)
            return false;
        if (string.Equals(node.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            return false;

        ProgramState prevState = Current.ProgramState;
        long totalStart = System.Diagnostics.Stopwatch.GetTimestamp();
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        long buildsBefore = LiveCrossRefFullRebuildCount;
        double loadVarsMs = 0, dirSeedMs = 0, sanitizeMs = 0, finalizeMs = 0;

        using var postLongEventScope = BeginDeferredPostLongEventScope();
        using var batchScope = BeginCrossRefBatchScope(CrossRefBatchMode.NormalLoad);
        try
        {
            if (prevState == ProgramState.Playing)
                Current.ProgramState = ProgramState.MapInitializing;

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Scribe.loader.curXmlParent = node;
            Scribe.loader.curParent = target;
            Scribe.loader.curPathRelToParent = null;
            Scribe.mode = LoadSaveMode.LoadingVars;

            target.ExposeData();
            Scribe.loader.crossRefs.RegisterForCrossRefResolve(target);
            Scribe.loader.initer.RegisterForPostLoadInit(target);
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            loadVarsMs = (double)(t1 - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            SeedLiveCrossReferenceDirectory(targetMap);
            long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
            dirSeedMs = (double)(t2 - t1) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            PrepareCrossReferencingExposablesBeforeFinalize(Scribe.loader.crossRefs);
            long t3 = System.Diagnostics.Stopwatch.GetTimestamp();
            sanitizeMs = (double)(t3 - t2) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            Scribe.loader.FinalizeLoading();
            long t4 = System.Diagnostics.Stopwatch.GetTimestamp();
            finalizeMs = (double)(t4 - t3) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            batchScope.MarkSucceeded();
            postLongEventScope.MarkSucceeded();
            return true;
        }
        catch (Exception ex)
        {
            ClearCrossRefSanitizationStamp();
            InvalidateLiveCrossReferenceCache();
            Log.Warning($"[RimCoop.Sync] Failed to refresh Pawn tracker {target.GetType().Name}: {ex.Message}");
            Scribe.ForceStop();
            return false;
        }
        finally
        {
            double totalMs = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - totalStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            long allocDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocStart);
            RecordScribeTiming(
                isElementRefresh: true,
                xmlParseMs: 0,
                loadVarsMs,
                dirSeedMs,
                sanitizeMs,
                finalizeMs,
                totalMs,
                allocDelta,
                LiveCrossRefFullRebuildCount - buildsBefore);
            ScribeLoadObservedHook?.Invoke(totalMs, $"{target.GetType().Name} element");
            Current.ProgramState = prevState;
        }
    }

    /// <summary>
    /// FIX-C14: Updates a live spawned Client Pawn's Faction, kindDef, Name, guest/prisoner/slave status,
    /// dynamic components, Overseer relations/mechanitor control, and MapPawns faction registries in place
    /// without disturbing continuous PawnPoseBatch position/rotation interpolation, and immediately invalidates
    /// tick-cached MainButtonWorkers (such as MainButtonWorker_ToggleMechTab / Milian_Config).
    /// </summary>
    private static int ParseXmlIntChild(XmlElement parent, string childName, int defaultValue)
    {
        var text = parent[childName]?.InnerText?.Trim();
        return !string.IsNullOrEmpty(text) &&
               int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : defaultValue;
    }
}
