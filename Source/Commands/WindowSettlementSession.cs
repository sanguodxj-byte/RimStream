using RimWorld;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

internal enum WindowSettlementSemantics { ConfirmOnly, CloseSettles, ReadOnly }
internal enum WindowSettlementCause { Confirm, AnimationComplete, Close, Cancel, ParentDestroyed }
internal enum WindowSettlementPhase { Unbound, AwaitingBinding, Bound, TerminationPending, Complete, Rejected, Cancelled, Stale, Unknown }
internal enum WindowSettlementActionResult { Accepted, DuplicateOrKnown, RefusedKeepBound, Stale }
internal enum WindowSettlementStatus { Bound, Complete, Rejected, Cancelled, Unknown }
internal readonly record struct WindowSettlementReceipt(WindowSettlementStatus Status, Guid OperationId);
internal readonly record struct WindowSettlementParams(int SelectionIndex, int Quantity, string? OptionKey = null)
{
    internal bool Valid => SelectionIndex >= 0 && Quantity >= 0 && (OptionKey == null || OptionKey.Length <= 64);
}
internal sealed record WindowSettlementOutcome(
    bool Accepted,
    bool AlreadyCommitted,
    WindowSettlementStatus Status,
    int[] AllocatedThingIds,
    string? Reason = null);
internal readonly record struct WindowSettlementSource(int MapId, int SourceThingId, int OwnerId, int ExpectedRevision)
{
    internal bool Valid => MapId >= 0 && SourceThingId >= 0 && OwnerId >= 0 && ExpectedRevision >= 0;
    internal InteractionOrder Order(string action, string key) => new(action, MapId, OwnerId, SourceThingId, 0, ExpectedRevision, key);
}
internal sealed record WindowSettlementBinding(long HostEpoch, int Generation, int MapId, int SourceThingId,
    int OwnerId, int ExpectedRevision, string Correlation, WindowSettlementSemantics Semantics, object? Parent = null,
    Type? ProviderType = null)
{
    internal WindowSettlementSource Source => new(MapId, SourceThingId, OwnerId, ExpectedRevision);
}
internal sealed record WindowSettlementCommand(
    string ActionKey, WindowSettlementSource Source, Guid OperationId, WindowSettlementCause Cause)
{
    internal InteractionOrder Order => Source.Order(ActionKey, OperationId.ToString("N"));
}

/// <summary>Host-owned id/correlation/terminal-result store. It has no gameplay callback or retry side effects.</summary>
internal sealed class HostWindowSettlementStore
{
    internal const int MaxActiveSessions = 128;
    internal const int MaxTerminalSessions = 256;
    internal const long BoundIdleLifetimeMs = 2 * 60_000;
    internal const long ResultLifetimeMs = 5 * 60_000;

    private sealed record Session(Guid Id, int Peer, long Epoch, WindowSettlementSource Source,
        WindowSettlementSemantics Semantics, string Correlation, WindowSettlementStatus Status,
        long LastActivityAt, long CompletedAt, Type? ProviderType = null);
    private readonly Dictionary<Guid, Session> sessions = new();
    private readonly Dictionary<(int Peer, string Correlation), Guid> correlations = new();
    private readonly Dictionary<(long Epoch, int MapId, int SourceThingId, int ExpectedRevision), Guid> committedSources = new();

    internal int ActiveSessionCount => sessions.Values.Count(s => s.Status == WindowSettlementStatus.Bound);
    internal int SessionCount => sessions.Count;
    internal int CorrelationCount => correlations.Count;
    internal int CommittedSourceCount => committedSources.Count;
    internal bool ContainsOperation(Guid operationId) => sessions.ContainsKey(operationId);

    internal bool TryBind(int peer, long epoch, WindowSettlementBinding binding, out Guid operationId, out bool duplicate, long? nowMsOverride = null)
    {
        operationId = Guid.Empty;
        duplicate = false;
        long nowMs = nowMsOverride ?? Environment.TickCount64;
        if (peer <= 0 || epoch <= 0 || binding.HostEpoch != epoch || !binding.Source.Valid ||
            binding.Semantics == WindowSettlementSemantics.ReadOnly || binding.Semantics is not WindowSettlementSemantics.ConfirmOnly and not WindowSettlementSemantics.CloseSettles ||
            string.IsNullOrWhiteSpace(binding.Correlation) || binding.Correlation.Length > 40) return false;
        var correlation = (peer, binding.Correlation);
        if (correlations.TryGetValue(correlation, out Guid existing))
        {
            if (!sessions.TryGetValue(existing, out var previous) || previous.Epoch != epoch ||
                previous.Source != binding.Source || previous.Semantics != binding.Semantics ||
                previous.ProviderType != binding.ProviderType) return false;
            if (previous.Status == WindowSettlementStatus.Bound)
                sessions[existing] = previous with { LastActivityAt = Math.Max(previous.LastActivityAt, nowMs) };
            operationId = existing;
            duplicate = true;
            return true;
        }
        if (ActiveSessionCount >= MaxActiveSessions)
        {
            Prune(nowMs);
            if (ActiveSessionCount >= MaxActiveSessions) return false;
        }
        operationId = Guid.NewGuid();
        sessions.Add(operationId, new(operationId, peer, epoch, binding.Source, binding.Semantics,
            binding.Correlation, WindowSettlementStatus.Bound, nowMs, 0, binding.ProviderType));
        correlations.Add(correlation, operationId);
        return true;
    }

    internal bool Touch(int peer, long epoch, Guid operationId, long? nowMsOverride = null)
    {
        if (!sessions.TryGetValue(operationId, out var entry) || entry.Peer != peer || entry.Epoch != epoch ||
            entry.Status != WindowSettlementStatus.Bound) return false;
        long nowMs = nowMsOverride ?? Environment.TickCount64;
        sessions[operationId] = entry with { LastActivityAt = Math.Max(entry.LastActivityAt, nowMs) };
        return true;
    }

