namespace RimCoop.Commands;

public readonly record struct PromptTargetContext(int MapId, int[] TargetThingIds);

/// <summary>
/// Bounded Host-side session store for G2 remote prompts (FloatMenu &amp; Dialog_Slider).
/// Enforces peer ownership, HostEpoch isolation, single-use consumption, per-peer cap, and TTL cleanup.
/// Pure C# so lifecycle &amp; security invariants can be exercised offline.
/// </summary>
public sealed class RemotePromptManager
{
    public const int DefaultMaxPendingPerPeer = 16;
    public const long DefaultSessionTtlMs = 120_000;

    public static RemotePromptManager Shared { get; } = new();

    private enum PromptSessionKind : byte
    {
        FloatMenu = 1,
        Slider = 2,
        MapTarget = 3,
        WorldTarget = 4,
        MessageBox = 5
    }

    private sealed class PromptEntry
    {
        public long SessionId;
        public int PeerId;
        public long HostEpoch;
        public PromptSessionKind Kind;
        public PromptTargetContext Target;
        public long CreatedAtMs;
        public Action?[]? MenuActions;
        public Action<int>? SliderConfirm;
        public int SliderMin;
        public int SliderMax;
        public Action<int, int, int>? TargetConfirm;
        public Action<int, int, int>? TargetPreview;
        public Action? TargetPreviewStop;
        public RemoteMapTargetConfirm PreviewPoint;
        public long PreviewUntil;
        public Action? MessageBoxButtonA;
        public Action? MessageBoxButtonB;
        public Action? MessageBoxCancel;
    }

    private readonly int _maxPendingPerPeer;
    private readonly long _sessionTtlMs;
    private readonly Dictionary<long, PromptEntry> _sessions = new();
    private readonly Dictionary<int, Queue<long>> _peerQueues = new();
    private readonly Dictionary<int, long> _activePreviews = new();
    internal const int PreviewIntervalMs = 80;
    internal const int PreviewLifetimeMs = 400;

    private long _activeHostEpoch;
    private long _nextSessionId;

    public RemotePromptManager(
        int maxPendingPerPeer = DefaultMaxPendingPerPeer,
        long sessionTtlMs = DefaultSessionTtlMs)
    {
        _maxPendingPerPeer = Math.Max(1, maxPendingPerPeer);
        _sessionTtlMs = Math.Max(100, sessionTtlMs);
    }

    public long ActiveHostEpoch => _activeHostEpoch;
    public int ActiveSessionCount => _sessions.Count;

    private static void StopEntryPreview(PromptEntry entry)
    {
        entry.TargetPreview = null;
        var stop = Interlocked.Exchange(ref entry.TargetPreviewStop, null);
        stop?.Invoke();
    }

    public void BindHostEpoch(long hostEpoch)
    {
        if (hostEpoch <= 0) throw new ArgumentOutOfRangeException(nameof(hostEpoch));
        _activeHostEpoch = hostEpoch;
        _activePreviews.Clear();
        foreach (var entry in _sessions.Values)
            StopEntryPreview(entry);
        _sessions.Clear();
        _peerQueues.Clear();
    }

    public void ClearHostEpoch()
    {
        _activeHostEpoch = 0;
        _activePreviews.Clear();
        foreach (var entry in _sessions.Values)
            StopEntryPreview(entry);
        _sessions.Clear();
        _peerQueues.Clear();
    }

    public void OnPeerDisconnected(int peerId)
    {
        _activePreviews.Remove(peerId);
        if (!_peerQueues.TryGetValue(peerId, out var q)) return;
        while (q.Count > 0)
        {
            if (_sessions.Remove(q.Dequeue(), out var entry))
                StopEntryPreview(entry);
        }
        _peerQueues.Remove(peerId);
    }

    public void PruneExpired(long nowMs)
    {
        if (_sessions.Count == 0) return;

        var expired = new List<long>();
        foreach (var kv in _sessions)
        {
            if (nowMs - kv.Value.CreatedAtMs > _sessionTtlMs)
                expired.Add(kv.Key);
        }

        for (int i = 0; i < expired.Count; i++)
        {
            RemoveSession(expired[i]);
        }
    }

    private void StopOlderMapPreviews(int peerId)
    {
        if (_peerQueues.TryGetValue(peerId, out var existingQueue))
        {
            foreach (long existingId in existingQueue)
            {
                if (_sessions.TryGetValue(existingId, out var previous) && previous.Kind == PromptSessionKind.MapTarget)
                    StopEntryPreview(previous);
            }
        }
        _activePreviews.Remove(peerId);
    }

