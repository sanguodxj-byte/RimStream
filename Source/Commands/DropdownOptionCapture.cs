using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Shared FloatMenu option tagging and local dropdown edit capture lifecycle.
/// Every observer that needs to diff state around <see cref="FloatMenuOption.Chosen"/> tags the
/// options of the menu it opened through <see cref="DropdownOptionTagTable{T}"/> and registers one
/// begin/end participant here. <c>FloatMenuOption.Chosen</c> is hooked once (in
/// <see cref="UniversalIntentPatches"/>); participants never add their own Harmony hooks.
/// </summary>
internal static class DropdownOptionCapture
{
    internal static readonly AccessTools.FieldRef<FloatMenu, List<FloatMenuOption>?> OptionsRef =
        AccessTools.FieldRefAccess<FloatMenu, List<FloatMenuOption>?>("options");

    internal static List<FloatMenuOption>? Options(FloatMenu? menu) => menu == null ? null : OptionsRef(menu);

    private sealed record Participant(string Key, Func<FloatMenuOption?, object?> Begin, Action<object?> End);

    internal sealed class CaptureState(object?[] states)
    {
        internal object?[] States { get; } = states;
    }

    private static readonly object Gate = new();

    // Built-in participants keep their historical begin/end order: ITab first, Gizmo second.
    private static Participant[] _participants =
    [
        new("GenericITabCompSync", GenericITabCompSync.BeginDropdownOptionCapture,
            GenericITabCompSync.EndDropdownOptionCapture),
        new("UniversalGizmoInteractionObserver", UniversalGizmoInteractionObserver.BeginDropdownOptionCapture,
            state => UniversalGizmoInteractionObserver.EndDropdownOptionCapture(state))
    ];

    internal static int ParticipantCount => Volatile.Read(ref _participants).Length;

    internal static IReadOnlyList<string> ParticipantKeys => Volatile.Read(ref _participants).Select(p => p.Key).ToArray();

    /// <summary>Registers an additional capture participant; duplicate keys are ignored.</summary>
    internal static bool Register(string key, Func<FloatMenuOption?, object?> begin, Action<object?> end)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(begin);
        ArgumentNullException.ThrowIfNull(end);
        lock (Gate)
        {
            var current = _participants;
            for (int i = 0; i < current.Length; i++)
                if (string.Equals(current[i].Key, key, StringComparison.Ordinal))
                    return false;
            var next = new Participant[current.Length + 1];
            Array.Copy(current, next, current.Length);
            next[^1] = new Participant(key, begin, end);
            Volatile.Write(ref _participants, next);
            return true;
        }
    }

    /// <summary>Captures baselines for every participant whose tag table knows this option.</summary>
    internal static object? Begin(FloatMenuOption? option)
    {
        var participants = Volatile.Read(ref _participants);
        object?[]? states = null;
        for (int i = 0; i < participants.Length; i++)
        {
            object? state = participants[i].Begin(option);
            if (state != null)
                (states ??= new object?[participants.Length])[i] = state;
        }
        return states == null ? null : new CaptureState(states);
    }

    /// <summary>Flushes diffs for each participant that produced a baseline in <see cref="Begin"/>.</summary>
    internal static void End(object? state)
    {
        if (state is not CaptureState capture) return;
        var participants = Volatile.Read(ref _participants);
        int count = Math.Min(participants.Length, capture.States.Length);
        for (int i = 0; i < count; i++)
        {
            if (capture.States[i] is { } participantState)
                participants[i].End(participantState);
        }
    }
}

/// <summary>Weak per-option tag table shared by dropdown capture participants.</summary>
internal sealed class DropdownOptionTagTable<T> where T : class
{
    private readonly ConditionalWeakTable<FloatMenuOption, T> _table = new();

    /// <summary>Tags every option of <paramref name="menu"/>; returns the number of tagged options.</summary>
    internal int Tag(FloatMenu? menu, T tag) => Tag(DropdownOptionCapture.Options(menu), tag);

    internal int Tag(IReadOnlyList<FloatMenuOption>? options, T tag)
    {
        ArgumentNullException.ThrowIfNull(tag);
        if (options == null || options.Count == 0) return 0;
        int tagged = 0;
        for (int i = 0; i < options.Count; i++)
        {
            var option = options[i];
            if (option == null) continue;
            _table.Remove(option);
            _table.Add(option, tag);
            tagged++;
        }
        return tagged;
    }

    internal bool TryGet(FloatMenuOption? option, out T tag)
    {
        if (option != null && _table.TryGetValue(option, out var found))
        {
            tag = found;
            return true;
        }
        tag = null!;
        return false;
    }
}