    internal bool TrySettle(int peer, long epoch, Guid operationId, WindowSettlementCause cause,
        Func<bool> validate, out WindowSettlementStatus status, long? nowMsOverride = null)
    {
        status = WindowSettlementStatus.Rejected;
        long nowMs = nowMsOverride ?? Environment.TickCount64;
        if (!sessions.TryGetValue(operationId, out var entry) || entry.Peer != peer || entry.Epoch != epoch) return false;
        if (entry.Status != WindowSettlementStatus.Bound) { status = entry.Status; return false; }
        if (entry.Semantics == WindowSettlementSemantics.ConfirmOnly && cause == WindowSettlementCause.Close ||
            entry.Semantics == WindowSettlementSemantics.CloseSettles && cause is not WindowSettlementCause.Close and not WindowSettlementCause.Cancel ||
            cause == WindowSettlementCause.ParentDestroyed) return false;
        var result = cause == WindowSettlementCause.Cancel ? WindowSettlementStatus.Cancelled : WindowSettlementStatus.Complete;
        var sourceKey = (entry.Epoch, entry.Source.MapId, entry.Source.SourceThingId, entry.Source.ExpectedRevision);
        // Exclusive source-revision contention guard: when two peers race on the exact same
        // (Epoch, MapId, SourceThingId, ExpectedRevision), only the first Complete/Unknown winner holds it.
        if (result == WindowSettlementStatus.Complete && entry.Source.SourceThingId > 0 &&
            committedSources.TryGetValue(sourceKey, out Guid existingWinner) && existingWinner != operationId)
        {
            sessions[operationId] = entry with { Status = WindowSettlementStatus.Rejected, LastActivityAt = nowMs, CompletedAt = nowMs };
            status = WindowSettlementStatus.Rejected;
            return false;
        }
        try
        {
            if (!validate()) return false;
            // The binding is terminal before a native commit can re-enter this API.
            sessions[operationId] = entry with { Status = result, LastActivityAt = nowMs, CompletedAt = nowMs };
            if (result == WindowSettlementStatus.Complete && entry.Source.SourceThingId > 0)
                committedSources[sourceKey] = operationId;
            status = result;
            return true;
        }
        catch
        {
            sessions[operationId] = entry with { Status = WindowSettlementStatus.Unknown, LastActivityAt = nowMs, CompletedAt = nowMs };
            if (result == WindowSettlementStatus.Complete && entry.Source.SourceThingId > 0)
                committedSources[sourceKey] = operationId;
            status = WindowSettlementStatus.Unknown;
            return true;
        }
    }

    internal bool TryReconcileOperation(int peer, long epoch, Guid operationId,
        out WindowSettlementStatus status, out Guid sourceWinnerId)
    {
        status = WindowSettlementStatus.Rejected;
        sourceWinnerId = Guid.Empty;
        if (!sessions.TryGetValue(operationId, out var session) || session.Peer != peer || session.Epoch != epoch)
            return false;
        status = session.Status;
        if (session.Source.SourceThingId > 0)
        {
            var sourceKey = (session.Epoch, session.Source.MapId, session.Source.SourceThingId, session.Source.ExpectedRevision);
            committedSources.TryGetValue(sourceKey, out sourceWinnerId);
        }
        return true;
    }

    internal bool TryGetKnownStatus(int peer, long epoch, Guid operationId, out WindowSettlementStatus status)
    {
        status = WindowSettlementStatus.Rejected;
        if (!sessions.TryGetValue(operationId, out var session) || session.Peer != peer || session.Epoch != epoch) return false;
        status = session.Status;
        return true;
    }

    internal bool TryResolveSource(int peer, long epoch, Guid operationId, out WindowSettlementSource source, out WindowSettlementSemantics semantics) =>
        TryResolveSource(peer, epoch, operationId, out source, out semantics, out _);

    internal bool TryResolveSource(int peer, long epoch, Guid operationId, out WindowSettlementSource source, out WindowSettlementSemantics semantics, out Type? providerType)
    {
        source = default;
        semantics = WindowSettlementSemantics.ReadOnly;
        providerType = null;
        if (!sessions.TryGetValue(operationId, out var entry) || entry.Peer != peer || entry.Epoch != epoch) return false;
        source = entry.Source;
        semantics = entry.Semantics;
        providerType = entry.ProviderType;
        return true;
    }

    internal void NoteUnknown(int peer, long epoch, Guid operationId, long? nowMsOverride = null)
    {
        if (!sessions.TryGetValue(operationId, out var entry) || entry.Peer != peer || entry.Epoch != epoch) return;
        long nowMs = nowMsOverride ?? Environment.TickCount64;
        sessions[operationId] = entry with { Status = WindowSettlementStatus.Unknown, LastActivityAt = nowMs, CompletedAt = nowMs };
    }

    internal void NoteComplete(int peer, long epoch, Guid operationId, WindowSettlementStatus status, long? nowMsOverride = null)
    {
        if (status is not WindowSettlementStatus.Complete and not WindowSettlementStatus.Cancelled) return;
        if (!sessions.TryGetValue(operationId, out var entry) || entry.Peer != peer || entry.Epoch != epoch) return;
        long nowMs = nowMsOverride ?? Environment.TickCount64;
        sessions[operationId] = entry with { Status = status, LastActivityAt = nowMs, CompletedAt = nowMs };
    }

    internal void Disconnect(int peer)
    {
        // Uncommitted Bound sessions and their correlation index are released together;
        // committed/unknown terminal records remain until Prune so native commitments never replay.
        foreach (var pair in sessions.Where(p => p.Value.Peer == peer && p.Value.Status == WindowSettlementStatus.Bound).ToArray())
        {
            sessions.Remove(pair.Key);
            correlations.Remove((pair.Value.Peer, pair.Value.Correlation));
        }
    }

    internal void Prune(long nowMs)
    {
        // 1. Reclaim abandoned uncommitted Bound sessions whose idle activity lease expired.
        foreach (var pair in sessions.Where(p =>
                     p.Value.Status == WindowSettlementStatus.Bound &&
                     p.Value.LastActivityAt > 0 &&
                     nowMs - p.Value.LastActivityAt >= BoundIdleLifetimeMs).ToArray())
        {
            sessions.Remove(pair.Key);
            correlations.Remove((pair.Value.Peer, pair.Value.Correlation));
        }

        // 2. Bound terminal session history by count (<= 256) and TTL (5 min).
        var terminal = sessions.Where(p => p.Value.Status != WindowSettlementStatus.Bound)
            .OrderBy(p => p.Value.CompletedAt).ThenBy(p => p.Key).ToArray();
        int excess = Math.Max(0, terminal.Length - MaxTerminalSessions);
        int expired = 0;
        foreach (var item in terminal)
        {
            if (expired >= excess && (item.Value.CompletedAt <= 0 || nowMs - item.Value.CompletedAt < ResultLifetimeMs)) break;
            sessions.Remove(item.Key);
            correlations.Remove((item.Value.Peer, item.Value.Correlation));
            expired++;
        }

        // 3. Defensive sweep of any orphaned correlation pointing to a missing session.
        if (correlations.Count > sessions.Count)
        {
            foreach (var corr in correlations.Where(c => !sessions.ContainsKey(c.Value)).ToArray())
                correlations.Remove(corr.Key);
        }

        // 4. Prune committed source-revision claims whose owning session has expired/evicted.
        if (committedSources.Count > 0)
        {
            foreach (var claim in committedSources.Where(c => !sessions.ContainsKey(c.Value)).ToArray())
                committedSources.Remove(claim.Key);
        }
    }

