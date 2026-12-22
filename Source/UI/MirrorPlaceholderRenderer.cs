using RimCoop.Mirror;
using RimCoop.Net;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop.UI;

public readonly record struct MirrorPlaceholderRecord(
    int MapId,
    int ThingId,
    ulong Revision,
    ulong CreatedAtCatalogRevision,
    short PosX,
    short PosZ,
    byte Rot4,
    byte SizeX,
    byte SizeZ,
    byte Category,
    DefDegradationReason Reason,
    string DefName,
    string Label,
    string SourcePackageName)
{
    public CellRect OccupiedRect =>
        GenAdj.OccupiedRect(new IntVec3(PosX, 0, PosZ), new Rot4(Rot4 & 0x3), new IntVec2(Math.Max(1, (int)SizeX), Math.Max(1, (int)SizeZ)));
}

/// <summary>
/// Pure visual overlay registry and OnGUI renderer for uninstantiable missing-mod entities (Task 4: T4-06).
/// Never registers markers into ThingGrid, ListerThings, pathfinding, work scanning, Scribe saves, or Selector.
/// Enforces single-representation mutual exclusion with live spawned Things and tombstone protection against stale packets.
/// </summary>
public static class MirrorPlaceholderRenderer
{
    public const int MaxMarkersPerMap = 4096;

    private static readonly object Gate = new();
    private static readonly Dictionary<(int MapId, int ThingId), MirrorPlaceholderRecord> ActiveMarkers = new();
    private static readonly Dictionary<(int MapId, int ThingId), ulong> DeletedTombstones = new();
    private static ulong _localRevisionCounter;

    private static (int MapId, int ThingId)? _inspectedMarkerKey;
    private static long _inspectedUntilMs;

    public static int ActiveCount
    {
        get { lock (Gate) return ActiveMarkers.Count; }
    }

    public static ulong NextLocalRevision()
    {
        lock (Gate) return ++_localRevisionCounter;
    }

    public static bool HasActiveMarker(int mapId, int thingId, out MirrorPlaceholderRecord record)
    {
        lock (Gate)
            return ActiveMarkers.TryGetValue((mapId, thingId), out record);
    }

    public static bool HasTombstone(int mapId, int thingId)
    {
        if (thingId <= 0) return false;
        lock (Gate)
            return DeletedTombstones.ContainsKey((mapId, thingId));
    }

    public static bool IsTombstonedAtOrAbove(int mapId, int thingId, ulong revision)
    {
        if (thingId <= 0 || revision == 0) return false;
        lock (Gate)
            return DeletedTombstones.TryGetValue((mapId, thingId), out ulong delRev) && revision <= delRev;
    }

    public static IReadOnlyList<MirrorPlaceholderRecord> GetMarkersForMapSnapshot(int mapId)
    {
        lock (Gate)
        {
            var list = new List<MirrorPlaceholderRecord>();
            foreach (var kv in ActiveMarkers)
            {
                if (kv.Key.MapId == mapId)
                    list.Add(kv.Value);
            }
            return list;
        }
    }

    public static bool TryFindMarkerAtCell(int mapId, IntVec3 cell, out MirrorPlaceholderRecord found)
    {
        found = default;
        lock (Gate)
        {
            foreach (var kv in ActiveMarkers)
            {
                if (kv.Key.MapId != mapId) continue;
                if (kv.Value.OccupiedRect.Contains(cell))
                {
                    found = kv.Value;
                    return true;
                }
            }
        }
        return false;
    }

