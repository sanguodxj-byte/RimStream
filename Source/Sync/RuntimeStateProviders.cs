using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using Verse;

namespace RimCoop.Sync;

public enum RuntimePresentationScope : byte { Cell = 1, CrossMap = 2, GlobalHud = 3 }

/// <summary>Immutable, provider-owned display data; this is never a gameplay object reference.</summary>
public sealed record RuntimePresentationSnapshot(
    string ShapeId, int ShapeVersion, string ProviderId, string ObjectId,
    RuntimePresentationScope Scope, long ObjectEpoch, long ContentVersion,
    long ExpiresAtMs = 0, int MapId = -1, string Payload = "")
{
    public bool IsValid => ShapeVersion == RuntimePresentationCodec.Version &&
        RuntimePresentationCodec.ValidName(ShapeId) && RuntimePresentationCodec.ValidName(ProviderId) &&
        RuntimePresentationCodec.ValidName(ObjectId) &&
        ((Scope == RuntimePresentationScope.GlobalHud && MapId == -1) ||
         ((Scope == RuntimePresentationScope.Cell || Scope == RuntimePresentationScope.CrossMap) && MapId >= 0)) &&
        ObjectEpoch > 0 && ContentVersion >= 0 && ExpiresAtMs >= 0 &&
        Payload != null && RuntimePresentationCodec.Utf8Length(Payload) <= 8192;
}

public sealed record RuntimePresentationBatch(
    string ShapeId, int ShapeVersion, string ProviderId, long ProviderEpoch,
    IReadOnlyList<RuntimePresentationSnapshot> States, bool Active = true)
{
    internal bool IsValid => ShapeVersion == RuntimePresentationCodec.Version && ProviderEpoch > 0 &&
        RuntimePresentationCodec.ValidName(ShapeId) && RuntimePresentationCodec.ValidName(ProviderId) &&
        States != null && States.Count <= 256 && (Active || States.Count == 0) &&
        States.All(s => s != null && s.IsValid && s.ShapeId == ShapeId && s.ProviderId == ProviderId &&
                        s.ShapeVersion == ShapeVersion) &&
        States.Select(RuntimePresentationCodec.Identity).Distinct().Count() == States.Count;
}

/// <remarks>
/// Capture and registration are synchronous host-main-thread operations. ProviderEpoch orders
/// complete snapshots and is also the control run ID. A changed snapshot needs a newer epoch;
/// an identical epoch is reserved for byte-for-byte-equivalent replay.
/// </remarks>
public interface IRuntimePresentationProvider
{
    string ShapeId { get; }
    int ShapeVersion { get; }
    string ProviderId { get; }
    RuntimePresentationBatch CaptureMainThread(long nowMs);
}

/// <summary>
/// Optional client half of a scoped provider. Resolve may return null for cell-only or global
/// displays. Attach returns ownership of exactly one temporary visual, or null to retry when an
/// entity has not arrived. Wire data never supplies a Type, assembly, method or resource path.
/// </summary>
public interface IRuntimePresentationPlayback
{
    string ShapeId { get; }
    int ShapeVersion { get; }
    string ProviderId { get; }
    object? ResolveMainThread(RuntimePresentationSnapshot state);
    Action? AttachMainThread(RuntimePresentationSnapshot state, object? target);
}

public readonly record struct RuntimePresentationControlView(
    int PeerId, long HostEpoch, long RunId, Guid ConnectionNonce, string ShapeId, int ShapeVersion,
    string ProviderId, string ObjectId, RuntimePresentationScope Scope, int MapId, long ObjectEpoch,
    long ContentVersion, string Action, string Argument);

public static partial class RuntimeStateProviders
{
    internal const string PresentationChannel = "rimcoop.runtime_presentation.v1";
    internal const string ControlChannel = "rimcoop.runtime_control.v1";
    private static readonly Dictionary<string, IRuntimePresentationProvider> scopedProviders = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, RuntimePresentationBatch> authoritative = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Action<RuntimePresentationControlView>> controlHandlers = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, long> providerEpochs = new(StringComparer.Ordinal);
    private static readonly List<IRuntimePresentationProvider> retiring = new();
    private static readonly object scopedGate = new();
    private static bool ChannelRegistered;
    private static long publishedHostEpoch;
    private static long lastScopedPump = -1;
    internal static Func<int, bool>? ScopedHostCanControlForTest;
    internal static Func<int, bool>? ScopedHostConnectionValidForTest;
    internal static Action<string, byte[]>? ScopedPublishForTest;
    internal static long? ScopedHostEpochForTest;
    internal static Func<int, IReadOnlyList<Guid>>? ScopedConnectionNoncesForTest;
    internal static Func<byte[], bool>? ScopedSendControlForTest;
    internal static Func<long>? ScopedNowForTest;
    internal static Func<bool>? ScopedClientActiveForTest;
    internal static Func<bool>? ScopedClientReadyForTest;