    internal void Clear() { sessions.Clear(); correlations.Clear(); committedSources.Clear(); }
}

/// <summary>One window has one host operation. Keyboard/button/animation/close share this session.</summary>
internal sealed class WindowSettlementClient
{
    internal const int MaxClientWindowSessions = 16;
    internal const long TouchThrottleMs = 30_000;

    private sealed class Session
    {
        internal readonly object Window;
        internal readonly WindowSettlementBinding Binding;
        internal readonly Guid Correlation;
        internal Guid OperationId;
        internal WindowSettlementPhase Phase;
        internal WindowSettlementCause PendingCause;
        internal bool CancelBeforeBinding;
        internal long CreatedAt;
        internal long LastTouchedAt;
        internal Session(object window, WindowSettlementBinding binding, Guid correlation, long nowMs)
        {
            Window = window;
            Binding = binding;
            Correlation = correlation;
            CreatedAt = nowMs;
            LastTouchedAt = nowMs;
            Phase = WindowSettlementPhase.AwaitingBinding;
        }
    }
    private readonly Dictionary<Guid, Session> sessions = new();
    private readonly Func<WindowSettlementCommand, Action<WindowSettlementReceipt>, bool> submit;
    internal Action<object, WindowSettlementPhase>? ReceiptCompleted;
    private readonly Func<long> epoch;
    private readonly Func<int> generation;

    internal WindowSettlementClient(Func<WindowSettlementCommand, Action<WindowSettlementReceipt>, bool> submit,
        Func<long> epoch, Func<int> generation)
    {
        this.submit = submit ?? throw new ArgumentNullException(nameof(submit));
        this.epoch = epoch ?? throw new ArgumentNullException(nameof(epoch));
        this.generation = generation ?? throw new ArgumentNullException(nameof(generation));
    }
    internal int SessionCount => sessions.Count;

    internal WindowSettlementActionResult Bind(object window, WindowSettlementBinding binding,
        Guid? adoptedOperationId = null, Guid? correlation = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(binding);
        if (TryFind(window, out var existing)) return Existing(existing.Phase);
        long nowMs = Environment.TickCount64;
        if (sessions.Count >= MaxClientWindowSessions)
            ReclaimInactiveSessions(nowMs);
        if (sessions.Count >= MaxClientWindowSessions || binding.Generation != generation()) return WindowSettlementActionResult.RefusedKeepBound;
        var session = new Session(window, binding, correlation ?? Guid.NewGuid(), nowMs)
        {
            OperationId = adoptedOperationId ?? Guid.Empty,
            Phase = binding.Semantics == WindowSettlementSemantics.ReadOnly || adoptedOperationId is { } ? WindowSettlementPhase.Bound : WindowSettlementPhase.AwaitingBinding
        };
        if (binding.Semantics == WindowSettlementSemantics.ReadOnly)
        {
            sessions.Add(session.Correlation, session);
            return WindowSettlementActionResult.Accepted;
        }
        if (binding.HostEpoch != epoch()) return WindowSettlementActionResult.Stale;
        sessions.Add(session.Correlation, session);
        if (adoptedOperationId is { }) return WindowSettlementActionResult.Accepted;
        if (!submit(new WindowSettlementCommand("window.bind", binding.Source, session.Correlation, WindowSettlementCause.Confirm), receipt => AcceptBinding(session, receipt)))
        {
            sessions.Remove(session.Correlation);
            return WindowSettlementActionResult.RefusedKeepBound;
        }
        return WindowSettlementActionResult.Accepted;
    }

    internal bool Touch(object window, long? nowMsOverride = null, bool forceSend = false)
    {
        if (!TryFind(window, out var session)) return false;
        if (session.Binding.Generation != generation() || session.Binding.HostEpoch != epoch())
        {
            InvalidateReference(session);
            return false;
        }
        if (session.Phase != WindowSettlementPhase.Bound || session.Binding.Semantics == WindowSettlementSemantics.ReadOnly || session.OperationId == Guid.Empty)
            return false;
        long nowMs = nowMsOverride ?? Environment.TickCount64;
        if (!forceSend && nowMs - session.LastTouchedAt < TouchThrottleMs)
            return false;
        session.LastTouchedAt = nowMs;
        return submit(new WindowSettlementCommand("window.touch", session.Binding.Source, session.OperationId, WindowSettlementCause.Confirm), _ => { });
    }

    internal WindowSettlementActionResult RequestTermination(object window, WindowSettlementCause cause, bool ready = true)
    {
        if (!TryFind(window, out var session)) return WindowSettlementActionResult.Stale;
        if (session.Binding.Generation != generation() || session.Binding.HostEpoch != epoch())
        {
            InvalidateReference(session);
            return WindowSettlementActionResult.Stale;
        }
        if (session.Phase is WindowSettlementPhase.Complete or WindowSettlementPhase.Cancelled or WindowSettlementPhase.Rejected)
            return Existing(session.Phase);
        if (session.Phase is WindowSettlementPhase.Stale or WindowSettlementPhase.Unknown or WindowSettlementPhase.Unbound)
            return WindowSettlementActionResult.Stale;
        if (cause == WindowSettlementCause.ParentDestroyed)
        {
            InvalidateReference(session);
            return WindowSettlementActionResult.Stale;
        }
        if (session.Binding.Semantics == WindowSettlementSemantics.ReadOnly)
        {
            session.Phase = cause == WindowSettlementCause.Cancel ? WindowSettlementPhase.Cancelled : WindowSettlementPhase.Stale;
            return WindowSettlementActionResult.DuplicateOrKnown;
        }
        if (session.Phase == WindowSettlementPhase.AwaitingBinding && cause == WindowSettlementCause.Cancel)
            session.CancelBeforeBinding = true;
        if (session.Phase == WindowSettlementPhase.AwaitingBinding || session.OperationId == Guid.Empty)
            return WindowSettlementActionResult.RefusedKeepBound;
        if (!CauseAllowed(session.Binding.Semantics, cause) || (cause is not WindowSettlementCause.Cancel && !ready))
            return WindowSettlementActionResult.RefusedKeepBound;
        if (session.Phase == WindowSettlementPhase.TerminationPending) return WindowSettlementActionResult.DuplicateOrKnown;
        var action = cause == WindowSettlementCause.Cancel ? "window.cancel" :
            session.Binding.Semantics == WindowSettlementSemantics.CloseSettles ? "window.close" : "window.confirm";
        session.Phase = WindowSettlementPhase.TerminationPending;
        session.PendingCause = cause;
        session.LastTouchedAt = Environment.TickCount64;
        var command = new WindowSettlementCommand(action, session.Binding.Source, session.OperationId, cause);
        bool sent = submit(command, receipt => AcceptReceipt(session, receipt));
        if (!sent) session.Phase = WindowSettlementPhase.Bound;
        return sent ? WindowSettlementActionResult.Accepted : WindowSettlementActionResult.RefusedKeepBound;
    }