    public static int CommitRemovedSeeds(int defaultMapId, IReadOnlyList<RemovedEntityMarkerSeed> seeds, Func<int, int, bool>? liveThingExists = null)
    {
        if (seeds == null || seeds.Count == 0) return 0;
        int added = 0;
        ulong catRev = MirrorCompatibilityRegistry.ClientCatalogRevision;

        lock (Gate)
        {
            for (int i = 0; i < seeds.Count; i++)
            {
                var s = seeds[i];
                int mapId = s.MapId >= 0 ? s.MapId : defaultMapId;
                if (mapId < 0 || !s.HasPosition || s.ThingId <= 0) continue;
                if (liveThingExists != null && liveThingExists(mapId, s.ThingId)) continue;

                ulong rev = ++_localRevisionCounter;
                if (CountMapMarkersLocked(mapId) >= MaxMarkersPerMap && !ActiveMarkers.ContainsKey((mapId, s.ThingId)))
                    continue;

                DeletedTombstones.Remove((mapId, s.ThingId));
                ActiveMarkers[(mapId, s.ThingId)] = new MirrorPlaceholderRecord(
                    mapId,
                    s.ThingId,
                    rev,
                    catRev,
                    s.PosX,
                    s.PosZ,
                    (byte)(s.Rot4 & 0x3),
                    Math.Clamp(s.SizeX, (byte)1, (byte)32),
                    Math.Clamp(s.SizeZ, (byte)1, (byte)32),
                    s.Category,
                    s.Reason == DefDegradationReason.None ? DefDegradationReason.UnsafeInstantiation : s.Reason,
                    s.DefName,
                    string.IsNullOrWhiteSpace(s.Label) ? s.DefName : s.Label,
                    s.SourcePackageName ?? string.Empty);
                added++;
            }
            MirrorCompatibilityRegistry.UpdateActiveVisualPlaceholderCount(ActiveMarkers.Count);
        }

        for (int i = 0; i < seeds.Count; i++)
        {
            var s = seeds[i];
            int mapId = s.MapId >= 0 ? s.MapId : defaultMapId;
            if (mapId >= 0 && s.HasPosition && s.ThingId > 0)
            {
                MirrorCompatibilityRegistry.SetClientEntityDisplayMode(
                    mapId,
                    s.ThingId,
                    s.Reason == DefDegradationReason.CatalogPending ? MirrorDisplayMode.PendingCatalog : MirrorDisplayMode.VisualPlaceholder,
                    s.Reason,
                    s.DefName,
                    s.SourcePackageName);
            }
        }
        return added;
    }

    public static bool UpsertDirectMarker(
        int mapId,
        int thingId,
        short posX,
        short posZ,
        byte rot4,
        byte sizeX,
        byte sizeZ,
        byte category,
        DefDegradationReason reason,
        string defName,
        string label,
        string sourcePackageName,
        ulong explicitRevision = 0,
        bool allowReplaceTombstoneOnFreshSpawn = false)
    {
        if (mapId < 0 || thingId <= 0) return false;
        ulong catRev = MirrorCompatibilityRegistry.ClientCatalogRevision;
        bool updated = false;

        lock (Gate)
        {
            ulong rev = explicitRevision > 0 ? explicitRevision : ++_localRevisionCounter;
            if (DeletedTombstones.TryGetValue((mapId, thingId), out ulong delRev))
            {
                if (!allowReplaceTombstoneOnFreshSpawn && rev <= delRev)
                    return false;
                if (rev <= delRev)
                    rev = delRev + 1;
                DeletedTombstones.Remove((mapId, thingId));
            }

            if (ActiveMarkers.TryGetValue((mapId, thingId), out var cur) && explicitRevision > 0 && explicitRevision < cur.Revision)
                return false;

            if (!ActiveMarkers.ContainsKey((mapId, thingId)) && CountMapMarkersLocked(mapId) >= MaxMarkersPerMap)
                return false;

            if (rev > _localRevisionCounter)
                _localRevisionCounter = rev;

            ActiveMarkers[(mapId, thingId)] = new MirrorPlaceholderRecord(
                mapId,
                thingId,
                rev,
                catRev,
                posX,
                posZ,
                (byte)(rot4 & 0x3),
                Math.Clamp(sizeX, (byte)1, (byte)32),
                Math.Clamp(sizeZ, (byte)1, (byte)32),
                category,
                reason == DefDegradationReason.None ? DefDegradationReason.UnsafeInstantiation : reason,
                string.IsNullOrWhiteSpace(defName) ? $"Thing_{thingId}" : defName,
                string.IsNullOrWhiteSpace(label) ? (string.IsNullOrWhiteSpace(defName) ? $"#{thingId}" : defName) : label,
                sourcePackageName ?? string.Empty);
            updated = true;
            MirrorCompatibilityRegistry.UpdateActiveVisualPlaceholderCount(ActiveMarkers.Count);
        }

        if (updated)
        {
            MirrorCompatibilityRegistry.SetClientEntityDisplayMode(
                mapId,
                thingId,
                reason == DefDegradationReason.CatalogPending ? MirrorDisplayMode.PendingCatalog : MirrorDisplayMode.VisualPlaceholder,
                reason,
                defName ?? string.Empty,
                sourcePackageName ?? string.Empty);
        }
        return updated;
    }

