using System.Reflection;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

/// <summary>Runs a synchronous native action with isolated Host map/UI/camera/world-mode state.</summary>
internal sealed class RemoteActionContext : IDisposable
{
    private static readonly FieldInfo? CameraRootPosField =
        typeof(CameraDriver).GetField("rootPos", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly Game _game;
    private readonly MapInterface? _mapUi;
    private readonly sbyte _priorMapIndex;
    private readonly Selector? _priorSelector;
    private readonly Targeter? _priorTargeter;
    private readonly DesignatorManager? _priorDesignators;
    private readonly Event? _priorEvent;
    private readonly bool _swappedEvent;
    private readonly WorldRenderer? _worldRenderer;
    private readonly WorldRenderMode _priorWorldRenderMode;
    private readonly CameraDriver? _cameraDriver;
    private readonly bool _hasPriorCamera;
    private readonly Vector3 _priorCamPos;
    private readonly float _priorCamSize;

    internal Event Input { get; }

    private RemoteActionContext(Game game, MapInterface? mapUi, sbyte? targetMapIndex, IEnumerable<object>? selection, int mouseButton, bool swapEvent)
    {
        _game = game;
        _mapUi = mapUi;
        _priorMapIndex = game.currentMapIndex;
        _worldRenderer = Find.World?.renderer;
        _priorWorldRenderMode = _worldRenderer?.wantedMode ?? WorldRenderMode.None;
        Input = new Event { type = EventType.MouseDown, button = mouseButton };

        _cameraDriver = Find.CameraDriver;
        if (_cameraDriver != null && CameraRootPosField?.GetValue(_cameraDriver) is Vector3 camPos)
        {
            _hasPriorCamera = true;
            _priorCamPos = camPos;
            _priorCamSize = _cameraDriver.RootSize;
        }

        if (mapUi != null)
        {
            var selector = new Selector();
            if (selection != null)
                selector.SelectedObjectsListForReading.AddRange(selection);
            var targeter = new Targeter();
            var designators = new DesignatorManager();

            _priorSelector = mapUi.selector;
            _priorTargeter = mapUi.targeter;
            _priorDesignators = mapUi.designatorManager;

            mapUi.selector = selector;
            mapUi.targeter = targeter;
            mapUi.designatorManager = designators;
        }

        if (targetMapIndex.HasValue)
        {
            // Changing Game.CurrentMap via its setter also clears the host's UI and changes ambient audio.
            game.currentMapIndex = targetMapIndex.Value;
        }

        _swappedEvent = swapEvent;
        if (swapEvent)
        {
            _priorEvent = Event.current;
            Event.current = Input;
        }
    }

    internal static RemoteActionContext? Enter(Map map, IEnumerable<object> selection, int mouseButton = 0)
    {
        var game = Current.Game;
        var mapUi = Find.MapUI;
        int index = game?.Maps.IndexOf(map) ?? -1;
        return game != null && mapUi != null && index is >= 0 and <= sbyte.MaxValue
            ? new RemoteActionContext(game, mapUi, (sbyte)index, selection, mouseButton, swapEvent: true)
            : null;
    }

    internal static RemoteActionContext? EnterMapless()
    {
        var game = Current.Game;
        return game != null
            ? new RemoteActionContext(game, Find.MapUI, targetMapIndex: null, selection: null, mouseButton: 0, swapEvent: false)
            : null;
    }

    internal static bool IsSelectionObjectAlive(object? obj) => obj switch
    {
        null => false,
        Plan p => p.planManager?.AllPlans?.Contains(p) == true,
        Zone z => z.zoneManager?.AllZones?.Contains(z) == true,
        Thing t => !t.Destroyed && t.Spawned,
        WorldObject wo => !wo.Destroyed && wo.Spawned,
        _ => true
    };

    internal static int PruneStaleSelection(Selector? selector)
    {
        var selected = selector?.SelectedObjectsListForReading;
        if (selector == null || selected == null || selected.Count == 0) return 0;

        int pruned = 0;
        var snapshot = new List<object>(selected);
        for (int i = 0; i < snapshot.Count; i++)
        {
            if (!IsSelectionObjectAlive(snapshot[i]))
            {
                selector.Deselect(snapshot[i]);
                pruned++;
            }
        }
        return pruned;
    }

    internal static int PruneStaleWorldSelection(WorldSelector? selector)
    {
        var selected = selector?.SelectedObjects;
        if (selector == null || selected == null || selected.Count == 0) return 0;

        int pruned = 0;
        var snapshot = new List<WorldObject>(selected);
        for (int i = 0; i < snapshot.Count; i++)
        {
            if (!IsSelectionObjectAlive(snapshot[i]))
            {
                selector.Deselect(snapshot[i]);
                pruned++;
            }
        }
        return pruned;
    }

    public void Dispose()
    {
        _game.currentMapIndex = _priorMapIndex;
        if (_mapUi != null)
        {
            if (_priorSelector != null)
            {
                _mapUi.selector = _priorSelector;
                PruneStaleSelection(_priorSelector);
            }
            if (_priorTargeter != null)
                _mapUi.targeter = _priorTargeter;
            if (_priorDesignators != null)
                _mapUi.designatorManager = _priorDesignators;
        }
        PruneStaleWorldSelection(Find.World?.UI?.selector);
        if (_worldRenderer != null && _worldRenderer.wantedMode != _priorWorldRenderMode)
            _worldRenderer.wantedMode = _priorWorldRenderMode;
        if (_hasPriorCamera && _cameraDriver != null && CameraRootPosField?.GetValue(_cameraDriver) is Vector3 curPos &&
            (curPos != _priorCamPos || _cameraDriver.RootSize != _priorCamSize))
        {
            _cameraDriver.SetRootPosAndSize(_priorCamPos, _priorCamSize);
        }
        if (_swappedEvent)
            Event.current = _priorEvent;
    }
}