    internal WindowSettlementActionResult BeforeClose(object window, bool animationFinished = true)
    {
        if (!TryFind(window, out var session)) return WindowSettlementActionResult.DuplicateOrKnown;
        return RequestTermination(window, WindowSettlementCause.Close, animationFinished);
    }

    internal void InvalidateWindow(object window)
    {
        if (TryFind(window, out var session)) InvalidateReference(session);
    }

    internal void ReleaseWindow(object window)
    {
        if (TryFind(window, out var session))
        {
            InvalidateReference(session);
            sessions.Remove(session.Correlation);
        }
    }

    internal void InvalidateParent(object parent)
    {
        foreach (var session in sessions.Values.Where(s => ReferenceEquals(s.Binding.Parent, parent)).ToArray())
            InvalidateReference(session);
    }

    internal void Prune(long nowMs) => ReclaimInactiveSessions(nowMs);

    private void ReclaimInactiveSessions(long nowMs)
    {
        long curEpoch = epoch();
        int curGen = generation();
        foreach (var pair in sessions.ToArray())
        {
            var s = pair.Value;
            bool epochInvalid = s.Binding.HostEpoch != curEpoch || s.Binding.Generation != curGen;
            bool windowClosed = s.Window is Window win && !win.IsOpen;
            bool isTerminalOrStale = s.Phase is WindowSettlementPhase.Complete or WindowSettlementPhase.Cancelled or
                                     WindowSettlementPhase.Rejected or WindowSettlementPhase.Stale or
                                     WindowSettlementPhase.Unknown or WindowSettlementPhase.Unbound;
            bool idleExpired = (s.Phase is WindowSettlementPhase.AwaitingBinding or WindowSettlementPhase.Bound) &&
                               windowClosed &&
                               nowMs - s.LastTouchedAt >= HostWindowSettlementStore.BoundIdleLifetimeMs;
            if (epochInvalid || windowClosed && isTerminalOrStale || isTerminalOrStale || idleExpired)
            {
                InvalidateReference(s);
                sessions.Remove(pair.Key);
            }
        }
    }

    internal bool TryGetPhase(object window, out WindowSettlementPhase phase)
    {
        phase = WindowSettlementPhase.Unbound;
        if (!TryFind(window, out var session)) return false;
        phase = session.Phase;
        return true;
    }

    internal bool TryGetSource(object window, out WindowSettlementSource source)
    {
        source = default;
        if (!TryFind(window, out var session)) return false;
        source = session.Binding.Source;
        return true;
    }

    internal void InvalidateConnection() => Clear();

    internal bool CanExecuteOriginal(object window)
    {
        // A registered settlement always owns its input; no native client mutation ran beforehand.
        return !TryFind(window, out _);
    }

    internal void Clear() => sessions.Clear();

    private void InvalidateReference(Session session) => session.Phase = WindowSettlementPhase.Stale;

    private void AcceptBinding(Session session, WindowSettlementReceipt receipt)
    {
        if (!sessions.ContainsKey(session.Correlation) || session.Binding.HostEpoch != epoch() || session.Binding.Generation != generation())
        {
            if (sessions.ContainsKey(session.Correlation)) InvalidateReference(session);
            return;
        }
        if (session.Phase == WindowSettlementPhase.Stale) return;
        if (receipt.OperationId == Guid.Empty && receipt.Status == WindowSettlementStatus.Bound)
        {
            session.Phase = WindowSettlementPhase.Rejected;
            ReceiptCompleted?.Invoke(session.Window, session.Phase);
            return;
        }
        session.OperationId = receipt.OperationId;
        switch (receipt.Status)
        {
            case WindowSettlementStatus.Bound:
                session.Phase = WindowSettlementPhase.Bound;
                break;
            case WindowSettlementStatus.Complete:
                session.Phase = WindowSettlementPhase.Complete;
                break;
            case WindowSettlementStatus.Cancelled:
                session.Phase = WindowSettlementPhase.Cancelled;
                break;
            case WindowSettlementStatus.Unknown:
                session.Phase = WindowSettlementPhase.Unknown;
                break;
            default:
                session.Phase = WindowSettlementPhase.Rejected;
                break;
        }
        if (session.Phase == WindowSettlementPhase.Bound && session.CancelBeforeBinding)
            RequestTermination(session.Window, WindowSettlementCause.Cancel);
        if (session.Phase is WindowSettlementPhase.Complete or WindowSettlementPhase.Cancelled or WindowSettlementPhase.Unknown)
            ReceiptCompleted?.Invoke(session.Window, session.Phase);
    }

    private void AcceptReceipt(Session session, WindowSettlementReceipt receipt)
    {
        if (!sessions.ContainsKey(session.Correlation) || session.Binding.HostEpoch != epoch() || session.Binding.Generation != generation())
        {
            if (sessions.ContainsKey(session.Correlation)) InvalidateReference(session);
            return;
        }
        if (receipt.OperationId != session.OperationId || session.Phase == WindowSettlementPhase.Stale) return;
        session.Phase = receipt.Status switch
        {
            WindowSettlementStatus.Complete => WindowSettlementPhase.Complete,
            WindowSettlementStatus.Cancelled => WindowSettlementPhase.Cancelled,
            WindowSettlementStatus.Rejected => WindowSettlementPhase.Rejected,
            WindowSettlementStatus.Unknown => WindowSettlementPhase.Unknown,
            _ => WindowSettlementPhase.Rejected,
        };
        ReceiptCompleted?.Invoke(session.Window, session.Phase);
    }

    private bool TryFind(object window, out Session session)
    {
        foreach (var item in sessions.Values)
            if (ReferenceEquals(item.Window, window)) { session = item; return true; }
        session = null!;
        return false;
    }

    private static bool CauseAllowed(WindowSettlementSemantics semantics, WindowSettlementCause cause)
    {
        if (cause == WindowSettlementCause.Cancel) return true;
        return semantics switch
        {
            WindowSettlementSemantics.ConfirmOnly => cause is WindowSettlementCause.Confirm or WindowSettlementCause.AnimationComplete,
            WindowSettlementSemantics.CloseSettles => cause == WindowSettlementCause.Close,
            _ => false,
        };
    }