    public static int ApplyWireBatch(PlaceholderMarkerBatchPayload batch, Func<int, int, bool>? liveThingExists = null)
    {
        if (batch == null) return 0;
        var scope = MirrorCompatibilityRegistry.GetClientMapScope(batch.MapId);
        if (scope.HostEpoch > 0 && batch.HostEpoch != scope.HostEpoch)
            return 0;

        int applied = 0;
        for (int i = 0; i < batch.Entries.Count; i++)
        {
            var e = batch.Entries[i];
            if (e.Op == PlaceholderMarkerOp.Remove)
            {
                if (RecordDespawn(batch.MapId, e.ThingId, e.Revision))
                    applied++;
            }
            else if (e.Op == PlaceholderMarkerOp.Upsert)
            {
                if (liveThingExists != null && liveThingExists(batch.MapId, e.ThingId))
                {
                    RemoveOnLiveSpawn(batch.MapId, e.ThingId);
                    continue;
                }
                if (UpsertDirectMarker(
                        batch.MapId,
                        e.ThingId,
                        e.PosX,
                        e.PosZ,
                        e.Rot4,
                        e.SizeX,
                        e.SizeZ,
                        e.Category,
                        (DefDegradationReason)e.Reason,
                        e.DefName,
                        e.Label,
                        e.SourcePackageName,
                        explicitRevision: e.Revision,
                        allowReplaceTombstoneOnFreshSpawn: false))
                {
                    applied++;
                }
            }
        }
        return applied;
    }

    /// <summary>
    /// Enforces single-representation invariant (T4-06): whenever a real Thing spawns on the client map,
    /// any visual placeholder with the same (MapId, ThingId) is immediately removed.
    /// </summary>
    public static bool RemoveOnLiveSpawn(int mapId, int thingId)
    {
        if (mapId < 0 || thingId <= 0) return false;
        bool removed;
        lock (Gate)
        {
            DeletedTombstones.Remove((mapId, thingId));
            removed = ActiveMarkers.Remove((mapId, thingId));
            if (_inspectedMarkerKey == (mapId, thingId))
                _inspectedMarkerKey = null;
            if (removed)
                MirrorCompatibilityRegistry.UpdateActiveVisualPlaceholderCount(ActiveMarkers.Count);
        }
        return removed;
    }

    /// <summary>
    /// Removes a visual marker on despawn / container-entry and records a deletion tombstone so stale packets cannot resurrect it.
    /// </summary>
    public static bool RecordDespawn(int mapId, int thingId, ulong explicitRevision = 0)
    {
        if (mapId < 0 || thingId <= 0) return false;
        bool hadMarker;
        lock (Gate)
        {
            ulong prevRev = ActiveMarkers.TryGetValue((mapId, thingId), out var cur) ? cur.Revision : 0UL;
            ulong prevTomb = DeletedTombstones.TryGetValue((mapId, thingId), out var t) ? t : 0UL;
            ulong baseRev = Math.Max(prevRev, Math.Max(prevTomb, _localRevisionCounter));
            ulong tombRev = explicitRevision > baseRev ? explicitRevision : baseRev + 1;
            if (tombRev > _localRevisionCounter)
                _localRevisionCounter = tombRev;

            hadMarker = ActiveMarkers.Remove((mapId, thingId));
            DeletedTombstones[(mapId, thingId)] = tombRev;
            if (_inspectedMarkerKey == (mapId, thingId))
                _inspectedMarkerKey = null;
            MirrorCompatibilityRegistry.UpdateActiveVisualPlaceholderCount(ActiveMarkers.Count);
        }
        MirrorCompatibilityRegistry.SetClientEntityDisplayMode(mapId, thingId, MirrorDisplayMode.FullNative, DefDegradationReason.None, advanceGeneration: true);
        return hadMarker;
    }

