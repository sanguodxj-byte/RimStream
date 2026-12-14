using RimWorld;
using UnityEngine;
using Verse;

namespace RimStream.Commands;

/// <summary>Runs a synchronous native action with the peer's map and selection.</summary>
internal sealed class RemoteActionContext : IDisposable
{
    private readonly Game _game;
    private readonly MapInterface _mapUi;
    private readonly sbyte _priorMapIndex;
    private readonly Selector _priorSelector;
    private readonly Targeter _priorTargeter;
    private readonly DesignatorManager _priorDesignators;
    private readonly Event? _priorEvent;

    internal Event Input { get; }

    private RemoteActionContext(Game game, MapInterface mapUi, sbyte mapIndex, IEnumerable<object> selection, int mouseButton)
    {
        var selector = new Selector();
        selector.SelectedObjectsListForReading.AddRange(selection);
        var targeter = new Targeter();
        var designators = new DesignatorManager();
        Input = new Event { type = EventType.MouseDown, button = mouseButton };

        _game = game;
        _mapUi = mapUi;
        _priorMapIndex = game.currentMapIndex;
        _priorSelector = mapUi.selector;
        _priorTargeter = mapUi.targeter;
        _priorDesignators = mapUi.designatorManager;
        _priorEvent = Event.current;

        // Changing Game.CurrentMap via its setter also clears the host's UI and changes ambient audio.
        game.currentMapIndex = mapIndex;
        mapUi.selector = selector;
        mapUi.targeter = targeter;
        mapUi.designatorManager = designators;
        Event.current = Input;
    }

    internal static RemoteActionContext? Enter(Map map, IEnumerable<object> selection, int mouseButton = 0)
    {
        var game = Current.Game;
        var mapUi = Find.MapUI;
        int index = game?.Maps.IndexOf(map) ?? -1;
        return game != null && mapUi != null && index is >= 0 and <= sbyte.MaxValue
            ? new RemoteActionContext(game, mapUi, (sbyte)index, selection, mouseButton)
            : null;
    }

    public void Dispose()
    {
        _game.currentMapIndex = _priorMapIndex;
        _mapUi.selector = _priorSelector;
        _mapUi.targeter = _priorTargeter;
        _mapUi.designatorManager = _priorDesignators;
        Event.current = _priorEvent;
    }
}
