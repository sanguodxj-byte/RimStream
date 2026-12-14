namespace RimStream.Core;

[Flags]
public enum PeerPermissions : byte
{
    None = 0,
    Control = 1 << 0,
    Chat = 1 << 1,
    Ping = 1 << 2,

    Spectator = Chat | Ping,
    Default = Control | Chat | Ping
}

/// <summary>
/// Item 16: Host-side multi-client permission registry (Controller / Spectator / Muted)
/// and concurrent target/cell conflict arbiter (first-come-first-served within a short contention window).
/// Pure C# with no Unity/RimWorld dependencies so it can be verified directly in offline tests.
/// </summary>
public sealed class PeerPermissionManager
{
    public static PeerPermissionManager Shared { get; } = new();

    private readonly object _gate = new();
    private readonly Dictionary<int, PeerPermissions> _permissions = new();
    private readonly Dictionary<(int MapId, long TargetKey), (int PeerId, long ExpiresMs)> _contentionSlots = new();

    internal event Action<int, PeerPermissions>? PermissionsChanged;

    public const long DefaultContentionWindowMs = 150;

    public int SpectatorRejectedCount { get; private set; }
    public int ConflictRejectedCount { get; private set; }

    public void Reset()
    {
        lock (_gate)
        {
            _permissions.Clear();
            _contentionSlots.Clear();
            SpectatorRejectedCount = 0;
            ConflictRejectedCount = 0;
        }
    }

    public void RegisterPeer(int peerId, PeerPermissions initial = PeerPermissions.Default)
    {
        lock (_gate)
        {
            _permissions[peerId] = initial;
        }
    }

    public void RemovePeer(int peerId)
    {
        lock (_gate)
        {
            _permissions.Remove(peerId);
        }
    }

    public PeerPermissions GetPermissions(int peerId)
    {
        lock (_gate)
        {
            return _permissions.TryGetValue(peerId, out var perms) ? perms : PeerPermissions.Default;
        }
    }

    public void SetPermissions(int peerId, PeerPermissions permissions)
    {
        lock (_gate)
        {
            _permissions[peerId] = permissions;
        }
        PermissionsChanged?.Invoke(peerId, permissions);
    }

    public void SetSpectatorMode(int peerId, bool spectator)
    {
        lock (_gate)
        {
            var cur = _permissions.TryGetValue(peerId, out var p) ? p : PeerPermissions.Default;
            _permissions[peerId] = spectator
                ? (cur & ~PeerPermissions.Control)
                : (cur | PeerPermissions.Control);
        }
        PermissionsChanged?.Invoke(peerId, GetPermissions(peerId));
    }

    public bool IsSpectator(int peerId) => !GetPermissions(peerId).HasFlag(PeerPermissions.Control);

    public bool CanControl(int peerId)
    {
        bool allowed = GetPermissions(peerId).HasFlag(PeerPermissions.Control);
        if (!allowed)
        {
            lock (_gate) { SpectatorRejectedCount++; }
        }
        return allowed;
    }

    public bool CanChat(int peerId) => GetPermissions(peerId).HasFlag(PeerPermissions.Chat);

    public bool CanPing(int peerId) => GetPermissions(peerId).HasFlag(PeerPermissions.Ping);

    /// <summary>
    /// Concurrent multi-client target/cell conflict arbiter.
    /// First peer to claim (mapId, targetKey) within windowMs wins; a DIFFERENT peer hitting the exact
    /// same target before expiry is rejected cleanly while the winning peer's follow-ups pass through.
    /// </summary>
    public bool TryAcquireActionSlot(int peerId, int mapId, long targetKey, long nowMs, long windowMs = DefaultContentionWindowMs)
    {
        if (windowMs <= 0) return true;
        lock (_gate)
        {
            if (_contentionSlots.Count > 512)
                PruneExpiredLocked(nowMs);

            var key = (mapId, targetKey);
            if (_contentionSlots.TryGetValue(key, out var existing) && existing.ExpiresMs > nowMs)
            {
                if (existing.PeerId != peerId)
                {
                    ConflictRejectedCount++;
                    return false;
                }
            }

            _contentionSlots[key] = (peerId, nowMs + windowMs);
            return true;
        }
    }

    public static long MakeCellTargetKey(int x, int z) => ((long)x << 32) | (uint)z | (1L << 62);

    public static long MakeThingTargetKey(int thingId) => (uint)thingId;

    private void PruneExpiredLocked(long nowMs)
    {
        var expired = new List<(int, long)>();
        foreach (var kv in _contentionSlots)
        {
            if (kv.Value.ExpiresMs <= nowMs)
                expired.Add(kv.Key);
        }
        for (int i = 0; i < expired.Count; i++)
            _contentionSlots.Remove(expired[i]);
    }
}