    public static void RemoveMap(int mapId)
    {
        if (mapId < 0) return;
        lock (Gate)
        {
            foreach (var k in ActiveMarkers.Keys.Where(k => k.MapId == mapId).ToArray())
                ActiveMarkers.Remove(k);
            foreach (var k in DeletedTombstones.Keys.Where(k => k.MapId == mapId).ToArray())
                DeletedTombstones.Remove(k);
            if (_inspectedMarkerKey?.MapId == mapId)
                _inspectedMarkerKey = null;
            MirrorCompatibilityRegistry.UpdateActiveVisualPlaceholderCount(ActiveMarkers.Count);
        }
        MirrorCompatibilityRegistry.ClearClientMap(mapId);
    }

    public static void ClearAll()
    {
        lock (Gate)
        {
            ActiveMarkers.Clear();
            DeletedTombstones.Clear();
            _localRevisionCounter = 0;
            _inspectedMarkerKey = null;
            _inspectedUntilMs = 0;
            MirrorCompatibilityRegistry.UpdateActiveVisualPlaceholderCount(0);
        }
    }

    private static int CountMapMarkersLocked(int mapId)
    {
        int count = 0;
        foreach (var k in ActiveMarkers.Keys)
        {
            if (k.MapId == mapId) count++;
        }
        return count;
    }

    // ==================== OnGUI Overlay Rendering (MapInterface_BeforeMainTabs) ====================