    public static bool Register(IRuntimePresentationProvider provider, Action<RuntimePresentationControlView>? control = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        string id, shape;
        int version;
        try { id = provider.ProviderId; shape = provider.ShapeId; version = provider.ShapeVersion; }
        catch { return false; }
        if (version != RuntimePresentationCodec.Version ||
            !RuntimePresentationCodec.ValidName(id) || !RuntimePresentationCodec.ValidName(shape)) return false;
        EnsurePresentationChannel();
        lock (scopedGate)
        {
            if (scopedProviders.ContainsKey(id)) return false;
            if (provider is IRuntimePresentationPlayback playback && !RuntimePresentation.Scoped.CanRegister(playback)) return false;
            scopedProviders.Add(id, provider);
            if (control != null) controlHandlers.Add(id, control);
            if (provider is IRuntimePresentationPlayback owned &&
                !RuntimePresentation.Scoped.RegisterPlayback(owned))
            {
                scopedProviders.Remove(id);
                controlHandlers.Remove(id);
                return false;
            }
        }
        return true;
    }

    /// <summary>Registers only the mirror binding half; host capture is not required on a client.</summary>
    public static bool RegisterPlayback(IRuntimePresentationPlayback playback)
    {
        ArgumentNullException.ThrowIfNull(playback);
        if (playback.ShapeVersion != RuntimePresentationCodec.Version ||
            !RuntimePresentationCodec.ValidName(playback.ProviderId) ||
            !RuntimePresentationCodec.ValidName(playback.ShapeId)) return false;
        EnsurePresentationChannel();
        return RuntimePresentation.Scoped.RegisterPlayback(playback);
    }

    public static bool UnregisterPlayback(string providerId) => RuntimePresentation.Scoped.UnregisterPlayback(providerId);

    public static void EnsurePresentationChannel()
    {
        lock (scopedGate)
        {
            if (ChannelRegistered) return;
            ChannelRegistered = true;
        }
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(ControlChannel, HandleScopedControl);
        UniversalIntentRouter.Shared.RegisterCustomModClientHandler(PresentationChannel, HandleScopedFrame);
        RimCoopSession.NetworkPumped += PumpScoped;
        RimCoopSession.ClientDisconnected += _ => DisconnectScopedPresentation();
        RimCoopSession.HostPeerAuthenticated += _ => RepublishScoped(CurrentScopedNow());
        CommandSessionBridge.SessionReset += ResetScopedSession;
    }

    public static bool Unregister(string providerId)
    {
        IRuntimePresentationPlayback? expectedPlayback;
        lock (scopedGate)
        {
            if (!scopedProviders.TryGetValue(providerId, out var provider) || !scopedProviders.Remove(providerId)) return false;
            expectedPlayback = provider as IRuntimePresentationPlayback;
            retiring.Add(provider);
            controlHandlers.Remove(providerId);
        }
        RuntimePresentation.Scoped.UnregisterPlayback(providerId, expectedPlayback);
        return true;
    }

    private static void HandleScopedFrame(CustomModSyncPayload packet)
    {
        if (packet.HostEpoch != (ScopedHostEpochForTest ?? RimCoopSession.HostEpoch) ||
            (ScopedClientActiveForTest != null
                ? !ScopedClientActiveForTest()
                : !MirrorWorldBootstrap.IsCurrentGameMirror) ||
            (ScopedClientReadyForTest != null
                ? !ScopedClientReadyForTest()
                : !MirrorWorldBootstrap.IsMirrorWorldReady)) return;

        // Only the live mirror-ready session callback may admit a new epoch after disconnect.
        RuntimePresentation.Scoped.BeginMirrorSession(packet.HostEpoch);
        RuntimePresentation.Scoped.Apply(packet.HostEpoch, packet.Data, CurrentScopedNow(), out _, out _);
    }

