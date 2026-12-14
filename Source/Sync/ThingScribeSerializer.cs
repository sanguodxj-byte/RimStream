using System.Reflection;
using System.Text;
using System.Xml;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimStream.Sync;

/// <summary>
/// Generic, whitelist-free single-Thing Scribe serializer/deserializer.
/// Works for any vanilla, DLC, or Mod Thing implementing IExposable by resolving
/// Scribe_References against live ILoadReferenceable objects in the Mirror Client's Game/Map.
/// </summary>
public static class ThingScribeSerializer
{
    /// <summary>
    /// Optional client-side hooks injected at runtime by TolerantMirrorScribePatches so
    /// SyncChecks can compile ThingScribeSerializer standalone without RimStream.Mirror/Harmony.
    /// </summary>
    public static Func<string, string>? ClientXmlSanitizerHook { get; set; }
    public static Func<IDisposable?>? ClientScribeScopeHook { get; set; }

    private static readonly FieldInfo? SaverWriterField =
        typeof(ScribeSaver).GetField("writer", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? SaverSavingForDebugField =
        typeof(ScribeSaver).GetField("savingForDebug", BindingFlags.Instance | BindingFlags.NonPublic);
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
    private static readonly Dictionary<Type, FieldInfo[]> CachedThingCompFieldsByType = new();
    private static readonly Dictionary<Type, MethodInfo[]> CachedUpdateOverlaysMethodsByCompType = new();
    private static readonly Dictionary<Type, FieldInfo?> CachedMainButtonTickFieldByType = new();
    private static readonly Dictionary<Type, (FieldInfo[] DirectPaths, (FieldInfo SubTracker, FieldInfo[] Paths)[] SubTrackers)> CachedWorldPathFieldsByType = new();
    private static readonly Dictionary<Type, FieldInfo?> SingletonFieldCache = new();
    private static readonly object CompFieldCacheLock = new();
    private static int _inPlaceExposableRefreshDepth;

    internal static bool IsInPlaceExposableRefreshActive => Volatile.Read(ref _inPlaceExposableRefreshDepth) > 0;

    internal interface IThingRefreshLifecycleHook
    {
        void BeforeLoad(Thing existing, Map? spawnedMap, bool keepComps);
        void AfterLoad(Thing existing, Map? spawnedMap, bool keepComps);
    }

    private sealed class RefreshHookState
    {
        public int? DoorTicksSinceOpen;
        public Pawn? PriorCorpseInnerPawn;
        public Pawn[]? PriorAssignedPawns;
    }

    [ThreadStatic]
    private static RefreshHookState? _activeRefreshHookState;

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
            _activeRefreshHookState.DoorTicksSinceOpen = spawnedMap != null && existing is Building_Door door && DoorTicksSinceOpenField != null
                ? DoorTicksSinceOpenField.GetValue(door) as int?
                : null;
        }