    private static WindowSettlementActionResult Existing(WindowSettlementPhase phase) => phase switch
    {
        WindowSettlementPhase.Stale or WindowSettlementPhase.Unknown or WindowSettlementPhase.Unbound => WindowSettlementActionResult.Stale,
        WindowSettlementPhase.Bound => WindowSettlementActionResult.DuplicateOrKnown,
        WindowSettlementPhase.AwaitingBinding => WindowSettlementActionResult.RefusedKeepBound,
        _ => WindowSettlementActionResult.DuplicateOrKnown,
    };
}

internal sealed record WindowSettlementProvider(Type WindowType, WindowSettlementSemantics Semantics,
    Func<Window, WindowSettlementBinding?> Describe, Func<Window, bool> Ready,
    Func<int, Map, WindowSettlementSource, bool> Validate,
    Func<int, Map, WindowSettlementSource, HostInteractionBus.Outcome>? Commit,
    bool AutoClose, Action<Window>? CloseAfterReceipt, Func<Window, Window?>? Preview,
    Func<Window, Event, WindowSettlementCause?>? ClassifyInput = null,
    Func<WindowSettlementSource, bool>? MatchSource = null,
    Func<int, Map, WindowSettlementSource, HostInteractionBus.Outcome>? Cancel = null,
    Func<int, Map, WindowSettlementSource, TransactionResource[]>? Resources = null);

/// <summary>
/// Versioned over the existing Interaction channel. Binding receipts carry a host-generated Guid;
/// ordinary transaction receipts remain nine bytes and older peers ignore this specific response safely.
/// </summary>
internal static class WindowSettlementSession
{
    private const int MaxCachedAssignments = 256;
    private readonly record struct AssignmentRecord(Guid OperationId, long CreatedAtMs);

    private static HostWindowSettlementStore Store { get; } = new();
    private static readonly List<WindowSettlementProvider> Providers = new();
    private static readonly Dictionary<(int Peer, Guid Correlation), AssignmentRecord> Assignments = new();
    private static readonly Dictionary<(int Scope, string DefName), string> ClosedLegacyScopes = new();
    private static WindowSettlementClient? client;
    private static bool hostWired;
    private static bool uiWired;

    internal static int ActiveHostSessionCount => Store.ActiveSessionCount;
    internal static int HostSessionCount => Store.SessionCount;
    internal static int HostCorrelationCount => Store.CorrelationCount;
    internal static int HostCommittedSourceCount => Store.CommittedSourceCount;
    internal static int HostAssignmentCount => Assignments.Count;
    internal static int ClientSessionCount => client?.SessionCount ?? 0;

    internal static void CloseLegacySideEffectScope(int scope, string reason, string? defName = null)
    {
        if (scope is < 6 or > 8) return;
        string normalizedDef = defName ?? string.Empty;
        ClosedLegacyScopes[(scope, normalizedDef)] = string.IsNullOrWhiteSpace(reason)
            ? $"Migrated to authoritative host settlement (scope {scope})"
            : reason;
    }

    internal static bool IsLegacySideEffectScopeClosed(int scope, string? defName, out string? reason)
    {
        reason = null;
        if (scope is < 6 or > 8) return false;
        if (ClosedLegacyScopes.TryGetValue((scope, string.Empty), out string? wholeScopeReason))
        {
            reason = wholeScopeReason;
            return true;
        }
        if (!string.IsNullOrEmpty(defName) && ClosedLegacyScopes.TryGetValue((scope, defName), out string? defReason))
        {
            reason = defReason;
            return true;
        }
        return false;
    }

    internal static bool IsWindowManagedBySettlement(Window? window) =>
        window != null && TryLocalProvider(window, out var provider) && provider.Semantics != WindowSettlementSemantics.ReadOnly;

    internal static bool IsLegacyScopeClosedForWindow(Window? window, int scope, string? defName, out string? reason)
    {
        if (IsLegacySideEffectScopeClosed(scope, defName, out reason))
            return true;
        if (IsWindowManagedBySettlement(window))
        {
            reason = $"Active window '{window!.GetType().Name}' is managed by WindowSettlementSession; legacy scope {scope} suppressed.";
            return true;
        }
        reason = null;
        return false;
    }

    internal static bool TryReconcileHostOperation(int peer, long epoch, Guid operationId,
        out WindowSettlementStatus status, out Guid sourceWinnerId) =>
        Store.TryReconcileOperation(peer, epoch, operationId, out status, out sourceWinnerId);

    internal static void Register<TWindow>(WindowSettlementSemantics semantics,
        Func<TWindow, WindowSettlementBinding?> describe,
        Func<int, Map, WindowSettlementSource, bool> validate,
        Func<TWindow, bool>? ready = null,
        Func<int, Map, WindowSettlementSource, HostInteractionBus.Outcome>? commit = null,
        bool nativeCloseHandled = false,
        bool autoClose = false,
        Action<TWindow>? closeAfterReceipt = null,
        Func<TWindow, Window?>? readonlyPreview = null,
        Func<TWindow, Event, WindowSettlementCause?>? classifyInput = null,
        Func<WindowSettlementSource, bool>? matchSource = null,
        Func<int, Map, WindowSettlementSource, HostInteractionBus.Outcome>? onCancel = null,
        Func<int, Map, WindowSettlementSource, TransactionResource[]>? resources = null) where TWindow : Window
    {
        ArgumentNullException.ThrowIfNull(describe);
        ArgumentNullException.ThrowIfNull(validate);
        // Do not pretend the old PostClose can be undone. If there is no interception,
        // registration is deliberately read-only and never obtains a host settlement id.
        bool canSettle = nativeCloseHandled && semantics != WindowSettlementSemantics.ReadOnly && commit != null;
        var effectiveSemantics = canSettle ? semantics : WindowSettlementSemantics.ReadOnly;
        var provider = new WindowSettlementProvider(typeof(TWindow), effectiveSemantics,
            w => describe((TWindow)w), w => ready?.Invoke((TWindow)w) ?? true, validate,
            effectiveSemantics == WindowSettlementSemantics.ReadOnly ? null : commit, autoClose,
            closeAfterReceipt == null ? null : w => closeAfterReceipt((TWindow)w),
            canSettle ? null : w => readonlyPreview?.Invoke((TWindow)w) ?? new Dialog_MessageBox("RimCoop_InteractionRejected".Translate()),
            classifyInput == null ? null : (w, ev) => classifyInput((TWindow)w, ev),
            matchSource,
            effectiveSemantics == WindowSettlementSemantics.ReadOnly ? null : onCancel,
            effectiveSemantics == WindowSettlementSemantics.ReadOnly ? null : resources);
        Providers.RemoveAll(p => p.WindowType == typeof(TWindow));
        Providers.Add(provider);
        EnsureHostWired();
    }