    public static void DrawActivePlaceholdersOnGUI()
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || Current.ProgramState != ProgramState.Playing)
            return;
        if (WorldRendererUtility.WorldSelected || Find.CurrentMap is not { } map || Find.CameraDriver == null)
            return;

        IReadOnlyList<MirrorPlaceholderRecord> markers;
        lock (Gate)
        {
            if (ActiveMarkers.Count == 0) return;
            markers = GetMarkersForMapSnapshot(map.uniqueID);
        }
        if (markers.Count == 0) return;

        CellRect viewRect = Find.CameraDriver.CurrentViewRect.ExpandedBy(16);
        var activeDesignator = Find.DesignatorManager?.SelectedDesignator;
        IntVec3 mouseCell = Verse.UI.MouseCell();

        var prevFont = Text.Font;
        var prevAnchor = Text.Anchor;
        var prevColor = GUI.color;

        try
        {
            Text.Font = GameFont.Tiny;
            for (int i = 0; i < markers.Count; i++)
            {
                var m = markers[i];
                var occ = m.OccupiedRect;
                if (!occ.Overlaps(viewRect)) continue;
                if (!IsAnyCellVisibleUnfogged(map, occ)) continue;

                Vector2 bl = Verse.UI.MapToUIPosition(new Vector3(occ.minX, 0f, occ.minZ));
                Vector2 tr = Verse.UI.MapToUIPosition(new Vector3(occ.maxX + 1, 0f, occ.maxZ + 1));
                float xMin = Mathf.Min(bl.x, tr.x);
                float xMax = Mathf.Max(bl.x, tr.x);
                float yMin = Mathf.Min(bl.y, tr.y);
                float yMax = Mathf.Max(bl.y, tr.y);
                var rect = new Rect(xMin, yMin, Mathf.Max(14f, xMax - xMin), Mathf.Max(14f, yMax - yMin));

                bool isInspected = _inspectedMarkerKey == (m.MapId, m.ThingId) && Environment.TickCount64 < _inspectedUntilMs;
                Color outline = isInspected
                    ? new Color(1f, 0.84f, 0.28f, 0.92f)
                    : new Color(0.86f, 0.68f, 0.24f, 0.72f);
                Color fill = new Color(0.14f, 0.16f, 0.20f, isInspected ? 0.42f : 0.26f);

                Widgets.DrawBoxSolidWithOutline(rect, fill, outline, 1);

                if (rect.width >= 28f && rect.height >= 16f)
                {
                    Text.Anchor = TextAnchor.MiddleCenter;
                    GUI.color = new Color(0.95f, 0.92f, 0.82f, 0.95f);
                    string tag = $"{m.Label} [{occ.Width}x{occ.Height}]";
                    Widgets.Label(rect.ContractedBy(2f), tag);
                }

                string reasonText = FormatReasonText(m.Reason, m.SourcePackageName);
                string tip = Commands.MirrorInteractionGuard.SafeTranslateFormat(
                    "RimCoop_CompatPlaceholderInspect", "{0} ({1}x{2}) — {3}", m.Label, occ.Width, occ.Height, reasonText);
                if (activeDesignator != null && occ.Contains(mouseCell))
                {
                    tip += "\n" + Commands.MirrorInteractionGuard.SafeTranslateFormat(
                        "RimCoop_CompatPlaceholderCellUnknown", "Cell ({0}, {1}) occupied by unloaded mod object", mouseCell.x, mouseCell.z);
                }
                TooltipHandler.TipRegion(rect, tip);

                if (activeDesignator == null &&
                    Event.current != null &&
                    Event.current.type == EventType.MouseDown &&
                    Event.current.button == 0 &&
                    rect.Contains(Event.current.mousePosition))
                {
                    _inspectedMarkerKey = (m.MapId, m.ThingId);
                    _inspectedUntilMs = Environment.TickCount64 + 6000;
                    Event.current.Use();
                }
            }

            DrawInspectedMarkerBanner(map);
        }
        finally
        {
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            GUI.color = prevColor;
        }
    }

    private static void DrawInspectedMarkerBanner(Map map)
    {
        if (_inspectedMarkerKey is not { } key || key.MapId != map.uniqueID || Environment.TickCount64 >= _inspectedUntilMs)
            return;
        if (!HasActiveMarker(key.MapId, key.ThingId, out var m))
            return;

        var occ = m.OccupiedRect;
        string reasonText = FormatReasonText(m.Reason, m.SourcePackageName);
        string text = Commands.MirrorInteractionGuard.SafeTranslateFormat(
            "RimCoop_CompatPlaceholderInspect", "{0} ({1}x{2}) — {3}", m.Label, occ.Width, occ.Height, reasonText);
        var cardRect = new Rect(16f, Verse.UI.screenHeight - 148f, 380f, 44f);
        Widgets.DrawBoxSolidWithOutline(cardRect, new Color(0.09f, 0.11f, 0.14f, 0.90f), new Color(0.86f, 0.68f, 0.24f, 0.85f), 1);
        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = Color.white;
        Widgets.Label(cardRect.ContractedBy(8f), text);
    }

    private static bool IsAnyCellVisibleUnfogged(Map map, CellRect rect)
    {
        var fog = map.fogGrid;
        foreach (var c in rect)
        {
            if (!c.InBounds(map)) continue;
            if (fog == null || !fog.IsFogged(c))
                return true;
        }
        return false;
    }

    public static string FormatReasonText(DefDegradationReason reason, string? packageName)
    {
        bool hasPkg = !string.IsNullOrWhiteSpace(packageName);
        return reason switch
        {
            DefDegradationReason.VersionMismatch => hasPkg
                ? Commands.MirrorInteractionGuard.SafeTranslateFormat("RimCoop_CompatVersionDiffNamed", "Mod version differs ({0})", packageName!)
                : Commands.MirrorInteractionGuard.SafeTranslateFormat("RimCoop_CompatVersionDiff", "Mod version differs"),
            DefDegradationReason.CatalogPending => Commands.MirrorInteractionGuard.SafeTranslateFormat("RimCoop_CompatCatalogPending", "Waiting for mod compatibility catalog"),
            _ => hasPkg
                ? Commands.MirrorInteractionGuard.SafeTranslateFormat("RimCoop_CompatMissingModNamed", "Missing mod: {0}", packageName!)
                : Commands.MirrorInteractionGuard.SafeTranslateFormat("RimCoop_MissingModPlaceholder", "Missing mod placeholder")
        };
    }
}