        public void AfterLoad(Thing existing, Map? spawnedMap, bool keepComps)
        {
            if (_activeRefreshHookState?.DoorTicksSinceOpen is int ticks && existing is Building_Door doorAfter)
                DoorTicksSinceOpenField?.SetValue(doorAfter, ticks);
        }
    }

    private sealed class CorpseInnerPawnRefreshLifecycleHook : IThingRefreshLifecycleHook
    {
        public void BeforeLoad(Thing existing, Map? spawnedMap, bool keepComps)
        {
            if (_activeRefreshHookState == null) return;
            Pawn? prior = existing is Corpse c ? c.InnerPawn : null;
            _activeRefreshHookState.PriorCorpseInnerPawn = prior;
            if (prior != null)
            {
                if (prior.holdingOwner != null)
                {
                    try { prior.holdingOwner.Remove(prior); } catch { }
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
                    try { ForgetRecentlyDespawnedPawn(corpseAfter.InnerPawn.GetUniqueLoadID()); } catch { }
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

            if (spawnedMap == null) return;
            var oldComps = twcBefore.AllComps;
            if (keepComps)
            {
                for (int i = 0; i < oldComps.Count; i++)
                {
                    if (oldComps[i] is CompPower keptPower)
                        DetachCompPowerConnectorBeforeKeepRefresh(keptPower, spawnedMap);
                }
            }
            else
            {
                for (int i = 0; i < oldComps.Count; i++)
                {
                    var oldComp = oldComps[i];
                    if (oldComp == null) continue;
                    try { oldComp.PostDeSpawn(spawnedMap, DestroyMode.Vanish); } catch { }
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
            if (spawnedMap == null || existing is not ThingWithComps twcAfter || !twcAfter.Spawned)
                return;

            bool hasGravFacility = false;
            var newComps = twcAfter.AllComps;
            if (keepComps)
            {
                for (int i = 0; i < newComps.Count; i++)
                {
                    var comp = newComps[i];
                    if (comp == null) continue;
                    if (comp is CompGravshipFacility)
                        hasGravFacility = true;
                    if (comp is CompPower keptPower)
                        ReconcileSpawnedCompPowerConnector(keptPower, spawnedMap);
                    InvokeCompUpdateOverlaysIfPresent(comp);
                }
            }
            else
            {
                for (int i = 0; i < newComps.Count; i++)
                {
                    if (newComps[i] is CompGravshipFacility)
                        hasGravFacility = true;
                    try { newComps[i].PostSpawnSetup(respawningAfterLoad: true); } catch { }
                    if (newComps[i] is CompPower refreshedPower)
                        ReconcileSpawnedCompPowerConnector(refreshedPower, spawnedMap);
                }
            }

            if (twcAfter is Building_GravEngine || hasGravFacility)
                RefreshMapGravshipFacilities(spawnedMap);
            if (twcAfter is Building_Bed bedAfter && bedAfter.Spawned)
            {
                try { bedAfter.NotifyRoomAssignedPawnsChanged(); } catch { }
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
    private static readonly FieldInfo? CrossRefDirField =
        typeof(CrossRefHandler).GetField("loadedObjectDirectory", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DirByLoadIdField =
        typeof(LoadedObjectDirectory).GetField("allObjectsByLoadID", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DirByThingIdField =
        typeof(LoadedObjectDirectory).GetField("allThingsByThingID", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? WantedIdsReadField =
        typeof(LoadIDsWantedBank).GetField("idsRead", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? WantedIdListsReadField =
        typeof(LoadIDsWantedBank).GetField("idListsRead", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? IdRecordTargetLoadIdField =
        typeof(LoadIDsWantedBank).GetNestedType("IdRecord", BindingFlags.NonPublic)
            ?.GetField("targetLoadID", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? IdListRecordTargetLoadIdsField =
        typeof(LoadIDsWantedBank).GetNestedType("IdListRecord", BindingFlags.NonPublic)
            ?.GetField("targetLoadIDs", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    internal const long LiveCrossRefCacheTtlMs = 250;
    private static readonly Dictionary<string, ILoadReferenceable> CachedLiveByLoadId = new(StringComparer.Ordinal);
    private static readonly Dictionary<int, ILoadReferenceable> CachedLiveByThingId = new();
    private static readonly Dictionary<object, List<(string LoadId, int? ThingId)>> CachedLiveDomainKeys = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<string> ReusableWantedLoadIds = new(StringComparer.Ordinal);
    private static System.WeakReference<Game>? _cachedLiveGameRef;
    private static System.WeakReference<Map>? _cachedLiveMapRef;
    private static long _cachedLiveBuiltAtMs;
    private static int _cachedLiveMapThingCount = -1;
    private static bool _cachedLiveValid;

    internal static long LiveCrossRefZeroSkipCount { get; private set; }
    internal static long LiveCrossRefCacheHitCount { get; private set; }
    internal static long LiveCrossRefFullRebuildCount { get; private set; }
    internal static long LiveCrossRefDomainRefreshCount { get; private set; }

    /// <summary>
    /// PLAY-03: Clears the cached live cross-reference snapshot (called on Game.FinalizeInit or test reset).
    /// </summary>
    public static void InvalidateLiveCrossReferenceCache()
    {
        _cachedLiveValid = false;
        _cachedLiveBuiltAtMs = 0;
        _cachedLiveMapThingCount = -1;
        _cachedLiveGameRef = null;
        _cachedLiveMapRef = null;
        CachedLiveByLoadId.Clear();
        CachedLiveByThingId.Clear();
        CachedLiveDomainKeys.Clear();
    }

    internal static void ResetLiveCrossReferenceDiagnostics()
    {
        LiveCrossRefZeroSkipCount = 0;
        LiveCrossRefCacheHitCount = 0;
        LiveCrossRefFullRebuildCount = 0;
        LiveCrossRefDomainRefreshCount = 0;
    }

    /// <summary>
    /// PLAY-03: Incrementally registers a newly spawned or tracked ILoadReferenceable into the live
    /// cross-reference cache in O(1) so subsequent Scribe loads resolve it without rescanning the map.
    /// </summary>
    public static void RegisterLiveCrossRefObject(ILoadReferenceable? obj)
    {
        if (!_cachedLiveValid || obj == null)
            return;

        try
        {
            string id = obj.GetUniqueLoadID();
            if (!string.IsNullOrEmpty(id))
                CachedLiveByLoadId[id] = obj;
            if (obj is Thing t && t.def?.saveCompressible != true)
                CachedLiveByThingId[t.thingIDNumber] = obj;
        }
        catch { }
    }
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
    private static readonly Dictionary<Type, FieldInfo?> CachedThingOwnerInnerListFieldByType = new();
    private static readonly Dictionary<Type, FieldInfo?> CachedThingOwnerLookModeFieldByType = new();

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
        catch
        {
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
        catch { }
        try
        {
            if (pawn.IsQuestLodger())
                return true;
        }
        catch { }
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
            catch { }
        }
    }

    private static bool TrySaveXml(
        Action<XmlWriter> writeBody,
        out string xml,
        int initialCapacity = 512,
        bool fragment = false,
        string warnLabel = "")
    {
        xml = string.Empty;
        if (Scribe.mode != LoadSaveMode.Inactive || SaverWriterField == null)
            return false;

        var sb = new StringBuilder(initialCapacity);
        XmlWriter? writer = null;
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
            SaverSavingForDebugField?.SetValue(Scribe.saver, true);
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
            if (!string.IsNullOrEmpty(warnLabel))
                Log.Warning($"[RimStream.Sync] Failed to serialize {warnLabel}: {ex.Message}");
            xml = string.Empty;
            return false;
        }
        finally
        {
            try { writer?.Dispose(); } catch { }
            SaverWriterField.SetValue(Scribe.saver, null);
            SaverSavingForDebugField?.SetValue(Scribe.saver, false);
            Scribe.saver.ForceStop();
            Scribe.mode = LoadSaveMode.Inactive;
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
        using var mirrorScope = useMirrorScope ? ClientScribeScopeHook?.Invoke() : null;
        try
        {
            if (forceMapInitState && prevState == ProgramState.Playing)
                Current.ProgramState = ProgramState.MapInitializing;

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

            if (!loadVars(root))
            {
                Scribe.ForceStop();
                return false;
            }

            SeedLiveCrossReferenceDirectory(targetMap);
            PrepareCrossReferencingExposablesBeforeFinalize(Scribe.loader.crossRefs);
            beforeFinalize?.Invoke(root);
            Scribe.loader.FinalizeLoading();
            postFinalize?.Invoke(root);
            return true;
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(warnLabel))
                Log.Warning($"[RimStream.Sync] Failed to load {warnLabel}: {ex.Message}");
            Scribe.ForceStop();
            return false;
        }
        finally
        {
            if (Current.ProgramState != prevState)
                Current.ProgramState = prevState;
        }
    }

    private static long _syntheticLoadIdSeq;

    /// <summary>
    /// PLAY-30: Prevents "Exception registering ... with unique load ID Verb_null: An item with the same key has
    /// already been added" during ScribeLoader.FinalizeLoading() -> CrossRefHandler.ResolveAllCrossReferences().
    /// Assigns unique synthetic loadIDs to unnumbered Verb / *_null ILoadReferenceable instances (keeping them in
    /// crossReferencingExposables so their ResolvingCrossRefs ExposeData() still runs), removes exact duplicate
    /// object registrations, and clears pre-seeded LoadedObjectDirectory collisions before RegisterLoaded runs.
    /// </summary>
    public static int PrepareCrossReferencingExposablesBeforeFinalize(CrossRefHandler? crossRefs)
    {
        var list = crossRefs?.crossReferencingExposables;
        if (list == null || list.Count == 0)
            return 0;

        Dictionary<string, ILoadReferenceable>? byLoadId = null;
        if (CrossRefDirField?.GetValue(crossRefs) is LoadedObjectDirectory dir)
            byLoadId = DirByLoadIdField?.GetValue(dir) as Dictionary<string, ILoadReferenceable>;

        int fixedCount = 0;
        var seenInstances = new HashSet<IExposable>(ReferenceEqualityComparer.Instance);
        var seenUids = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < list.Count; i++)
        {
            var item = list[i];
            if (item == null || !seenInstances.Add(item))
            {
                list.RemoveAt(i--);
                fixedCount++;
                continue;
            }

            if (item is not ILoadReferenceable lr)
                continue;

            if (lr is Verb verb)
            {
                if (string.IsNullOrEmpty(verb.loadID))
                {
                    verb.loadID = $"rs_transient_{Interlocked.Increment(ref _syntheticLoadIdSeq)}";
                    fixedCount++;
                }

                // PLAY-32: Verb.ToString() evaluates HediffCompSource/EquipmentSource -> DirectOwner -> verbTracker.directOwner.
                // During ResolvingCrossRefs (before VerbTracker.ExposeData runs InitVerbs, or on detached mod Verbs),
                // verb.verbTracker is null, so an unresolved target warning calling curParent.ToStringSafe() throws NRE.
                if (verb.verbTracker == null)
                {
                    verb.verbTracker = new VerbTracker(null!);
                    fixedCount++;
                }
            }

            string? uid = null;
            try
            {
                uid = lr.GetUniqueLoadID();
            }
            catch
            {
                // Let downstream handler deal with broken custom GetUniqueLoadID
            }

            if (string.IsNullOrEmpty(uid))
                continue;

            if (uid.EndsWith("_null", StringComparison.Ordinal) &&
                TryAssignFallbackStringLoadId(lr, $"rs_transient_{Interlocked.Increment(ref _syntheticLoadIdSeq)}"))
            {
                try { uid = lr.GetUniqueLoadID(); } catch { }
                fixedCount++;
            }

            if (!string.IsNullOrEmpty(uid))
            {
                if (!seenUids.Add(uid))
                {
                    list.RemoveAt(i--);
                    fixedCount++;
                    continue;
                }

                if (byLoadId != null && byLoadId.Remove(uid))
                    fixedCount++;
            }
        }

        return fixedCount;
    }

    private static bool TryAssignFallbackStringLoadId(ILoadReferenceable target, string syntheticId)
    {
        var field = target.GetType().GetField("loadID", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field != null && field.FieldType == typeof(string))
        {
            string? cur = field.GetValue(target) as string;
            if (string.IsNullOrEmpty(cur))
            {
                field.SetValue(target, syntheticId);
                return true;
            }
        }
        return false;
    }

    internal static int PruneNullDictionaryKeyEntriesInXml(XmlElement? root)
    {
        if (root == null) return 0;
        var keyLists = root.SelectNodes(".//keys");
        if (keyLists == null || keyLists.Count == 0) return 0;

        int pruned = 0;
        for (int k = 0; k < keyLists.Count; k++)
        {
            if (keyLists[k] is not XmlElement keysEl) continue;
            if (keysEl.ParentNode is not XmlElement dictEl) continue;
            if (dictEl["values"] is not XmlElement valsEl) continue;

            int count = keysEl.ChildNodes.Count;
            if (count == 0 || valsEl.ChildNodes.Count != count) continue;

            for (int i = count - 1; i >= 0; i--)
            {
                if (keysEl.ChildNodes[i] is not XmlElement keyItem) continue;
                bool isNullAttr = string.Equals(keyItem.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase);
                bool isLiteralNull = !isNullAttr &&
                                     (keyItem.ChildNodes.Count == 0
                                         ? false
                                         : keyItem.ChildNodes.Count == 1 &&
                                           keyItem.FirstChild is XmlText &&
                                           string.Equals(keyItem.InnerText.Trim(), "null", StringComparison.Ordinal));
                if (isNullAttr || isLiteralNull)
                {
                    var valItem = valsEl.ChildNodes[i];
                    keysEl.RemoveChild(keyItem);
                    if (valItem != null)
                        valsEl.RemoveChild(valItem);
                    pruned++;
                }
            }
        }
        return pruned;
    }

    /// <summary>
    /// PLAY-29: Mods (such as SuperSword BloodMoonErosionRecord) occasionally serialize a Scribe_References
    /// pointer to an unnumbered Thing (def.HasThingIDNumber == false, e.g. Mote_Text -> "Thing_Mote_Text").
    /// On Client, Verse.LoadedObjectDirectory.ObjectWithLoadID("Thing_Mote_Text") misses the directory and
    /// falls through to Thing.IDNumberFromThingID("Thing_Mote_Text"), throwing System.FormatException on empty
    /// trailing digits. Rewriting unnumbered "Thing_*" leaf references to "null" before LoadingVars (and before
    /// PruneNullDictionaryKeyEntriesInXml) lets Scribe resolve them cleanly as null with zero errors.
    /// </summary>
    internal static int SanitizeUnnumberedThingRefsInXml(XmlElement? root)
    {
        if (root == null) return 0;
        int sanitized = 0;
        SanitizeUnnumberedThingRefsRecursive(root, ref sanitized);
        return sanitized;
    }

    private static void SanitizeUnnumberedThingRefsRecursive(XmlElement el, ref int sanitized)
    {
        var children = el.ChildNodes;
        int count = children.Count;
        if (count == 1 && children[0] is XmlText textNode)
        {
            string? raw = textNode.Value;
            if (!string.IsNullOrEmpty(raw))
            {
                ReadOnlySpan<char> span = raw.AsSpan().Trim();
                if (span.Length > 6 &&
                    span.StartsWith("Thing_".AsSpan(), StringComparison.Ordinal) &&
                    !HasNonNegativeTrailingIdNumber(span))
                {
                    textNode.Value = "null";
                    sanitized++;
                }
            }
            return;
        }

        for (int i = 0; i < count; i++)
        {
            if (children[i] is XmlElement childEl)
                SanitizeUnnumberedThingRefsRecursive(childEl, ref sanitized);
        }
    }

    private static bool HasNonNegativeTrailingIdNumber(ReadOnlySpan<char> loadId)
    {
        int i = loadId.Length - 1;
        if (i < 6 || !char.IsAsciiDigit(loadId[i]))
            return false;
        while (i >= 6 && char.IsAsciiDigit(loadId[i]))
            i--;
        return loadId[i] != '-';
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
            Scribe_Deep.Look(ref targetPawn, saveDestroyedThings: true, "rimStreamInnerPawn");
        }, out xmlFragment, initialCapacity: 1024, fragment: true);
    }

    private static Pawn? FindFirstEmbeddedUnspawnedPawn(Thing? root)
    {
        if (root is Corpse { Bugged: false, InnerPawn: { } corpsePawn })
            return corpsePawn;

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
            if (held != null)
            {
                // Only emit <rimStreamInnerPawn> fallback when the ThingOwner serializes items by LookMode.Reference
                // (such as Corpse.innerContainer). LookMode.Deep containers (CompTransporter, CryptosleepCasket,
                // BiosculpterPod, VehiclePawn) already embed the full Pawn XML inside <thing>.
                if (GetThingOwnerContentsLookMode(held) != LookMode.Reference)
                {
                    continue;
                }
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

    private static bool IsLoadIdAlreadyInCurrentCrossRefs(string? loadId)
    {
        if (string.IsNullOrEmpty(loadId))
            return false;
        var exposables = Scribe.loader?.crossRefs?.crossReferencingExposables;
        if (exposables == null)
            return false;
        for (int i = 0; i < exposables.Count; i++)
        {
            if (exposables[i] is ILoadReferenceable lr)
            {
                try
                {
                    if (string.Equals(lr.GetUniqueLoadID(), loadId, StringComparison.Ordinal))
                        return true;
                }
                catch { }
            }
        }
        return false;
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
                    catch { }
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
                catch { }
            }
        }

        return null;
    }

    private static readonly FieldInfo? PawnHealthStateField =
        typeof(Pawn_HealthTracker).GetField("healthState", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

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
            try { pawn.health.SetDead(); } catch { }
        }

        if (!pawn.Dead && PawnHealthStateField != null)
        {
            try { PawnHealthStateField.SetValue(pawn.health, PawnHealthState.Dead); } catch { }
        }
    }

    private static void PrepareExistingCorpseInnerPawn(Pawn pawn, Corpse targetCorpse)
    {
        if (pawn.Spawned)
        {
            try { pawn.DeSpawn(DestroyMode.Vanish); } catch { }
        }

        var worldPawns = Current.Game?.World?.worldPawns;
        if (worldPawns != null)
        {
            try
            {
                if (worldPawns.Contains(pawn))
                    worldPawns.RemovePawn(pawn);
            }
            catch { }
        }

        if (pawn.holdingOwner != null && !ReferenceEquals(pawn.holdingOwner.Owner, targetCorpse))
        {
            try { pawn.holdingOwner.Remove(pawn); } catch { }
        }

        ForceCorpseInnerPawnDead(pawn);

        RememberRecentlyDespawnedPawn(pawn);
    }

    public static bool TrySerializeThing(Thing thing, out string xml)
    {
        xml = string.Empty;
        if (thing == null) return false;

        if (thing is Pawn hostPawnToSerialize)
        {
            EnsurePlayerPawnWorkSettingsInitialized(hostPawnToSerialize);
        }

        string embeddedInnerPawnXml = string.Empty;
        if (FindFirstEmbeddedUnspawnedPawn(thing) is { } embeddedInnerPawn)
        {
            TrySerializeEmbeddedInnerPawn(embeddedInnerPawn, out embeddedInnerPawnXml);
        }

        return TrySaveXml(writer =>
        {
            Scribe.saver.EnterNode("RimStreamThing");
            Thing target = thing;
            Scribe_Deep.Look(ref target, "thing");
            if (!string.IsNullOrEmpty(embeddedInnerPawnXml))
            {
                writer.WriteRaw(embeddedInnerPawnXml);
            }
            Scribe.saver.ExitNode();
        }, out xml, initialCapacity: 1024 + embeddedInnerPawnXml.Length, fragment: false, warnLabel: $"Thing {thing.ThingID}");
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
                             root["rimStreamInnerPawn"] is XmlElement innerPawnEl)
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
                            try { fallbackPawn.holdingOwner.Remove(fallbackPawn); } catch { }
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
                            try { fallbackPawn.holdingOwner.Remove(fallbackPawn); } catch { }
                        }
                        try { held.TryAdd(fallbackPawn); } catch { }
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

        var prevHookState = _activeRefreshHookState;
        _activeRefreshHookState = new RefreshHookState();
        try
        {
            for (int i = 0; i < RefreshLifecycleHooks.Length; i++)
                RefreshLifecycleHooks[i].BeforeLoad(existing, spawnedMap, keepComps);

            using var mirrorScope = ClientScribeScopeHook?.Invoke();
            try
            {
                xml = ClientXmlSanitizerHook?.Invoke(xml) ?? xml;
                var doc = LoadXmlSafe(xml);
                XmlNode? thingNode = doc.DocumentElement?["thing"];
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

                    existing.ExposeData();
                    if (strippedForReuse.Count > 0)
                        RebindReusedHeldPawnsBeforeFinalize(existing, strippedForReuse);

                    if (savedMapIndex != null)
                        ThingMapIndexField?.SetValue(existing, savedMapIndex);
                    if (savedPos != null)
                        ThingPositionField?.SetValue(existing, savedPos);
                    Scribe.loader.crossRefs.RegisterForCrossRefResolve(existing);
                    Scribe.loader.initer.RegisterForPostLoadInit(existing);

                    SeedLiveCrossReferenceDirectory(targetMap);
                    ReconcileAssignableBuildingPawnOwnershipBeforeFinalize(
                        existing,
                        thingNode,
                        spawnedMap ?? targetMap,
                        _activeRefreshHookState?.PriorAssignedPawns);
                    Scribe.loader.FinalizeLoading();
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

                if (spawnedMap != null && existing.Spawned && existing.def != null && existing.def.drawerType != DrawerType.RealtimeOnly)
                {
                    spawnedMap.mapDrawer?.MapMeshDirty(existing.Position, MapMeshFlagDefOf.Things);
                    if (MapMeshFlagDefOf.Buildings != null)
                        spawnedMap.mapDrawer?.MapMeshDirty(existing.Position, MapMeshFlagDefOf.Buildings);
                }
                return true;
            }
            catch (Exception ex)
            {
                if (existing.def == null && savedDef != null)
                    existing.def = savedDef;
                Log.Warning($"[RimStream.Sync] Failed to refresh Thing {existing.ThingID} in place: {ex.Message}");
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
                        try { recoverComps[i].PostSpawnSetup(respawningAfterLoad: true); } catch { }
                    }
                }
                Scribe.ForceStop();
                return false;
            }
        }
        finally
        {
            _activeRefreshHookState = prevHookState;
        }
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
            catch { }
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
                try { held = h.GetDirectlyHeldThings(); } catch { }
                if (held != null && GetThingOwnerContentsLookMode(held) == LookMode.Deep)
                {
                    for (int i = 0; i < held.Count; i++)
                    {
                        if (held[i] is Pawn hp && !hp.Discarded)
                            AddPawnKeys(hp);
                    }
                }

                children.Clear();
                try { h.GetChildHolders(children); } catch { }
                for (int i = 0; i < children.Count; i++)
                    if (children[i] != null && !visited.Contains(children[i])) queue.Enqueue(children[i]);
            }
        }

        return map;
    }

    private static readonly Dictionary<Type, ThingDef> ReusedPawnStubDefByType = new();

    private static ThingDef EnsureReusedPawnStubDef(Type? concretePawnType = null)
    {
        Type targetType = concretePawnType != null && typeof(Pawn).IsAssignableFrom(concretePawnType)
            ? concretePawnType
            : typeof(Pawn);

        if (ReusedPawnStubDefByType.TryGetValue(targetType, out ThingDef? cached))
            return cached;

        string stubDefName = targetType == typeof(Pawn)
            ? "__RimStream_ReusedPawnStub__"
            : $"__RimStream_ReusedPawnStub_{targetType.Name}__";
        var existing = DefDatabase<ThingDef>.GetNamedSilentFail(stubDefName);
        if (existing != null && existing.thingClass == targetType)
        {
            ReusedPawnStubDefByType[targetType] = existing;
            return existing;
        }

        var stubDef = new ThingDef
        {
            defName = stubDefName,
            label = "reused pawn stub",
            thingClass = targetType,
            category = ThingCategory.Pawn,
            comps = new List<CompProperties>(),
            race = new RaceProperties()
        };
        DefDatabase<ThingDef>.Add(stubDef);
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
            try { held = h.GetDirectlyHeldThings(); } catch { }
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

                    saveables?.Remove(stub);
                    crossRefList?.Remove(stub);
                    if (stub.AllComps != null)
                    {
                        for (int c = 0; c < stub.AllComps.Count; c++)
                        {
                            if (stub.AllComps[c] is IExposable sc)
                            {
                                saveables?.Remove(sc);
                                crossRefList?.Remove(sc);
                            }
                        }
                    }
                    ThingHoldingOwnerField?.SetValue(stub, null);

                    if (livePawn.holdingOwner != null && !ReferenceEquals(livePawn.holdingOwner, held))
                    {
                        try { livePawn.holdingOwner.Remove(livePawn); } catch { }
                    }

                    innerList[i] = livePawn;
                    ThingHoldingOwnerField?.SetValue(livePawn, held);
                    try { ForgetRecentlyDespawnedPawn(livePawn.GetUniqueLoadID()); } catch { }
                }
            }

            children.Clear();
            try { h.GetChildHolders(children); } catch { }
            for (int i = 0; i < children.Count; i++)
                if (children[i] != null && !visited.Contains(children[i])) queue.Enqueue(children[i]);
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
            return;

        if (existing is Building b)
        {
            try
            {
                ThingFactionField?.SetValue(b, prevFaction);
                try { spawnedMap.listerBuildingsRepairable?.Notify_BuildingDeSpawned(b); } catch { }
                try { spawnedMap.listerBuildingWithTagInProximity?.Notify_BuildingDeSpawned(b); } catch { }
                spawnedMap.listerBuildings?.Remove(b);
            }
            finally
            {
                ThingFactionField?.SetValue(b, newFaction);
            }

            try { spawnedMap.listerBuildingsRepairable?.Notify_BuildingSpawned(b); } catch { }
            try { spawnedMap.listerArtificialBuildingsForMeditation?.Notify_BuildingSpawned(b); } catch { }
            try { spawnedMap.listerBuildingWithTagInProximity?.Notify_BuildingSpawned(b); } catch { }
            spawnedMap.listerBuildings?.Add(b);

            try
            {
                spawnedMap.mapDrawer?.MapMeshDirty(
                    b.Position,
                    MapMeshFlagDefOf.PowerGrid,
                    regenAdjacentCells: true,
                    regenAdjacentSections: false);
            }
            catch { }

            if (b is Building_GravEngine ge)
            {
                ge.ForceSubstructureDirty();
            }
        }

        if (existing is IAttackTarget attackTarget)
        {
            try { spawnedMap.attackTargetsCache?.UpdateTarget(attackTarget); } catch { }
        }

        try { spawnedMap.events?.Notify_ThingFactionChanged(prevFaction, newFaction); } catch { }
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
            try { ge.AffectedByFacilities?.Notify_ThingChanged(); } catch { }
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
            Log.Warning($"[RimStream.Sync] KeepComps PowerNet connector detach failed for {power.parent?.ThingID}: {ex.Message}");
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
            Log.Warning($"[RimStream.Sync] PowerNet connector reconcile failed for {power.parent?.ThingID}: {ex.Message}");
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

        int invoked = 0;
        for (int i = 0; i < methods.Length; i++)
        {
            try
            {
                methods[i].Invoke(comp, null);
                invoked++;
            }
            catch
            {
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
            Log.Warning($"[RimStream.Sync] PowerNet cleanup failed for {existing.ThingID}: {ex.Message}");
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
            Log.Warning($"[RimStream.Sync] Facility cleanup failed for {existing.ThingID}: {ex.Message}");
        }
    }

    public static bool TryRefreshZoneManagerInPlace(ZoneManager zoneManager, string xml, Map targetMap)
    {
        if (zoneManager == null || targetMap == null || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        Selector? selector = Current.Root is Root_Play rp && rp.uiRoot is UIRoot_Play up
            ? up.mapUI?.selector
            : null;
        int? selectedZoneId = selector?.SelectedZone is { } sel && sel.zoneManager == zoneManager
            ? sel.ID
            : null;

        var haulMgr = targetMap.haulDestinationManager;
        var removed = new List<IHaulDestination>();
        if (haulMgr != null)
        {
            var oldZones = zoneManager.AllZones;
            for (int i = 0; i < oldZones.Count; i++)
            {
                if (oldZones[i] is IHaulDestination hd &&
                    haulMgr.AllHaulDestinationsListForReading.Contains(hd))
                {
                    haulMgr.RemoveHaulDestination(hd);
                    removed.Add(hd);
                }
            }
        }

        if (!TryRefreshExposableInPlace(zoneManager, xml, targetMap))
        {
            if (haulMgr != null)
            {
                for (int i = 0; i < removed.Count; i++)
                {
                    if (!haulMgr.AllHaulDestinationsListForReading.Contains(removed[i]))
                        haulMgr.AddHaulDestination(removed[i]);
                }
            }
            return false;
        }

        if (selectedZoneId.HasValue && selector != null)
        {
            Zone? replacement = null;
            var newZones = zoneManager.AllZones;
            for (int i = 0; i < newZones.Count; i++)
            {
                if (newZones[i] != null && newZones[i].ID == selectedZoneId.Value)
                {
                    replacement = newZones[i];
                    break;
                }
            }

            selector.ClearSelection();
            if (replacement != null)
            {
                selector.Select(replacement, playSound: false, forceDesignatorDeselect: false);
            }
        }

        return true;
    }

    private static readonly FieldInfo? PawnLordField =
        typeof(Pawn).GetField("lord", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    public static bool TryRefreshLordManagerInPlace(Verse.AI.Group.LordManager? lordManager, string xml, Map? targetMap)
    {
        if (lordManager == null || targetMap == null || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        var oldLords = lordManager.lords != null
            ? lordManager.lords.ToArray()
            : Array.Empty<Verse.AI.Group.Lord>();
        var previousPawnLords = new List<(Pawn Pawn, Verse.AI.Group.Lord Lord)>();

        for (int i = 0; i < oldLords.Length; i++)
        {
            var oldLord = oldLords[i];
            if (oldLord == null) continue;
            try { Find.SignalManager?.DeregisterReceiver(oldLord); } catch { }
            if (PawnLordField != null && oldLord.ownedPawns != null)
            {
                for (int p = 0; p < oldLord.ownedPawns.Count; p++)
                {
                    var pawn = oldLord.ownedPawns[p];
                    if (pawn != null && ReferenceEquals(PawnLordField.GetValue(pawn), oldLord))
                    {
                        previousPawnLords.Add((pawn, oldLord));
                        PawnLordField.SetValue(pawn, null);
                    }
                }
            }
        }

        if (!TryRefreshExposableInPlace(lordManager, xml, targetMap))
        {
            for (int i = 0; i < oldLords.Length; i++)
            {
                var oldLord = oldLords[i];
                if (oldLord != null)
                {
                    try { Find.SignalManager?.RegisterReceiver(oldLord); } catch { }
                }
            }
            if (PawnLordField != null)
            {
                for (int i = 0; i < previousPawnLords.Count; i++)
                {
                    var (pawn, oldLord) = previousPawnLords[i];
                    if (PawnLordField.GetValue(pawn) == null)
                        PawnLordField.SetValue(pawn, oldLord);
                }
            }
            return false;
        }

        if (PawnLordField != null)
        {
            var allMapPawns = targetMap.mapPawns?.AllPawns;
            if (allMapPawns != null)
            {
                for (int i = 0; i < allMapPawns.Count; i++)
                {
                    var pawn = allMapPawns[i];
                    if (pawn != null && PawnLordField.GetValue(pawn) is Verse.AI.Group.Lord curLord &&
                        (lordManager.lords == null || !lordManager.lords.Contains(curLord)))
                    {
                        PawnLordField.SetValue(pawn, null);
                    }
                }
            }
        }

        return true;
    }

    private sealed class ThingCompExposableProxy(ThingComp comp) : IExposable
    {
        public void ExposeData() => comp.PostExposeData();
    }

    public static bool TrySerializeThingComp(ThingComp comp, out string xml)
    {
        xml = string.Empty;
        if (comp == null) return false;
        return TrySerializeExposable(new ThingCompExposableProxy(comp), out xml);
    }

    public static bool TryRefreshThingCompInPlace(ThingComp comp, string xml, Map? targetMap)
    {
        if (comp == null || comp.parent is Pawn || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        if (!TryRefreshExposableInPlace(new ThingCompExposableProxy(comp), xml, targetMap))
            return false;

        if (comp.parent != null && comp.parent.Spawned && comp.parent.Map != null &&
            comp.parent.def != null && comp.parent.def.drawerType != DrawerType.RealtimeOnly)
        {
            comp.parent.Map.mapDrawer?.MapMeshDirty(comp.parent.Position, MapMeshFlagDefOf.Things);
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

    public static bool IsNonCoreModType(Type? type)
    {
        if (type == null) return false;
        var asm = type.Assembly;
        if (asm == typeof(Thing).Assembly || asm == typeof(object).Assembly)
            return false;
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

    /// <summary>
    /// Refreshes a non-core third-party Mod <see cref="ThingComp"/> attached to a <see cref="Pawn"/> in place
    /// without invoking <c>Pawn.ExposeData</c>, tearing down sibling comps, or touching core vanilla Pawn comps.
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
        if (comp == null || !IsNonCoreModType(comp.GetType()))
            return false;

        return TryRefreshExposableInPlace(new ThingCompExposableProxy(comp), xml, targetMap);
    }

    public static bool TrySerializeJob(Job job, out string xml)
    {
        if (job?.def == null)
        {
            xml = string.Empty;
            return false;
        }
        return TrySaveXml(_ =>
        {
            Scribe.saver.EnterNode("RimStreamJob");
            Job target = job;
            Scribe_Deep.Look(ref target, "job");
            Scribe.saver.ExitNode();
        }, out xml, initialCapacity: 512, fragment: false, warnLabel: $"Job {job.def.defName}");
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
        catch { return false; }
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
                nested.SetAttribute("rimstream_record", "1");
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
        if (removed.Count != 0) patch.SetAttribute("rimstream_removed", string.Join(",", removed));
        if (expected.Count != 0) patch.SetAttribute("rimstream_before", string.Join(",", expected));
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
        catch { return false; }
    }

    private static (string? Id, string? Def, string? Part) HediffIdentity(XmlElement root) =>
        (root["loadID"]?.OuterXml, root["def"]?.OuterXml, root["part"]?.OuterXml);

    private static bool ApplyFieldChanges(XmlElement live, XmlElement patch, bool checkVersions, int depth)
    {
        if (depth > 24) return false;
        var fields = GroupChildElementsByName(live);
        var changes = GroupChildElementsByName(patch);
        var removed = patch.GetAttribute("rimstream_removed").Split(',', StringSplitOptions.RemoveEmptyEntries);
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in patch.GetAttribute("rimstream_before").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0 || !expected.TryAdd(pair[..eq], pair[(eq + 1)..])) return false;
        }

        foreach (string name in changes.Keys.Concat(removed))
        {
            fields.TryGetValue(name, out var old);
            changes.TryGetValue(name, out var updated);
            if (updated?.Count == 1 && updated[0].GetAttribute("rimstream_record") == "1")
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

    private static XmlDocument LoadXmlSafe(string xml)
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

    // These managers use distinct top-level labels. One Scribe pass registers all deep objects
    // before resolving any references, including ship -> shuttle -> ship cycles.
    internal sealed class QuestSnapshot(bool includePawns) : IExposable
    {
        internal bool IncludesPawns { get; private set; } = includePawns;

        public void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                IncludesPawns = Scribe.loader.curXmlParent["pawnsAlive"] != null;
            if (IncludesPawns) Find.WorldPawns.ExposeData();
            Find.TransportShipManager.ExposeData();
            Find.QuestManager.ExposeData();
        }
    }

    public static bool TrySerializeExposable(IExposable target, out string xml)
    {
        if (target == null)
        {
            xml = string.Empty;
            return false;
        }
        return TrySaveXml(_ =>
        {
            Scribe.saver.EnterNode("RimStreamExposable");
            target.ExposeData();
            Scribe.saver.ExitNode();
        }, out xml, initialCapacity: 1024, fragment: false, warnLabel: target.GetType().Name);
    }

    public static bool TryRefreshWorldObjectsInPlace(WorldObjectsHolder? holder, string xml, Map? targetMap)
    {
        if (holder == null || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        List<int>? selectedIds = null;
        var worldSelector = Current.Game?.World != null ? Find.WorldSelector : null;
        var curSelected = worldSelector?.SelectedObjects;
        if (curSelected is { Count: > 0 })
        {
            selectedIds = new List<int>(curSelected.Count);
            for (int i = 0; i < curSelected.Count; i++)
            {
                var sel = curSelected[i];
                if (sel != null && sel.ID >= 0)
                    selectedIds.Add(sel.ID);
            }
        }

        ReleasePooledWorldPaths(holder);

        bool ok = TryRefreshExposableInPlace(holder, xml, targetMap);
        if (ok)
        {
            ReconcileRefreshedWorldObjects(holder);
        }

        if (ok && worldSelector != null && curSelected != null)
        {
            curSelected.Clear();
            if (selectedIds is { Count: > 0 })
            {
                var refreshedAll = holder.AllWorldObjects;
                for (int i = 0; i < refreshedAll.Count; i++)
                {
                    var wo = refreshedAll[i];
                    if (wo != null && selectedIds.Contains(wo.ID) && !curSelected.Contains(wo))
                        curSelected.Add(wo);
                }
            }
        }

        return ok;
    }

    public static void NormalizeFactionRandomKey(Faction? faction)
    {
        if (faction != null && faction.randomKey < 0)
        {
            faction.randomKey = faction.randomKey == int.MinValue ? 0 : -faction.randomKey;
        }
    }

    public static void NormalizeFactionRandomKeys(FactionManager? factionManager = null)
    {
        var manager = factionManager ?? Current.Game?.World?.factionManager;
        var factions = manager?.AllFactionsListForReading;
        if (factions == null)
            return;

        for (int i = 0; i < factions.Count; i++)
        {
            NormalizeFactionRandomKey(factions[i]);
        }
    }

    private static void SanitizeCaravanPawnBasic(Pawn pawn)
    {
        if (pawn.kindDef == null)
        {
            pawn.kindDef = pawn.def?.race?.AnyPawnKind
                ?? (pawn.def?.race?.Humanlike == true ? PawnKindDefOf.Colonist : PawnKindDefOf.Muffalo)
                ?? DefDatabase<PawnKindDef>.AllDefsListForReading?.FirstOrDefault();
        }

        NormalizeFactionRandomKey(pawn.Faction);
        pawn.health?.hediffSet?.hediffs?.RemoveAll(static h => h == null || h.def == null);
        pawn.abilities?.abilities?.RemoveAll(static a => a == null || a.def == null);
        pawn.story?.traits?.allTraits?.RemoveAll(static t => t == null || t.def == null);
    }

    /// <summary>
    /// PLAY-37 &amp; PLAY-38: Rebinds loaded Map.info.parent references to refreshed MapParent instances so
    /// MapParent.HasMap and FormCaravanComp gizmos (Reform Caravan / Zoom In) remain active on Client mirror,
    /// normalizes Faction.randomKey &gt;= 0, reconciles player-faction identity on Caravan &amp; Caravan pawns,
    /// and marks ColonistBar dirty whenever WorldObjectsHolder refreshes in place.
    /// </summary>
    public static void ReconcileRefreshedWorldObjects(WorldObjectsHolder? holder)
    {
        var all = holder?.AllWorldObjects;
        if (all == null)
            return;

        NormalizeFactionRandomKeys();
        Faction? playerFaction = Current.Game?.World?.factionManager?.OfPlayer;

        var maps = Current.Game?.Maps;
        if (maps is { Count: > 0 })
        {
            for (int m = 0; m < maps.Count; m++)
            {
                var map = maps[m];
                if (map?.info == null)
                    continue;

                var curParent = map.info.parent;
                if (curParent != null && all.Contains(curParent))
                    continue;

                MapParent? matched = null;
                if (curParent != null && curParent.ID >= 0)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (all[i] is MapParent mp && mp.ID == curParent.ID)
                        {
                            matched = mp;
                            break;
                        }
                    }
                }

                if (matched == null && map.Tile.Valid)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (all[i] is MapParent mp && mp.Tile == map.Tile)
                        {
                            matched = mp;
                            break;
                        }
                    }
                }

                if (matched != null)
                {
                    map.info.parent = matched;
                }
            }
        }

        for (int i = 0; i < all.Count; i++)
        {
            var wo = all[i];
            if (wo == null)
                continue;

            NormalizeFactionRandomKey(wo.Faction);
            if (playerFaction != null && wo.Faction != null && wo.Faction.loadID == playerFaction.loadID && !ReferenceEquals(wo.Faction, playerFaction))
            {
                WorldObjectFactionField?.SetValue(wo, playerFaction);
            }

            if (wo is Caravan caravan)
            {
                var pawns = caravan.PawnsListForReading;
                if (pawns != null)
                {
                    for (int p = 0; p < pawns.Count; p++)
                    {
                        var pawn = pawns[p];
                        if (pawn == null)
                            continue;

                        if (playerFaction != null && pawn.Faction != null && pawn.Faction.loadID == playerFaction.loadID && !ReferenceEquals(pawn.Faction, playerFaction))
                        {
                            ThingFactionField?.SetValue(pawn, playerFaction);
                        }

                        SanitizeCaravanPawnBasic(pawn);
                    }
                }
            }
        }

        if (Current.Game != null)
        {
            Find.ColonistBar?.MarkColonistsDirty();
        }
    }

    public static int ReleasePooledWorldPaths(WorldObjectsHolder? holder)
    {
        var all = holder?.AllWorldObjects;
        if (all == null || all.Count == 0)
            return 0;

        int released = 0;
        for (int i = 0; i < all.Count; i++)
        {
            released += ReleasePooledWorldPathsFromObject(all[i]);
        }
        return released;
    }

    public static int ReleasePooledWorldPathsFromObject(WorldObject? worldObj)
    {
        if (worldObj == null)
            return 0;

        int released = 0;
        if (worldObj is Caravan caravan && caravan.pather?.curPath != null)
        {
            var vanillaPath = caravan.pather.curPath;
            caravan.pather.curPath = null;
            if (!ReferenceEquals(vanillaPath, WorldPathPool.NotFoundPath) && vanillaPath.inUse)
            {
                vanillaPath.ReleaseToPool();
                released++;
            }
        }

        var type = worldObj.GetType();
        if (type.Assembly == typeof(WorldObject).Assembly)
            return released;

        var layout = GetCachedWorldPathLayout(type);
        for (int i = 0; i < layout.DirectPaths.Length; i++)
        {
            var f = layout.DirectPaths[i];
            if (f.GetValue(worldObj) is WorldPath directPath)
            {
                f.SetValue(worldObj, null);
                if (!ReferenceEquals(directPath, WorldPathPool.NotFoundPath) && directPath.inUse)
                {
                    directPath.ReleaseToPool();
                    released++;
                }
            }
        }

        for (int i = 0; i < layout.SubTrackers.Length; i++)
        {
            var (subField, subPathFields) = layout.SubTrackers[i];
            object? subTracker = subField.GetValue(worldObj);
            if (subTracker == null) continue;
            for (int j = 0; j < subPathFields.Length; j++)
            {
                var pf = subPathFields[j];
                if (pf.GetValue(subTracker) is WorldPath subPath)
                {
                    pf.SetValue(subTracker, null);
                    if (!ReferenceEquals(subPath, WorldPathPool.NotFoundPath) && subPath.inUse)
                    {
                        subPath.ReleaseToPool();
                        released++;
                    }
                }
            }
        }

        return released;
    }

    private static (FieldInfo[] DirectPaths, (FieldInfo SubTracker, FieldInfo[] Paths)[] SubTrackers) GetCachedWorldPathLayout(Type worldObjType)
    {
        lock (CompFieldCacheLock)
        {
            if (CachedWorldPathFieldsByType.TryGetValue(worldObjType, out var cached))
                return cached;

            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var directList = new List<FieldInfo>();
            var subList = new List<(FieldInfo SubTracker, FieldInfo[] Paths)>();

            for (Type? cur = worldObjType;
                 cur != null && cur != typeof(WorldObject) && cur != typeof(Caravan) && cur != typeof(MapParent) && cur != typeof(object);
                 cur = cur.BaseType)
            {
                var fields = cur.GetFields(Flags);
                for (int i = 0; i < fields.Length; i++)
                {
                    var f = fields[i];
                    var ft = f.FieldType;
                    if (ft == typeof(WorldPath))
                    {
                        directList.Add(f);
                        continue;
                    }

                    if (ft.IsValueType || ft == typeof(string) || ft == typeof(Caravan_PathFollower) ||
                        typeof(WorldObject).IsAssignableFrom(ft) || typeof(Thing).IsAssignableFrom(ft) ||
                        typeof(Def).IsAssignableFrom(ft) || typeof(System.Collections.IEnumerable).IsAssignableFrom(ft))
                    {
                        continue;
                    }

                    var subPaths = new List<FieldInfo>();
                    for (Type? st = ft; st != null && st != typeof(object); st = st.BaseType)
                    {
                        var sFields = st.GetFields(Flags);
                        for (int j = 0; j < sFields.Length; j++)
                        {
                            if (sFields[j].FieldType == typeof(WorldPath))
                                subPaths.Add(sFields[j]);
                        }
                    }
                    if (subPaths.Count > 0)
                        subList.Add((f, subPaths.ToArray()));
                }
            }

            var built = (
                directList.Count == 0 ? Array.Empty<FieldInfo>() : directList.ToArray(),
                subList.Count == 0 ? Array.Empty<(FieldInfo, FieldInfo[])>() : subList.ToArray());
            CachedWorldPathFieldsByType[worldObjType] = built;
            return built;
        }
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

    internal static bool ShouldInvalidateLiveCrossRefCacheAfterRefresh(IExposable? target)
    {
        return target is ZoneManager or AreaManager or WorldObjectsHolder or WorldPawns
            or QuestManager or LetterStack or Verse.AI.Group.LordManager or FactionManager or IdeoManager
            or TransportShipManager or PassingShipManager;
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

    /// <summary>
    /// FIX-C16: Warms up <see cref="Pawn_AgeTracker.CurLifeStageIndex"/> on freshly deserialized
    /// <see cref="Pawn"/>s (both standalone and nested inside <see cref="IThingHolder"/> containers such as
    /// <c>CompTransporter.innerContainer</c>) while <see cref="Current.ProgramState"/> is
    /// <see cref="ProgramState.MapInitializing"/>. Because <see cref="Pawn_AgeTracker.ExposeData"/> resets
    /// <c>cachedLifeStageIndex = -1</c> during <c>PostLoadInit</c>, warming it up before returning to
    /// <see cref="ProgramState.Playing"/> prevents <see cref="LifeStageWorker_HumanlikeAdult.Notify_LifeStageStarted"/>
    /// from dereferencing a null <c>previousLifeStage</c> during live mirror sync.
    /// </summary>
    internal static void WarmUpDeserializedPawnLifeStages(object? root)
    {
        if (root == null)
            return;

        static void WarmSingle(Pawn? pawn)
        {
            if (pawn?.ageTracker == null || pawn.def?.race?.lifeStageAges is not { Count: > 0 })
                return;
            try
            {
                _ = pawn.ageTracker.CurLifeStageIndex;
            }
            catch
            {
            }
        }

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
            try { held = holder.GetDirectlyHeldThings(); } catch { }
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
            try { holder.GetChildHolders(children); } catch { }
            for (int i = 0; i < children.Count; i++)
                EnqueueHolder(children[i]);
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
            Scribe.saver.EnterNode("RimStreamDeep");
            IExposable copy = target;
            Scribe_Deep.Look(ref copy, "item");
            Scribe.saver.ExitNode();
        }, out xml, initialCapacity: 512, fragment: false, warnLabel: $"deep {target.GetType().Name}");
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

    public static void InvalidateMainButtonWorkerCache(MainButtonWorker? worker)
    {
        if (worker == null)
            return;

        if (worker is MainButtonWorker_ToggleMechTab)
        {
            MechTabLastCheckTickField?.SetValue(worker, -10000000L);
            MechTabLastCheckMapIdField?.SetValue(worker, int.MinValue);
            return;
        }

        Type workerType = worker.GetType();
        FieldInfo? tickField;
        lock (CompFieldCacheLock)
        {
            if (!CachedMainButtonTickFieldByType.TryGetValue(workerType, out tickField))
            {
                tickField = workerType.GetField("lastDisabledCheckTick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                CachedMainButtonTickFieldByType[workerType] = tickField;
            }
        }
        if (tickField != null && tickField.FieldType == typeof(long))
        {
            tickField.SetValue(worker, -10000000L);
        }
    }

    public static void InvalidateAllMainButtonCaches()
    {
        var defs = DefDatabase<MainButtonDef>.AllDefsListForReading;
        if (defs == null)
            return;

        for (int i = 0; i < defs.Count; i++)
        {
            var def = defs[i];
            if (def?.workerClass == null) continue;
            try
            {
                InvalidateMainButtonWorkerCache(def.Worker);
            }
            catch { }
        }
    }

    private static Faction? ResolveFactionByLoadId(string? rawFactionRef)
    {
        string trimmed = rawFactionRef?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
            return null;

        var factions = Current.Game?.World?.factionManager?.AllFactionsListForReading;
        if (factions != null)
        {
            for (int i = 0; i < factions.Count; i++)
            {
                var f = factions[i];
                if (f == null) continue;
                try
                {
                    if (string.Equals(f.GetUniqueLoadID(), trimmed, StringComparison.Ordinal))
                        return f;
                }
                catch { }
            }
        }

        try
        {
            var player = Faction.OfPlayerSilentFail;
            if (player != null && string.Equals(player.GetUniqueLoadID(), trimmed, StringComparison.Ordinal))
                return player;
        }
        catch { }

        return null;
    }

    private static bool TryRefreshExposableElementInPlace(IExposable? target, XmlElement? node, Map? targetMap)
    {
        if (target == null || node == null || Scribe.mode != LoadSaveMode.Inactive)
            return false;
        if (string.Equals(node.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            return false;

        ProgramState prevState = Current.ProgramState;
        try
        {
            if (prevState == ProgramState.Playing)
                Current.ProgramState = ProgramState.MapInitializing;

            Scribe.loader.curXmlParent = node;
            Scribe.loader.curParent = target;
            Scribe.loader.curPathRelToParent = null;
            Scribe.mode = LoadSaveMode.LoadingVars;

            target.ExposeData();
            Scribe.loader.crossRefs.RegisterForCrossRefResolve(target);
            Scribe.loader.initer.RegisterForPostLoadInit(target);

            SeedLiveCrossReferenceDirectory(targetMap);
            PrepareCrossReferencingExposablesBeforeFinalize(Scribe.loader.crossRefs);
            Scribe.loader.FinalizeLoading();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Sync] Failed to refresh Pawn tracker {target.GetType().Name}: {ex.Message}");
            Scribe.ForceStop();
            return false;
        }
        finally
        {
            Current.ProgramState = prevState;
        }
    }

    internal static bool RefreshCarriedThing(Pawn carrier, XmlElement carry, Map? map)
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

        var incoming = new Pawn_CarryTracker(carrier);
        if (!TryRefreshExposableElementInPlace(incoming, carry, map)) return false;
        var item = incoming.CarriedThing;
        if (entry != null && item == null) return false;
        tracker.innerContainer.Clear();
        if (item != null)
        {
            incoming.innerContainer.Remove(item);
            if (!tracker.innerContainer.TryAdd(item, false)) return false;
        }
        InvalidateLiveCrossReferenceCache();
        return true;
    }

    /// <summary>
    /// FIX-C14: Updates a live spawned Client Pawn's Faction, kindDef, Name, guest/prisoner/slave status,
    /// dynamic components, Overseer relations/mechanitor control, and MapPawns faction registries in place
    /// without disturbing continuous PawnPoseBatch position/rotation interpolation, and immediately invalidates
    /// tick-cached MainButtonWorkers (such as MainButtonWorker_ToggleMechTab / Milian_Config).
    /// </summary>
    public static bool TryRefreshPawnAllegianceInPlace(Pawn existingPawn, string xml, Map? targetMap)
    {
        if (existingPawn == null || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        using var mirrorScope = ClientScribeScopeHook?.Invoke();
        try
        {
            xml = ClientXmlSanitizerHook?.Invoke(xml) ?? xml;
            var doc = LoadXmlSafe(xml);
            if (doc.DocumentElement?["thing"] is not XmlElement thingEl)
                return false;

            Map? map = existingPawn.Spawned ? existingPawn.Map : targetMap;
            Faction? prevFaction = existingPawn.Faction;
            PawnKindDef? prevKind = existingPawn.kindDef;

            if (existingPawn.Spawned && map?.mapPawns != null)
            {
                try { map.mapPawns.DeRegisterPawn(existingPawn); } catch { }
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

            XmlElement? curMentalEl = thingEl["mindState"]?["mentalStateHandler"]?["curState"];
            if ((curMentalEl == null || string.Equals(curMentalEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase)) &&
                existingPawn.MentalStateDef != null)
            {
                try { existingPawn.mindState?.mentalStateHandler?.Reset(); } catch { }
            }

            if (existingPawn.mindState != null && thingEl["mindState"] is XmlElement mindStateEl &&
                !string.Equals(mindStateEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                bool hostWantsTrade = string.Equals(
                    mindStateEl["wantsToTradeWithColony"]?.InnerText?.Trim(),
                    "True",
                    StringComparison.OrdinalIgnoreCase);
                existingPawn.mindState.wantsToTradeWithColony = hostWantsTrade;
            }

            if (thingEl["name"] is XmlElement nameEl &&
                !string.Equals(nameEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            {
                ProgramState prevState = Current.ProgramState;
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
                }
                catch
                {
                    Scribe.ForceStop();
                }
                finally
                {
                    Current.ProgramState = prevState;
                }
            }

            // PLAY-47: Refresh guest tracker BEFORE AddAndRemoveDynamicComponents & EnsurePlayerPawnWorkSettingsInitialized
            // so a visitor/prisoner joining Faction.OfPlayer clears GuestStatus first and IsColonist evaluates true immediately.
            TryRefreshExposableElementInPlace(existingPawn.guest, thingEl["guest"], map);

            try
            {
                if (existingPawn.RaceProps != null)
                    PawnComponentsUtility.AddAndRemoveDynamicComponents(existingPawn);
            }
            catch { }

            EnsurePlayerPawnWorkSettingsInitialized(existingPawn);

            if (existingPawn.drafter != null)
            {
                bool hostDrafted = string.Equals(thingEl["drafter"]?["drafted"]?.InnerText?.Trim(), "True", StringComparison.OrdinalIgnoreCase);
                if (existingPawn.Drafted != hostDrafted)
                {
                    try { existingPawn.drafter.Drafted = hostDrafted; } catch { }
                }
            }

            TryRefreshExposableElementInPlace(existingPawn.playerSettings, thingEl["playerSettings"], map);
            TryRefreshExposableElementInPlace(existingPawn.workSettings, thingEl["workSettings"], map);
            EnsurePlayerPawnWorkSettingsInitialized(existingPawn);
            TryRefreshExposableElementInPlace(existingPawn.relations, thingEl["relations"], map);
            TryRefreshExposableElementInPlace(existingPawn.mechanitor, thingEl["mechanitor"], map);
            TryRefreshExposableElementInPlace(existingPawn.training, thingEl["training"], map);
            TryRefreshExposableElementInPlace(existingPawn.royalty, thingEl["royalty"], map);
            if (existingPawn.carryTracker != null && thingEl["carryTracker"] is { } carry)
                RefreshCarriedThing(existingPawn, carry, map);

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
                        catch { }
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

            if (existingPawn.Spawned && map != null)
            {
                try { map.mapPawns?.UpdateRegistryForPawn(existingPawn); } catch { }
                try { map.attackTargetsCache?.UpdateTarget(existingPawn); } catch { }
                try { map.autoSlaughterManager?.Notify_PawnChangedFaction(); } catch { }
                try { ReachabilityUtility.ClearCacheFor(existingPawn); } catch { }
                if (!ReferenceEquals(prevFaction, existingPawn.Faction))
                {
                    try { map.events?.Notify_ThingFactionChanged(prevFaction, existingPawn.Faction); } catch { }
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
                catch { }
            }

            if (!ReferenceEquals(prevFaction, existingPawn.Faction) || !ReferenceEquals(prevKind, existingPawn.kindDef))
            {
                try { existingPawn.Drawer?.renderer?.SetAllGraphicsDirty(); } catch { }
            }

            InvalidateAllMainButtonCaches();
            try { MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged(); } catch { }
            try
            {
                if (Find.UIRoot is UIRoot_Play)
                    Find.ColonistBar?.MarkColonistsDirty();
            }
            catch { }
            existingPawn.Drawer?.renderer?.SetAllGraphicsDirty();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Sync] Failed to refresh Pawn allegiance for {existingPawn.ThingID}: {ex.Message}");
            Scribe.ForceStop();
            return false;
        }
    }

    private static bool TryCollectWantedLoadIds(CrossRefHandler? crossRefs, HashSet<string> wantedOut)
    {
        wantedOut.Clear();
        if (crossRefs?.loadIDs == null ||
            WantedIdsReadField == null ||
            WantedIdListsReadField == null ||
            IdRecordTargetLoadIdField == null ||
            IdListRecordTargetLoadIdsField == null)
        {
            return false;
        }

        if (WantedIdsReadField.GetValue(crossRefs.loadIDs) is not System.Collections.IDictionary idsRead ||
            WantedIdListsReadField.GetValue(crossRefs.loadIDs) is not System.Collections.IDictionary idListsRead)
        {
            return false;
        }

        if (idsRead.Count == 0 && idListsRead.Count == 0)
            return true;

        foreach (object? rec in idsRead.Values)
        {
            if (rec == null) continue;
            if (IdRecordTargetLoadIdField.GetValue(rec) is string id &&
                !string.IsNullOrEmpty(id) &&
                !string.Equals(id, "null", StringComparison.Ordinal))
            {
                wantedOut.Add(id);
            }
        }

        foreach (object? rec in idListsRead.Values)
        {
            if (rec == null) continue;
            if (IdListRecordTargetLoadIdsField.GetValue(rec) is List<string> list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    string id = list[i];
                    if (!string.IsNullOrEmpty(id) && !string.Equals(id, "null", StringComparison.Ordinal))
                        wantedOut.Add(id);
                }
            }
        }

        return true;
    }

    internal static bool TryExtractThingIdNumber(string loadId, out int thingIdNumber)
    {
        thingIdNumber = -1;
        if (string.IsNullOrEmpty(loadId))
            return false;

        if (loadId.StartsWith("Thing_", StringComparison.Ordinal))
        {
            int digitStart = loadId.Length;
            while (digitStart > 6 && char.IsAsciiDigit(loadId[digitStart - 1]))
                digitStart--;
            if (digitStart < loadId.Length &&
                int.TryParse(loadId.AsSpan(digitStart), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out thingIdNumber))
            {
                return true;
            }
        }

        int sep = loadId.LastIndexOf('_');
        if (sep >= 0 && sep + 1 < loadId.Length &&
            int.TryParse(loadId.AsSpan(sep + 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out thingIdNumber))
        {
            return true;
        }
        thingIdNumber = -1;
        return false;
    }

    private static int ComputeLiveMapThingCount(Game? game, Map? targetMap)
    {
        int total = 0;
        bool hasAnyMap = false;
        var liveMaps = game?.Maps;
        if (liveMaps != null)
        {
            for (int i = 0; i < liveMaps.Count; i++)
            {
                var m = liveMaps[i];
                if (m == null) continue;
                hasAnyMap = true;
                total += m.listerThings?.AllThings?.Count ?? 0;
            }
        }
        if (targetMap != null && (liveMaps == null || !liveMaps.Contains(targetMap)))
        {
            hasAnyMap = true;
            total += targetMap.listerThings?.AllThings?.Count ?? 0;
        }
        return hasAnyMap ? total : -1;
    }

    private static bool IsLiveCrossRefCacheBoundTo(Game? game, Map? targetMap)
    {
        if (!_cachedLiveValid)
            return false;

        bool sameGame = game == null
            ? _cachedLiveGameRef == null
            : _cachedLiveGameRef != null && _cachedLiveGameRef.TryGetTarget(out Game? cg) && ReferenceEquals(cg, game);
        if (!sameGame)
            return false;

        if (targetMap == null)
            return true;

        var liveMaps = game?.Maps;
        if (liveMaps != null && liveMaps.Contains(targetMap))
            return true;

        return _cachedLiveMapRef != null && _cachedLiveMapRef.TryGetTarget(out Map? cm) && ReferenceEquals(cm, targetMap);
    }

    private static List<(string LoadId, int? ThingId)> GetOrCreateDomainKeyList(object domain)
    {
        if (!CachedLiveDomainKeys.TryGetValue(domain, out var list))
        {
            list = new List<(string LoadId, int? ThingId)>();
            CachedLiveDomainKeys[domain] = list;
        }
        return list;
    }

    private static void TryCacheLiveObject(
        ILoadReferenceable? obj,
        List<(string LoadId, int? ThingId)>? domainKeys,
        bool overwriteExisting)
    {
        if (obj == null) return;
        try
        {
            string id = obj.GetUniqueLoadID();
            int? thingId = null;
            if (!string.IsNullOrEmpty(id))
            {
                if (overwriteExisting || !CachedLiveByLoadId.ContainsKey(id))
                    CachedLiveByLoadId[id] = obj;
            }
            if (obj is Thing t && t.def?.saveCompressible != true)
            {
                thingId = t.thingIDNumber;
                if (overwriteExisting || !CachedLiveByThingId.ContainsKey(t.thingIDNumber))
                    CachedLiveByThingId[t.thingIDNumber] = obj;
            }
            if (domainKeys != null && (!string.IsNullOrEmpty(id) || thingId.HasValue))
                domainKeys.Add((id ?? string.Empty, thingId));
        }
        catch { }
    }

    private static void CacheLiveHolderTree(
        IThingHolder? root,
        HashSet<IThingHolder> visitedHolders,
        List<IThingHolder> tmpChildren,
        Queue<IThingHolder> holderQueue,
        List<(string LoadId, int? ThingId)>? domainKeys,
        bool overwriteExisting)
    {
        if (root == null || !visitedHolders.Add(root)) return;
        holderQueue.Clear();
        holderQueue.Enqueue(root);
        int steps = 0;
        const int MaxHolderSteps = 4096;
        while (holderQueue.Count > 0 && steps++ < MaxHolderSteps)
        {
            var node = holderQueue.Dequeue();
            if (node is ILoadReferenceable lr)
                TryCacheLiveObject(lr, domainKeys, overwriteExisting);

            ThingOwner? held = null;
            try { held = node.GetDirectlyHeldThings(); } catch { }
            if (held != null)
            {
                for (int i = 0; i < held.Count; i++)
                {
                    var h = held[i];
                    if (h == null) continue;
                    TryCacheLiveObject(h, domainKeys, overwriteExisting);
                    if (h is IThingHolder heldHolder && visitedHolders.Add(heldHolder))
                        holderQueue.Enqueue(heldHolder);
                    if (h is ThingWithComps heldTwc && heldTwc.AllComps != null)
                    {
                        var comps = heldTwc.AllComps;
                        for (int c = 0; c < comps.Count; c++)
                        {
                            var comp = comps[c];
                            if (comp is ILoadReferenceable compLr) TryCacheLiveObject(compLr, domainKeys, overwriteExisting);
                            if (comp is IThingHolder compHolder && visitedHolders.Add(compHolder))
                                holderQueue.Enqueue(compHolder);
                        }
                    }
                }
            }

            tmpChildren.Clear();
            try { node.GetChildHolders(tmpChildren); } catch { }
            for (int i = 0; i < tmpChildren.Count; i++)
            {
                var child = tmpChildren[i];
                if (child != null && visitedHolders.Add(child))
                    holderQueue.Enqueue(child);
            }
        }
    }

    /// <summary>
    /// PERF-03: Domain-scoped incremental refresh of the live cross-reference cache after a non-map
    /// substate (WorldPawns, WorldObjects, Zones, Areas, Factions, Ideos, Quests, Letters, Lords,
    /// TransportShips, PassingShips) is refreshed in place. Evicts only stale entries belonging to
    /// that domain and re-indexes the updated domain without rescanning all map listerThings.
    /// </summary>
    internal static bool TryRefreshLiveCrossRefDomainInPlace(IExposable? target)
    {
        if (target == null || !_cachedLiveValid || Current.Game == null || !IsLiveCrossRefCacheBoundTo(Current.Game, null))
            return false;

        if (!ShouldInvalidateLiveCrossRefCacheAfterRefresh(target))
            return false;

        if (CachedLiveDomainKeys.TryGetValue(target, out var prevKeys))
        {
            for (int i = 0; i < prevKeys.Count; i++)
            {
                var (loadId, thingId) = prevKeys[i];
                if (!string.IsNullOrEmpty(loadId) &&
                    CachedLiveByLoadId.TryGetValue(loadId, out var existingByLoad) &&
                    !(existingByLoad is Thing existingThing && existingThing.Spawned))
                {
                    CachedLiveByLoadId.Remove(loadId);
                }
                if (thingId.HasValue &&
                    CachedLiveByThingId.TryGetValue(thingId.Value, out var existingByThing) &&
                    !(existingByThing is Thing existingT && existingT.Spawned))
                {
                    CachedLiveByThingId.Remove(thingId.Value);
                }
            }
            prevKeys.Clear();
        }
        else
        {
            prevKeys = GetOrCreateDomainKeyList(target);
        }

        var visitedHolders = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
        var tmpChildren = new List<IThingHolder>();
        var holderQueue = new Queue<IThingHolder>();

        switch (target)
        {
            case WorldPawns wp when wp.AllPawnsAliveOrDead != null:
                foreach (var p in wp.AllPawnsAliveOrDead)
                {
                    TryCacheLiveObject(p, prevKeys, overwriteExisting: true);
                    if (p is IThingHolder h)
                        CacheLiveHolderTree(h, visitedHolders, tmpChildren, holderQueue, prevKeys, overwriteExisting: true);
                }
                break;

            case WorldObjectsHolder woh when woh.AllWorldObjects != null:
                foreach (var wo in woh.AllWorldObjects)
                {
                    TryCacheLiveObject(wo, prevKeys, overwriteExisting: true);
                    if (wo is IThingHolder h)
                        CacheLiveHolderTree(h, visitedHolders, tmpChildren, holderQueue, prevKeys, overwriteExisting: true);
                }
                break;

            case ZoneManager zm when zm.AllZones != null:
                foreach (var z in zm.AllZones)
                    TryCacheLiveObject(z, prevKeys, overwriteExisting: true);
                break;

            case AreaManager am when am.AllAreas != null:
                foreach (var a in am.AllAreas)
                    TryCacheLiveObject(a, prevKeys, overwriteExisting: true);
                break;

            case FactionManager fm when fm.AllFactionsListForReading != null:
                foreach (var f in fm.AllFactionsListForReading)
                    TryCacheLiveObject(f, prevKeys, overwriteExisting: true);
                break;

            case IdeoManager im when im.IdeosListForReading != null:
                foreach (var ideo in im.IdeosListForReading)
                    CacheIdeoAndNestedReferenceables(ideo, prevKeys, overwriteExisting: true);
                break;

            case QuestManager qm when qm.QuestsListForReading != null:
                foreach (var q in qm.QuestsListForReading)
                    TryCacheLiveObject(q, prevKeys, overwriteExisting: true);
                break;

            case LetterStack ls when ls.LettersListForReading != null:
                foreach (var l in ls.LettersListForReading)
                    TryCacheLiveObject(l, prevKeys, overwriteExisting: true);
                break;

            case Verse.AI.Group.LordManager lm when lm.lords != null:
                foreach (var lord in lm.lords)
                    TryCacheLiveObject(lord, prevKeys, overwriteExisting: true);
                break;

            case TransportShipManager tsm when tsm.AllTransportShips != null:
                foreach (var s in tsm.AllTransportShips)
                {
                    TryCacheLiveObject(s, prevKeys, overwriteExisting: true);
                    TryCacheLiveObject(s?.shipThing, prevKeys, overwriteExisting: true);
                }
                break;

            case PassingShipManager psm when psm.passingShips != null:
                foreach (var s in psm.passingShips)
                    TryCacheLiveObject(s, prevKeys, overwriteExisting: true);
                break;

            default:
                return false;
        }

        LiveCrossRefDomainRefreshCount++;
        return true;
    }

    /// <summary>
    /// PLAY-49: Indexes an <see cref="Ideo"/> together with all nested <see cref="Precept"/> and
    /// <see cref="RitualObligation"/> referenceables so client-side <see cref="LordJob_Ritual"/> (e.g.
    /// funerals/speeches/festivals) resolves <c>ritual</c> and <c>obligation</c> Scribe_References cleanly
    /// without <see cref="NullReferenceException"/> in <c>LordJob_Ritual.GetCancelGizmo()</c>.
    /// </summary>
    internal static void CacheIdeoAndNestedReferenceables(
        Ideo? ideo,
        List<(string LoadId, int? ThingId)>? domainKeys,
        bool overwriteExisting)
    {
        if (ideo == null) return;
        TryCacheLiveObject(ideo, domainKeys, overwriteExisting);
        var precepts = ideo.PreceptsListForReading;
        if (precepts == null) return;
        for (int i = 0; i < precepts.Count; i++)
        {
            var precept = precepts[i];
            if (precept == null) continue;
            TryCacheLiveObject(precept, domainKeys, overwriteExisting);
            if (precept is Precept_Ritual ritual)
            {
                var active = ritual.activeObligations;
                if (active != null)
                {
                    for (int a = 0; a < active.Count; a++)
                    {
                        if (active[a] is ILoadReferenceable activeRef)
                            TryCacheLiveObject(activeRef, domainKeys, overwriteExisting);
                    }
                }

                var completed = ritual.completedObligations;
                if (completed != null)
                {
                    for (int c = 0; c < completed.Count; c++)
                    {
                        if (completed[c] is ILoadReferenceable completedRef)
                            TryCacheLiveObject(completedRef, domainKeys, overwriteExisting);
                    }
                }
            }
        }
    }

    private static void RebuildLiveCrossReferenceCache(Map? targetMap, long nowMs)
    {
        LiveCrossRefFullRebuildCount++;
        CachedLiveByLoadId.Clear();
        CachedLiveByThingId.Clear();
        CachedLiveDomainKeys.Clear();
        _cachedLiveGameRef = Current.Game != null ? new System.WeakReference<Game>(Current.Game) : null;
        var liveMapsForBind = Current.Game?.Maps;
        bool isDetachedTargetMap = targetMap != null && (liveMapsForBind == null || !liveMapsForBind.Contains(targetMap));
        _cachedLiveMapRef = isDetachedTargetMap ? new System.WeakReference<Map>(targetMap!) : null;
        _cachedLiveBuiltAtMs = nowMs;
        _cachedLiveMapThingCount = ComputeLiveMapThingCount(Current.Game, targetMap);
        _cachedLiveValid = true;

        static void TryCache(ILoadReferenceable? obj) =>
            TryCacheLiveObject(obj, domainKeys: null, overwriteExisting: false);

        var visitedHolders = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
        var tmpChildren = new List<IThingHolder>();
        var holderQueue = new Queue<IThingHolder>();

        void CacheHolderTree(IThingHolder? root) =>
            CacheLiveHolderTree(root, visitedHolders, tmpChildren, holderQueue, domainKeys: null, overwriteExisting: false);

        Pawn[] recentPawns;
        lock (RecentlyDespawnedLock)
        {
            recentPawns = RecentlyDespawnedPawns.Count > 0
                ? RecentlyDespawnedPawns.Values.ToArray()
                : Array.Empty<Pawn>();
        }
        for (int i = 0; i < recentPawns.Length; i++)
        {
            var rp = recentPawns[i];
            if (rp == null || rp.Discarded) continue;
            TryCache(rp);
            CacheHolderTree(rp);
        }

        if (Current.Game != null)
        {
            var factions = Current.Game.World?.factionManager?.AllFactionsListForReading;
            if (factions != null)
            {
                var keys = GetOrCreateDomainKeyList(Current.Game.World!.factionManager!);
                foreach (var f in factions) TryCacheLiveObject(f, keys, overwriteExisting: false);
            }

            var ideos = Current.Game.World?.ideoManager?.IdeosListForReading;
            if (ideos != null)
            {
                var keys = GetOrCreateDomainKeyList(Current.Game.World!.ideoManager!);
                foreach (var ideo in ideos) CacheIdeoAndNestedReferenceables(ideo, keys, overwriteExisting: false);
            }

            var maps = Current.Game.Maps;
            if (maps != null)
                foreach (var m in maps) TryCache(m);

            var worldPawns = Current.Game.World?.worldPawns?.AllPawnsAliveOrDead;
            if (worldPawns != null)
            {
                var keys = GetOrCreateDomainKeyList(Current.Game.World!.worldPawns!);
                foreach (var wp in worldPawns)
                {
                    TryCacheLiveObject(wp, keys, overwriteExisting: false);
                    if (wp is IThingHolder wpHolder)
                        CacheLiveHolderTree(wpHolder, visitedHolders, tmpChildren, holderQueue, keys, overwriteExisting: false);
                }
            }

            var worldObjects = Current.Game.World?.worldObjects?.AllWorldObjects;
            if (worldObjects != null)
            {
                var keys = GetOrCreateDomainKeyList(Current.Game.World!.worldObjects!);
                foreach (var wo in worldObjects)
                {
                    TryCacheLiveObject(wo, keys, overwriteExisting: false);
                    if (wo is IThingHolder woHolder)
                        CacheLiveHolderTree(woHolder, visitedHolders, tmpChildren, holderQueue, keys, overwriteExisting: false);
                }
            }

            var drugPolicies = Current.Game.drugPolicyDatabase?.AllPolicies;
            if (drugPolicies != null)
                foreach (var p in drugPolicies) TryCache(p);

            var outfits = Current.Game.outfitDatabase?.AllOutfits;
            if (outfits != null)
                foreach (var o in outfits) TryCache(o);

            var foodRestrictions = Current.Game.foodRestrictionDatabase?.AllFoodRestrictions;
            if (foodRestrictions != null)
                foreach (var f in foodRestrictions) TryCache(f);

            var readingPolicies = Current.Game.readingPolicyDatabase?.AllReadingPolicies;
            if (readingPolicies != null)
                foreach (var r in readingPolicies) TryCache(r);

            var quests = Current.Game.questManager?.QuestsListForReading;
            if (quests != null)
            {
                var keys = GetOrCreateDomainKeyList(Current.Game.questManager!);
                foreach (var q in quests) TryCacheLiveObject(q, keys, overwriteExisting: false);
            }

            var ships = Current.Game.transportShipManager?.AllTransportShips;
            if (ships != null)
            {
                var keys = GetOrCreateDomainKeyList(Current.Game.transportShipManager!);
                foreach (var s in ships)
                {
                    TryCacheLiveObject(s, keys, overwriteExisting: false);
                    TryCacheLiveObject(s?.shipThing, keys, overwriteExisting: false);
                }
            }

            if (Current.Game.relationshipRecords?.Records != null)
                foreach (var record in Current.Game.relationshipRecords.Records.Values) TryCache(record);
            if (Current.Game.playLog?.AllEntries != null)
                foreach (var entry in Current.Game.playLog.AllEntries) TryCache(entry);
            if (Current.Game.battleLog?.Battles != null)
                foreach (var battle in Current.Game.battleLog.Battles)
                {
                    TryCache(battle);
                    if (battle?.Entries != null)
                        foreach (var entry in battle.Entries) TryCache(entry);
                }

            var letters = Current.Game.letterStack?.LettersListForReading;
            if (letters != null)
            {
                var keys = GetOrCreateDomainKeyList(Current.Game.letterStack!);
                foreach (var l in letters) TryCacheLiveObject(l, keys, overwriteExisting: false);
            }

            var gameComps = Current.Game.components;
            if (gameComps != null)
                foreach (var gc in gameComps) if (gc is ILoadReferenceable lr) TryCache(lr);

            var worldComps = Current.Game.World?.components;
            if (worldComps != null)
                foreach (var wc in worldComps) if (wc is ILoadReferenceable lr) TryCache(lr);
        }

        void CacheSingleMap(Map map)
        {
            var mapComps = map.components;
            if (mapComps != null)
                foreach (var mc in mapComps) if (mc is ILoadReferenceable lr) TryCache(lr);

            var areas = map.areaManager?.AllAreas;
            if (areas != null)
            {
                var keys = GetOrCreateDomainKeyList(map.areaManager!);
                foreach (var a in areas) TryCacheLiveObject(a, keys, overwriteExisting: false);
            }

            var zones = map.zoneManager?.AllZones;
            if (zones != null)
            {
                var keys = GetOrCreateDomainKeyList(map.zoneManager!);
                foreach (var z in zones) TryCacheLiveObject(z, keys, overwriteExisting: false);
            }

            var lords = map.lordManager?.lords;
            if (lords != null)
            {
                var keys = GetOrCreateDomainKeyList(map.lordManager!);
                foreach (var lord in lords) TryCacheLiveObject(lord, keys, overwriteExisting: false);
            }

            var allThings = map.listerThings?.AllThings;
            if (allThings != null)
            {
                for (int i = 0; i < allThings.Count; i++)
                {
                    var t = allThings[i];
                    TryCache(t);
                    if (t is IBillGiver billGiver && (t is not Pawn pBill || pBill.health != null) && billGiver.BillStack?.Bills != null)
                    {
                        var bills = billGiver.BillStack.Bills;
                        for (int b = 0; b < bills.Count; b++)
                            TryCache(bills[b]);
                    }
                    if (t is IThingHolder tHolder)
                        CacheHolderTree(tHolder);
                    if (t is ThingWithComps twc && twc.AllComps != null)
                    {
                        var comps = twc.AllComps;
                        for (int c = 0; c < comps.Count; c++)
                        {
                            var comp = comps[c];
                            if (comp is ILoadReferenceable compLr) TryCache(compLr);
                            if (comp is IThingHolder compHolder) CacheHolderTree(compHolder);
                        }
                    }
                }
            }

            var passingShips = map.passingShipManager?.passingShips;
            if (passingShips != null)
            {
                var keys = GetOrCreateDomainKeyList(map.passingShipManager!);
                foreach (var ship in passingShips) TryCacheLiveObject(ship, keys, overwriteExisting: false);
            }
        }

        // PLAY-26: Index ALL live maps in Current.Game.Maps (not just targetMap) so global refreshes
        // with targetMap == null (GameComponent, WorldComponent, WorldPawns, WorldObjects, QuestManager)
        // and cross-map references resolve spawned Things/Pawns without null dictionary keys.
        var indexedMaps = new HashSet<Map>(ReferenceEqualityComparer.Instance);
        var activeGameMaps = Current.Game?.Maps;
        if (activeGameMaps != null)
        {
            for (int mIdx = 0; mIdx < activeGameMaps.Count; mIdx++)
            {
                var m = activeGameMaps[mIdx];
                if (m != null && indexedMaps.Add(m))
                    CacheSingleMap(m);
            }
        }
        if (targetMap != null && indexedMaps.Add(targetMap))
        {
            CacheSingleMap(targetMap);
        }
    }

    internal static void SeedLiveCrossReferenceDirectory(Map? targetMap)
    {
        var crossRefs = Scribe.loader.crossRefs;
        if (crossRefs == null)
            return;

        // PLAY-03 Fast Path #1: O(1) skip when the active LoadingVars pass recorded zero Scribe_References.
        bool hasWantedInfo = Scribe.mode == LoadSaveMode.LoadingVars &&
                             TryCollectWantedLoadIds(crossRefs, ReusableWantedLoadIds);
        if (hasWantedInfo && ReusableWantedLoadIds.Count == 0)
        {
            LiveCrossRefZeroSkipCount++;
            return;
        }

        if (CrossRefDirField?.GetValue(crossRefs) is not LoadedObjectDirectory dir)
            return;
        if (DirByLoadIdField?.GetValue(dir) is not Dictionary<string, ILoadReferenceable> byLoadId ||
            DirByThingIdField?.GetValue(dir) is not Dictionary<int, ILoadReferenceable> byThingId)
            return;

        // Avoid colliding with objects that ResolveAllCrossReferences() is about to register itself.
        var reservedLoadIds = new HashSet<string>(StringComparer.Ordinal);
        var reservedThingIds = new HashSet<int>();
        foreach (var exp in crossRefs.crossReferencingExposables)
        {
            if (exp is ILoadReferenceable lr)
            {
                try
                {
                    string id = lr.GetUniqueLoadID();
                    if (!string.IsNullOrEmpty(id)) reservedLoadIds.Add(id);
                }
                catch { }
                if (lr is Thing t) reservedThingIds.Add(t.thingIDNumber);
            }
        }

        void TrySeed(ILoadReferenceable? obj)
        {
            if (obj == null) return;
            try
            {
                string id = obj.GetUniqueLoadID();
                if (!string.IsNullOrEmpty(id) && !reservedLoadIds.Contains(id) && !byLoadId.ContainsKey(id))
                    byLoadId[id] = obj;
                if (obj is Thing t && t.def?.saveCompressible != true &&
                    !reservedThingIds.Contains(t.thingIDNumber) && !byThingId.ContainsKey(t.thingIDNumber))
                    byThingId[t.thingIDNumber] = obj;
            }
            catch { }
        }

        long nowMs = Environment.TickCount64;
        bool rebuiltThisCall = false;
        if (!IsLiveCrossRefCacheBoundTo(Current.Game, targetMap))
        {
            RebuildLiveCrossReferenceCache(targetMap, nowMs);
            rebuiltThisCall = true;
        }

        if (hasWantedInfo)
        {
            // PLAY-03 Fast Path #2: Targeted O(K) seeding of ONLY the wanted loadIDs from the cached snapshot.
            bool SeedWantedFromCache()
            {
                bool anyMissing = false;
                foreach (string wantedId in ReusableWantedLoadIds)
                {
                    if (reservedLoadIds.Contains(wantedId) || byLoadId.ContainsKey(wantedId))
                        continue;

                    if (CachedLiveByLoadId.TryGetValue(wantedId, out ILoadReferenceable? obj))
                    {
                        TrySeed(obj);
                        continue;
                    }

                    if (TryExtractThingIdNumber(wantedId, out int tid) &&
                        !reservedThingIds.Contains(tid) &&
                        CachedLiveByThingId.TryGetValue(tid, out ILoadReferenceable? byTidObj))
                    {
                        TrySeed(byTidObj);
                        continue;
                    }

                    anyMissing = true;
                }
                return anyMissing;
            }

            bool anyMissing = SeedWantedFromCache();
            int currentMapThingCount = ComputeLiveMapThingCount(Current.Game, targetMap);
            if (anyMissing && !rebuiltThisCall &&
                (nowMs - _cachedLiveBuiltAtMs >= LiveCrossRefCacheTtlMs || currentMapThingCount != _cachedLiveMapThingCount))
            {
                RebuildLiveCrossReferenceCache(targetMap, nowMs);
                rebuiltThisCall = true;
                SeedWantedFromCache();
            }

            if (!rebuiltThisCall)
                LiveCrossRefCacheHitCount++;
            return;
        }

        // Graceful fallback when LoadIDsWantedBank reflection is unavailable: refresh cache at most once per TTL
        // and copy cached entries into the active LoadedObjectDirectory.
        if (!rebuiltThisCall && (nowMs - _cachedLiveBuiltAtMs >= LiveCrossRefCacheTtlMs))
        {
            RebuildLiveCrossReferenceCache(targetMap, nowMs);
            rebuiltThisCall = true;
        }
        if (!rebuiltThisCall)
            LiveCrossRefCacheHitCount++;

        foreach (var kv in CachedLiveByLoadId)
        {
            if (!reservedLoadIds.Contains(kv.Key) && !byLoadId.ContainsKey(kv.Key))
                byLoadId[kv.Key] = kv.Value;
        }
        foreach (var kv in CachedLiveByThingId)
        {
            if (!reservedThingIds.Contains(kv.Key) && !byThingId.ContainsKey(kv.Key))
                byThingId[kv.Key] = kv.Value;
        }
    }
}