    internal static WindowSettlementActionResult RequestTermination(Window window, WindowSettlementCause cause)
    {
        if (window == null || client == null || !TryLocalProvider(window, out var provider))
            return WindowSettlementActionResult.Stale;
        return client.RequestTermination(window, cause, provider.Ready(window));
    }

    internal static Guid ResolveOperationId(int peer, InteractionOrder order)
    {
        if (!RimCoopSession.IsHost || order.Action != "window.bind" || !Guid.TryParseExact(order.Key, "N", out var correlation)) return Guid.Empty;
        return Assignments.TryGetValue((peer, correlation), out var record) ? record.OperationId : Guid.Empty;
    }

    internal static bool TryDecodeAssignmentReply(byte[]? data, out long request, out Guid operation)
    {
        request = 0;
        operation = Guid.Empty;
        if (data == null || data.Length != 25 || data[8] != 3) return false;
        request = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(data);
        operation = new Guid(data.AsSpan(9, 16));
        return request > 0 && operation != Guid.Empty;
    }

    private static void EnsureHostWired()
    {
        if (hostWired) return;
        hostWired = true;
        HostInteractionBus.RegisterAssignmentResolver("window.bind", ResolveOperationId);
        HostInteractionBus.Register("window.bind", HostBind, resources: Resources);
        HostInteractionBus.Register("window.touch", HostTouch, resources: Resources);
        HostInteractionBus.Register("window.confirm", HostConfirm, resources: Resources);
        HostInteractionBus.Register("window.close", HostClose, resources: Resources);
        HostInteractionBus.Register("window.cancel", HostCancel, resources: Resources);
        RimCoopSession.HostPeerDisconnected += HandleHostPeerDisconnected;
        RimCoopSession.NetworkPumped += () => PruneHostAndClient(Environment.TickCount64);
        CommandSessionBridge.SessionReset += Reset;
    }

    internal static void HandleHostPeerDisconnected(int peer)
    {
        Store.Disconnect(peer);
        foreach (var key in Assignments.Keys.Where(k => k.Peer == peer).ToArray())
            Assignments.Remove(key);
    }

    internal static void PruneHostAndClient(long nowMs)
    {
        Store.Prune(nowMs);
        PruneAssignments(nowMs);
        if (client != null && Current.ProgramState == ProgramState.Playing && Find.WindowStack?.Windows is { } openWindows)
        {
            for (int i = 0; i < openWindows.Count; i++)
            {
                if (openWindows[i] is { } win && TryLocalProvider(win, out var p) && p.Semantics != WindowSettlementSemantics.ReadOnly)
                    client.Touch(win, nowMs);
            }
        }
    }

    private static void PruneAssignments(long nowMs)
    {
        foreach (var pair in Assignments.Where(a =>
                     !Store.ContainsOperation(a.Value.OperationId) ||
                     (a.Value.CreatedAtMs > 0 && nowMs - a.Value.CreatedAtMs >= HostWindowSettlementStore.ResultLifetimeMs)).ToArray())
        {
            Assignments.Remove(pair.Key);
        }

        if (Assignments.Count > MaxCachedAssignments)
        {
            int excess = Assignments.Count - MaxCachedAssignments;
            foreach (var oldest in Assignments.OrderBy(a => a.Value.CreatedAtMs).ThenBy(a => a.Key.Correlation).Take(excess).ToArray())
                Assignments.Remove(oldest.Key);
        }
    }