    public long RegisterFloatMenu(
        int peerId,
        long hostEpoch,
        int mapId,
        int[] targetThingIds,
        Action?[] optionActions,
        long nowMs)
    {
        ArgumentNullException.ThrowIfNull(optionActions);
        if (hostEpoch <= 0 || hostEpoch != _activeHostEpoch)
            throw new InvalidOperationException("Host epoch mismatch when registering FloatMenu prompt.");

        PruneExpired(nowMs);
        EnsurePeerCapacity(peerId);

        long sessionId = ++_nextSessionId;
        var entry = new PromptEntry
        {
            SessionId = sessionId,
            PeerId = peerId,
            HostEpoch = hostEpoch,
            Kind = PromptSessionKind.FloatMenu,
            Target = new PromptTargetContext(mapId, targetThingIds ?? Array.Empty<int>()),
            CreatedAtMs = nowMs,
            MenuActions = optionActions
        };
        TrackEntry(entry);
        return sessionId;
    }

    public long RegisterSlider(
        int peerId,
        long hostEpoch,
        int mapId,
        int[] targetThingIds,
        int from,
        int to,
        Action<int> confirmAction,
        long nowMs)
    {
        ArgumentNullException.ThrowIfNull(confirmAction);
        if (hostEpoch <= 0 || hostEpoch != _activeHostEpoch)
            throw new InvalidOperationException("Host epoch mismatch when registering Dialog_Slider prompt.");

        PruneExpired(nowMs);
        EnsurePeerCapacity(peerId);

        long sessionId = ++_nextSessionId;
        var entry = new PromptEntry
        {
            SessionId = sessionId,
            PeerId = peerId,
            HostEpoch = hostEpoch,
            Kind = PromptSessionKind.Slider,
            Target = new PromptTargetContext(mapId, targetThingIds ?? Array.Empty<int>()),
            CreatedAtMs = nowMs,
            SliderConfirm = confirmAction,
            SliderMin = Math.Min(from, to),
            SliderMax = Math.Max(from, to)
        };
        TrackEntry(entry);
        return sessionId;
    }

    public bool TryConsumeFloatMenu(
        int peerId,
        in RemoteFloatMenuSelect reply,
        long nowMs,
        out PromptTargetContext target,
        out Action? action)
    {
        target = default;
        action = null;
        if (_activeHostEpoch <= 0 || reply.HostEpoch != _activeHostEpoch) return false;
        if (!_sessions.TryGetValue(reply.PromptSessionId, out var entry)) return false;
        if (entry.PeerId != peerId || entry.HostEpoch != _activeHostEpoch || entry.Kind != PromptSessionKind.FloatMenu)
            return false;

        if (nowMs - entry.CreatedAtMs > _sessionTtlMs)
        {
            RemoveSession(entry.SessionId);
            return false;
        }

        var actions = entry.MenuActions;
        if (actions == null || reply.OptionIndex < 0 || reply.OptionIndex >= actions.Length)
            return false;

        RemoveSession(entry.SessionId);
        target = entry.Target;
        action = actions[reply.OptionIndex];
        return true;
    }

    public bool TryConsumeSlider(
        int peerId,
        in RemoteSliderConfirm reply,
        long nowMs,
        out PromptTargetContext target,
        out Action<int>? confirmAction,
        out int validatedValue)
    {
        target = default;
        confirmAction = null;
        validatedValue = 0;
        if (_activeHostEpoch <= 0 || reply.HostEpoch != _activeHostEpoch) return false;
        if (!_sessions.TryGetValue(reply.PromptSessionId, out var entry)) return false;
        if (entry.PeerId != peerId || entry.HostEpoch != _activeHostEpoch || entry.Kind != PromptSessionKind.Slider)
            return false;

        if (nowMs - entry.CreatedAtMs > _sessionTtlMs)
        {
            RemoveSession(entry.SessionId);
            return false;
        }

        if (reply.Value < entry.SliderMin || reply.Value > entry.SliderMax)
            return false;

        RemoveSession(entry.SessionId);
        target = entry.Target;
        confirmAction = entry.SliderConfirm;
        validatedValue = reply.Value;
        return confirmAction != null;
    }

    public long RegisterMapTarget(
        int peerId,
        long hostEpoch,
        int mapId,
        int[] targetThingIds,
        Action<int, int, int> confirmAction,
        long nowMs)
    {
        ArgumentNullException.ThrowIfNull(confirmAction);
        if (hostEpoch <= 0 || hostEpoch != _activeHostEpoch)
            throw new InvalidOperationException("Host epoch mismatch when registering MapTarget prompt.");

        PruneExpired(nowMs);
        EnsurePeerCapacity(peerId);
        StopOlderMapPreviews(peerId);

        long sessionId = ++_nextSessionId;
        var entry = new PromptEntry
        {
            SessionId = sessionId,
            PeerId = peerId,
            HostEpoch = hostEpoch,
            Kind = PromptSessionKind.MapTarget,
            Target = new PromptTargetContext(mapId, targetThingIds ?? Array.Empty<int>()),
            CreatedAtMs = nowMs,
            TargetConfirm = confirmAction
        };
        TrackEntry(entry);
        return sessionId;
    }