    private static void HandleScopedControl(int peerId, CustomModSyncPayload packet)
    {
        long epoch = ScopedHostEpochForTest ?? RimCoopSession.HostEpoch;
        if (packet.HostEpoch != epoch ||
            !(ScopedHostCanControlForTest?.Invoke(peerId) ?? PeerPermissionManager.Shared.CanControl(peerId)) ||
            !(ScopedHostConnectionValidForTest?.Invoke(peerId) ??
              RimCoopSession.GetAuthenticatedPeersSnapshot().Any(p => p.PeerId == peerId)) ||
            !RuntimePresentationCodec.TryDecodeControl(packet.Data, epoch, out var control)) return;
        IReadOnlyList<Guid> nonces = ScopedConnectionNoncesForTest?.Invoke(peerId) ??
            RimCoopSession.GetAuthenticatedPeersSnapshot().Where(p => p.PeerId == peerId).Select(p => p.ClientNonce).ToArray();
        if (!nonces.Contains(control.ConnectionNonce)) return;
        Action<RuntimePresentationControlView> handler;
        RuntimePresentationControlView view = control.ToView(peerId);
        lock (scopedGate)
        {
            authoritative.TryGetValue(control.ProviderId, out var batch);
            if (!RuntimePresentationCodec.ControlMatches(batch, control, CurrentScopedNow()) ||
                !controlHandlers.TryGetValue(control.ProviderId, out handler!)) return;
        }
        // A control is an explicit host intent, never an effect of decoding presentation data.
        try { handler(view); }
        catch (Exception ex) { RecordScopedFault("RuntimeState.Control", ex); }
    }

    /// <summary>Host publishes provider-owned complete snapshots; a failed provider only retires itself.</summary>
    public static void PublishScoped(long nowMs) => PublishScoped(nowMs, false);

    /// <summary>Issues fresh run IDs for late joiners and reconnects, even when content is unchanged.</summary>
    public static void RepublishScoped(long nowMs) => PublishScoped(nowMs, true);

    private static void PublishScoped(long nowMs, bool force)
    {
        long epoch = ScopedHostEpochForTest ?? RimCoopSession.HostEpoch;
        if (nowMs < 0 || epoch <= 0 || (ScopedPublishForTest == null && !RimCoopSession.IsHost)) return;
        IRuntimePresentationProvider[] providers;
        IRuntimePresentationProvider[] retired;
        lock (scopedGate)
        {
            if (publishedHostEpoch != epoch)
            {
                publishedHostEpoch = epoch;
                authoritative.Clear();
                providerEpochs.Clear();
                retiring.Clear();
            }
            providers = scopedProviders.Values.ToArray();
            retired = retiring.ToArray();
            retiring.Clear();
        }

        var output = new List<RuntimePresentationBatch>();
        var failedPlaybacks = new List<IRuntimePresentationPlayback>();
        foreach (var provider in providers)
        {
            RuntimePresentationBatch? batch = null;
            Exception? failure = null;
            try { batch = provider.CaptureMainThread(nowMs); }
            catch (Exception ex) { failure = ex; }
            lock (scopedGate)
            {
                if (!scopedProviders.TryGetValue(provider.ProviderId, out var current) || !ReferenceEquals(current, provider)) continue;
                authoritative.TryGetValue(provider.ProviderId, out var previous);
                bool valid = failure == null && batch != null && batch.IsValid &&
                    batch.ProviderId == provider.ProviderId && batch.ShapeId == provider.ShapeId &&
                    batch.ShapeVersion == provider.ShapeVersion &&
                    batch.States.All(s => s.ExpiresAtMs == 0 || s.ExpiresAtMs > nowMs);
                bool unchanged = valid && previous is { Active: true } && batch!.Active &&
                    previous.ProviderEpoch == batch.ProviderEpoch && AreSame(previous.States, batch.States);
                if (unchanged && !force) continue;
                if (valid && batch!.Active)
                {
                    if (force)
                    {
                        batch = batch with { ProviderEpoch = NextProviderEpoch(provider.ProviderId) };
                    }
                    else if ((previous != null && batch.ProviderEpoch < previous.ProviderEpoch) ||
                             (providerEpochs.TryGetValue(provider.ProviderId, out long high) && batch.ProviderEpoch < high))
                    {
                        // A delayed observation isn't evidence that the host provider has stopped.
                        continue;
                    }
                    else if ((previous != null && batch.ProviderEpoch == previous.ProviderEpoch) ||
                             (providerEpochs.TryGetValue(provider.ProviderId, out long equal) && batch.ProviderEpoch == equal))
                    {
                        valid = false;
                    }
                }
                else
                {
                    valid = false;
                }

                if (!valid)
                {
                    scopedProviders.Remove(provider.ProviderId);
                    controlHandlers.Remove(provider.ProviderId);
                    authoritative.Remove(provider.ProviderId);
                    output.Add(Tombstone(provider));
                    if (failure != null) RecordScopedFault("RuntimeState.Capture." + provider.ProviderId, failure);
                    if (provider is IRuntimePresentationPlayback playback) failedPlaybacks.Add(playback);
                    continue;
                }
                authoritative[provider.ProviderId] = batch!;
                providerEpochs[provider.ProviderId] = batch!.ProviderEpoch;
                output.Add(batch);
            }
        }
        foreach (var provider in retired)
        {
            lock (scopedGate)
            {
                authoritative.Remove(provider.ProviderId);
                output.Add(Tombstone(provider));
            }
        }
        foreach (var playback in failedPlaybacks)
            RuntimePresentation.Scoped.UnregisterPlayback(playback.ProviderId, playback);

        foreach (var batch in output)
        {
            if (!RuntimePresentationCodec.TryEncode(epoch, nowMs, new[] { batch }, out var bytes)) continue;
            try
            {
                if (ScopedPublishForTest != null) ScopedPublishForTest(PresentationChannel, bytes);
                else CommandSessionBridge.BroadcastCustomModToClients(PresentationChannel, bytes);
            }
            catch (Exception ex) { RecordScopedFault("RuntimeState.Publish." + batch.ProviderId, ex); }
        }
    }

