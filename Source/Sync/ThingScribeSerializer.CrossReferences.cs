using System.Reflection;
using System.Text;
using System.Xml;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimCoop.Sync;

/// <summary>
/// ThingScribeSerializer live ILoadReferenceable directory cache, incremental domain refresh, and unresolved cross-reference sanitization before ResolveAllCrossReferences.
/// </summary>
public static partial class ThingScribeSerializer
{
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
    private static readonly FieldInfo? IdRecordTargetTypeField =
        typeof(LoadIDsWantedBank).GetNestedType("IdRecord", BindingFlags.NonPublic)
            ?.GetField("targetType", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? IdListRecordTargetLoadIdsField =
        typeof(LoadIDsWantedBank).GetNestedType("IdListRecord", BindingFlags.NonPublic)
            ?.GetField("targetLoadIDs", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    internal static string LastUnresolvedRefDiagnostic { get; private set; } = string.Empty;

    internal static bool? TransientScribeBusyOverrideForTest { get; set; }
    internal static Func<string, Map?, bool>? LiveLoadIdResolverOverride { get; set; }

    public static bool IsScribeOrLongEventBusy =>
        TransientScribeBusyOverrideForTest ?? (Scribe.mode != LoadSaveMode.Inactive || LongEventHandler.AnyEventNowOrWaiting);

    public static bool IsLiveCoreLoadIdResolvable(string? loadId, Map? targetMap = null)
    {
        if (string.IsNullOrEmpty(loadId) || string.Equals(loadId, "null", StringComparison.Ordinal))
            return true;

        if (LiveLoadIdResolverOverride != null)
            return LiveLoadIdResolverOverride(loadId, targetMap);

        if (Current.Game == null)
            return true;

        long nowMs = Environment.TickCount64;
        bool gameMatches = _cachedLiveValid &&
                           _cachedLiveGameRef != null &&
                           _cachedLiveGameRef.TryGetTarget(out var cachedGame) &&
                           ReferenceEquals(cachedGame, Current.Game);

        bool TryLookupInCache(string id)
        {
            if (CachedLiveByLoadId.ContainsKey(id))
                return true;
            if (id.StartsWith("Thing_", StringComparison.Ordinal) &&
                TryExtractThingIdNumber(id, out int tid) &&
                CachedLiveByThingId.TryGetValue(tid, out var obj) &&
                obj is Thing liveThing &&
                TryExtractThingDefName(id, out string wantedDef) &&
                string.Equals(liveThing.def?.defName, wantedDef, StringComparison.Ordinal))
            {
                return true;
            }
            return false;
        }

        if (gameMatches && TryLookupInCache(loadId))
            return true;

        RebuildLiveCrossReferenceCache(targetMap, nowMs);
        return TryLookupInCache(loadId);
    }

    internal const long LiveCrossRefCacheTtlMs = 250;
    internal const long NegativeCrossRefCacheTtlMs = 120000;
    private const int MaxNegativeCrossRefCacheEntries = 4096;
    private const int MaxPooledDomainKeyLists = 256;
    private static readonly Dictionary<string, ILoadReferenceable> CachedLiveByLoadId = new(StringComparer.Ordinal);
    private static readonly Dictionary<int, ILoadReferenceable> CachedLiveByThingId = new();
    private static readonly Dictionary<object, List<(string LoadId, int? ThingId)>> CachedLiveDomainKeys = new(ReferenceEqualityComparer.Instance);
    private static readonly Stack<List<(string LoadId, int? ThingId)>> DomainKeyListPool = new();
    private static readonly Dictionary<string, long> CachedUnresolvableLoadIds = new(StringComparer.Ordinal);
    private static readonly FieldInfo? WorldPawnsAliveSetField =
        typeof(WorldPawns).GetField("pawnsAlive", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? WorldPawnsMothballedSetField =
        typeof(WorldPawns).GetField("pawnsMothballed", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? WorldPawnsDeadSetField =
        typeof(WorldPawns).GetField("pawnsDead", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly HashSet<string> ReusableWantedLoadIds = new(StringComparer.Ordinal);
    private static System.WeakReference<Game>? _cachedLiveGameRef;
    private static System.WeakReference<Map>? _cachedLiveMapRef;
    private static long _cachedLiveBuiltAtMs;
    private static int _cachedLiveMapThingCount = -1;
    private static bool _cachedLiveValid;

    internal enum CrossRefBatchMode
    {
        None = 0,
        NormalLoad = 1,
        MirrorIncremental = 2,
        StandaloneTolerant = 3
    }

    internal readonly record struct CrossRefSanitizationStats(
        CrossRefBatchMode LastMode,
        long PassCount,
        long SingleRefVisitCount,
        long ListRefVisitCount,
        long ListItemVisitCount,
        long SanitizedCount,
        long SkippedDuplicatePassCount,
        long AbortedBatchCount,
        long LastAllocationDeltaBytes);

    private readonly record struct CrossRefSanitizationStamp(
        long BatchGeneration,
        bool MirrorPoliciesIncluded,
        int PendingCount,
        int IdsReadCount,
        int IdListsReadCount);

    internal struct CrossRefBatchScope : IDisposable
    {
        private readonly bool _active;
        private readonly long _prevGeneration;
        private readonly CrossRefBatchMode _prevMode;
        private bool _succeeded;

        internal CrossRefBatchScope(CrossRefBatchMode mode)
        {
            _active = true;
            _prevGeneration = _activeBatchGeneration;
            _prevMode = _activeBatchMode;
            _succeeded = false;
            _activeBatchDepth++;
            _activeBatchGeneration = Interlocked.Increment(ref _batchGenerationSeq);
            _activeBatchMode = mode;
            ClearCrossRefSanitizationStamp();
        }

        public void MarkSucceeded() => _succeeded = true;

        public void Dispose()
        {
            if (!_active)
                return;

            if (!_succeeded)
                CrossRefSanitizationAbortedBatchCount++;

            ClearCrossRefSanitizationStamp();
            _activeBatchDepth = Math.Max(0, _activeBatchDepth - 1);
            _activeBatchGeneration = _prevGeneration;
            _activeBatchMode = _prevMode;
        }
    }

    private sealed class CrossRefBatchIndex
    {
        public readonly CrossRefHandler CrossRefs;
        public readonly System.Collections.IDictionary? IdsRead;
        public readonly System.Collections.IDictionary? IdListsRead;
        public readonly Dictionary<string, ILoadReferenceable>? ByLoadId;
        public readonly Dictionary<int, ILoadReferenceable>? ByThingId;
        public readonly List<IExposable>? Pending;

        private bool _pendingIndexed;
        private Dictionary<string, ILoadReferenceable>? _pendingByLoadId;
        private Dictionary<int, ILoadReferenceable>? _pendingByThingId;
        private HashSet<string>? _batchLogEntryIds;

        public CrossRefBatchIndex(CrossRefHandler crossRefs)
        {
            CrossRefs = crossRefs;
            IdsRead = crossRefs.loadIDs != null ? WantedIdsReadField?.GetValue(crossRefs.loadIDs) as System.Collections.IDictionary : null;
            IdListsRead = crossRefs.loadIDs != null ? WantedIdListsReadField?.GetValue(crossRefs.loadIDs) as System.Collections.IDictionary : null;
            if (CrossRefDirField?.GetValue(crossRefs) is LoadedObjectDirectory dir)
            {
                ByLoadId = DirByLoadIdField?.GetValue(dir) as Dictionary<string, ILoadReferenceable>;
                ByThingId = DirByThingIdField?.GetValue(dir) as Dictionary<int, ILoadReferenceable>;
            }
            Pending = crossRefs.crossReferencingExposables;
        }

        public void InvalidatePendingIndex()
        {
            _pendingIndexed = false;
            _pendingByLoadId = null;
            _pendingByThingId = null;
            _batchLogEntryIds = null;
        }

        private void EnsurePendingIndexed()
        {
            if (_pendingIndexed)
                return;
            _pendingIndexed = true;
            if (Pending == null || Pending.Count == 0)
                return;

            _pendingByLoadId = new Dictionary<string, ILoadReferenceable>(Pending.Count, StringComparer.Ordinal);
            _pendingByThingId = new Dictionary<int, ILoadReferenceable>(Pending.Count);
            for (int i = 0; i < Pending.Count; i++)
            {
                var item = Pending[i];
                if (item is ILoadReferenceable lr)
                {
                    try
                    {
                        string uid = lr.GetUniqueLoadID();
                        if (!string.IsNullOrEmpty(uid))
                        {
                            if (!_pendingByLoadId.ContainsKey(uid))
                                _pendingByLoadId[uid] = lr;
                            if (item is LogEntry)
                            {
                                _batchLogEntryIds ??= new HashSet<string>(StringComparer.Ordinal);
                                _batchLogEntryIds.Add(uid);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch5", ex);
                    }

                    if (lr is Thing pendingThing && pendingThing.thingIDNumber >= 0 && !_pendingByThingId.ContainsKey(pendingThing.thingIDNumber))
                        _pendingByThingId[pendingThing.thingIDNumber] = pendingThing;
                }
            }
        }

        public bool IsLogEntryKnown(string id)
        {
            if (ByLoadId != null && ByLoadId.ContainsKey(id))
                return true;
            EnsurePendingIndexed();
            return _batchLogEntryIds != null && _batchLogEntryIds.Contains(id);
        }

        public bool IsLoadIdKnown(string id)
        {
            if (ByLoadId != null && ByLoadId.ContainsKey(id))
                return true;
            EnsurePendingIndexed();
            return _pendingByLoadId != null && _pendingByLoadId.ContainsKey(id);
        }

        public bool IsKnownOrResolvable(string id, Type? targetType)
        {
            if (id == "null")
                return true;

            if (ByLoadId != null && ByLoadId.TryGetValue(id, out var exactObj) && exactObj != null)
                return targetType == null || targetType.IsInstanceOfType(exactObj);

            EnsurePendingIndexed();
            if (_pendingByLoadId != null && _pendingByLoadId.TryGetValue(id, out var pendingExact))
                return targetType == null || targetType.IsInstanceOfType(pendingExact);

            if (id.StartsWith("Thing_", StringComparison.Ordinal) &&
                TryExtractThingIdNumber(id, out int tid))
            {
                ILoadReferenceable? fallbackObj = null;
                if (ByThingId != null && ByThingId.TryGetValue(tid, out var liveByTid) && liveByTid != null)
                    fallbackObj = liveByTid;
                else if (_pendingByThingId != null && _pendingByThingId.TryGetValue(tid, out var pendingByTid))
                    fallbackObj = pendingByTid;

                if (fallbackObj != null)
                {
                    if (targetType != null)
                        return typeof(Thing).IsAssignableFrom(targetType) && targetType.IsInstanceOfType(fallbackObj);

                    return fallbackObj is Thing fallbackThing &&
                           TryExtractThingDefName(id, out string wantedDef) &&
                           string.Equals(fallbackThing.def?.defName, wantedDef, StringComparison.Ordinal);
                }
            }

            return false;
        }
    }

    private static long _batchGenerationSeq;

    [ThreadStatic] private static int _activeBatchDepth;
    [ThreadStatic] private static long _activeBatchGeneration;
    [ThreadStatic] private static CrossRefBatchMode _activeBatchMode;
    [ThreadStatic] private static CrossRefHandler? _stampedCrossRefs;
    [ThreadStatic] private static CrossRefSanitizationStamp _lastSanitizationStamp;

    internal static long LiveCrossRefZeroSkipCount { get; private set; }
    internal static long LiveCrossRefCacheHitCount { get; private set; }
    internal static long LiveCrossRefFullRebuildCount { get; private set; }
    internal static long LiveCrossRefDomainRefreshCount { get; private set; }

    internal static CrossRefBatchMode LastCrossRefSanitizationMode { get; private set; }
    internal static long CrossRefSanitizationPassCount { get; private set; }
    internal static long CrossRefSingleRefVisitCount { get; private set; }
    internal static long CrossRefListRefVisitCount { get; private set; }
    internal static long CrossRefListItemVisitCount { get; private set; }
    internal static long CrossRefSanitizationSkippedDuplicateCount { get; private set; }
    internal static long CrossRefSanitizationAbortedBatchCount { get; private set; }
    internal static long LastCrossRefSanitizationAllocBytes { get; private set; }

    internal static CrossRefBatchScope BeginCrossRefBatchScope(CrossRefBatchMode mode) =>
        new(mode);

    internal static bool IsCrossRefStampedFor(CrossRefHandler? crossRefs) =>
        crossRefs != null && ReferenceEquals(_stampedCrossRefs, crossRefs);

    internal static void ClearCrossRefSanitizationStamp()
    {
        _stampedCrossRefs = null;
        _lastSanitizationStamp = default;
    }

    internal static void ResetCrossRefSanitizationDiagnostics()
    {
        LastCrossRefSanitizationMode = CrossRefBatchMode.None;
        CrossRefSanitizationPassCount = 0;
        CrossRefSingleRefVisitCount = 0;
        CrossRefListRefVisitCount = 0;
        CrossRefListItemVisitCount = 0;
        CrossRefSanitizationSkippedDuplicateCount = 0;
        CrossRefSanitizationAbortedBatchCount = 0;
        LastCrossRefSanitizationAllocBytes = 0;
    }

    internal static CrossRefSanitizationStats GetCrossRefSanitizationStats() =>
        new(
            LastCrossRefSanitizationMode,
            CrossRefSanitizationPassCount,
            CrossRefSingleRefVisitCount,
            CrossRefListRefVisitCount,
            CrossRefListItemVisitCount,
            UnresolvedCrossRefsSanitizedCount,
            CrossRefSanitizationSkippedDuplicateCount,
            CrossRefSanitizationAbortedBatchCount,
            LastCrossRefSanitizationAllocBytes);

    internal static bool IsCrossRefSanitizationCurrent(CrossRefHandler? crossRefs, bool requireMirrorPolicies)
    {
        if (crossRefs == null || !ReferenceEquals(_stampedCrossRefs, crossRefs))
            return false;
        if (requireMirrorPolicies && !_lastSanitizationStamp.MirrorPoliciesIncluded)
            return false;

        int pendingCount = crossRefs.crossReferencingExposables?.Count ?? 0;
        int idsCount = (crossRefs.loadIDs != null && WantedIdsReadField?.GetValue(crossRefs.loadIDs) is System.Collections.IDictionary ids)
            ? ids.Count
            : 0;
        int idListsCount = (crossRefs.loadIDs != null && WantedIdListsReadField?.GetValue(crossRefs.loadIDs) is System.Collections.IDictionary lists)
            ? lists.Count
            : 0;

        return _lastSanitizationStamp.PendingCount == pendingCount &&
               _lastSanitizationStamp.IdsReadCount == idsCount &&
               _lastSanitizationStamp.IdListsReadCount == idListsCount;
    }

    private static void StampCrossRefSanitization(CrossRefHandler crossRefs, bool includeMirrorPolicies)
    {
        int pendingCount = crossRefs.crossReferencingExposables?.Count ?? 0;
        int idsCount = (crossRefs.loadIDs != null && WantedIdsReadField?.GetValue(crossRefs.loadIDs) is System.Collections.IDictionary ids)
            ? ids.Count
            : 0;
        int idListsCount = (crossRefs.loadIDs != null && WantedIdListsReadField?.GetValue(crossRefs.loadIDs) is System.Collections.IDictionary lists)
            ? lists.Count
            : 0;

        long generation = _activeBatchDepth > 0
            ? _activeBatchGeneration
            : Interlocked.Increment(ref _batchGenerationSeq);
        _stampedCrossRefs = crossRefs;
        _lastSanitizationStamp = new CrossRefSanitizationStamp(
            generation,
            includeMirrorPolicies,
            pendingCount,
            idsCount,
            idListsCount);
    }

    /// <summary>
    /// T6-01: Single-pass cross-reference sanitization shared across TryLoadXml and
    /// TolerantMirrorScribePatches.ResolveAllCrossReferences prefix. Traverses idsRead and
    /// idListsRead at most once per batch, shares a single CrossRefBatchIndex, commits
    /// mutations uniformly (preserving LogEntry, DirectPawnRelation, Thought_MemorySocial,
    /// Thought_Memory, Job/Lord, RelationshipRecord, and generic mirror-scope policies),
    /// and stamps the active CrossRefHandler so ResolveAllCrossReferences skips duplicate passes.
    /// </summary>
    internal static int SanitizeCrossRefsBatchBeforeFinalize(
        CrossRefHandler? crossRefs,
        bool includeMirrorPolicies,
        CrossRefBatchMode mode)
    {
        if (crossRefs == null)
            return 0;

        if (IsCrossRefSanitizationCurrent(crossRefs, requireMirrorPolicies: includeMirrorPolicies))
        {
            CrossRefSanitizationSkippedDuplicateCount++;
            return 0;
        }

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        LastCrossRefSanitizationMode = mode;
        CrossRefSanitizationPassCount++;

        var index = new CrossRefBatchIndex(crossRefs);
        var idsRead = index.IdsRead;
        var idListsRead = index.IdListsRead;
        bool hasIds = idsRead != null && idsRead.Count > 0 && IdRecordTargetLoadIdField != null;
        bool hasIdLists = includeMirrorPolicies && idListsRead != null && idListsRead.Count > 0 && IdListRecordTargetLoadIdsField != null;

        int sanitizedTotal = 0;
        int genericSanitizedCount = 0;
        if (hasIds || hasIdLists)
        {
            HashSet<object>? unresolvedPruneParents = null;
            List<(object Key, object Boxed, string TargetId, object? Parent, bool CountAsGeneric)>? nullifyIdUpdates = null;

            if (hasIds)
            {
                CrossRefSingleRefVisitCount += idsRead!.Count;
                foreach (System.Collections.DictionaryEntry entry in idsRead)
                {
                    object? boxed = entry.Value;
                    if (boxed == null)
                        continue;
                    if (IdRecordTargetLoadIdField!.GetValue(boxed) is not string targetId ||
                        string.IsNullOrEmpty(targetId) ||
                        string.Equals(targetId, "null", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    object? parent = null;
                    if (entry.Key is System.Runtime.CompilerServices.ITuple tuple && tuple.Length >= 1)
                        parent = tuple[0];

                    Type? targetType = null;
                    bool targetTypeRead = false;
                    Type? GetTargetType()
                    {
                        if (!targetTypeRead)
                        {
                            targetTypeRead = true;
                            targetType = IdRecordTargetTypeField?.GetValue(boxed) as Type;
                        }
                        return targetType;
                    }

                    // 1. LogEntry policy (always active in both NormalLoad and MirrorIncremental)
                    bool isLogEntryRef = targetId.StartsWith("LogEntry_", StringComparison.Ordinal);
                    if (!isLogEntryRef && GetTargetType() is Type ttLog)
                        isLogEntryRef = typeof(LogEntry).IsAssignableFrom(ttLog);
                    if (isLogEntryRef)
                    {
                        if (!index.IsLogEntryKnown(targetId))
                        {
                            (nullifyIdUpdates ??= new(4)).Add((entry.Key, boxed, targetId, parent, CountAsGeneric: false));
                        }
                        continue;
                    }

                    if (!includeMirrorPolicies)
                        continue;

                    // 2. DirectPawnRelation & Thought_MemorySocial prune policy
                    if (parent is DirectPawnRelation)
                    {
                        if (!index.IsLoadIdKnown(targetId))
                        {
                            unresolvedPruneParents ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
                            unresolvedPruneParents.Add(parent);
                        }
                        continue;
                    }

                    if (parent is Thought_Memory)
                    {
                        bool isPawnRef = targetId.StartsWith("Thing_", StringComparison.Ordinal);
                        if (!isPawnRef && GetTargetType() is Type ttPawn)
                            isPawnRef = typeof(Pawn).IsAssignableFrom(ttPawn);
                        if (isPawnRef)
                        {
                            if (!index.IsLoadIdKnown(targetId))
                            {
                                if (parent is Thought_MemorySocial)
                                {
                                    unresolvedPruneParents ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
                                    unresolvedPruneParents.Add(parent);
                                }
                                else
                                {
                                    (nullifyIdUpdates ??= new(4)).Add((entry.Key, boxed, targetId, parent, CountAsGeneric: false));
                                }
                            }
                            continue;
                        }
                    }

                    if (parent is Verse.AI.Job)
                    {
                        bool isLordRef = targetId.StartsWith("Lord_", StringComparison.Ordinal);
                        if (!isLordRef && GetTargetType() is Type ttLord)
                            isLordRef = typeof(Verse.AI.Group.Lord).IsAssignableFrom(ttLord);
                        if (isLordRef)
                        {
                            if (!index.IsLoadIdKnown(targetId))
                            {
                                (nullifyIdUpdates ??= new(4)).Add((entry.Key, boxed, targetId, parent, CountAsGeneric: false));
                            }
                            continue;
                        }
                    }

                    // 3. Generic mirror cross-ref compatibility & existence policy
                    if (!index.IsKnownOrResolvable(targetId, GetTargetType()))
                    {
                        (nullifyIdUpdates ??= new(4)).Add((entry.Key, boxed, targetId, parent, CountAsGeneric: true));
                    }
                }
            }

            if (unresolvedPruneParents != null && unresolvedPruneParents.Count > 0)
            {
                var pending = index.Pending;
                if (pending != null && pending.Count > 0)
                {
                    int write = 0;
                    for (int i = 0; i < pending.Count; i++)
                    {
                        var item = pending[i];
                        if (item != null && unresolvedPruneParents.Contains(item))
                            continue;
                        if (item is Pawn_RelationsTracker tracker &&
                            PawnRelationsDirectListField != null &&
                            PawnRelationsDirectListField.GetValue(tracker) is List<DirectPawnRelation> rels &&
                            rels.Count > 0)
                        {
                            rels.RemoveAll(r => r != null && unresolvedPruneParents.Contains(r));
                        }
                        else if (item is MemoryThoughtHandler memHandler &&
                                 memHandler.Memories is List<Thought_Memory> mems &&
                                 mems.Count > 0)
                        {
                            mems.RemoveAll(m => m != null && unresolvedPruneParents.Contains(m));
                        }
                        pending[write++] = item!;
                    }
                    if (write < pending.Count)
                    {
                        pending.RemoveRange(write, pending.Count - write);
                        index.InvalidatePendingIndex();
                    }
                }
                RemoveEntriesForDetachedParents(idsRead, unresolvedPruneParents);
                sanitizedTotal += unresolvedPruneParents.Count;
            }

            if (nullifyIdUpdates != null && idsRead != null && IdRecordTargetLoadIdField != null)
            {
                for (int i = 0; i < nullifyIdUpdates.Count; i++)
                {
                    var (key, boxed, targetId, parent, countAsGeneric) = nullifyIdUpdates[i];
                    if (unresolvedPruneParents != null && parent != null && unresolvedPruneParents.Contains(parent))
                        continue;
                    LastUnresolvedRefDiagnostic = targetId;
                    IdRecordTargetLoadIdField.SetValue(boxed, "null");
                    idsRead[key] = boxed;
                    sanitizedTotal++;
                    if (countAsGeneric)
                    {
                        genericSanitizedCount++;
                        if (parent != null)
                        {
                            string parentType = parent.GetType().FullName ?? parent.GetType().Name;
                            if (LoggedUnresolvedCrossRefParentTypes.Add(parentType))
                                Log.Message($"[RimCoop.Sync] Nullified unresolved mirror cross-ref on {parentType} (e.g. {targetId}; further repeats suppressed).");
                        }
                    }
                }
            }

            if (hasIdLists)
            {
                CrossRefListRefVisitCount += idListsRead!.Count;
                foreach (System.Collections.DictionaryEntry entry in idListsRead)
                {
                    object? boxed = entry.Value;
                    if (boxed == null)
                        continue;
                    if (IdListRecordTargetLoadIdsField!.GetValue(boxed) is not List<string> targetList ||
                        targetList.Count == 0)
                    {
                        continue;
                    }

                    bool isRelationshipRecord =
                        entry.Key is System.Runtime.CompilerServices.ITuple tuple &&
                        tuple.Length >= 1 &&
                        tuple[0] is RelationshipRecord;

                    CrossRefListItemVisitCount += targetList.Count;
                    for (int i = 0; i < targetList.Count; i++)
                    {
                        string id = targetList[i];
                        if (string.IsNullOrEmpty(id) || string.Equals(id, "null", StringComparison.Ordinal))
                            continue;

                        if (isRelationshipRecord && id.StartsWith("Thing_", StringComparison.Ordinal))
                        {
                            if (!index.IsLoadIdKnown(id))
                            {
                                targetList[i] = "null";
                                sanitizedTotal++;
                            }
                            continue;
                        }

                        if (!index.IsKnownOrResolvable(id, null))
                        {
                            targetList[i] = "null";
                            sanitizedTotal++;
                            genericSanitizedCount++;
                        }
                    }
                }
            }
        }

        UnresolvedCrossRefsSanitizedCount += genericSanitizedCount;
        StampCrossRefSanitization(crossRefs, includeMirrorPolicies);
        LastCrossRefSanitizationAllocBytes = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        return sanitizedTotal;
    }

    private static void ClearAndRecycleDomainKeyLists()
    {
        foreach (var list in CachedLiveDomainKeys.Values)
        {
            list.Clear();
            if (list.Capacity <= 16384 && DomainKeyListPool.Count < MaxPooledDomainKeyLists)
                DomainKeyListPool.Push(list);
        }
        CachedLiveDomainKeys.Clear();
    }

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
        ClearAndRecycleDomainKeyLists();
        CachedUnresolvableLoadIds.Clear();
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
        if (obj == null || (!_cachedLiveValid && obj is not Pawn))
            return;

        try
        {
            string id = obj.GetUniqueLoadID();
            if (!string.IsNullOrEmpty(id))
                CachedUnresolvableLoadIds.Remove(id);
            if (obj is Pawn) SnapshotPawnCollections.RegisterPawn(Current.Game, id);
            if (!_cachedLiveValid) return;
            if (!string.IsNullOrEmpty(id))
                CachedLiveByLoadId[id] = obj;
            if (obj is Thing t && t.def?.saveCompressible != true)
                CachedLiveByThingId[t.thingIDNumber] = obj;
        }
        catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch1", ex); }
    }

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
        HashSet<object>? removedDuplicates = null;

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
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch13", ex);
                // Let downstream handler deal with broken custom GetUniqueLoadID
            }

            if (string.IsNullOrEmpty(uid))
                continue;

            if (uid.EndsWith("_null", StringComparison.Ordinal) &&
                TryAssignFallbackStringLoadId(lr, $"rs_transient_{Interlocked.Increment(ref _syntheticLoadIdSeq)}"))
            {
                try { uid = lr.GetUniqueLoadID(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch2", ex); }
                fixedCount++;
            }

            if (!string.IsNullOrEmpty(uid))
            {
                if (!seenUids.Add(uid))
                {
                    // Re-key renamable duplicates (such as duplicate Verb instances carrying the same
                    // CompEquippable_* loadID across WorldReferenceBatch) so they remain in
                    // crossReferencingExposables and consume their LoadIDsWantedBank entries instead of
                    // triggering "Not all loadIDs which were read were consumed" warnings.
                    string dupId = $"{uid}_dup_{Interlocked.Increment(ref _syntheticLoadIdSeq)}";
                    bool renamed = false;
                    if (lr is Verb dupVerb)
                    {
                        dupVerb.loadID = dupId;
                        renamed = true;
                    }
                    else if (TryOverwriteStringLoadId(lr, dupId))
                    {
                        renamed = true;
                    }

                    string? updatedUid = null;
                    if (renamed)
                    {
                        try { updatedUid = lr.GetUniqueLoadID(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch3", ex); }
                    }

                    if (!string.IsNullOrEmpty(updatedUid) && seenUids.Add(updatedUid))
                    {
                        uid = updatedUid;
                        fixedCount++;
                    }
                    else
                    {
                        list.RemoveAt(i--);
                        (removedDuplicates ??= new HashSet<object>(ReferenceEqualityComparer.Instance)).Add(item);
                        fixedCount++;
                        continue;
                    }
                }

                if (byLoadId != null && byLoadId.Remove(uid))
                    fixedCount++;
            }
        }

        if (removedDuplicates != null && removedDuplicates.Count > 0)
            PurgeWantedLoadIdsForDetachedObjects(crossRefs?.loadIDs, removedDuplicates);

        return fixedCount;
    }

    private static bool TryOverwriteStringLoadId(ILoadReferenceable target, string syntheticId)
    {
        var field = target.GetType().GetField("loadID", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field != null && field.FieldType == typeof(string))
        {
            field.SetValue(target, syntheticId);
            return true;
        }
        return false;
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
        // Scribe_Values stores the object's own ID here. Verb IDs can start with
        // Thing_ but end in a tool and maneuver name, not the numeric Thing ID.
        if (el.Name == "loadID") return;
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
                catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch4", ex); }
            }
        }
        return false;
    }

    internal static int PurgeWantedLoadIdsForDetachedObjects(LoadIDsWantedBank? bank, HashSet<object> detachedObjects)
    {
        if (bank == null || detachedObjects == null || detachedObjects.Count == 0)
            return 0;

        int removed = 0;
        removed += RemoveEntriesForDetachedParents(WantedIdsReadField?.GetValue(bank) as System.Collections.IDictionary, detachedObjects);
        removed += RemoveEntriesForDetachedParents(WantedIdListsReadField?.GetValue(bank) as System.Collections.IDictionary, detachedObjects);
        return removed;
    }
    private static readonly HashSet<string> LoggedUnresolvedCrossRefParentTypes = new(StringComparer.Ordinal);

    /// <summary>
    /// Generic mirror-scope safety net: after <see cref="SeedLiveCrossReferenceDirectory"/> has populated
    /// all live map/container/world/recently-despawned objects and <see cref="SanitizeUnresolvedDirectRelationsBeforeFinalize"/>
    /// has pruned orphaned social/relation records, rewrites any remaining genuinely unresolvable (e.g.
    /// destroyed historical pawn IDs in <c>BattleLogEntry</c> or third-party mod components like
    /// <c>VanillaCookingExpandedVariety.PawnDiet</c>) <see cref="LoadIDsWantedBank"/> targets to <c>"null"</c>
    /// before <see cref="CrossRefHandler.ResolveAllCrossReferences"/> runs. Produces the exact same live
    /// null reference graph without 20-line per-tick WARN stack traces, regardless of whether modlists differ.
    /// </summary>
    internal static int SanitizeUnresolvedCrossRefsBeforeFinalize(CrossRefHandler? crossRefs)
    {
        if (crossRefs?.loadIDs == null)
            return 0;

        var idsRead = WantedIdsReadField?.GetValue(crossRefs.loadIDs) as System.Collections.IDictionary;
        var idListsRead = WantedIdListsReadField?.GetValue(crossRefs.loadIDs) as System.Collections.IDictionary;
        bool hasIds = idsRead != null && idsRead.Count > 0 && IdRecordTargetLoadIdField != null;
        bool hasIdLists = idListsRead != null && idListsRead.Count > 0 && IdListRecordTargetLoadIdsField != null;
        if (!hasIds && !hasIdLists)
            return 0;

        Dictionary<string, ILoadReferenceable>? byLoadId = null;
        Dictionary<int, ILoadReferenceable>? byThingId = null;
        if (CrossRefDirField?.GetValue(crossRefs) is LoadedObjectDirectory dir)
        {
            byLoadId = DirByLoadIdField?.GetValue(dir) as Dictionary<string, ILoadReferenceable>;
            byThingId = DirByThingIdField?.GetValue(dir) as Dictionary<int, ILoadReferenceable>;
        }

        var pending = crossRefs.crossReferencingExposables;
        bool pendingIndexed = false;
        Dictionary<string, ILoadReferenceable>? pendingByLoadId = null;
        Dictionary<int, ILoadReferenceable>? pendingByThingId = null;

        void EnsurePendingIndexed()
        {
            if (pendingIndexed)
                return;
            pendingIndexed = true;
            if (pending == null || pending.Count == 0)
                return;

            pendingByLoadId = new Dictionary<string, ILoadReferenceable>(pending.Count, StringComparer.Ordinal);
            pendingByThingId = new Dictionary<int, ILoadReferenceable>(pending.Count);
            for (int i = 0; i < pending.Count; i++)
            {
                if (pending[i] is ILoadReferenceable lr)
                {
                    try
                    {
                        string uid = lr.GetUniqueLoadID();
                        if (!string.IsNullOrEmpty(uid) && !pendingByLoadId.ContainsKey(uid))
                            pendingByLoadId[uid] = lr;
                    }
                    catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch5", ex); }
                    if (lr is Thing pendingThing && pendingThing.thingIDNumber >= 0 && !pendingByThingId.ContainsKey(pendingThing.thingIDNumber))
                        pendingByThingId[pendingThing.thingIDNumber] = pendingThing;
                }
            }
        }

        bool IsKnownOrResolvable(string id, Type? targetType)
        {
            if (id == "null")
                return true;

            if (byLoadId != null && byLoadId.TryGetValue(id, out var exactObj) && exactObj != null)
                return targetType == null || targetType.IsInstanceOfType(exactObj);

            EnsurePendingIndexed();
            if (pendingByLoadId != null && pendingByLoadId.TryGetValue(id, out var pendingExact))
                return targetType == null || targetType.IsInstanceOfType(pendingExact);

            // Verse.LoadedObjectDirectory.ObjectWithLoadID<T> falls back to allThingsByThingID[tid]
            // without checking `value is T` first, throwing InvalidCastException when a stale/orphaned
            // mod reference (e.g. from a prior loaded world) shares a numeric ID with an uncompressed
            // FullThingSaveScope entity (such as Slate346499 colliding with Pawn 346499).
            // Only treat numeric fallback as resolvable when the loaded Thing is actually compatible.
            if (id.StartsWith("Thing_", StringComparison.Ordinal) &&
                TryExtractThingIdNumber(id, out int tid))
            {
                ILoadReferenceable? fallbackObj = null;
                if (byThingId != null && byThingId.TryGetValue(tid, out var liveByTid) && liveByTid != null)
                    fallbackObj = liveByTid;
                else if (pendingByThingId != null && pendingByThingId.TryGetValue(tid, out var pendingByTid))
                    fallbackObj = pendingByTid;

                if (fallbackObj != null)
                {
                    if (targetType != null)
                        return typeof(Thing).IsAssignableFrom(targetType) && targetType.IsInstanceOfType(fallbackObj);

                    return fallbackObj is Thing fallbackThing &&
                           TryExtractThingDefName(id, out string wantedDef) &&
                           string.Equals(fallbackThing.def?.defName, wantedDef, StringComparison.Ordinal);
                }
            }
            return false;
        }

        int sanitized = 0;
        if (hasIds)
        {
            List<(object Key, object Boxed)>? updates = null;
            foreach (System.Collections.DictionaryEntry entry in idsRead!)
            {
                object? boxed = entry.Value;
                if (boxed == null)
                    continue;
                var targetType = IdRecordTargetTypeField?.GetValue(boxed) as Type;
                if (IdRecordTargetLoadIdField!.GetValue(boxed) is not string targetId ||
                    string.IsNullOrEmpty(targetId) ||
                    IsKnownOrResolvable(targetId, targetType))
                {
                    continue;
                }

                LastUnresolvedRefDiagnostic = targetId;
                IdRecordTargetLoadIdField.SetValue(boxed, "null");
                updates ??= new List<(object, object)>(4);
                updates.Add((entry.Key, boxed));

                if (entry.Key is System.Runtime.CompilerServices.ITuple tuple && tuple.Length >= 1 && tuple[0] != null)
                {
                    string parentType = tuple[0]!.GetType().FullName ?? tuple[0]!.GetType().Name;
                    if (LoggedUnresolvedCrossRefParentTypes.Add(parentType))
                        Log.Message($"[RimCoop.Sync] Nullified unresolved mirror cross-ref on {parentType} (e.g. {targetId}; further repeats suppressed).");
                }
            }
            if (updates != null)
            {
                for (int i = 0; i < updates.Count; i++)
                    idsRead![updates[i].Key] = updates[i].Boxed;
                sanitized += updates.Count;
            }
        }

        if (hasIdLists)
        {
            foreach (System.Collections.DictionaryEntry entry in idListsRead!)
            {
                object? boxed = entry.Value;
                if (boxed == null)
                    continue;
                if (IdListRecordTargetLoadIdsField!.GetValue(boxed) is not List<string> targetList ||
                    targetList.Count == 0)
                {
                    continue;
                }
                for (int i = 0; i < targetList.Count; i++)
                {
                    string id = targetList[i];
                    if (string.IsNullOrEmpty(id) || IsKnownOrResolvable(id, null))
                        continue;
                    targetList[i] = "null";
                    sanitized++;
                }
            }
        }

        UnresolvedCrossRefsSanitizedCount += sanitized;
        return sanitized;
    }

    internal static int SanitizeUnresolvedLogEntryRefsBeforeFinalize(CrossRefHandler? crossRefs)
    {
        if (crossRefs?.loadIDs == null || WantedIdsReadField == null || IdRecordTargetLoadIdField == null)
            return 0;

        if (WantedIdsReadField.GetValue(crossRefs.loadIDs) is not System.Collections.IDictionary idsRead ||
            idsRead.Count == 0)
        {
            return 0;
        }

        Dictionary<string, ILoadReferenceable>? byLoadId = null;
        if (CrossRefDirField?.GetValue(crossRefs) is LoadedObjectDirectory dir)
            byLoadId = DirByLoadIdField?.GetValue(dir) as Dictionary<string, ILoadReferenceable>;

        var pending = crossRefs.crossReferencingExposables;
        bool batchLogEntryIdsBuilt = false;
        HashSet<string>? batchLogEntryIds = null;

        void EnsureBatchLogEntryIds()
        {
            if (batchLogEntryIdsBuilt)
                return;
            batchLogEntryIdsBuilt = true;
            if (pending == null || pending.Count == 0)
                return;

            for (int i = 0; i < pending.Count; i++)
            {
                if (pending[i] is LogEntry le)
                {
                    try
                    {
                        string uid = le.GetUniqueLoadID();
                        if (!string.IsNullOrEmpty(uid))
                        {
                            batchLogEntryIds ??= new HashSet<string>(StringComparer.Ordinal);
                            batchLogEntryIds.Add(uid);
                        }
                    }
                    catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch6", ex); }
                }
            }
        }

        List<(object Key, object Value)>? updates = null;
        foreach (System.Collections.DictionaryEntry entry in idsRead)
        {
            object? boxed = entry.Value;
            if (boxed == null)
                continue;

            if (IdRecordTargetLoadIdField.GetValue(boxed) is not string targetId ||
                string.IsNullOrEmpty(targetId) ||
                string.Equals(targetId, "null", StringComparison.Ordinal))
            {
                continue;
            }

            bool isLogEntryRef = targetId.StartsWith("LogEntry_", StringComparison.Ordinal);
            if (!isLogEntryRef && IdRecordTargetTypeField?.GetValue(boxed) is Type targetType)
                isLogEntryRef = typeof(LogEntry).IsAssignableFrom(targetType);
            if (!isLogEntryRef)
                continue;

            if (byLoadId != null && byLoadId.ContainsKey(targetId))
                continue;

            EnsureBatchLogEntryIds();
            if (batchLogEntryIds != null && batchLogEntryIds.Contains(targetId))
                continue;

            IdRecordTargetLoadIdField.SetValue(boxed, "null");
            updates ??= new List<(object Key, object Value)>(4);
            updates.Add((entry.Key, boxed));
        }

        if (updates == null)
            return 0;

        for (int i = 0; i < updates.Count; i++)
            idsRead[updates[i].Key] = updates[i].Value;

        return updates.Count;
    }

    /// <summary>
    /// Prunes <see cref="DirectPawnRelation"/> and <see cref="Thought_MemorySocial"/> entries whose target
    /// <c>otherPawn</c> loadID is absent from both the live <see cref="LoadedObjectDirectory"/> (all spawned
    /// map Things, WorldPawns, and staged arrivals) and the current Scribe batch BEFORE
    /// <see cref="CrossRefHandler.ResolveAllCrossReferences"/> runs, and nullifies unresolved optional
    /// <see cref="Thought_Memory"/> pawn references and transient mirror <see cref="Verse.AI.Job"/> <c>Lord</c>
    /// references. Vanilla <see cref="Pawn_RelationsTracker.ExposeData"/> already deletes every relation with
    /// <c>otherPawn == null</c> during <c>PostLoadInit</c>, and <see cref="Thought_MemorySocial.ShouldDiscard"/>
    /// already discards every social memory with <c>otherPawn == null</c>, so cleaning genuinely unserialized/
    /// orphaned Host references ahead of finalize produces the exact same live state with zero unresolved
    /// cross-ref warnings during incremental <see cref="WorldReferenceBatch"/> or snapshot sync.
    /// </summary>
    internal static int SanitizeUnresolvedDirectRelationsBeforeFinalize(CrossRefHandler? crossRefs)
    {
        if (crossRefs?.loadIDs == null)
            return 0;

        var idsRead = WantedIdsReadField != null
            ? WantedIdsReadField.GetValue(crossRefs.loadIDs) as System.Collections.IDictionary
            : null;
        var idListsRead = WantedIdListsReadField != null
            ? WantedIdListsReadField.GetValue(crossRefs.loadIDs) as System.Collections.IDictionary
            : null;
        bool hasIds = idsRead != null && idsRead.Count > 0 && IdRecordTargetLoadIdField != null;
        bool hasIdLists = idListsRead != null && idListsRead.Count > 0 && IdListRecordTargetLoadIdsField != null;
        if (!hasIds && !hasIdLists)
            return 0;

        List<(object Parent, string TargetId)>? pruneCandidates = null;
        List<(object Key, object Boxed, string TargetId)>? nullifyCandidates = null;
        List<(List<string> TargetIds, int Index, string TargetId)>? nullifyListCandidates = null;
        if (hasIds)
        foreach (System.Collections.DictionaryEntry entry in idsRead!)
        {
            if (entry.Key is not System.Runtime.CompilerServices.ITuple tuple ||
                tuple.Length < 1 ||
                tuple[0] is not object parent)
            {
                continue;
            }
            object? boxed = entry.Value;
            if (boxed == null)
                continue;
            if (IdRecordTargetLoadIdField!.GetValue(boxed) is not string targetId ||
                string.IsNullOrEmpty(targetId) ||
                string.Equals(targetId, "null", StringComparison.Ordinal))
            {
                continue;
            }

            if (parent is DirectPawnRelation)
            {
                pruneCandidates ??= new List<(object, string)>(4);
                pruneCandidates.Add((parent, targetId));
            }
            else if (parent is Thought_Memory)
            {
                bool isPawnRef = targetId.StartsWith("Thing_", StringComparison.Ordinal);
                if (!isPawnRef && IdRecordTargetTypeField?.GetValue(boxed) is Type targetType)
                    isPawnRef = typeof(Pawn).IsAssignableFrom(targetType);
                if (!isPawnRef)
                    continue;
                if (parent is Thought_MemorySocial)
                {
                    pruneCandidates ??= new List<(object, string)>(4);
                    pruneCandidates.Add((parent, targetId));
                }
                else
                {
                    nullifyCandidates ??= new List<(object, object, string)>(4);
                    nullifyCandidates.Add((entry.Key, boxed, targetId));
                }
            }
            else if (parent is Verse.AI.Job)
            {
                bool isLordRef = targetId.StartsWith("Lord_", StringComparison.Ordinal);
                if (!isLordRef && IdRecordTargetTypeField?.GetValue(boxed) is Type targetType)
                    isLordRef = typeof(Verse.AI.Group.Lord).IsAssignableFrom(targetType);
                if (!isLordRef)
                    continue;
                nullifyCandidates ??= new List<(object, object, string)>(4);
                nullifyCandidates.Add((entry.Key, boxed, targetId));
            }
        }

        // Also sanitize unresolved Pawn references inside RelationshipRecord.references (LookMode.Reference
        // list registered in LoadIDsWantedBank.idListsRead). Vanilla RelationshipRecord.ExposeData already
        // removes null entries during PostLoadInit, so nullifying unserialized world-pawn IDs produces the
        // exact same live reference set with zero unresolved cross-ref WARNs.
        if (hasIdLists)
        {
            foreach (System.Collections.DictionaryEntry entry in idListsRead!)
            {
                if (entry.Key is not System.Runtime.CompilerServices.ITuple tuple ||
                    tuple.Length < 1 ||
                    tuple[0] is not RelationshipRecord)
                {
                    continue;
                }
                object? boxed = entry.Value;
                if (boxed == null)
                    continue;
                if (IdListRecordTargetLoadIdsField!.GetValue(boxed) is not List<string> targetList ||
                    targetList.Count == 0)
                {
                    continue;
                }
                for (int i = 0; i < targetList.Count; i++)
                {
                    string targetId = targetList[i];
                    if (string.IsNullOrEmpty(targetId) ||
                        string.Equals(targetId, "null", StringComparison.Ordinal) ||
                        !targetId.StartsWith("Thing_", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    nullifyListCandidates ??= new List<(List<string>, int, string)>(4);
                    nullifyListCandidates.Add((targetList, i, targetId));
                }
            }
        }

        if ((pruneCandidates == null || pruneCandidates.Count == 0) &&
            (nullifyCandidates == null || nullifyCandidates.Count == 0) &&
            (nullifyListCandidates == null || nullifyListCandidates.Count == 0))
        {
            return 0;
        }

        Dictionary<string, ILoadReferenceable>? byLoadId = null;
        if (CrossRefDirField?.GetValue(crossRefs) is LoadedObjectDirectory dir)
            byLoadId = DirByLoadIdField?.GetValue(dir) as Dictionary<string, ILoadReferenceable>;

        var pending = crossRefs.crossReferencingExposables;
        bool batchLoadIdsBuilt = false;
        HashSet<string>? batchLoadIds = null;

        bool IsKnown(string id)
        {
            if (byLoadId != null && byLoadId.ContainsKey(id))
                return true;

            if (!batchLoadIdsBuilt)
            {
                batchLoadIdsBuilt = true;
                if (pending != null && pending.Count > 0)
                {
                    batchLoadIds = new HashSet<string>(pending.Count, StringComparer.Ordinal);
                    for (int i = 0; i < pending.Count; i++)
                    {
                        if (pending[i] is ILoadReferenceable lr)
                        {
                            try
                            {
                                string uid = lr.GetUniqueLoadID();
                                if (!string.IsNullOrEmpty(uid))
                                    batchLoadIds.Add(uid);
                            }
                            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch7", ex); }
                        }
                    }
                }
            }

            return batchLoadIds != null && batchLoadIds.Contains(id);
        }

        int totalCleaned = 0;

        HashSet<object>? unresolved = null;
        if (pruneCandidates != null)
        {
            for (int i = 0; i < pruneCandidates.Count; i++)
            {
                var (parent, targetId) = pruneCandidates[i];
                if (IsKnown(targetId))
                    continue;
                unresolved ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
                unresolved.Add(parent);
            }
        }

        if (unresolved != null && unresolved.Count > 0)
        {
            if (pending != null && pending.Count > 0)
            {
                int write = 0;
                for (int i = 0; i < pending.Count; i++)
                {
                    var item = pending[i];
                    if (item != null && unresolved.Contains(item))
                        continue;
                    if (item is Pawn_RelationsTracker tracker &&
                        PawnRelationsDirectListField != null &&
                        PawnRelationsDirectListField.GetValue(tracker) is List<DirectPawnRelation> rels &&
                        rels.Count > 0)
                    {
                        rels.RemoveAll(r => r != null && unresolved.Contains(r));
                    }
                    else if (item is MemoryThoughtHandler memHandler &&
                             memHandler.Memories is List<Thought_Memory> mems &&
                             mems.Count > 0)
                    {
                        mems.RemoveAll(m => m != null && unresolved.Contains(m));
                    }
                    pending[write++] = item;
                }
                if (write < pending.Count)
                    pending.RemoveRange(write, pending.Count - write);
            }

            RemoveEntriesForDetachedParents(idsRead, unresolved);
            totalCleaned += unresolved.Count;
        }

        if (nullifyCandidates != null && idsRead != null && IdRecordTargetLoadIdField != null)
        {
            for (int i = 0; i < nullifyCandidates.Count; i++)
            {
                var (key, boxed, targetId) = nullifyCandidates[i];
                if (IsKnown(targetId))
                    continue;
                LastUnresolvedRefDiagnostic = targetId;
                IdRecordTargetLoadIdField.SetValue(boxed, "null");
                idsRead[key] = boxed;
                totalCleaned++;
            }
        }

        if (nullifyListCandidates != null)
        {
            for (int i = 0; i < nullifyListCandidates.Count; i++)
            {
                var (targetList, index, targetId) = nullifyListCandidates[i];
                if (IsKnown(targetId))
                    continue;
                targetList[index] = "null";
                totalCleaned++;
            }
        }

        return totalCleaned;
    }

    private static int RemoveEntriesForDetachedParents(System.Collections.IDictionary? dict, HashSet<object> detachedObjects)
    {
        if (dict == null || dict.Count == 0)
            return 0;

        List<object>? keysToRemove = null;
        foreach (System.Collections.DictionaryEntry entry in dict)
        {
            if (entry.Key is System.Runtime.CompilerServices.ITuple tuple &&
                tuple.Length >= 1 &&
                tuple[0] is object parent &&
                detachedObjects.Contains(parent))
            {
                keysToRemove ??= new List<object>(4);
                keysToRemove.Add(entry.Key);
            }
        }

        if (keysToRemove == null)
            return 0;

        for (int i = 0; i < keysToRemove.Count; i++)
            dict.Remove(keysToRemove[i]);
        return keysToRemove.Count;
    }

    internal static bool ShouldInvalidateLiveCrossRefCacheAfterRefresh(IExposable? target)
    {
        if (target is QuestSnapshot or ZoneManager or AreaManager or StorageGroupManager or WorldObjectsHolder or WorldPawns
            or QuestManager or LetterStack or Verse.AI.Group.LordManager or FactionManager or IdeoManager
            or TransportShipManager or PassingShipManager
            or OutfitDatabase or FoodRestrictionDatabase or DrugPolicyDatabase or ReadingPolicyDatabase
            or Pawn_EquipmentTracker or Pawn_ApparelTracker or Pawn_GeneTracker)
        {
            return true;
        }

        return (target is GameComponent or WorldComponent or MapComponent) &&
               IsNonCoreModType(target.GetType());
    }

    internal static void ClearNegativeCrossReferenceCache()
    {
        CachedUnresolvableLoadIds.Clear();
    }

    internal static void CacheComponentSelfIfReferenceable(
        IExposable? comp,
        List<(string LoadId, int? ThingId)>? domainKeys,
        bool overwriteExisting)
    {
        if (comp is ILoadReferenceable compLr)
            TryCacheLiveObject(compLr, domainKeys, overwriteExisting);
    }

    private static void CachePawnGenes(
        Pawn_GeneTracker? genes,
        List<(string LoadId, int? ThingId)>? domainKeys,
        bool overwriteExisting)
    {
        if (genes == null) return;
        var xeno = genes.Xenogenes;
        if (xeno != null)
        {
            for (int i = 0; i < xeno.Count; i++)
                TryCacheLiveObject(xeno[i], domainKeys, overwriteExisting);
        }
        var endo = genes.Endogenes;
        if (endo != null)
        {
            for (int i = 0; i < endo.Count; i++)
                TryCacheLiveObject(endo[i], domainKeys, overwriteExisting);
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

    internal static bool TryExtractThingDefName(string loadId, out string defName)
    {
        defName = string.Empty;
        if (string.IsNullOrEmpty(loadId) || !loadId.StartsWith("Thing_", StringComparison.Ordinal))
            return false;

        int digitStart = loadId.Length;
        while (digitStart > 6 && char.IsAsciiDigit(loadId[digitStart - 1]))
            digitStart--;
        if (digitStart <= 6 || digitStart >= loadId.Length)
            return false;

        defName = loadId[6..digitStart];
        return !string.IsNullOrEmpty(defName);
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
        bool hasAny = false;
        var liveMaps = game?.Maps;
        if (liveMaps != null)
        {
            hasAny = true;
            total = unchecked(total * 397 ^ liveMaps.Count);
            for (int i = 0; i < liveMaps.Count; i++)
            {
                var m = liveMaps[i];
                if (m == null) continue;
                total = unchecked(total + (m.listerThings?.AllThings?.Count ?? 0));
            }
        }
        if (targetMap != null && (liveMaps == null || !liveMaps.Contains(targetMap)))
        {
            hasAny = true;
            total = unchecked(total + (targetMap.listerThings?.AllThings?.Count ?? 0));
        }
        var worldObjects = game?.World?.worldObjects?.AllWorldObjects;
        if (worldObjects != null)
        {
            hasAny = true;
            total = unchecked(total * 397 ^ worldObjects.Count);
        }
        return hasAny ? total : -1;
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
            list = DomainKeyListPool.Count > 0
                ? DomainKeyListPool.Pop()
                : new List<(string LoadId, int? ThingId)>();
            CachedLiveDomainKeys[domain] = list;
        }
        return list;
    }

    private static bool TryIndexWorldPawnsFromSets(
        WorldPawns wp,
        HashSet<IThingHolder> visitedHolders,
        List<IThingHolder> tmpChildren,
        Queue<IThingHolder> holderQueue,
        List<(string LoadId, int? ThingId)> keys,
        bool overwriteExisting)
    {
        var alive = WorldPawnsAliveSetField?.GetValue(wp) as HashSet<Pawn>;
        var mothballed = WorldPawnsMothballedSetField?.GetValue(wp) as HashSet<Pawn>;
        var dead = WorldPawnsDeadSetField?.GetValue(wp) as HashSet<Pawn>;
        if (alive == null && mothballed == null && dead == null)
            return false;

        void IndexSet(HashSet<Pawn>? set)
        {
            if (set == null) return;
            foreach (var p in set)
            {
                if (p == null) continue;
                TryCacheLiveObject(p, keys, overwriteExisting);
                if (p is IThingHolder h)
                    CacheLiveHolderTree(h, visitedHolders, tmpChildren, holderQueue, keys, overwriteExisting);
            }
        }

        IndexSet(alive);
        IndexSet(mothballed);
        IndexSet(dead);
        return true;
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
                CachedUnresolvableLoadIds.Remove(id);
                if (obj is Pawn) SnapshotPawnCollections.RegisterPawn(Current.Game, id);
                if (overwriteExisting || !CachedLiveByLoadId.ContainsKey(id))
                    CachedLiveByLoadId[id] = obj;
            }
            if (obj is Thing t && t.def?.saveCompressible != true)
            {
                thingId = t.thingIDNumber;
                if (overwriteExisting || !CachedLiveByThingId.ContainsKey(t.thingIDNumber))
                    CachedLiveByThingId[t.thingIDNumber] = obj;
            }
            if (obj is Pawn cachedPawn && cachedPawn.genes != null)
                CachePawnGenes(cachedPawn.genes, GetOrCreateDomainKeyList(cachedPawn.genes), overwriteExisting);
            if (domainKeys != null && (!string.IsNullOrEmpty(id) || thingId.HasValue))
                domainKeys.Add((id ?? string.Empty, thingId));
        }
        catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch8", ex); }
    }

    private static void CacheGravshipContents(
        Gravship gs,
        HashSet<IThingHolder> visitedHolders,
        List<IThingHolder> tmpChildren,
        Queue<IThingHolder> holderQueue,
        List<(string LoadId, int? ThingId)>? domainKeys)
    {
        if (GravshipPawnsDictField?.GetValue(gs) != null)
        {
            foreach (var p in gs.Pawns)
            {
                if (p == null) continue;
                TryCacheLiveObject(p, domainKeys, overwriteExisting: false);
                if (p is IThingHolder pHolder)
                    CacheLiveHolderTree(pHolder, visitedHolders, tmpChildren, holderQueue, domainKeys, overwriteExisting: false);
            }
        }
        if (GravshipThingsDictField?.GetValue(gs) != null)
        {
            foreach (var t in gs.Things)
            {
                if (t == null) continue;
                TryCacheLiveObject(t, domainKeys, overwriteExisting: false);
                if (t is IBillGiver billGiver && (t is not Pawn pBill || pBill.health != null) && billGiver.BillStack?.Bills != null)
                {
                    var bills = billGiver.BillStack.Bills;
                    for (int b = 0; b < bills.Count; b++)
                        TryCacheLiveObject(bills[b], domainKeys, overwriteExisting: false);
                }
                if (t is IThingHolder tHolder)
                    CacheLiveHolderTree(tHolder, visitedHolders, tmpChildren, holderQueue, domainKeys, overwriteExisting: false);
                if (t is ThingWithComps twc && twc.AllComps != null)
                {
                    var comps = twc.AllComps;
                    for (int c = 0; c < comps.Count; c++)
                    {
                        var comp = comps[c];
                        if (comp is ILoadReferenceable compLr) TryCacheLiveObject(compLr, domainKeys, overwriteExisting: false);
                        if (comp is IThingHolder compHolder)
                            CacheLiveHolderTree(compHolder, visitedHolders, tmpChildren, holderQueue, domainKeys, overwriteExisting: false);
                    }
                }
            }
        }
    }

    private static void CacheLiveHolderTree(
        IThingHolder? root,
        HashSet<IThingHolder> visitedHolders,
        List<IThingHolder> tmpChildren,
        Queue<IThingHolder> holderQueue,
        List<(string LoadId, int? ThingId)>? domainKeys,
        bool overwriteExisting)
    {
        // Never descend across a MapParent -> Map boundary when indexing WorldObjectsHolder or Thing holders:
        // maps are indexed directly from Current.Game.Maps and must never be recorded under WorldObjectsHolder's
        // eviction key list (otherwise TryRefreshWorldObjectsInPlace evicts "Map_0" from CachedLiveByLoadId!).
        if (root == null || root is Map || !visitedHolders.Add(root)) return;
        holderQueue.Clear();
        holderQueue.Enqueue(root);
        int steps = 0;
        const int MaxHolderSteps = 4096;
        while (holderQueue.Count > 0 && steps++ < MaxHolderSteps)
        {
            var node = holderQueue.Dequeue();
            if (node is Map) continue;
            if (node is ILoadReferenceable lr)
                TryCacheLiveObject(lr, domainKeys, overwriteExisting);

            ThingOwner? held = null;
            try { held = node.GetDirectlyHeldThings(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch9", ex); }
            if (held != null)
            {
                for (int i = 0; i < held.Count; i++)
                {
                    var h = held[i];
                    if (h == null) continue;
                    TryCacheLiveObject(h, domainKeys, overwriteExisting);
                    if (h is IThingHolder heldHolder && heldHolder is not Map && visitedHolders.Add(heldHolder))
                        holderQueue.Enqueue(heldHolder);
                    if (h is ThingWithComps heldTwc && heldTwc.AllComps != null)
                    {
                        var comps = heldTwc.AllComps;
                        for (int c = 0; c < comps.Count; c++)
                        {
                            var comp = comps[c];
                            if (comp is ILoadReferenceable compLr) TryCacheLiveObject(compLr, domainKeys, overwriteExisting);
                            if (comp is IThingHolder compHolder && compHolder is not Map && visitedHolders.Add(compHolder))
                                holderQueue.Enqueue(compHolder);
                        }
                    }
                }
            }

            tmpChildren.Clear();
            try { node.GetChildHolders(tmpChildren); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch10", ex); }
            for (int i = 0; i < tmpChildren.Count; i++)
            {
                var child = tmpChildren[i];
                if (child != null && child is not Map && visitedHolders.Add(child))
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

        if (target is QuestSnapshot qs)
        {
            if (qs.IncludesPawns && Current.Game.World?.worldPawns != null &&
                !TryRefreshLiveCrossRefDomainInPlace(Current.Game.World.worldPawns))
            {
                return false;
            }
            if (Current.Game.transportShipManager != null &&
                !TryRefreshLiveCrossRefDomainInPlace(Current.Game.transportShipManager))
            {
                return false;
            }
            if (Current.Game.questManager != null &&
                !TryRefreshLiveCrossRefDomainInPlace(Current.Game.questManager))
            {
                return false;
            }
            return true;
        }

        if (CachedLiveDomainKeys.TryGetValue(target, out var prevKeys))
        {
            for (int i = 0; i < prevKeys.Count; i++)
            {
                var (loadId, thingId) = prevKeys[i];
                if (!string.IsNullOrEmpty(loadId) &&
                    CachedLiveByLoadId.TryGetValue(loadId, out var existingByLoad) &&
                    existingByLoad is not Map &&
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
            case WorldPawns wp:
                if (!TryIndexWorldPawnsFromSets(wp, visitedHolders, tmpChildren, holderQueue, prevKeys, overwriteExisting: true) &&
                    wp.AllPawnsAliveOrDead != null)
                {
                    foreach (var p in wp.AllPawnsAliveOrDead)
                    {
                        TryCacheLiveObject(p, prevKeys, overwriteExisting: true);
                        if (p is IThingHolder h)
                            CacheLiveHolderTree(h, visitedHolders, tmpChildren, holderQueue, prevKeys, overwriteExisting: true);
                    }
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

            case Pawn_EquipmentTracker eq:
                CacheLiveHolderTree(eq, visitedHolders, tmpChildren, holderQueue, prevKeys, overwriteExisting: true);
                break;

            case Pawn_ApparelTracker ap:
                CacheLiveHolderTree(ap, visitedHolders, tmpChildren, holderQueue, prevKeys, overwriteExisting: true);
                break;

            case Pawn_GeneTracker gt:
                CachePawnGenes(gt, prevKeys, overwriteExisting: true);
                break;

            case StorageGroupManager sgm when sgm.StorageGroupsForReading != null:
                foreach (var sg in sgm.StorageGroupsForReading)
                    TryCacheLiveObject(sg, prevKeys, overwriteExisting: true);
                break;

            case OutfitDatabase od when od.AllOutfits != null:
                foreach (var o in od.AllOutfits)
                    TryCacheLiveObject(o, prevKeys, overwriteExisting: true);
                break;

            case FoodRestrictionDatabase frd when frd.AllFoodRestrictions != null:
                foreach (var f in frd.AllFoodRestrictions)
                    TryCacheLiveObject(f, prevKeys, overwriteExisting: true);
                break;

            case DrugPolicyDatabase dpd when dpd.AllPolicies != null:
                foreach (var p in dpd.AllPolicies)
                    TryCacheLiveObject(p, prevKeys, overwriteExisting: true);
                break;

            case ReadingPolicyDatabase rpd when rpd.AllReadingPolicies != null:
                foreach (var r in rpd.AllReadingPolicies)
                    TryCacheLiveObject(r, prevKeys, overwriteExisting: true);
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

            case GameComponent or WorldComponent or MapComponent:
                CacheComponentSelfIfReferenceable(target, prevKeys, overwriteExisting: true);
                ClearNegativeCrossReferenceCache();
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
        ClearAndRecycleDomainKeyLists();
        CachedUnresolvableLoadIds.Clear();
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

            if (Current.Game.World?.worldPawns is { } wpManager)
            {
                var keys = GetOrCreateDomainKeyList(wpManager);
                if (!TryIndexWorldPawnsFromSets(wpManager, visitedHolders, tmpChildren, holderQueue, keys, overwriteExisting: false) &&
                    wpManager.AllPawnsAliveOrDead is { } worldPawns)
                {
                    foreach (var wp in worldPawns)
                    {
                        TryCacheLiveObject(wp, keys, overwriteExisting: false);
                        if (wp is IThingHolder wpHolder)
                            CacheLiveHolderTree(wpHolder, visitedHolders, tmpChildren, holderQueue, keys, overwriteExisting: false);
                    }
                }
            }

            var worldObjects = Current.Game.World?.worldObjects?.AllWorldObjects;
            Gravship? indexedGravship = null;
            if (worldObjects != null)
            {
                var keys = GetOrCreateDomainKeyList(Current.Game.World!.worldObjects!);
                foreach (var wo in worldObjects)
                {
                    TryCacheLiveObject(wo, keys, overwriteExisting: false);
                    if (wo is IThingHolder woHolder)
                        CacheLiveHolderTree(woHolder, visitedHolders, tmpChildren, holderQueue, keys, overwriteExisting: false);
                    if (wo is Gravship gs)
                    {
                        indexedGravship = gs;
                        CacheGravshipContents(gs, visitedHolders, tmpChildren, holderQueue, keys);
                    }
                }
            }
            if (Current.Game.Gravship is { } activeGs && !ReferenceEquals(activeGs, indexedGravship))
            {
                var gsKeys = GetOrCreateDomainKeyList(activeGs);
                TryCacheLiveObject(activeGs, gsKeys, overwriteExisting: false);
                CacheGravshipContents(activeGs, visitedHolders, tmpChildren, holderQueue, gsKeys);
            }

            var drugPolicies = Current.Game.drugPolicyDatabase?.AllPolicies;
            if (drugPolicies != null)
            {
                var keys = GetOrCreateDomainKeyList(Current.Game.drugPolicyDatabase!);
                foreach (var p in drugPolicies) TryCacheLiveObject(p, keys, overwriteExisting: false);
            }

            var outfits = Current.Game.outfitDatabase?.AllOutfits;
            if (outfits != null)
            {
                var keys = GetOrCreateDomainKeyList(Current.Game.outfitDatabase!);
                foreach (var o in outfits) TryCacheLiveObject(o, keys, overwriteExisting: false);
            }

            var foodRestrictions = Current.Game.foodRestrictionDatabase?.AllFoodRestrictions;
            if (foodRestrictions != null)
            {
                var keys = GetOrCreateDomainKeyList(Current.Game.foodRestrictionDatabase!);
                foreach (var f in foodRestrictions) TryCacheLiveObject(f, keys, overwriteExisting: false);
            }

            var readingPolicies = Current.Game.readingPolicyDatabase?.AllReadingPolicies;
            if (readingPolicies != null)
            {
                var keys = GetOrCreateDomainKeyList(Current.Game.readingPolicyDatabase!);
                foreach (var r in readingPolicies) TryCacheLiveObject(r, keys, overwriteExisting: false);
            }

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
            {
                foreach (var gc in gameComps)
                {
                    if (gc == null) continue;
                    var keys = IsNonCoreModType(gc.GetType()) ? GetOrCreateDomainKeyList(gc) : null;
                    CacheComponentSelfIfReferenceable(gc, keys, overwriteExisting: false);
                }
            }

            var worldComps = Current.Game.World?.components;
            if (worldComps != null)
            {
                foreach (var wc in worldComps)
                {
                    if (wc == null) continue;
                    var keys = IsNonCoreModType(wc.GetType()) ? GetOrCreateDomainKeyList(wc) : null;
                    CacheComponentSelfIfReferenceable(wc, keys, overwriteExisting: false);
                }
            }
        }

        void CacheSingleMap(Map map)
        {
            var mapComps = map.components;
            if (mapComps != null)
            {
                foreach (var mc in mapComps)
                {
                    if (mc == null) continue;
                    var keys = IsNonCoreModType(mc.GetType()) ? GetOrCreateDomainKeyList(mc) : null;
                    CacheComponentSelfIfReferenceable(mc, keys, overwriteExisting: false);
                }
            }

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

            var storageGroups = map.storageGroups?.StorageGroupsForReading;
            if (storageGroups != null)
            {
                var keys = GetOrCreateDomainKeyList(map.storageGroups!);
                foreach (var sg in storageGroups) TryCacheLiveObject(sg, keys, overwriteExisting: false);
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

    internal static void RefreshReferenceCache() =>
        RebuildLiveCrossReferenceCache(null, Environment.TickCount64);

    private static bool TryExtractPrefixedIntId(string loadId, string prefix, out int id)
    {
        id = -1;
        return loadId.StartsWith(prefix, StringComparison.Ordinal) &&
               loadId.Length > prefix.Length &&
               int.TryParse(
                   loadId.AsSpan(prefix.Length),
                   System.Globalization.NumberStyles.Integer,
                   System.Globalization.CultureInfo.InvariantCulture,
                   out id);
    }

    private static bool TryResolveMissingCoreWantedDirectly(
        string wantedId,
        Map? targetMap,
        HashSet<int>? reservedThingIds,
        out ILoadReferenceable? resolved,
        out bool isExhaustiveFlatDomain)
    {
        resolved = null;
        isExhaustiveFlatDomain = false;
        var game = Current.Game;
        if (game == null || string.IsNullOrEmpty(wantedId))
            return false;

        if (wantedId.StartsWith("LogEntry_", StringComparison.Ordinal))
        {
            isExhaustiveFlatDomain = true;
            if (!TryExtractPrefixedIntId(wantedId, "LogEntry_", out int logId))
                return false;
            var playEntries = game.playLog?.AllEntries;
            if (playEntries != null)
            {
                for (int i = 0; i < playEntries.Count; i++)
                {
                    var e = playEntries[i];
                    if (e != null && e.LogID == logId && string.Equals(e.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
                    {
                        resolved = e;
                        return true;
                    }
                }
            }
            var battles = game.battleLog?.Battles;
            if (battles != null)
            {
                for (int b = 0; b < battles.Count; b++)
                {
                    var entries = battles[b]?.Entries;
                    if (entries == null) continue;
                    for (int e = 0; e < entries.Count; e++)
                    {
                        var entry = entries[e];
                        if (entry != null && entry.LogID == logId && string.Equals(entry.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
                        {
                            resolved = entry;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        if (wantedId.StartsWith("Battle_", StringComparison.Ordinal))
        {
            isExhaustiveFlatDomain = true;
            var battles = game.battleLog?.Battles;
            if (battles != null)
            {
                for (int b = 0; b < battles.Count; b++)
                {
                    var battle = battles[b];
                    if (battle != null && string.Equals(battle.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
                    {
                        resolved = battle;
                        return true;
                    }
                }
            }
            return false;
        }

        if (wantedId.StartsWith("RelationshipRecord_", StringComparison.Ordinal))
        {
            isExhaustiveFlatDomain = true;
            if (TryExtractPrefixedIntId(wantedId, "RelationshipRecord_", out int relId) &&
                game.relationshipRecords?.Records is { } records &&
                records.TryGetValue(relId, out var rec) &&
                rec != null &&
                string.Equals(rec.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
            {
                resolved = rec;
                return true;
            }
            return false;
        }

        if (wantedId.StartsWith("Quest_", StringComparison.Ordinal))
        {
            isExhaustiveFlatDomain = true;
            if (!TryExtractPrefixedIntId(wantedId, "Quest_", out int questId))
                return false;
            var quests = game.questManager?.QuestsListForReading;
            if (quests != null)
            {
                for (int i = 0; i < quests.Count; i++)
                {
                    var q = quests[i];
                    if (q != null && q.id == questId && string.Equals(q.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
                    {
                        resolved = q;
                        return true;
                    }
                }
            }
            return false;
        }

        if (wantedId.StartsWith("Letter_", StringComparison.Ordinal))
        {
            isExhaustiveFlatDomain = true;
            if (!TryExtractPrefixedIntId(wantedId, "Letter_", out int letterId))
                return false;
            var letters = game.letterStack?.LettersListForReading;
            if (letters != null)
            {
                for (int i = 0; i < letters.Count; i++)
                {
                    var l = letters[i];
                    if (l != null && l.ID == letterId && string.Equals(l.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
                    {
                        resolved = l;
                        return true;
                    }
                }
            }
            return false;
        }

        if (wantedId.StartsWith("Map_", StringComparison.Ordinal))
        {
            isExhaustiveFlatDomain = true;
            var maps = game.Maps;
            if (maps != null)
            {
                for (int i = 0; i < maps.Count; i++)
                {
                    var m = maps[i];
                    if (m != null && string.Equals(m.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
                    {
                        resolved = m;
                        return true;
                    }
                }
            }
            if (targetMap != null && string.Equals(targetMap.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
            {
                resolved = targetMap;
                return true;
            }
            return false;
        }

        if (wantedId.StartsWith("Thing_", StringComparison.Ordinal) &&
            TryExtractThingIdNumber(wantedId, out int tid) &&
            (reservedThingIds == null || !reservedThingIds.Contains(tid)))
        {
            Pawn? recent = null;
            lock (RecentlyDespawnedLock)
            {
                RecentlyDespawnedPawns.TryGetValue(wantedId, out recent);
            }
            if (recent != null && !recent.Discarded && string.Equals(recent.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
            {
                resolved = recent;
                return true;
            }

            var maps = game.Maps;
            if (maps != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    var map = maps[m];
                    if (map == null || ReferenceEquals(map, targetMap))
                        continue;
                    if (TryFindLiveMapThingForCrossRef(map, tid, wantedId) is { } foundOnOtherMap)
                    {
                        resolved = foundOnOtherMap;
                        return true;
                    }
                }
            }

            if (game.World?.worldPawns is { } wp)
            {
                Pawn? SearchWpSet(HashSet<Pawn>? set)
                {
                    if (set == null) return null;
                    foreach (var p in set)
                    {
                        if (p != null && p.thingIDNumber == tid && string.Equals(p.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
                            return p;
                    }
                    return null;
                }

                var alive = WorldPawnsAliveSetField?.GetValue(wp) as HashSet<Pawn>;
                var mothballed = WorldPawnsMothballedSetField?.GetValue(wp) as HashSet<Pawn>;
                var dead = WorldPawnsDeadSetField?.GetValue(wp) as HashSet<Pawn>;
                if (alive != null || mothballed != null || dead != null)
                {
                    var wpFound = SearchWpSet(alive) ?? SearchWpSet(mothballed) ?? SearchWpSet(dead);
                    if (wpFound != null)
                    {
                        resolved = wpFound;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static Thing? TryFindLiveMapThingForCrossRef(Map? targetMap, int tid, string wantedId)
    {
        var allThings = targetMap?.listerThings?.AllThings;
        if (allThings == null)
            return null;
        Thing? exactCompressible = null;
        for (int i = 0; i < allThings.Count; i++)
        {
            var t = allThings[i];
            if (t == null || t.thingIDNumber != tid)
                continue;
            if (t.def?.saveCompressible != true)
                return t;
            if (exactCompressible == null && string.Equals(t.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
                exactCompressible = t;
        }
        return exactCompressible;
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
        var exposables = crossRefs.crossReferencingExposables;
        HashSet<string>? reservedLoadIds = null;
        HashSet<int>? reservedThingIds = null;
        if (exposables != null && exposables.Count > 0)
        {
            for (int i = 0; i < exposables.Count; i++)
            {
                if (exposables[i] is ILoadReferenceable lr)
                {
                    try
                    {
                        string id = lr.GetUniqueLoadID();
                        if (!string.IsNullOrEmpty(id))
                            (reservedLoadIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(id);
                    }
                    catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch11", ex); }
                    if (lr is Thing t)
                        (reservedThingIds ??= new HashSet<int>()).Add(t.thingIDNumber);
                }
            }
        }

        void TrySeed(ILoadReferenceable? obj)
        {
            if (obj == null) return;
            try
            {
                string id = obj.GetUniqueLoadID();
                if (!string.IsNullOrEmpty(id) && (reservedLoadIds == null || !reservedLoadIds.Contains(id)) && !byLoadId.ContainsKey(id))
                    byLoadId[id] = obj;
                if (obj is Thing t && t.def?.saveCompressible != true &&
                    (reservedThingIds == null || !reservedThingIds.Contains(t.thingIDNumber)) && !byThingId.ContainsKey(t.thingIDNumber))
                    byThingId[t.thingIDNumber] = obj;
            }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.CrossRef.Catch12", ex); }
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
            bool IsNegativelyCached(string id) =>
                CachedUnresolvableLoadIds.TryGetValue(id, out long negAtMs) &&
                nowMs >= negAtMs &&
                nowMs - negAtMs < NegativeCrossRefCacheTtlMs;

            // PLAY-03 Fast Path #2: Targeted O(K) seeding of ONLY the wanted loadIDs from the cached snapshot.
            bool SeedWantedFromCache()
            {
                bool anyMissing = false;
                foreach (string wantedId in ReusableWantedLoadIds)
                {
                    if ((reservedLoadIds != null && reservedLoadIds.Contains(wantedId)) || byLoadId.ContainsKey(wantedId))
                        continue;

                    if (CachedLiveByLoadId.TryGetValue(wantedId, out ILoadReferenceable? obj))
                    {
                        TrySeed(obj);
                        continue;
                    }

                    if (wantedId.StartsWith("Map_", StringComparison.Ordinal))
                    {
                        Map? resolvedMap = null;
                        var liveMaps = Current.Game?.Maps;
                        if (liveMaps != null)
                        {
                            for (int m = 0; m < liveMaps.Count; m++)
                            {
                                var cand = liveMaps[m];
                                if (cand != null && string.Equals(cand.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
                                {
                                    resolvedMap = cand;
                                    break;
                                }
                            }
                        }
                        if (resolvedMap == null && targetMap != null &&
                            string.Equals(targetMap.GetUniqueLoadID(), wantedId, StringComparison.Ordinal))
                        {
                            resolvedMap = targetMap;
                        }
                        if (resolvedMap != null)
                        {
                            TrySeed(resolvedMap);
                            TryCacheLiveObject(resolvedMap, domainKeys: null, overwriteExisting: true);
                            continue;
                        }
                    }

                    // Numeric suffixes are not unique across Scribe domains. A UnitGroup_1
                    // (or a Quest_1) is never satisfied by a Thing with ID 1.
                    if (wantedId.StartsWith("Thing_", StringComparison.Ordinal) &&
                        TryExtractThingIdNumber(wantedId, out int tid) &&
                        (reservedThingIds == null || !reservedThingIds.Contains(tid)))
                    {
                        if (CachedLiveByThingId.TryGetValue(tid, out ILoadReferenceable? byTidObj))
                        {
                            TrySeed(byTidObj);
                            continue;
                        }
                        if (TryFindLiveMapThingForCrossRef(targetMap, tid, wantedId) is { } liveMapThing)
                        {
                            TrySeed(liveMapThing);
                            TryCacheLiveObject(liveMapThing, domainKeys: null, overwriteExisting: true);
                            continue;
                        }
                    }

                    if (!IsNegativelyCached(wantedId))
                        anyMissing = true;
                }
                return anyMissing;
            }

            // Two-tier live resolver: resolve non-core mod ILoadReferenceable instances
            // (both single Scribe_References and list Scribe_Collections) via ComponentReferences
            // BEFORE deciding whether a full Tier-1 world rescan is warranted. Do NOT cache deep-scribed
            // ComponentReferences targets in CachedLiveByLoadId, because refreshing their owning
            // GameComponent/WorldComponent/MapComponent replaces the owner's collection instances in place.
            void ResolveNonCoreWanted()
            {
                if (Current.Game is not { } live)
                    return;

                if (WantedIdsReadField?.GetValue(crossRefs.loadIDs) is System.Collections.IDictionary singles)
                {
                    foreach (object? record in singles.Values)
                    {
                        if (record == null || IdRecordTargetLoadIdField?.GetValue(record) is not string id ||
                            !ReusableWantedLoadIds.Contains(id) ||
                            (reservedLoadIds != null && reservedLoadIds.Contains(id)) ||
                            byLoadId.ContainsKey(id) ||
                            IsNegativelyCached(id) ||
                            IdRecordTargetTypeField?.GetValue(record) is not Type type || !IsNonCoreModType(type))
                            continue;

                        TrySeed(ComponentReferences.Resolve(live, targetMap, type, id));
                    }
                }

                if (WantedIdListsReadField?.GetValue(crossRefs.loadIDs) is System.Collections.IDictionary listMap &&
                    IdListRecordTargetLoadIdsField != null)
                {
                    foreach (System.Collections.DictionaryEntry entry in listMap)
                    {
                        if (entry.Key == null || entry.Value == null)
                            continue;
                        if (IdListRecordTargetLoadIdsField.GetValue(entry.Value) is not List<string> targetIds ||
                            targetIds.Count == 0)
                            continue;

                        Type keyType = entry.Key.GetType();
                        Type elemType = typeof(ILoadReferenceable);
                        bool hasExplicitType = false;
                        if (keyType.IsGenericType)
                        {
                            Type[] gArgs = keyType.GetGenericArguments();
                            if (gArgs.Length == 1)
                            {
                                if (!IsNonCoreModType(gArgs[0]))
                                    continue;
                                elemType = gArgs[0];
                                hasExplicitType = true;
                            }
                        }

                        for (int i = 0; i < targetIds.Count; i++)
                        {
                            string id = targetIds[i];
                            if (string.IsNullOrEmpty(id) || id == "null" ||
                                !ReusableWantedLoadIds.Contains(id) ||
                                (reservedLoadIds != null && reservedLoadIds.Contains(id)) ||
                                byLoadId.ContainsKey(id) ||
                                IsNegativelyCached(id))
                                continue;

                            if (!hasExplicitType && IsKnownCoreLoadIdPrefix(id))
                                continue;

                            TrySeed(ComponentReferences.Resolve(live, targetMap, elemType, id));
                        }
                    }
                }
            }

            static bool IsKnownCoreLoadIdPrefix(string id) =>
                id.StartsWith("Thing_", StringComparison.Ordinal) ||
                id.StartsWith("Map_", StringComparison.Ordinal) ||
                id.StartsWith("WorldObject_", StringComparison.Ordinal) ||
                id.StartsWith("Faction_", StringComparison.Ordinal) ||
                id.StartsWith("Ideo_", StringComparison.Ordinal) ||
                id.StartsWith("Precept_", StringComparison.Ordinal) ||
                id.StartsWith("Lord_", StringComparison.Ordinal) ||
                id.StartsWith("Zone_", StringComparison.Ordinal) ||
                id.StartsWith("Area_", StringComparison.Ordinal) ||
                id.StartsWith("Plan_", StringComparison.Ordinal) ||
                id.StartsWith("StorageGroup_", StringComparison.Ordinal) ||
                id.StartsWith("Bill_", StringComparison.Ordinal) ||
                id.StartsWith("Gene_", StringComparison.Ordinal) ||
                id.StartsWith("Hediff_", StringComparison.Ordinal) ||
                id.StartsWith("Quest_", StringComparison.Ordinal) ||
                id.StartsWith("Battle_", StringComparison.Ordinal) ||
                id.StartsWith("LogEntry_", StringComparison.Ordinal) ||
                id.StartsWith("Letter_", StringComparison.Ordinal) ||
                id.StartsWith("PassingShip_", StringComparison.Ordinal) ||
                id.StartsWith("TransportShip_", StringComparison.Ordinal);

            bool HasUnresolvedNonNegativeWanted()
            {
                foreach (string wantedId in ReusableWantedLoadIds)
                {
                    if ((reservedLoadIds != null && reservedLoadIds.Contains(wantedId)) ||
                        byLoadId.ContainsKey(wantedId) ||
                        IsNegativelyCached(wantedId))
                        continue;
                    return true;
                }
                return false;
            }

            void ResolveCoreWantedDirectly()
            {
                foreach (string wantedId in ReusableWantedLoadIds)
                {
                    if ((reservedLoadIds != null && reservedLoadIds.Contains(wantedId)) ||
                        byLoadId.ContainsKey(wantedId) ||
                        IsNegativelyCached(wantedId))
                        continue;

                    if (TryResolveMissingCoreWantedDirectly(wantedId, targetMap, reservedThingIds, out ILoadReferenceable? directObj, out bool exhaustiveFlat))
                    {
                        TrySeed(directObj);
                        TryCacheLiveObject(directObj, domainKeys: null, overwriteExisting: true);
                    }
                    else if (exhaustiveFlat)
                    {
                        if (CachedUnresolvableLoadIds.Count >= MaxNegativeCrossRefCacheEntries)
                            CachedUnresolvableLoadIds.Clear();
                        CachedUnresolvableLoadIds[wantedId] = nowMs;
                    }
                }
            }

            bool anyMissing = SeedWantedFromCache();
            if (anyMissing)
            {
                ResolveNonCoreWanted();
                anyMissing = HasUnresolvedNonNegativeWanted();
            }
            if (anyMissing)
            {
                ResolveCoreWantedDirectly();
                anyMissing = HasUnresolvedNonNegativeWanted();
            }

            if (anyMissing && !rebuiltThisCall &&
                nowMs - _cachedLiveBuiltAtMs >= LiveCrossRefCacheTtlMs)
            {
                RebuildLiveCrossReferenceCache(targetMap, nowMs);
                rebuiltThisCall = true;
                anyMissing = SeedWantedFromCache();
                if (anyMissing)
                {
                    ResolveNonCoreWanted();
                    anyMissing = HasUnresolvedNonNegativeWanted();
                }
            }

            if (rebuiltThisCall && anyMissing)
            {
                foreach (string wantedId in ReusableWantedLoadIds)
                {
                    if ((reservedLoadIds != null && reservedLoadIds.Contains(wantedId)) || byLoadId.ContainsKey(wantedId))
                        continue;
                    if (CachedUnresolvableLoadIds.Count >= MaxNegativeCrossRefCacheEntries)
                        CachedUnresolvableLoadIds.Clear();
                    CachedUnresolvableLoadIds[wantedId] = nowMs;
                }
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
            if ((reservedLoadIds == null || !reservedLoadIds.Contains(kv.Key)) && !byLoadId.ContainsKey(kv.Key))
                byLoadId[kv.Key] = kv.Value;
        }
        foreach (var kv in CachedLiveByThingId)
        {
            if ((reservedThingIds == null || !reservedThingIds.Contains(kv.Key)) && !byThingId.ContainsKey(kv.Key))
                byThingId[kv.Key] = kv.Value;
        }
    }

    internal readonly record struct ScribeLoadTimingSnapshot(
        long LoadCalls,
        long ElementRefreshCalls,
        long DirectoryBuildCount,
        double LastXmlParseMs,
        double LastLoadVarsMs,
        double LastDirSeedMs,
        double LastCrossRefSanitizeMs,
        double LastFinalizeMs,
        double LastTotalMs,
        double DirSeedP95Ms,
        double DirSeedMaxMs,
        double TotalP95Ms,
        double TotalMaxMs,
        long LastAllocBytes,
        long PeakAllocBytes);

    private const int TimingRingSize = 64;
    private static readonly double[] _dirSeedSamples = new double[TimingRingSize];
    private static readonly double[] _totalLoadSamples = new double[TimingRingSize];
    private static int _timingSampleWriteIdx;
    private static int _timingSampleCount;
    private static long _scribeLoadCalls;
    private static long _scribeElementRefreshCalls;
    private static long _scribeDirBuildCount;
    private static double _lastXmlParseMs;
    private static double _lastLoadVarsMs;
    private static double _lastDirSeedMs;
    private static double _lastCrossRefSanitizeMs;
    private static double _lastFinalizeMs;
    private static double _lastTotalMs;
    private static double _dirSeedMaxMs;
    private static double _totalMaxMs;
    private static long _lastAllocBytes;
    private static long _peakAllocBytes;

    internal static void ResetScribeTimingDiagnostics()
    {
        Array.Clear(_dirSeedSamples, 0, _dirSeedSamples.Length);
        Array.Clear(_totalLoadSamples, 0, _totalLoadSamples.Length);
        _timingSampleWriteIdx = 0;
        _timingSampleCount = 0;
        _scribeLoadCalls = 0;
        _scribeElementRefreshCalls = 0;
        _scribeDirBuildCount = 0;
        _lastXmlParseMs = 0;
        _lastLoadVarsMs = 0;
        _lastDirSeedMs = 0;
        _lastCrossRefSanitizeMs = 0;
        _lastFinalizeMs = 0;
        _lastTotalMs = 0;
        _dirSeedMaxMs = 0;
        _totalMaxMs = 0;
        _lastAllocBytes = 0;
        _peakAllocBytes = 0;
    }

    private static void RecordScribeTiming(
        bool isElementRefresh,
        double xmlParseMs,
        double loadVarsMs,
        double dirSeedMs,
        double crossRefSanitizeMs,
        double finalizeMs,
        double totalMs,
        long allocBytes,
        long dirBuildDelta)
    {
        if (isElementRefresh) _scribeElementRefreshCalls++;
        else _scribeLoadCalls++;

        if (dirBuildDelta > 0) _scribeDirBuildCount += dirBuildDelta;
        _lastXmlParseMs = xmlParseMs;
        _lastLoadVarsMs = loadVarsMs;
        _lastDirSeedMs = dirSeedMs;
        _lastCrossRefSanitizeMs = crossRefSanitizeMs;
        _lastFinalizeMs = finalizeMs;
        _lastTotalMs = totalMs;
        if (dirSeedMs > _dirSeedMaxMs) _dirSeedMaxMs = dirSeedMs;
        if (totalMs > _totalMaxMs) _totalMaxMs = totalMs;
        _lastAllocBytes = allocBytes;
        if (allocBytes > _peakAllocBytes) _peakAllocBytes = allocBytes;

        _dirSeedSamples[_timingSampleWriteIdx] = dirSeedMs;
        _totalLoadSamples[_timingSampleWriteIdx] = totalMs;
        _timingSampleWriteIdx = (_timingSampleWriteIdx + 1) % TimingRingSize;
        if (_timingSampleCount < TimingRingSize) _timingSampleCount++;
    }

    private static double ComputeP95(double[] ring, int count)
    {
        if (count <= 0) return 0;
        Span<double> scratch = stackalloc double[TimingRingSize];
        for (int i = 0; i < count; i++)
            scratch[i] = ring[i];
        var slice = scratch.Slice(0, count);
        slice.Sort();
        int idx = Math.Clamp((int)Math.Ceiling(count * 0.95) - 1, 0, count - 1);
        return slice[idx];
    }

    internal static ScribeLoadTimingSnapshot GetScribeTimingSnapshot() =>
        new(
            _scribeLoadCalls,
            _scribeElementRefreshCalls,
            _scribeDirBuildCount,
            _lastXmlParseMs,
            _lastLoadVarsMs,
            _lastDirSeedMs,
            _lastCrossRefSanitizeMs,
            _lastFinalizeMs,
            _lastTotalMs,
            ComputeP95(_dirSeedSamples, _timingSampleCount),
            _dirSeedMaxMs,
            ComputeP95(_totalLoadSamples, _timingSampleCount),
            _totalMaxMs,
            _lastAllocBytes,
            _peakAllocBytes);
}