    // Only the host can attach a visual callback. A preview never consumes or
    // extends a prompt, and can never dispatch a confirmation.
    internal void AttachMapPreview(long sessionId, Action<int, int, int> preview, Action? onStop = null)
    {
        if (!_sessions.TryGetValue(sessionId, out var entry) || entry.Kind != PromptSessionKind.MapTarget) return;
        // A client can only have one map targeter. Late samples from an old
        // targeter must not steal the effect from a newer session.
        foreach (long id in _peerQueues[entry.PeerId])
            if (id < sessionId && _sessions.TryGetValue(id, out var previous))
                StopEntryPreview(previous);
        entry.TargetPreview = preview;
        entry.TargetPreviewStop = onStop;
        _activePreviews.Remove(entry.PeerId);
    }

    internal bool UpdateMapPreview(int peerId, in RemoteMapTargetConfirm point, long nowMs)
    {
        if (point.HostEpoch != _activeHostEpoch ||
            !_sessions.TryGetValue(point.PromptSessionId, out var entry) ||
            entry.PeerId != peerId || entry.TargetPreview == null || nowMs - entry.CreatedAtMs > _sessionTtlMs) return false;
        if (point is { CellX: -1, CellZ: -1, TargetThingId: -1 })
        {
            _activePreviews.Remove(peerId);
            StopEntryPreview(entry);
            return true;
        }
        if (point.CellX < 0 || point.CellZ < 0 || point.TargetThingId < -1) return false;
        entry.PreviewPoint = point;
        entry.PreviewUntil = nowMs + PreviewLifetimeMs;
        _activePreviews[peerId] = entry.SessionId;
        return true;
    }

    internal void PumpMapPreviews(long nowMs)
    {
        if (_activePreviews.Count == 0) return;
        foreach (var (peer, id) in _activePreviews)
        {
            if (!_sessions.TryGetValue(id, out var entry) || entry.TargetPreview == null ||
                nowMs >= entry.PreviewUntil || nowMs - entry.CreatedAtMs > _sessionTtlMs)
            {
                _activePreviews.Remove(peer);
                continue;
            }
            var point = entry.PreviewPoint;
            entry.TargetPreview(point.CellX, point.CellZ, point.TargetThingId);
        }
    }

    public bool TryConsumeMapTarget(
        int peerId,
        in RemoteMapTargetConfirm reply,
        long nowMs,
        out PromptTargetContext target,
        out Action<int, int, int>? confirmAction)
    {
        target = default;
        confirmAction = null;
        if (_activeHostEpoch <= 0 || reply.HostEpoch != _activeHostEpoch) return false;
        if (!_sessions.TryGetValue(reply.PromptSessionId, out var entry)) return false;
        if (entry.PeerId != peerId || entry.HostEpoch != _activeHostEpoch || entry.Kind != PromptSessionKind.MapTarget)
            return false;

        if (nowMs - entry.CreatedAtMs > _sessionTtlMs)
        {
            RemoveSession(entry.SessionId, stopPreview: true);
            return false;
        }

        RemoveSession(entry.SessionId, stopPreview: false);
        target = entry.Target;
        confirmAction = entry.TargetConfirm;
        return confirmAction != null;
    }

    public long RegisterWorldTarget(
        int peerId,
        long hostEpoch,
        int mapId,
        int[] targetThingIds,
        Action<int, int, int> confirmAction,
        long nowMs)
    {
        ArgumentNullException.ThrowIfNull(confirmAction);
        if (hostEpoch <= 0 || hostEpoch != _activeHostEpoch)
            throw new InvalidOperationException("Host epoch mismatch when registering WorldTarget prompt.");

        PruneExpired(nowMs);
        EnsurePeerCapacity(peerId);
        StopOlderMapPreviews(peerId);

        long sessionId = ++_nextSessionId;
        var entry = new PromptEntry
        {
            SessionId = sessionId,
            PeerId = peerId,
            HostEpoch = hostEpoch,
            Kind = PromptSessionKind.WorldTarget,
            Target = new PromptTargetContext(mapId, targetThingIds ?? Array.Empty<int>()),
            CreatedAtMs = nowMs,
            TargetConfirm = confirmAction
        };
        TrackEntry(entry);
        return sessionId;
    }