    private static RuntimePresentationBatch Tombstone(IRuntimePresentationProvider provider) =>
        new(provider.ShapeId, provider.ShapeVersion, provider.ProviderId,
            NextProviderEpoch(provider.ProviderId), Array.Empty<RuntimePresentationSnapshot>(), false);

    private static bool AreSame(IReadOnlyList<RuntimePresentationSnapshot> a, IReadOnlyList<RuntimePresentationSnapshot> b) =>
        a.Count == b.Count && a.All(n => b.Any(m => m == n));

    // Every accepted run consumes its ID, preventing equal-run tombstone/active reordering.
    private static long NextProviderEpoch(string id)
    {
        long next = (providerEpochs.TryGetValue(id, out long value) ? value : 0) + 1;
        providerEpochs[id] = next;
        return next;
    }

    /// <summary>Rendering calls this only to enqueue an intent; it must never invoke a provider.</summary>
    public static bool QueuePresentationControl(RuntimePresentationControlView control)
    {
        if (control.ShapeVersion != RuntimePresentationCodec.Version || control.RunId <= 0 ||
            control.PeerId <= 0 || control.ConnectionNonce == Guid.Empty ||
            !RuntimePresentation.Scoped.HasCurrent(control, CurrentScopedNow())) return false;
        return ScopedSendControlForTest?.Invoke(RuntimePresentationCodec.EncodeControl(control))
            ?? CommandSessionBridge.SendCustomModToHost(ControlChannel, RuntimePresentationCodec.EncodeControl(control));
    }

    public static void PruneScoped(long nowMs)
    {
        if (nowMs >= 0) RuntimePresentation.Scoped.Prune(nowMs);
    }

    public static void NotifyScopedMapRemoved(int mapId)
    {
        if (mapId >= 0) RuntimePresentation.Scoped.RemoveMap(mapId);
    }

    public static void DisconnectScopedPresentation() => RuntimePresentation.Scoped.Disconnect();

    /// <summary>Stops a client without unregistering its locally registered playback types.</summary>
    public static void ShutdownScopedPresentation() => DisconnectScopedPresentation();

    private static void PumpScoped()
    {
        long now = CurrentScopedNow();
        if (lastScopedPump >= 0 && now >= lastScopedPump && now - lastScopedPump < 50) return;
        lastScopedPump = now;
        PruneScoped(now);
        PublishScoped(now);
    }

    private static void ResetScopedSession()
    {
        lock (scopedGate)
        {
            authoritative.Clear();
            providerEpochs.Clear();
            retiring.Clear();
            publishedHostEpoch = 0;
            lastScopedPump = -1;
        }
        RuntimePresentation.ResetSession();
    }

