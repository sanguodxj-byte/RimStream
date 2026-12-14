using System.Reflection;
using System.Xml;
using HarmonyLib;
using RimStream.Core;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimStream.Mirror;

/// <summary>
/// Harmony guards enabling mod-tolerant Scribe deserialization, cross-mod shortHash recovery,
/// post-load null pruning, clean exit teardown, and degraded UI/render exception containment
/// strictly scoped to Mirror Client snapshot loading / incremental sync / live mirror gameplay.
/// Never patches open generic methods and never interferes with single-player or Host saves.
/// </summary>
public static class TolerantMirrorScribePatches
{
    private static int _scopeDepth;
    private static long _lastDegradedWarnMs;

    private static readonly FieldInfo? MapLoadedFullThingsField = AccessTools.Field(typeof(Map), "loadedFullThings");
    private static readonly FieldInfo? IdeoPreceptsField = AccessTools.Field(typeof(Ideo), "precepts");
    private static readonly FieldInfo? QuestAllField = AccessTools.Field(typeof(QuestManager), "allQuests");
    private static readonly FieldInfo? QuestActiveField = AccessTools.Field(typeof(QuestManager), "activeQuests");
    private static readonly FieldInfo? QuestHistoricalField = AccessTools.Field(typeof(QuestManager), "historicalQuests");
    private static readonly FieldInfo? ScenarioPartsField = AccessTools.Field(typeof(Scenario), "parts");
    private static readonly FieldInfo? DesignationSaveListField = AccessTools.Field(typeof(DesignationManager), "saveDesignations");
    private static readonly FieldInfo? CrossRefDirField = AccessTools.Field(typeof(CrossRefHandler), "loadedObjectDirectory");
    private static readonly FieldInfo? DirByLoadIdField = AccessTools.Field(typeof(LoadedObjectDirectory), "allObjectsByLoadID");
    private static readonly FieldInfo? WantedIdsReadField = AccessTools.Field(typeof(LoadIDsWantedBank), "idsRead");
    private static readonly FieldInfo? WantedIdListsReadField = AccessTools.Field(typeof(LoadIDsWantedBank), "idListsRead");
    private static readonly Type? IdRecordType = typeof(LoadIDsWantedBank).GetNestedType("IdRecord", BindingFlags.NonPublic);
    private static readonly FieldInfo? IdRecordTargetLoadIdField = IdRecordType?.GetField("targetLoadID", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly Type? IdListRecordType = typeof(LoadIDsWantedBank).GetNestedType("IdListRecord", BindingFlags.NonPublic);
    private static readonly FieldInfo? IdListRecordTargetLoadIdsField = IdListRecordType?.GetField("targetLoadIDs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo? SaveablesToPostLoadField = AccessTools.Field(typeof(PostLoadIniter), "saveablesToPostLoad");

    public static bool IsTolerantMirrorScribeActive =>
        MirrorWorldBootstrap.IsMirrorWorldLoading || Volatile.Read(ref _scopeDepth) > 0;

    private sealed class ScribeScope : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.Decrement(ref _scopeDepth);
        }
    }

    public static IDisposable EnterMirrorScribeScope()
    {
        Interlocked.Increment(ref _scopeDepth);
        return new ScribeScope();
    }

    public static void ApplyAll(Harmony harmony)
    {
        // Wire pure-.NET hooks into ThingScribeSerializer so SyncChecks stays decoupled from Mirror/Harmony.
        ThingScribeSerializer.ClientXmlSanitizerHook = static xml =>
        {
            if (!MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorSurrogateDefRegistry.HasActiveCatalog)
                return xml;
            return MirrorXmlSanitizer.SanitizeXmlString(xml, MirrorSurrogateDefRegistry.CreateSanitizerContext(), out _);
        };
        ThingScribeSerializer.ClientScribeScopeHook = static () =>
            MirrorWorldBootstrap.IsCurrentGameMirror ? EnterMirrorScribeScope() : null;

        // 1. Missing Def resolution & silent removal (zero "Could not load reference to..." errors)
        var backCompatDefName = AccessTools.Method(typeof(BackCompatibility), nameof(BackCompatibility.BackCompatibleDefName),
            new[] { typeof(Type), typeof(string), typeof(bool), typeof(XmlNode) });
        if (backCompatDefName != null)
            harmony.Patch(backCompatDefName, prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(BackCompatibleDefName_Prefix)));