    public bool TryConsumeWorldTarget(
        int peerId,
        in RemoteWorldTargetConfirm reply,
        long nowMs,
        out PromptTargetContext target,
        out Action<int, int, int>? confirmAction)
    {
        target = default;
        confirmAction = null;
        if (_activeHostEpoch <= 0 || reply.HostEpoch != _activeHostEpoch) return false;
        if (!_sessions.TryGetValue(reply.PromptSessionId, out var entry)) return false;
        if (entry.PeerId != peerId || entry.HostEpoch != _activeHostEpoch || entry.Kind != PromptSessionKind.WorldTarget)
            return false;

        if (nowMs - entry.CreatedAtMs > _sessionTtlMs)
        {
            RemoveSession(entry.SessionId, stopPreview: true);
            return false;
        }

        RemoveSession(entry.SessionId, stopPreview: false);
        target = entry.Target;
        confirmAction = entry.TargetConfirm;
        return confirmAction != null;
    }

    public long RegisterMessageBox(
        int peerId,
        long hostEpoch,
        int mapId,
        int[] targetThingIds,
        Action? buttonAAction,
        Action? buttonBAction,
        Action? cancelAction,
        long nowMs)
    {
        if (hostEpoch <= 0 || hostEpoch != _activeHostEpoch)
            throw new InvalidOperationException("Host epoch mismatch when registering Dialog_MessageBox prompt.");

        PruneExpired(nowMs);
        EnsurePeerCapacity(peerId);

        long sessionId = ++_nextSessionId;
        var entry = new PromptEntry
        {
            SessionId = sessionId,
            PeerId = peerId,
            HostEpoch = hostEpoch,
            Kind = PromptSessionKind.MessageBox,
            Target = new PromptTargetContext(mapId, targetThingIds ?? Array.Empty<int>()),
            CreatedAtMs = nowMs,
            MessageBoxButtonA = buttonAAction,
            MessageBoxButtonB = buttonBAction,
            MessageBoxCancel = cancelAction
        };
        TrackEntry(entry);
        return sessionId;
    }

    public bool TryConsumeMessageBox(
        int peerId,
        in RemoteMessageBoxResponse reply,
        long nowMs,
        out PromptTargetContext target,
        out Action? action)
    {
        target = default;
        action = null;
        if (_activeHostEpoch <= 0 || reply.HostEpoch != _activeHostEpoch || reply.Choice > 2) return false;
        if (!_sessions.TryGetValue(reply.PromptSessionId, out var entry)) return false;
        if (entry.PeerId != peerId || entry.HostEpoch != _activeHostEpoch || entry.Kind != PromptSessionKind.MessageBox)
            return false;

        if (nowMs - entry.CreatedAtMs > _sessionTtlMs)
        {
            RemoveSession(entry.SessionId);
            return false;
        }

        RemoveSession(entry.SessionId);
        target = entry.Target;
        action = reply.Choice switch
        {
            0 => entry.MessageBoxButtonA,
            1 => entry.MessageBoxButtonB,
            2 => entry.MessageBoxCancel,
            _ => null
        };
        return true;
    }

    private void TrackEntry(PromptEntry entry)
    {
        _sessions.Add(entry.SessionId, entry);
        if (!_peerQueues.TryGetValue(entry.PeerId, out var q))
        {
            q = new Queue<long>();
            _peerQueues[entry.PeerId] = q;
        }
        q.Enqueue(entry.SessionId);
    }

    private void EnsurePeerCapacity(int peerId)
    {
        if (!_peerQueues.TryGetValue(peerId, out var q)) return;

        // Compact dead entries at head before checking capacity
        while (q.Count > 0 && !_sessions.ContainsKey(q.Peek()))
            q.Dequeue();

        while (q.Count >= _maxPendingPerPeer)
        {
            long oldest = q.Dequeue();
            if (_sessions.Remove(oldest, out var evicted))
            {
                if (_activePreviews.TryGetValue(peerId, out long activeId) && activeId == oldest)
                    _activePreviews.Remove(peerId);
                StopEntryPreview(evicted);
            }
        }
    }

    private void RemoveSession(long sessionId, bool stopPreview = true)
    {
        if (_sessions.Remove(sessionId, out var entry))
        {
            if (_activePreviews.TryGetValue(entry.PeerId, out long activeId) && activeId == sessionId)
                _activePreviews.Remove(entry.PeerId);
            if (stopPreview)
            {
                StopEntryPreview(entry);
            }
            else
            {
                entry.TargetPreview = null;
                entry.TargetPreviewStop = null;
            }
            if (_peerQueues.TryGetValue(entry.PeerId, out var q))
            {
                while (q.Count > 0 && !_sessions.ContainsKey(q.Peek()))
                    q.Dequeue();
                if (q.Count == 0) _peerQueues.Remove(entry.PeerId);
            }
        }
    }
}