    private static long CurrentScopedNow() => ScopedNowForTest?.Invoke() ?? Environment.TickCount64;

    private static void RecordScopedFault(string feature, Exception ex) =>
        SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, feature, ex);

    internal static void ResetScopedPresentation()
    {
        lock (scopedGate)
        {
            scopedProviders.Clear();
            retiring.Clear();
            authoritative.Clear();
            controlHandlers.Clear();
            providerEpochs.Clear();
            publishedHostEpoch = 0;
            lastScopedPump = -1;
        }
        RuntimePresentation.Scoped.Reset();
        lock (scopedGate)
        {
            // Reset is main-thread only. Mark transport inactive before allowing a later enabled call.
            ChannelRegistered = false;
        }
        ScopedClientActiveForTest = null;
        ScopedClientReadyForTest = null;
        ScopedHostCanControlForTest = null;
        ScopedHostConnectionValidForTest = null;
        ScopedPublishForTest = null;
        ScopedHostEpochForTest = null;
        ScopedConnectionNoncesForTest = null;
        ScopedSendControlForTest = null;
        ScopedNowForTest = null;
    }
}

/// <summary>Register once on the main thread during mod initialization. A signal is a
/// read-only observation, never a command. Attach returns cleanup, or null to retry
/// after the actor is available. The host and mirror must agree on id/channel/version.</summary>
public static partial class RuntimeStateProviders
{
    public static void Register<T>(string id, ushort channel, byte version,
        Func<T, IEnumerable<RuntimeSignal>> capture, Func<T, RuntimeSignal, bool> validate,
        Func<T, RuntimeSignal, Thing?, Action?> attach) where T : MapComponent
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(validate);
        ArgumentNullException.ThrowIfNull(attach);
        if (string.IsNullOrWhiteSpace(id) || MapVisualFrame.Utf8.GetByteCount(id) > 128 ||
            channel < 1024 || version == 0 || typeof(T).IsAbstract || typeof(T) == typeof(MapComponent))
            throw new ArgumentException("Expected a concrete map component, provider ID, channel >= 1024 and nonzero version.");
        MapVisualRegistry.Register(new Provider<T>(id, channel, version, capture, validate, attach));
    }

    private sealed class Provider<T>(string id, ushort channel, byte version,
        Func<T, IEnumerable<RuntimeSignal>> capture, Func<T, RuntimeSignal, bool> validate,
        Func<T, RuntimeSignal, Thing?, Action?> attach) : RuntimePresentation(channel, typeof(T), null, version)
        where T : MapComponent
    {
        internal override bool OwnsDraws => false;
        protected override void Collect(MapComponent component, List<RuntimeSignal> output)
        {
            foreach (var s in capture((T)component))
            {
                if (s.Actor <= 0 || s.Start < 0 || !float.IsFinite(s.Value) || string.IsNullOrEmpty(s.Key) ||
                    MapVisualFrame.Utf8.GetByteCount(s.Key) > 128 || !validate((T)component, s))
                    throw new InvalidDataException("Invalid runtime observation for " + id);
                output.Add(s);
                if (output.Count == MapVisualFrame.MaxInstances) break;
            }
        }

        protected override bool Write(BinaryWriter writer, object item)
        {
            // Channel numbers alone can collide when clients have different mod sets.
            MapVisualFrame.WriteName(writer, id);
            return base.Write(writer, item);
        }

        internal override MapVisualPlayback Create(Map map, MapComponent component) =>
            new Player(map, Channel, id, (T)component, validate, attach);

        private sealed class Player(Map owner, ushort wireChannel, string providerId, T component,
            Func<T, RuntimeSignal, bool> accepts, Func<T, RuntimeSignal, Thing?, Action?> bind)
            : Playback(owner, wireChannel)
        {
            protected override RuntimeSignal Read(BinaryReader reader, int tick)
            {
                if (MapVisualFrame.ReadName(reader) != providerId) throw new InvalidDataException("Provider mismatch");
                return base.Read(reader, tick);
            }
            protected override bool Valid(RuntimeSignal[] samples) => samples.All(s => accepts(component, s));
            protected override Action? Attach(RuntimeSignal signal, Thing? actor, Def? definition) => bind(component, signal, actor);
        }
    }
}
