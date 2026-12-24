using System.Reflection;
using System.Xml;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Mirror;

/// <summary>
/// Harmony guards enabling mod-tolerant Scribe deserialization, cross-mod shortHash recovery,
/// post-load null pruning, clean exit teardown, and degraded UI/render exception containment
/// strictly scoped to Mirror Client snapshot loading / incremental sync / live mirror gameplay.
/// Never patches open generic methods and never interferes with single-player or Host saves.
/// </summary>
public static class TolerantMirrorScribePatches
{
    private static int _scopeDepth;

    // Do not replay PostLoadInit. Rebuild deferred main-thread presentation resources cleanly on the Unity UI thread.
    private const int MaxPendingGraphicRecoveries = 1024;
    private const int MaxGraphicRecoveriesPerFrame = 16;
    private static readonly System.Collections.Concurrent.ConcurrentQueue<
        (System.WeakReference<Game> Game, System.WeakReference<Thing> Thing)> PendingGraphics = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Thing, object> QueuedGraphicThings = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo[]> GraphicFieldsByTypeCache = new();

    private static FieldInfo[] GetGraphicFieldsForType(Type type) =>
        GraphicFieldsByTypeCache.GetOrAdd(type, static t =>
        {
            var list = new List<FieldInfo>(4);
            for (Type? cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                var fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < fields.Length; i++)
                {
                    if (typeof(Graphic).IsAssignableFrom(fields[i].FieldType))
                        list.Add(fields[i]);
                }
            }
            return list.ToArray();
        });

    private static bool IsPresentationLoadFailureTrace(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        return text.Contains("Verse.Graphic", StringComparison.Ordinal) ||
               text.Contains("GraphicDatabase", StringComparison.Ordinal) ||
               text.Contains("GraphicData", StringComparison.Ordinal) ||
               text.Contains("GraphicColoredFor", StringComparison.Ordinal) ||
               text.Contains("GetColoredVersion", StringComparison.Ordinal) ||
               text.Contains("MaterialPool", StringComparison.Ordinal) ||
               text.Contains("ShaderDatabase", StringComparison.Ordinal) ||
               text.Contains("ContentFinder", StringComparison.Ordinal) ||
               text.Contains("UnityEngine.Texture", StringComparison.Ordinal) ||
               text.Contains("UnityEngine.Material", StringComparison.Ordinal) ||
               text.Contains("UnityEngine.Shader", StringComparison.Ordinal) ||
               text.Contains("Recolour", StringComparison.Ordinal) ||
               text.Contains("Recolor", StringComparison.Ordinal) ||
               text.Contains("Notify_ColorChanged", StringComparison.Ordinal) ||
               text.Contains("off the main thread", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool QueueGraphicRecovery(Game? game, IExposable? item, string? trace) =>
        QueueGraphicRecovery(game, item, trace, exception: null);

    internal static bool QueueGraphicRecovery(Game? game, IExposable? item, string? trace, Exception? exception)
    {
        Thing? thing = item as Thing ?? (item as ThingComp)?.parent;
        if (game == null || thing == null || PendingGraphics.Count >= MaxPendingGraphicRecoveries)
            return false;
        if (!IsPresentationLoadFailureTrace(trace) && !IsPresentationLoadFailureTrace(exception?.Message))
            return false;
        lock (QueuedGraphicThings)
        {
            if (QueuedGraphicThings.TryGetValue(thing, out _))
                return true;
            QueuedGraphicThings.Add(thing, string.Empty);
        }
        PendingGraphics.Enqueue((new(game), new(thing)));
        return true;
    }

    internal static bool RecoverThingPresentationOnMainThread(Thing? thing)
    {
        if (thing == null || thing.Destroyed)
            return false;

        // 1. Clear BaseContent.BadGraphic across Thing.graphicInt and all subtype Graphic caches (e.g. Book.verticalGraphic / openGraphic).
        var graphicFields = GetGraphicFieldsForType(thing.GetType());
        for (int f = 0; f < graphicFields.Length; f++)
        {
            if (ReferenceEquals(graphicFields[f].GetValue(thing), BaseContent.BadGraphic))
                graphicFields[f].SetValue(thing, null);
        }

        // 2. Invoke RimWorld's canonical virtual presentation rebuild hook so Thing, Book, GrimoireBook, Apparel,
        // CompColorable, and arbitrary mod subclasses regenerate tinted/derived graphics on the Unity main thread.
        if (thing.def != null)
            thing.Notify_ColorChanged();

        Graphic? resolved = null;
        if (thing.def?.graphicData != null)
            resolved = thing.Graphic;
        if (thing is Book book && book.BookComp?.Props?.verticalGraphic != null)
            _ = book.VerticalGraphic;

        // 3. Dirty either the spawned Thing's own map mesh OR any ancestor IThingHolder container / Pawn renderer
        // (e.g. Building_Bookcase, Building_OutfitStand, shelves, caskets, or Pawn equipment/apparel/inventory).
        if (thing.Spawned && thing.Map is { Disposed: false, mapDrawer: not null } map)
        {
            if (resolved == null || !ReferenceEquals(resolved, BaseContent.BadGraphic))
                thing.DirtyMapMesh(map);
        }
        else
        {
            IThingHolder? holder = thing.ParentHolder;
            for (int hop = 0; hop < 8 && holder != null; hop++)
            {
                if (holder is Pawn holderPawn)
                {
                    holderPawn.Drawer?.renderer?.SetAllGraphicsDirty();
                    break;
                }
                if (holder is Thing holderThing && holderThing.Spawned && holderThing.Map is { Disposed: false, mapDrawer: not null } holderMap)
                {
                    holderThing.DirtyMapMesh(holderMap);
                    break;
                }
                holder = holder.ParentHolder;
            }
        }
        return resolved == null || !ReferenceEquals(resolved, BaseContent.BadGraphic);
    }

    internal static void PumpGraphicRecovery()
    {
        if (PendingGraphics.IsEmpty ||
            MirrorWorldBootstrap.IsMirrorWorldLoading ||
            (MirrorWorldBootstrap.IsCurrentGameMirror && !MirrorWorldBootstrap.IsMirrorWorldReady) ||
            Current.ProgramState != ProgramState.Playing || Scribe.mode != LoadSaveMode.Inactive || !UnityData.IsInMainThread)
            return;
        for (int i = 0; i < MaxGraphicRecoveriesPerFrame && PendingGraphics.TryDequeue(out var pending); i++)
        {
            if (pending.Thing.TryGetTarget(out var dequeuedThing))
            {
                lock (QueuedGraphicThings)
                    QueuedGraphicThings.Remove(dequeuedThing);
            }
            if (!pending.Game.TryGetTarget(out var game) || !ReferenceEquals(game, Current.Game) ||
                !pending.Thing.TryGetTarget(out var thing) || thing.Destroyed)
                continue;
            try
            {
                RecoverThingPresentationOnMainThread(thing);
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback,
                    "MirrorGraphicRefresh", ex, thing.GetType().Name);
            }
        }
    }

    [ThreadStatic]
    private static (int MapId, SanitizeHolderKind HolderKind, int HolderId, string HolderDefName) _incrementalSanitizeScope;

    [ThreadStatic]
    private static SanitizeReport? _lastIncrementalSanitizeReport;

    public readonly struct IncrementalSanitizeScope : IDisposable
    {
        private readonly (int MapId, SanitizeHolderKind HolderKind, int HolderId, string HolderDefName) _prev;

        public IncrementalSanitizeScope(
            int mapId,
            SanitizeHolderKind holderKind = SanitizeHolderKind.Unknown,
            int holderId = -1,
            string? holderDefName = null)
        {
            _prev = _incrementalSanitizeScope;
            _incrementalSanitizeScope = (mapId, holderKind, holderId, holderDefName ?? string.Empty);
            _lastIncrementalSanitizeReport = null;
        }

        public void Dispose()
        {
            _incrementalSanitizeScope = _prev;
        }
    }

    public static SanitizeReport? ConsumeLastIncrementalSanitizeReport()
    {
        var report = _lastIncrementalSanitizeReport;
        _lastIncrementalSanitizeReport = null;
        return report;
    }

    private static readonly FieldInfo? MapLoadedFullThingsField = AccessTools.Field(typeof(Map), "loadedFullThings");
    private static readonly FieldInfo? IdeoPreceptsField = AccessTools.Field(typeof(Ideo), "precepts");
    private static readonly FieldInfo? QuestAllField = AccessTools.Field(typeof(QuestManager), "allQuests");
    private static readonly FieldInfo? QuestActiveField = AccessTools.Field(typeof(QuestManager), "activeQuests");
    private static readonly FieldInfo? QuestHistoricalField = AccessTools.Field(typeof(QuestManager), "historicalQuests");
    private static readonly FieldInfo? ScenarioPartsField = AccessTools.Field(typeof(Scenario), "parts");
    private static readonly FieldInfo? DesignationSaveListField = AccessTools.Field(typeof(DesignationManager), "saveDesignations");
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
            if (!MirrorWorldBootstrap.IsCurrentGameMirror ||
                (!MirrorSurrogateDefRegistry.HasActiveCatalog && !MirrorCompatibilityRegistry.IsClientCompatibilityActive))
            {
                return xml;
            }
            var scope = _incrementalSanitizeScope;
            var ctx = MirrorSurrogateDefRegistry.CreateSanitizerContext(
                scope.MapId,
                scope.HolderKind,
                scope.HolderId,
                scope.HolderDefName);
            string sanitized = MirrorXmlSanitizer.SanitizeXmlStringWithReport(xml, ctx, out var report);
            _lastIncrementalSanitizeReport = report;
            return sanitized;
        };
        ThingScribeSerializer.ClientScribeScopeHook = static () =>
            MirrorWorldBootstrap.IsCurrentGameMirror ? EnterMirrorScribeScope() : null;
        ThingScribeSerializer.AuthoritativeHostActiveHook = static () =>
            RimCoopSession.IsHost && !MirrorWorldBootstrap.IsCurrentGameMirror;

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
            harmony.Patch(mapFinalizeLoading,
                prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(Map_FinalizeLoading_Prefix)),
                postfix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(Map_FinalizeLoading_Postfix)));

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

        var renderPawnAt = AccessTools.Method(typeof(PawnRenderer), nameof(PawnRenderer.RenderPawnAt));
        if (renderPawnAt != null)
        {
            harmony.Patch(
                renderPawnAt,
                postfix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(PawnRenderer_RenderPawnAt_EnsureSilhouette_Postfix)),
                finalizer: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(SuppressMirrorRenderException_Finalizer)));
        }

        var trySetupGraphIfNeeded = AccessTools.Method(typeof(PawnRenderTree), "TrySetupGraphIfNeeded");
        if (trySetupGraphIfNeeded != null)
        {
            harmony.Patch(
                trySetupGraphIfNeeded,
                finalizer: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(SuppressPawnRenderTreeException_Finalizer)));
        }

        // 10. Scrub unresolvable Scribe cross-references and isolate PostLoadInit exceptions in tolerant mode
        var resolveRefs = AccessTools.Method(typeof(CrossRefHandler), nameof(CrossRefHandler.ResolveAllCrossReferences));
        if (resolveRefs != null)
            harmony.Patch(
                resolveRefs,
                prefix: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(CrossRefHandler_ResolveAllCrossReferences_Prefix)),
                finalizer: new HarmonyMethod(typeof(TolerantMirrorScribePatches), nameof(CrossRefHandler_ResolveAllCrossReferences_Finalizer)));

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

        if (GenTypes.GetTypeInAnyAssembly(providedClassName) is { } resolvedType)
        {
            if ((baseType == typeof(GameComponent) || baseType == typeof(WorldComponent) || baseType == typeof(MapComponent)) &&
                MirrorWorldBootstrap.IsMirrorWorldLoading &&
                node is XmlElement component && ThingScribeSerializer.IsNonCoreModType(resolvedType))
            {
                int removed = SnapshotPawnCollections.Prune(resolvedType, component, Current.Game);
                if (removed > 0)
                    Log.Message($"[RimCoop.ModCompat] Snapshot {providedClassName}: skipped {removed} orphan pawn cache entries.");
            }
            return true;
        }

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

    private static void Map_FinalizeLoading_Prefix(Map __instance, out List<Filth>? __state)
    {
        __state = null;
        if (!MirrorWorldBootstrap.IsMirrorWorldLoading || __instance == null) return;
        __state = PruneMapBeforeFinalize(__instance);
    }

    private static void Map_FinalizeLoading_Postfix(Map __instance, List<Filth>? __state)
    {
        if (__state == null) return;
        // FinalizeInit already ran PostMapInit and rebuilt the home-area list.
        // SpawnSetup only updates that list itself during Playing.
        foreach (var detail in __state)
        {
            try
            {
                if (detail.Spawned || detail.Destroyed) continue;
                if (BackCompatibility.CheckSpawnBackCompatibleThingAfterLoading(detail, __instance)) continue;
                GenSpawn.Spawn(detail, detail.Position, __instance, detail.Rotation,
                    WipeMode.FullRefund, respawningAfterLoad: true);
                if (!detail.Spawned) continue;
                detail.PostMapInit();
                if (Current.ProgramState != ProgramState.Playing && detail.Spawned)
                    __instance.listerFilthInHomeArea.Notify_FilthSpawned(detail);
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimCoop.Mirror] Failed to restore surface detail {detail.thingIDNumber}: {ex.Message}");
            }
        }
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

        // Preserve indexed inputs when clean. A lazy provider can return a different
        // instance on each enumeration, so share one snapshot with observation and draw.
        if (gizmos is IList<Gizmo> indexed)
        {
            int i = 0;
            while (i < indexed.Count && indexed[i] != null) i++;
            if (i == indexed.Count) return 0;
        }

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

    private static void GenScene_GoToMainMenu_Prefix()
    {
        if (MirrorWorldBootstrap.IsMirrorWorldLoading || MirrorWorldBootstrap.IsCurrentGameMirror ||
            MirrorSurrogateDefRegistry.ActiveSurrogateCount > 0 ||
            MirrorSurrogateDefRegistry.HasActiveCatalog ||
            MirrorCompatibilityRegistry.IsClientCompatibilityActive ||
            RimCoopSession.IsMirrorClient)
        {
            MirrorWorldBootstrap.ClearMirrorGameBinding();
            MirrorSurrogateDefRegistry.ClearAll();
            MirrorCompatibilityRegistry.ClearClientState();
            UI.MirrorPlaceholderRenderer.ClearAll();
            LoggedRenderTreeFaultPawns.Clear();
            Commands.MirrorPartialStateGuard.ResetClientState();
            Commands.MirrorInteractionGuard.ResetClientState();
            if (RimCoopSession.IsMirrorClient)
                RimCoopSession.StopAll();
            else if (MirrorWorldBootstrap.IsMirrorWorldLoading)
                MirrorWorldBootstrap.ResetSession();
        }
    }

    public static void TryEmitOneTimeCompatJoinSummary()
    {
        if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing)
            return;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.TryConsumeClientSummaryNoticeGate())
            return;

        var metrics = MirrorCompatibilityRegistry.GetSessionMetricsSnapshot(isHost: false);
        string msg = Commands.MirrorInteractionGuard.SafeTranslateFormat(
            "RimCoop_CompatDialogSummary",
            "Compat mode: missing={0}, versionDiff={1}, readOnly={2}, markers={3}, pruned={4}",
            metrics.MissingModCount,
            metrics.VersionMismatchModCount,
            metrics.ReadOnlyEntityCount,
            metrics.VisualPlaceholderCount,
            metrics.SanitizedPrunedItemCount);
        MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
            Messages.Message(msg, MessageTypeDefOf.CautionInput, historical: false));
    }

    private static void Thing_GetInspectString_Postfix(Thing __instance, ref string __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || __instance?.def == null)
            return;
        if (!MirrorCompatibilityRegistry.IsClientCompatibilityActive && !MirrorSurrogateDefRegistry.IsSurrogate(__instance.def))
            return;

        List<string>? badges = null;
        bool hasEntityBadge = false;

        if (MirrorSurrogateDefRegistry.IsDegradedOrSurrogate(__instance.def, out var defInfo))
        {
            badges ??= new List<string>(2);
            badges.Add(UI.MirrorPlaceholderRenderer.FormatReasonText(defInfo.Reason, defInfo.SourcePackageName));
            hasEntityBadge = true;
        }
        else
        {
            int mapId = __instance.MapHeld?.uniqueID ?? -1;
            var mode = MirrorCompatibilityRegistry.GetClientEntityDisplayMode(mapId, __instance.thingIDNumber, __instance.def.defName);
            if (mode != MirrorDisplayMode.FullNative)
            {
                badges ??= new List<string>(2);
                var reason = mode == MirrorDisplayMode.PendingCatalog
                    ? DefDegradationReason.CatalogPending
                    : DefDegradationReason.MissingPackage;
                badges.Add(UI.MirrorPlaceholderRenderer.FormatReasonText(reason, null));
                hasEntityBadge = true;
            }
        }

        if (__instance is IBillGiver billGiver &&
            Commands.MirrorPartialStateGuard.IsClientBillStackReadOnly(__instance, billGiver.BillStack, out var billStatus, out string billSummary))
        {
            if (!hasEntityBadge || billStatus.PrunedItemCount > 0)
            {
                badges ??= new List<string>(2);
                badges.Add(billSummary);
            }
        }

        if (!hasEntityBadge && __instance is IStoreSettingsParent storeParent)
        {
            var storeSettings = storeParent.GetStoreSettings();
            if (storeSettings != null)
            {
                int mapId = __instance.MapHeld?.uniqueID ?? -1;
                var storeStatus = MirrorCompatibilityRegistry.EvaluateClientHolderDomain(
                    mapId,
                    SanitizeHolderKind.Thing,
                    __instance.thingIDNumber,
                    __instance.def.defName,
                    MirrorDataDomain.StorageFilter);
                if (storeStatus.IsReadOnly)
                {
                    badges ??= new List<string>(2);
                    badges.Add("RimCoop_CompatPartialDomainReadOnly".Translate("TabStorage".Translate()));
                }
            }
        }

        if (badges == null || badges.Count == 0)
            return;

        string suffix = string.Join("\n", badges);
        __result = string.IsNullOrEmpty(__result) ? suffix : __result + "\n" + suffix;
    }

    private static readonly FieldInfo? PawnRendererPawnField =
        typeof(PawnRenderer).GetField("pawn", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnRendererSilhouetteGraphicField =
        typeof(PawnRenderer).GetField("silhouetteGraphic", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnRendererSilhouettePosField =
        typeof(PawnRenderer).GetField("silhouettePos", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>
    /// Ensures <see cref="PawnRenderer.SilhouetteGraphic"/> is populated whenever a rendered pawn
    /// finishes <see cref="PawnRenderer.RenderPawnAt"/> (including when a mod's animation prefix
    /// short-circuits the vanilla body before <c>SetSilhouetteData</c> runs). Without this,
    /// <see cref="DynamicDrawManager.DrawSilhouettes"/> dereferences <c>SilhouetteGraphic.drawSize</c>
    /// on every zoomed-out frame and throws a per-frame <see cref="NullReferenceException"/>.
    /// </summary>
    internal static bool EnsurePawnSilhouetteDataPopulated(PawnRenderer? renderer, Pawn? pawn, UnityEngine.Vector3 fallbackPos)
    {
        if (renderer == null || PawnRendererSilhouetteGraphicField == null)
            return false;
        if (renderer.SilhouetteGraphic != null)
            return true;

        pawn ??= PawnRendererPawnField?.GetValue(renderer) as Pawn;
        if (pawn == null || pawn.def?.race == null)
            return false;

        Graphic? graphic = null;
        try
        {
            if (pawn.RaceProps.Humanlike)
            {
                graphic = pawn.ageTracker?.CurLifeStage?.silhouetteGraphicData?.Graphic;
            }
            else
            {
                var kindLifeStage = pawn.ageTracker?.CurKindLifeStage;
                graphic = kindLifeStage?.silhouetteGraphicData?.Graphic
                    ?? renderer.BodyGraphic
                    ?? kindLifeStage?.bodyGraphicData?.Graphic;
            }
        }
        catch
        {
            graphic = null;
        }

        if (graphic == null)
            return false;

        PawnRendererSilhouetteGraphicField.SetValue(renderer, graphic);
        PawnRendererSilhouettePosField?.SetValue(renderer, fallbackPos);
        return true;
    }

    private static void PawnRenderer_RenderPawnAt_EnsureSilhouette_Postfix(PawnRenderer __instance, UnityEngine.Vector3 drawLoc)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || __instance == null || __instance.SilhouetteGraphic != null)
            return;

        EnsurePawnSilhouetteDataPopulated(__instance, null, drawLoc);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> LoggedRenderTreeFaultPawns = new();

    internal static Exception? SuppressPawnRenderTreeException_Finalizer(PawnRenderTree? __instance, Exception? __exception)
    {
        if (__exception == null) return null;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            return __exception;

        int pawnId = __instance?.pawn?.thingIDNumber ?? 0;
        if (LoggedRenderTreeFaultPawns.TryAdd(pawnId, 1))
        {
            string pawnLabel = __instance?.pawn?.LabelShort ?? $"pawn#{pawnId}";
            Log.Warning($"[RimCoop.Mirror] Suppressed PawnRenderTree.TrySetupGraphIfNeeded exception for {pawnLabel}: {__exception.GetType().Name}: {__exception.Message}");
        }

        return SuppressMirrorRenderException_Finalizer(__exception);
    }

    internal static Exception? SuppressMirrorRenderException_Finalizer(Exception? __exception)
    {
        if (__exception == null) return null;
        bool faultIsolationEnabled = UI.RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true;
        bool compatActive = MirrorSurrogateDefRegistry.HasActiveCatalog || MirrorCompatibilityRegistry.IsClientCompatibilityActive;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || (!compatActive && !faultIsolationEnabled))
        {
            return __exception;
        }

        if (faultIsolationEnabled)
        {
            var siteType = __exception.TargetSite?.DeclaringType;
            string pkg = SanitizeFaultDelimiter(siteType?.Assembly.GetName().Name, "unknown");
            string typeName = SanitizeFaultDelimiter(siteType?.FullName ?? siteType?.Name, "MirrorRender");
            string session = Math.Max(1L, RimCoopSession.HostEpoch).ToString(System.Globalization.CultureInfo.InvariantCulture);
            FeatureFaultRegistry.Shared.ReportFailure(
                new FeatureFaultKey(session, FeatureFaultRole.Client, pkg, typeName, "MirrorRenderOrInspect", "mirror-ui"),
                __exception.GetType().Name + ": " + __exception.Message,
                Math.Max(0L, Environment.TickCount64),
                FeatureFaultOperation.ReadOnlyOrLocal);
        }

        SyncFaultTracker.RecordRecoverable(
            SyncFaultCategory.VisualFallback,
            "TolerantMirrorScribePatches.DegradedUiRender",
            __exception);
        return null;
    }

    private static string SanitizeFaultDelimiter(string? raw, string fallback) =>
        string.IsNullOrWhiteSpace(raw) ? fallback : raw.Replace('|', '_');

    private static bool CrossRefHandler_ResolveAllCrossReferences_Prefix(CrossRefHandler __instance)
    {
        if (!IsTolerantMirrorScribeActive || __instance == null)
            return true;

        if (ThingScribeSerializer.IsCrossRefSanitizationCurrent(__instance, requireMirrorPolicies: true))
        {
            ThingScribeSerializer.SanitizeCrossRefsBatchBeforeFinalize(
                __instance,
                includeMirrorPolicies: true,
                mode: ThingScribeSerializer.CrossRefBatchMode.StandaloneTolerant);
            return true;
        }

        ThingScribeSerializer.PrepareCrossReferencingExposablesBeforeFinalize(__instance);
        ThingScribeSerializer.SanitizeCrossRefsBatchBeforeFinalize(
            __instance,
            includeMirrorPolicies: true,
            mode: ThingScribeSerializer.CrossRefBatchMode.StandaloneTolerant);
        return true;
    }

    private static Exception? CrossRefHandler_ResolveAllCrossReferences_Finalizer(CrossRefHandler? __instance, Exception? __exception)
    {
        if (ThingScribeSerializer.IsCrossRefStampedFor(__instance))
            ThingScribeSerializer.ClearCrossRefSanitizationStamp();
        return __exception;
    }

    private static bool PostLoadIniter_DoAllPostLoadInits_Prefix(PostLoadIniter __instance)
    {
        if (__instance == null)
            return true;
        bool mirrorActive = IsTolerantMirrorScribeActive;
        bool offMainThreadAsyncLoad = !UnityData.IsInMainThread && LongEventHandler.AnyEventNowOrWaiting;
        if (!mirrorActive && !offMainThreadAsyncLoad)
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
                var itemType = item.GetType();
                bool queuedGraphic = QueueGraphicRecovery(Current.Game, item, ex.StackTrace, ex);
                if (!mirrorActive)
                {
                    if (!queuedGraphic)
                        Log.Error("Could not do PostLoadInit on " + item.ToStringSafe() + ": " + ex);
                    continue;
                }
                if (!(queuedGraphic && !UnityData.IsInMainThread) &&
                    ThingScribeSerializer.IsNonCoreModType(itemType) &&
                    (UI.RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true))
                {
                    string pkg = SanitizeFaultDelimiter(itemType.Assembly.GetName().Name, "unknown");
                    string typeName = SanitizeFaultDelimiter(itemType.FullName ?? itemType.Name, "Exposable");
                    string session = Math.Max(1L, RimCoopSession.HostEpoch).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    FeatureFaultRegistry.Shared.ReportFailure(
                        new FeatureFaultKey(session, FeatureFaultRole.Client, pkg, typeName, "PostLoadInit", "mirror-load"),
                        ex.GetType().Name + ": " + ex.Message,
                        Math.Max(0L, Environment.TickCount64),
                        FeatureFaultOperation.ReadOnlyOrLocal);
                }
                SyncFaultTracker.RecordRecoverable(
                    SyncFaultCategory.RemoteApply,
                    "TolerantMirrorScribePatches.PostLoadInitSkip",
                    ex,
                    itemType.Name);
            }
        }
        __instance.Clear();
        Scribe.loader.curParent = null;
        Scribe.loader.curPathRelToParent = null;
        Scribe.mode = LoadSaveMode.Inactive;
        return false;
    }

    // GenSpawn wipes existing filth when a non-standable item is loaded on top of it.
    // Map.FinalizeLoading has a second, independent building pass. Defer only
    // details inside blocking footprints past that pass, retaining their IDs.
    internal static List<Filth>? LoadSurfaceDetailsLast(List<Thing> loaded)
    {
        int first = loaded.FindIndex(static t => t is Filth);
        if (first < 0) return null;
        var footprints = new HashSet<IntVec3>();
        foreach (var thing in loaded)
        {
            if (thing is not Building || thing.def.passability == Traversability.Standable) continue;
            foreach (var cell in thing.OccupiedRect()) footprints.Add(cell);
        }
        List<Filth>? deferred = null;
        var details = new List<Filth>();
        int write = first;
        for (int read = first; read < loaded.Count; read++)
        {
            var thing = loaded[read];
            if (thing is Filth detail)
            {
                if (detail.def.destroyable && footprints.Contains(detail.Position))
                    (deferred ??= new List<Filth>()).Add(detail);
                else details.Add(detail);
            }
            else loaded[write++] = thing;
        }
        for (int i = 0; i < details.Count; i++) loaded[write++] = details[i];
        loaded.RemoveRange(write, loaded.Count - write);
        return deferred;
    }

    internal static List<Filth>? PruneMapBeforeFinalize(Map map)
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
                return LoadSurfaceDetailsLast(loaded);
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Mirror] Map pre-finalize cleanup warning: {ex.Message}");
        }
        return null;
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
            Log.Warning($"[RimCoop.Mirror] Game post-load cleanup warning: {ex.Message}");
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
        RimCoop.Sync.ClientSyncApplier.EnsurePlayerPawnWorkSettingsInitialized(pawn);
    }

    /// <summary>
    /// PLAY-38: Ensures Faction.randomKey is non-negative so vanilla PawnNameColorUtility.PawnNameColorOf
    /// (which indexes 10-element color lists via signed <c>faction.randomKey % 10</c>) never throws
    /// ArgumentOutOfRangeException on Client mirror ColonistBar / World Caravan rendering.
    /// </summary>
    public static void NormalizeFactionRandomKey(Faction? faction) =>
        RimCoop.Sync.ThingScribeSerializer.NormalizeFactionRandomKey(faction);

    public static void NormalizeFactionRandomKeys(FactionManager? factionManager = null) =>
        RimCoop.Sync.ThingScribeSerializer.NormalizeFactionRandomKeys(factionManager);
}