    private static TransactionResource[] Resources(int peer, Map map, InteractionOrder order)
    {
        if (order.Action is "window.confirm" or "window.close" or "window.cancel" &&
            Guid.TryParseExact(order.Key, "N", out var operation) &&
            Store.TryResolveSource(peer, RimCoopSession.HostEpoch, operation, out var source, out _, out var providerType) &&
            TryFindRegisteredProvider(providerType, out var provider) && provider.Resources != null)
        {
            try
            {
                var declared = provider.Resources(peer, map, source);
                if (declared != null && declared.Length > 0) return declared;
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "WindowSettlement.Resources", ex);
            }
        }
        if (order.Action is "window.bind" or "window.touch" && order.OwnerId > 0) return [TransactionResource.Entity(order.OwnerId, shared: true)];
        if (order.SourceId > 0) return [TransactionResource.Entity(order.SourceId)];
        return [new TransactionResource("rimcoop.window", order.MapId)];
    }

    private static HostInteractionBus.Outcome HostBind(int peer, Map map, InteractionOrder order)
    {
        if (!Guid.TryParseExact(order.Key, "N", out var correlation)) return HostInteractionBus.Outcome.Denied;
        var source = new WindowSettlementSource(order.MapId, order.SourceId, order.OwnerId, order.Expected);
        if (!TryGetProvider(peer, map, source, out var provider, out var semantics) || semantics == WindowSettlementSemantics.ReadOnly)
            return HostInteractionBus.Outcome.Denied;
        long nowMs = Environment.TickCount64;
        var binding = new WindowSettlementBinding(RimCoopSession.HostEpoch, peer, source.MapId, source.SourceThingId,
            source.OwnerId, source.ExpectedRevision, order.Key, semantics, ProviderType: provider.WindowType);
        if (!Store.TryBind(peer, RimCoopSession.HostEpoch, binding, out var id, out _, nowMs))
            return HostInteractionBus.Outcome.Denied;
        Assignments[(peer, correlation)] = new AssignmentRecord(id, nowMs);
        if (Assignments.Count > MaxCachedAssignments)
            PruneAssignments(nowMs);
        return HostInteractionBus.Outcome.Done;
    }

    private static HostInteractionBus.Outcome HostTouch(int peer, Map map, InteractionOrder order)
    {
        if (!Guid.TryParseExact(order.Key, "N", out var operation)) return HostInteractionBus.Outcome.Denied;
        return Store.Touch(peer, RimCoopSession.HostEpoch, operation) ? HostInteractionBus.Outcome.Done : HostInteractionBus.Outcome.Denied;
    }

    private static HostInteractionBus.Outcome HostConfirm(int peer, Map map, InteractionOrder order) => Settle(peer, map, order, WindowSettlementCause.Confirm);
    private static HostInteractionBus.Outcome HostClose(int peer, Map map, InteractionOrder order) => Settle(peer, map, order, WindowSettlementCause.Close);
    private static HostInteractionBus.Outcome HostCancel(int peer, Map map, InteractionOrder order) => Settle(peer, map, order, WindowSettlementCause.Cancel);

    private static HostInteractionBus.Outcome Settle(int peer, Map map, InteractionOrder order, WindowSettlementCause cause)
    {
        if (!Guid.TryParseExact(order.Key, "N", out var operation) ||
            !Store.TryResolveSource(peer, RimCoopSession.HostEpoch, operation, out var source, out var semantics, out var providerType))
            return HostInteractionBus.Outcome.Denied;
        if (source.MapId != order.MapId || source.SourceThingId != order.SourceId || source.OwnerId != order.OwnerId || source.ExpectedRevision != order.Expected)
            return HostInteractionBus.Outcome.Denied;
        WindowSettlementProvider provider;
        if (providerType != null)
        {
            if (!TryFindRegisteredProvider(providerType, out provider) || provider.Semantics != semantics ||
                (provider.MatchSource != null && !provider.MatchSource(source)) ||
                !SafeValidate(provider, peer, map, source))
                return HostInteractionBus.Outcome.Denied;
        }
        else if (!TryGetProvider(peer, map, source, out provider, out var providerSemantics) || providerSemantics != semantics)
        {
            return HostInteractionBus.Outcome.Denied;
        }
        if (cause != WindowSettlementCause.Cancel && provider.Commit == null)
            return HostInteractionBus.Outcome.Denied;
        if (!Store.TrySettle(peer, RimCoopSession.HostEpoch, operation, cause, static () => true, out var status))
            return HostInteractionBus.Outcome.Denied;
        if (status == WindowSettlementStatus.Unknown)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "WindowSettlement.Native", new InvalidOperationException("Settlement entered an unknown outcome."));
            return HostInteractionBus.Outcome.Uncertain;
        }
        if (cause == WindowSettlementCause.Cancel)
        {
            if (provider.Cancel == null) return HostInteractionBus.Outcome.Done;
            try
            {
                var cancelResult = provider.Cancel(peer, map, source);
                if (!cancelResult.Accepted)
                {
                    Store.NoteUnknown(peer, RimCoopSession.HostEpoch, operation);
                    return HostInteractionBus.Outcome.Uncertain;
                }
                if (cancelResult.Settled != null)
                {
                    Store.NoteUnknown(peer, RimCoopSession.HostEpoch, operation);
                    var settled = cancelResult.Settled;
                    cancelResult = cancelResult with { Settled = () =>
                    {
                        if (!settled()) return false;
                        Store.NoteComplete(peer, RimCoopSession.HostEpoch, operation, WindowSettlementStatus.Cancelled);
                        return true;
                    } };
                }
                return cancelResult;
            }
            catch (Exception ex)
            {
                Store.NoteUnknown(peer, RimCoopSession.HostEpoch, operation);
                SyncFaultTracker.RecordCritical(SyncFaultCategory.AuthoritativeExecution, "WindowSettlement.Cancel", ex);
                return HostInteractionBus.Outcome.Uncertain;
            }
        }
        try
        {
            var result = provider.Commit!(peer, map, source);
            if (!result.Accepted)
            {
                Store.NoteUnknown(peer, RimCoopSession.HostEpoch, operation);
                return HostInteractionBus.Outcome.Uncertain;
            }
            if (result.Settled != null)
            {
                Store.NoteUnknown(peer, RimCoopSession.HostEpoch, operation);
                var settled = result.Settled;
                result = result with { Settled = () =>
                {
                    if (!settled()) return false;
                    Store.NoteComplete(peer, RimCoopSession.HostEpoch, operation, WindowSettlementStatus.Complete);
                    return true;
                } };
            }
            return result;
        }
        catch (Exception ex)
        {
            Store.NoteUnknown(peer, RimCoopSession.HostEpoch, operation);
            SyncFaultTracker.RecordCritical(SyncFaultCategory.AuthoritativeExecution, "WindowSettlement.Commit", ex);
            return HostInteractionBus.Outcome.Uncertain;
        }
    }

    private static bool TryFindRegisteredProvider(Type? windowType, out WindowSettlementProvider provider)
    {
        provider = null!;
        if (windowType == null) return false;
        foreach (var candidate in Providers)
            if (candidate.WindowType == windowType) { provider = candidate; return true; }
        return false;
    }

    private static bool SafeValidate(WindowSettlementProvider candidate, int peer, Map map, WindowSettlementSource source)
    {
        try { return candidate.Validate(peer, map, source); }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "WindowSettlement.Validate", ex);
            return false;
        }
    }

    private static bool TryGetProvider(int peer, Map map, WindowSettlementSource source,
        out WindowSettlementProvider provider, out WindowSettlementSemantics semantics)
    {
        provider = null!;
        semantics = WindowSettlementSemantics.ReadOnly;
        int matches = 0;
        foreach (var candidate in Providers)
        {
            if (candidate.MatchSource != null && !candidate.MatchSource(source))
                continue;
            if (!SafeValidate(candidate, peer, map, source)) continue;
            if (++matches > 1) return false;
            provider = candidate;
            semantics = candidate.Semantics;
        }
        return matches == 1;
    }

    internal static void EnsureUiWired()
    {
        if (uiWired) return;
        uiWired = true;
        WindowLifecycleHub.RegisterAddPrefix("WindowSettlement.Open", Open);
        WindowLifecycleHub.RegisterBeforeRemove("WindowSettlement.PreRemove", BeforeRemove);
        WindowLifecycleHub.RegisterRemovePostfix("WindowSettlement.PostRemove", AfterRemove);
        RimCoopSession.ClientDisconnected += _ => client?.InvalidateConnection();
        CommandSessionBridge.SessionReset += () => client?.InvalidateConnection();
    }

    private static bool Open(Window window)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote || !TryLocalProvider(window, out var provider)) return true;
        if (provider.Preview != null) return ShowReadOnlyPreview(window, provider);
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || CoopPresenceManager.IsLocalSpectator) return RejectedWindow();
        return BindLocal(window, provider);
    }

    internal static Window? CreateReadOnlyPreview(Window source)
    {
        return TryLocalProvider(source, out var provider) && provider.Preview != null ? provider.Preview(source) : null;
    }

    private static bool ShowReadOnlyPreview(Window source, WindowSettlementProvider provider)
    {
        try
        {
            var preview = provider.Preview?.Invoke(source);
            // The original is not admitted, so none of its existing close callbacks can award on the mirror.
            if (preview == null || ReferenceEquals(preview, source) || preview is Dialog_MessageBox == false)
                throw new InvalidOperationException("A read-only preview must be a safe dialog backed by a provider.");
            Find.WindowStack.Add(preview);
            return false;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "WindowSettlement.ReadOnlyPreview", ex);
            return RejectedWindow();
        }
    }

    private static bool BindLocal(Window window, WindowSettlementProvider provider)
    {
        try
        {
            if (client == null) client = new WindowSettlementClient(Submit, () => RimCoopSession.HostEpoch,
                () => RimCoopSession.ClientConnection?.ActiveGeneration ?? 0);
            client.ReceiptCompleted = OnReceipt;
            var binding = provider.Describe(window);
            if (binding == null) return RejectedWindow();
            var parent = binding.Parent ?? (UniversalWindowSideEffectRelay.TryGetChildModWindowOwner(window, out var owner) ? owner : null);
            binding = binding with { HostEpoch = RimCoopSession.HostEpoch,
                Generation = RimCoopSession.ClientConnection?.ActiveGeneration ?? 0, Parent = parent };
            return client.Bind(window, binding) is WindowSettlementActionResult.Accepted or WindowSettlementActionResult.DuplicateOrKnown;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "WindowSettlement.Open", ex);
            return RejectedWindow();
        }
    }

    private static bool Submit(WindowSettlementCommand command, Action<WindowSettlementReceipt> complete)
    {
        Guid operation = command.OperationId;
        WindowSettlementStatus Failure(InteractionResult result) => result == InteractionResult.Unknown ? WindowSettlementStatus.Unknown : WindowSettlementStatus.Rejected;
        if (command.ActionKey == "window.bind")
        {
            return HostInteractionBus.Submit(command.Order,
                success: null,
                assignment => complete(new WindowSettlementReceipt(WindowSettlementStatus.Bound, assignment)),
                failure: result => { complete(new WindowSettlementReceipt(Failure(result), Guid.Empty)); HostInteractionBus.Notify(result); });
        }
        if (command.ActionKey == "window.touch")
        {
            return HostInteractionBus.Submit(command.Order,
                success: () => complete(new WindowSettlementReceipt(WindowSettlementStatus.Bound, operation)),
                failure: _ => { });
        }
        var successStatus = command.Cause == WindowSettlementCause.Cancel ? WindowSettlementStatus.Cancelled : WindowSettlementStatus.Complete;
        return HostInteractionBus.Submit(command.Order,
            () => complete(new WindowSettlementReceipt(successStatus, operation)),
            failure: result => { complete(new WindowSettlementReceipt(Failure(result), operation)); HostInteractionBus.Notify(result); });
    }

    private static bool BeforeRemove(Window window)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote || !TryLocalProvider(window, out var provider) || client == null) return true;
        if (!client.TryGetPhase(window, out var phase)) return provider.Semantics != WindowSettlementSemantics.ReadOnly ? RejectedWindow() : true;
        if (phase is WindowSettlementPhase.Stale or WindowSettlementPhase.Unknown or WindowSettlementPhase.Complete or WindowSettlementPhase.Cancelled or WindowSettlementPhase.Rejected) return true;
        var decision = client.BeforeClose(window, provider.Ready(window));
        return decision == WindowSettlementActionResult.Stale || decision == WindowSettlementActionResult.DuplicateOrKnown && ProviderFinished(window, provider);
    }

    private static bool ProviderFinished(Window window, WindowSettlementProvider provider) => provider.Semantics == WindowSettlementSemantics.ReadOnly;

    private static void OnReceipt(object target, WindowSettlementPhase phase)
    {
        if (phase is not WindowSettlementPhase.Complete and not WindowSettlementPhase.Cancelled ||
            target is not Window window || !window.IsOpen || !TryLocalProvider(window, out var provider)) return;
        // No fallback to native award/PostClose here. The registered proxy/controller owns safe closing.
        if (phase != WindowSettlementPhase.Cancelled && !provider.AutoClose) return;
        try { provider.CloseAfterReceipt?.Invoke(window); }
        catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "WindowSettlement.CloseReceipt", ex); }
    }

    private static void AfterRemove(Window window, bool removed)
    {
        if (removed && client != null)
        {
            client.InvalidateParent(window);
            client.ReleaseWindow(window);
        }
    }

    internal static bool BeforeInput(Window window)
    {
        return BeforeInput(window, Event.current, MirrorWorldBootstrap.IsCurrentGameMirror, CoopPresenceManager.IsLocalSpectator);
    }

    internal static bool BeforeInput(Window window, Event? ev, bool isCurrentGameMirror, bool isLocalSpectator)
    {
        if (!isCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote || !TryLocalProvider(window, out var provider) || client == null) return false;
        if (provider.Semantics == WindowSettlementSemantics.ReadOnly) return false;
        if (ev == null || !(ev.isMouse || ev.isKey)) return false;
        if (ev.type is not EventType.MouseDown and not EventType.KeyDown) return false;
        if (isLocalSpectator)
        {
            ev.Use();
            HostInteractionBus.Notify(InteractionResult.Rejected);
            return true;
        }

        WindowSettlementCause? mappedCause = null;
        if (provider.ClassifyInput != null)
        {
            try { mappedCause = provider.ClassifyInput(window, ev); }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "WindowSettlement.ClassifyInput", ex);
                ev.Use();
                HostInteractionBus.Notify(InteractionResult.Rejected);
                return true;
            }
        }

        if (mappedCause == null)
        {
            if (ev.isKey && ev.keyCode == KeyCode.Escape)
                mappedCause = WindowSettlementCause.Cancel;
            else if (ev.isKey && (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter) &&
                     provider.Semantics == WindowSettlementSemantics.ConfirmOnly)
                mappedCause = WindowSettlementCause.Confirm;
            else
            {
                // Ordinary mouse clicks (scrollbars, tabs, Cancel/Close buttons) and non-settlement keys
                // must reach the window's GUI controls while renewing the active session lease.
                client.Touch(window);
                return false;
            }
        }

        var result = client.RequestTermination(window, mappedCause.Value, provider.Ready(window));
        FocusWindowCurrent(ev, result);
        return true;
    }

    private static void FocusWindowCurrent(Event ev, WindowSettlementActionResult result)
    {
        if (result is WindowSettlementActionResult.RefusedKeepBound or WindowSettlementActionResult.Stale)
            HostInteractionBus.Notify(InteractionResult.Rejected);
        ev.Use();
    }

    private static bool TryLocalProvider(Window window, out WindowSettlementProvider provider)
    {
        provider = null!;
        foreach (var candidate in Providers)
        {
            if (candidate.WindowType == window.GetType()) { provider = candidate; return true; }
            if (provider == null && candidate.WindowType.IsAssignableFrom(window.GetType())) provider = candidate;
        }
        return provider != null;
    }

    private static bool RejectedWindow()
    {
        HostInteractionBus.Notify(InteractionResult.Rejected);
        return false;
    }

    internal static void AttachClientForTests(WindowSettlementClient? testClient) => client = testClient;

    internal static void ResetForTests()
    {
        Reset();
        Providers.Clear();
        ClosedLegacyScopes.Clear();
        client = null;
        // Bus/Hub subscriptions are process-wide and retain unique keys; never re-register duplicate routes.
    }

    private static void Reset()
    {
        Store.Clear();
        Assignments.Clear();
        client?.InvalidateConnection();
    }
}