        var wasDefRemoved = AccessTools.Method(typeof(BackCompatibility), nameof(BackCompatibility.WasDefRemoved),
            new[] { typeof(string), typeof(Type) });
        if (wasDefRemoved != null)
            harmony.Patch(wasDefRemoved, prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(WasDefRemoved_Prefix)));

        // 2. Missing C# Class resolution
        var getBackCompatType = AccessTools.Method(typeof(BackCompatibility), nameof(BackCompatibility.GetBackCompatibleType),
            new[] { typeof(Type), typeof(string), typeof(XmlNode) });
        if (getBackCompatType != null)
            harmony.Patch(getBackCompatType, prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(GetBackCompatibleType_Prefix)));

        // 3. BodyPart fallback for custom alien BodyDefs missing on Client
        var bodyPartFromNode = AccessTools.Method(typeof(ScribeExtractor), nameof(ScribeExtractor.BodyPartFromNode),
            new[] { typeof(XmlNode), typeof(string), typeof(BodyPartRecord) });
        if (bodyPartFromNode != null)
            harmony.Patch(bodyPartFromNode, prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(BodyPartFromNode_Prefix)));

        // 4. ShortHash fallback for compressed Things & Terrains
        var thingShortHash = AccessTools.Method(typeof(BackCompatibility), nameof(BackCompatibility.BackCompatibleThingDefWithShortHash_Force),
            new[] { typeof(ushort), typeof(int), typeof(int) });
        if (thingShortHash != null)
            harmony.Patch(thingShortHash, postfix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(BackCompatibleThingShortHash_Postfix)));

        var terrainShortHash = AccessTools.Method(typeof(BackCompatibility), nameof(BackCompatibility.BackCompatibleTerrainWithShortHash),
            new[] { typeof(ushort) });
        if (terrainShortHash != null)
            harmony.Patch(terrainShortHash, postfix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(BackCompatibleTerrainShortHash_Postfix)));

        // 5. Suppress vanilla ModMismatch dialog during mirror snapshot load
        var mismatchDialogs = AccessTools.Method(typeof(ScribeMetaHeaderUtility), nameof(ScribeMetaHeaderUtility.TryCreateDialogsForVersionMismatchWarnings),
            new[] { typeof(Action) });
        if (mismatchDialogs != null)
            harmony.Patch(mismatchDialogs, prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(SuppressModMismatchDialog_Prefix)));

        // 6. Post-load null cleanup & missing PawnKind safety before Map.FinalizeLoading
        // (Game.FinalizeInit Prefix is dispatched via MirrorClientPatches's single Game.FinalizeInit patch)
        var mapFinalizeLoading = AccessTools.Method(typeof(Map), nameof(Map.FinalizeLoading));
        if (mapFinalizeLoading != null)
            harmony.Patch(mapFinalizeLoading, prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(Map_FinalizeLoading_Prefix)));

        // 7. Clean up surrogate Defs when leaving back to Main Menu
        var goToMainMenu = AccessTools.Method(typeof(GenScene), nameof(GenScene.GoToMainMenu));
        if (goToMainMenu != null)
            harmony.Patch(goToMainMenu, prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(GenScene_GoToMainMenu_Prefix)));

        // 8. Show clean placeholder inspect badge on missing-mod Things
        var getInspectString = AccessTools.Method(typeof(Thing), nameof(Thing.GetInspectString));
        if (getInspectString != null)
            harmony.Patch(getInspectString, postfix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(Thing_GetInspectString_Postfix)));

        // 9. Degraded UI/Render resilience for surrogate entities (active ONLY when Current.Game is Mirror with active catalog)
        var doTabs = AccessTools.Method(typeof(InspectPaneUtility), "DoTabs", new[] { typeof(IInspectPane) });
        if (doTabs != null)
            harmony.Patch(doTabs, finalizer: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(SuppressMirrorRenderException_Finalizer)));

        // PLAY-16: Scrub null gizmos yielded by third-party Mods BEFORE GizmoGridDrawer.DrawGizmoGrid's
        // SortStable(SortByOrder) runs (DrawGizmoGridFor swallows the NRE internally and aborts the gizmo bar),
        // while keeping the degraded surrogate render Finalizer on the same single patch site.
        var drawGizmoGrid = AccessTools.DeclaredMethod(typeof(GizmoGridDrawer), nameof(GizmoGridDrawer.DrawGizmoGrid));
        if (drawGizmoGrid != null)
        {
            harmony.Patch(
                drawGizmoGrid,
                prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(GizmoGridDrawer_DrawGizmoGrid_Prefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(SuppressMirrorRenderException_Finalizer)));
        }

        var renderPawnAt = AccessTools.Method(typeof(PawnRenderer), nameof(PawnRenderer.RenderPawnAt));
        if (renderPawnAt != null)
            harmony.Patch(renderPawnAt, finalizer: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(SuppressMirrorRenderException_Finalizer)));

        // 10. Scrub unresolvable Scribe cross-references and isolate PostLoadInit exceptions in tolerant mode
        var resolveRefs = AccessTools.Method(typeof(CrossRefHandler), nameof(CrossRefHandler.ResolveAllCrossReferences));
        if (resolveRefs != null)
            harmony.Patch(resolveRefs, prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(CrossRefHandler_ResolveAllCrossReferences_Prefix)));

        var postLoadInits = AccessTools.Method(typeof(PostLoadIniter), nameof(PostLoadIniter.DoAllPostLoadInits));
        if (postLoadInits != null)
            harmony.Patch(postLoadInits, prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(PostLoadIniter_DoAllPostLoadInits_Prefix)));

        // 11. Reuse already-live singleton IExposable sub-objects during in-place Exposable refreshes (on both Host & Client)
        // so third-party singletons (e.g. OberoniaAurea OAInteractHandler, PLAMilira_Faction_Handler) do not throw
        // "Instance is not null when constructing" and null out their live fields.
        var createInstance = AccessTools.Method(typeof(ScribeExtractor), "CreateInstance", new[] { typeof(Type), typeof(object[]) });
        if (createInstance != null)
            harmony.Patch(createInstance, prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(ScribeExtractor_CreateInstance_Prefix)) { priority = Priority.First });
    }

    [HarmonyPriority(Priority.First)]
    private static bool ScribeExtractor_CreateInstance_Prefix(Type type, object[] ctorArgs, ref IExposable? __result)
    {
        if (!ThingScribeSerializer.IsInPlaceExposableRefreshActive)
            return true;
        if (ThingScribeSerializer.TryResolveLiveSingletonExposable(type, ctorArgs, out IExposable? existing) && existing != null)
        {
            __result = existing;
            return false;
        }
        return true;
    }

    private static bool BackCompatibleDefName_Prefix(Type defType, string defName, ref string __result)
    {
        if (!IsTolerantMirrorScribeActive || defType == null || string.IsNullOrEmpty(defName) || defName == "null")
            return true;

        if (GenDefDatabase.GetDefSilentFail(defType, defName, specialCaseForSoundDefs: false) != null)
            return true;

        if (MirrorSurrogateDefRegistry.TryResolveMissingDefName(defType, defName, out string resolved))
        {
            __result = resolved;
            return false;
        }
        return true;
    }

    private static bool WasDefRemoved_Prefix(ref bool __result)
    {
        if (!IsTolerantMirrorScribeActive) return true;
        __result = true;
        return false;
    }

    private static bool GetBackCompatibleType_Prefix(Type baseType, string providedClassName, XmlNode? node, ref Type? __result)
    {
        if (!IsTolerantMirrorScribeActive || string.IsNullOrEmpty(providedClassName))
            return true;

        if (GenTypes.GetTypeInAnyAssembly(providedClassName) != null)
            return true;

        string? resolvedName = MirrorSurrogateDefRegistry.ResolveMissingClassForXml(
            providedClassName,
            node?.ParentNode?.Name,
            node?["def"]?.InnerText?.Trim());
        if (!string.IsNullOrEmpty(resolvedName))
        {
            var mapped = GenTypes.GetTypeInAnyAssembly(resolvedName);
            if (mapped != null)
            {
                __result = mapped;
                return false;
            }
        }

        if (baseType != null)
        {
            if (typeof(Pawn).IsAssignableFrom(baseType)) { __result = typeof(Pawn); return false; }
            if (typeof(Apparel).IsAssignableFrom(baseType)) { __result = typeof(Apparel); return false; }
            if (typeof(Plant).IsAssignableFrom(baseType)) { __result = typeof(Plant); return false; }
            if (typeof(Filth).IsAssignableFrom(baseType)) { __result = typeof(Filth); return false; }
            if (typeof(Building).IsAssignableFrom(baseType)) { __result = typeof(Building); return false; }
            if (typeof(Thing).IsAssignableFrom(baseType)) { __result = typeof(ThingWithComps); return false; }
            if (typeof(Hediff).IsAssignableFrom(baseType)) { __result = typeof(Hediff); return false; }
            if (typeof(WorldObject).IsAssignableFrom(baseType)) { __result = typeof(WorldObject); return false; }
        }

        return true;
    }

    private static bool BodyPartFromNode_Prefix(XmlNode? node, BodyPartRecord? defaultValue, ref BodyPartRecord? __result)
    {
        if (!IsTolerantMirrorScribeActive) return true;
        if (node == null)
        {
            __result = defaultValue;
            return false;
        }
        XmlAttribute? isNull = node.Attributes?["IsNull"];
        if (isNull != null && isNull.Value.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            __result = null;
            return false;
        }

        string? bodyName = node["body"]?.InnerText?.Trim();
        var bodyDef = string.IsNullOrEmpty(bodyName) ? null : DefDatabase<BodyDef>.GetNamedSilentFail(bodyName);
        if (bodyDef == null)
        {
            __result = null;
            return false;
        }

        string? idxText = node["index"]?.InnerText?.Trim();
        if (!int.TryParse(idxText, out int idx) || idx < 0 || idx >= bodyDef.AllParts.Count)
        {
            __result = null;
            return false;
        }

        return true;
    }

    private static void BackCompatibleThingShortHash_Postfix(ushort hash, ref ThingDef? __result)
    {
        if (__result != null || hash == 0 || !IsTolerantMirrorScribeActive) return;
        if (MirrorSurrogateDefRegistry.TryLookupHostShortHashDefName(SurrogateDefKind.Thing, hash, out string defName))
            __result = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
    }

    private static void BackCompatibleTerrainShortHash_Postfix(ushort hash, ref TerrainDef? __result)
    {
        if (__result != null || hash == 0 || !IsTolerantMirrorScribeActive) return;
        if (MirrorSurrogateDefRegistry.TryLookupHostShortHashDefName(SurrogateDefKind.Terrain, hash, out string defName))
            __result = DefDatabase<TerrainDef>.GetNamedSilentFail(defName);
    }

    private static bool SuppressModMismatchDialog_Prefix(ref bool __result)
    {
        if (!MirrorWorldBootstrap.IsMirrorWorldLoading) return true;
        __result = false;
        return false;
    }

    private static void Map_FinalizeLoading_Prefix(Map __instance)
    {
        if (!MirrorWorldBootstrap.IsMirrorWorldLoading || __instance == null) return;
        PruneMapBeforeFinalize(__instance);
    }

    internal static void OnBeforeGameFinalizeInit(Game __instance)
    {
        if (!MirrorWorldBootstrap.IsMirrorWorldLoading || __instance == null) return;
        PruneGameAfterLoad(__instance);
    }

    internal static int ScrubNullGizmosInPlace(ref IEnumerable<Gizmo>? gizmos)
    {
        if (gizmos == null)
        {
            gizmos = Array.Empty<Gizmo>();
            return 0;
        }

        if (gizmos is IList<Gizmo> list && !list.IsReadOnly)
        {
            int removed = 0;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i] == null)
                {
                    list.RemoveAt(i);
                    removed++;
                }
            }
            return removed;
        }

        bool hasNull = false;
        foreach (var g in gizmos)
        {
            if (g == null)
            {
                hasNull = true;
                break;
            }
        }
        if (!hasNull)
            return 0;

        var cleaned = new List<Gizmo>();
        int dropped = 0;
        foreach (var g in gizmos)
        {
            if (g != null) cleaned.Add(g);
            else dropped++;
        }
        gizmos = cleaned;
        return dropped;
    }

    private static void GizmoGridDrawer_DrawGizmoGrid_Prefix(ref IEnumerable<Gizmo>? gizmos)
    {
        ScrubNullGizmosInPlace(ref gizmos);
    }

    private static void GenScene_GoToMainMenu_Prefix()
    {
        if (MirrorWorldBootstrap.IsMirrorWorldLoading || MirrorWorldBootstrap.IsCurrentGameMirror ||
            MirrorSurrogateDefRegistry.ActiveSurrogateCount > 0 ||
            MirrorSurrogateDefRegistry.HasActiveCatalog ||
            RimStreamSession.IsMirrorClient)
        {
            MirrorWorldBootstrap.ClearMirrorGameBinding();
            MirrorSurrogateDefRegistry.ClearAll();
            if (RimStreamSession.IsMirrorClient)
                RimStreamSession.StopAll();
            else if (MirrorWorldBootstrap.IsMirrorWorldLoading)
                MirrorWorldBootstrap.ResetSession();
        }
    }

    private static void Thing_GetInspectString_Postfix(Thing __instance, ref string __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || __instance?.def == null) return;
        if (!MirrorSurrogateDefRegistry.IsSurrogate(__instance.def)) return;
        string badge = "RimStream_MissingModPlaceholder".Translate();
        __result = string.IsNullOrEmpty(__result) ? badge : __result + "\n" + badge;
    }

    private static Exception? SuppressMirrorRenderException_Finalizer(Exception? __exception)
    {
        if (__exception == null) return null;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorSurrogateDefRegistry.HasActiveCatalog)
            return __exception;

        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastDegradedWarnMs) > 5000)
        {
            Volatile.Write(ref _lastDegradedWarnMs, now);
            Log.Warning($"[RimStream.Mirror] Contained degraded placeholder UI/render exception: {__exception.GetType().Name}: {__exception.Message}");
        }
        return null;
    }

    private static bool CrossRefHandler_ResolveAllCrossReferences_Prefix(CrossRefHandler __instance)
    {
        if (!IsTolerantMirrorScribeActive || __instance == null)
            return true;

        ThingScribeSerializer.PrepareCrossReferencingExposablesBeforeFinalize(__instance);
        if (!MirrorSurrogateDefRegistry.HasActiveCatalog)
            return true;

        try
        {
            var knownIds = new HashSet<string>(StringComparer.Ordinal) { "null" };
            var dir = CrossRefDirField?.GetValue(__instance);
            if (dir != null && DirByLoadIdField?.GetValue(dir) is System.Collections.IDictionary existingById)
            {
                foreach (var k in existingById.Keys)
                {
                    if (k is string s && !string.IsNullOrEmpty(s))
                        knownIds.Add(s);
                }
            }

            var exposables = __instance.crossReferencingExposables;
            for (int i = 0; i < exposables.Count; i++)
            {
                if (exposables[i] is ILoadReferenceable lr)
                {
                    try
                    {
                        string id = lr.GetUniqueLoadID();
                        if (!string.IsNullOrEmpty(id)) knownIds.Add(id);
                    }
                    catch { }
                }
            }

            var bank = __instance.loadIDs;
            if (bank == null) return true;

            if (IdRecordTargetLoadIdField != null &&
                WantedIdsReadField?.GetValue(bank) is System.Collections.IDictionary idsRead &&
                idsRead.Count > 0)
            {
                var keysToFix = new List<object>();
                foreach (System.Collections.DictionaryEntry entry in idsRead)
                {
                    if (entry.Value == null) continue;
                    string? targetId = IdRecordTargetLoadIdField.GetValue(entry.Value) as string;
                    if (!string.IsNullOrEmpty(targetId) && !knownIds.Contains(targetId))
                        keysToFix.Add(entry.Key);
                }
                for (int i = 0; i < keysToFix.Count; i++)
                {
                    object key = keysToFix[i];
                    object? boxed = idsRead[key];
                    if (boxed == null) continue;
                    IdRecordTargetLoadIdField.SetValue(boxed, "null");
                    idsRead[key] = boxed;
                }
            }

            if (IdListRecordTargetLoadIdsField != null &&
                WantedIdListsReadField?.GetValue(bank) is System.Collections.IDictionary idListsRead &&
                idListsRead.Count > 0)
            {
                foreach (System.Collections.DictionaryEntry entry in idListsRead)
                {
                    if (entry.Value == null) continue;
                    if (IdListRecordTargetLoadIdsField.GetValue(entry.Value) is not List<string> targetList)
                        continue;
                    for (int i = 0; i < targetList.Count; i++)
                    {
                        string id = targetList[i];
                        if (!string.IsNullOrEmpty(id) && !knownIds.Contains(id))
                            targetList[i] = "null";
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Mirror] Tolerant CrossRef scrub warning: {ex.Message}");
        }
        return true;
    }

    private static bool PostLoadIniter_DoAllPostLoadInits_Prefix(PostLoadIniter __instance)
    {
        if (!IsTolerantMirrorScribeActive || __instance == null)
            return true;
        if (SaveablesToPostLoadField?.GetValue(__instance) is not HashSet<IExposable> saveables)
            return true;

        Scribe.mode = LoadSaveMode.PostLoadInit;
        foreach (IExposable item in saveables)
        {
            if (item == null) continue;
            try
            {
                Scribe.loader.curParent = item;
                Scribe.loader.curPathRelToParent = null;
                item.ExposeData();
            }
            catch (Exception ex)
            {
                long now = Environment.TickCount64;
                if (now - Volatile.Read(ref _lastDegradedWarnMs) > 5000)
                {
                    Volatile.Write(ref _lastDegradedWarnMs, now);
                    Log.Warning($"[RimStream.Mirror] Tolerant PostLoadInit skip on {item.GetType().Name}: {ex.Message}");
                }
            }
        }
        __instance.Clear();
        Scribe.loader.curParent = null;
        Scribe.loader.curPathRelToParent = null;
        Scribe.mode = LoadSaveMode.Inactive;
        return false;
    }

    internal static void PruneMapBeforeFinalize(Map map)
    {
        try
        {
            map.components?.RemoveAll(static c => c == null);
            if (map.designationManager != null && DesignationSaveListField?.GetValue(map.designationManager) is List<Designation> saveDesignations)
                saveDesignations.RemoveAll(static d => d == null || d.def == null);

            if (MapLoadedFullThingsField?.GetValue(map) is List<Thing> loaded)
            {
                loaded.RemoveAll(static t => t == null || t.def == null);
                for (int i = 0; i < loaded.Count; i++)
                {
                    if (loaded[i] is Pawn pawn)
                        SanitizePawn(pawn);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Mirror] Map pre-finalize cleanup warning: {ex.Message}");
        }
    }

    internal static void PruneGameAfterLoad(Game game)
    {
        try
        {
            game.components?.RemoveAll(static c => c == null);
            game.World?.components?.RemoveAll(static c => c == null);

            if (game.Scenario != null && ScenarioPartsField?.GetValue(game.Scenario) is List<ScenPart> scenParts)
                scenParts.RemoveAll(static p => p == null || p.def == null);

            if (game.questManager != null)
            {
                (QuestAllField?.GetValue(game.questManager) as List<Quest>)?.RemoveAll(static q => q == null);
                (QuestActiveField?.GetValue(game.questManager) as List<Quest>)?.RemoveAll(static q => q == null);
                (QuestHistoricalField?.GetValue(game.questManager) as List<Quest>)?.RemoveAll(static q => q == null);
                game.questManager.questsInDisplayOrder?.RemoveAll(static q => q == null);
            }

            var worldObjects = game.World?.worldObjects?.AllWorldObjects;
            worldObjects?.RemoveAll(static w => w == null || w.def == null);

            var ideos = game.World?.ideoManager?.IdeosListForReading;
            if (ideos != null)
            {
                for (int i = 0; i < ideos.Count; i++)
                {
                    var ideo = ideos[i];
                    if (ideo == null) continue;
                    ideo.memes?.RemoveAll(static m => m == null);
                    if (IdeoPreceptsField?.GetValue(ideo) is List<Precept> precepts)
                        precepts.RemoveAll(static p => p == null || p.def == null);
                }
            }

            NormalizeFactionRandomKeys(game.World?.factionManager);

            var worldPawns = game.World?.worldPawns?.AllPawnsAliveOrDead;
            if (worldPawns != null)
            {
                foreach (var wp in worldPawns)
                    if (wp != null) SanitizePawn(wp);
            }

            var maps = game.Maps;
            if (maps != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    var mapPawns = maps[m]?.mapPawns?.AllPawns;
                    if (mapPawns == null) continue;
                    for (int p = 0; p < mapPawns.Count; p++)
                    {
                        if (mapPawns[p] != null) SanitizePawn(mapPawns[p]);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Mirror] Game post-load cleanup warning: {ex.Message}");
        }
    }

    internal static void SanitizePawn(Pawn pawn)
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
        RimStream.Sync.ClientSyncApplier.EnsurePlayerPawnWorkSettingsInitialized(pawn);
    }

    /// <summary>
    /// PLAY-38: Ensures Faction.randomKey is non-negative so vanilla PawnNameColorUtility.PawnNameColorOf
    /// (which indexes 10-element color lists via signed <c>faction.randomKey % 10</c>) never throws
    /// ArgumentOutOfRangeException on Client mirror ColonistBar / World Caravan rendering.
    /// </summary>
    public static void NormalizeFactionRandomKey(Faction? faction) =>
        RimStream.Sync.ThingScribeSerializer.NormalizeFactionRandomKey(faction);

    public static void NormalizeFactionRandomKeys(FactionManager? factionManager = null) =>
        RimStream.Sync.ThingScribeSerializer.NormalizeFactionRandomKeys(factionManager);
}
