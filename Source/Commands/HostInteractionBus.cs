using System.Text;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using Verse;

namespace RimCoop.Commands;

// Only registered operations are addressable. No method names, callbacks or object graphs on the wire.
public readonly record struct InteractionOrder(string Action, int MapId, int OwnerId = 0,
    int SourceId = 0, int MemberId = 0, int Expected = 0, string Key = "", int X = -1, int Z = -1);

internal enum InteractionResult : byte { Rejected, Complete, Unknown }

internal sealed class InteractionLedger(Action? flush = null)
{
    private readonly Dictionary<int, long> last = new();
    private readonly HostTransactionCoordinator coordinator = new();
    private readonly List<Pending> waiting = new();
    private sealed record Pending(int Peer, long Request, long Until, Func<bool> Settled, Action Refresh,
        object? Resource, int? ReleaseTick, Func<bool>? Invalidated, HostTransactionCoordinator.Lease? Lease);
    internal int Count => waiting.Count;

    // Claim before entering native code. Exceptions after a partial effect must never cause a retry.
    internal bool Claim(int peer, long request)
    {
        if (peer <= 0 || request <= last.GetValueOrDefault(peer) || waiting.Count >= 128) return false;
        last[peer] = request;
        return true;
    }

    internal bool IsBusy(object resource) => waiting.Any(p => ReferenceEquals(p.Resource, resource));

    internal void Watch(int peer, long request, long now, Func<bool> settled, Action refresh,
        object? resource = null, int? releaseTick = null, Func<bool>? invalidated = null,
        HostTransactionCoordinator.Lease? lease = null) =>
        waiting.Add(new(peer, request, now + 60_000, settled, refresh, resource, releaseTick, invalidated, lease));

    // Null means the native timer owns the reservation and the eventual receipt.
    internal InteractionResult? Execute(int peer, long id, long now, TransactionResource[]? resources,
        Func<HostInteractionBus.Outcome> run)
    {
        var lease = coordinator.Acquire(resources);
        if (lease == null) return InteractionResult.Rejected;
        try
        {
            var result = run();
            if (!result.Accepted) return InteractionResult.Rejected;
            if (result.Settled == null)
            {
                result.Refresh?.Invoke();
                return InteractionResult.Complete;
            }
            Watch(peer, id, now, result.Settled, () =>
            {
                result.Refresh?.Invoke();
                flush?.Invoke();
            }, result.Resource, result.ReleaseTick, result.Invalidated, lease);
            lease = null;
            return null;
        }
        finally { lease?.Dispose(); }
    }

    internal void Pump(long now, Action<int, long, InteractionResult> reply, int gameTick = 0)
    {
        if (waiting.Count == 0) return;
        foreach (var pending in waiting.ToArray())
        {
            var result = InteractionResult.Unknown;
            try
            {
                bool invalidated = pending.Invalidated?.Invoke() == true;
                if (!invalidated && pending.Settled())
                {
                    pending.Refresh();
                    result = InteractionResult.Complete;
                }
                else if (!invalidated)
                {
                    // A wall-clock timeout ends the receipt, never an outstanding game timer.
                    if (pending.ReleaseTick is int limit && gameTick < limit)
                    {
                        if (pending.Peer > 0 && now >= pending.Until)
                        {
                            int index = waiting.IndexOf(pending);
                            if (index >= 0) waiting[index] = pending with { Peer = 0 };
                            reply(pending.Peer, pending.Request, InteractionResult.Unknown);
                        }
                        continue;
                    }
                    if (pending.ReleaseTick == null && now < pending.Until) continue;
                }
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordCritical(SyncFaultCategory.AuthoritativeExecution, "Interaction.Delayed", ex);
            }
            waiting.Remove(pending);
            pending.Lease?.Dispose();
            if (pending.Peer > 0) reply(pending.Peer, pending.Request, result);
        }
    }

    internal void Disconnect(int peer)
    {
        last.Remove(peer);
        // A native timer survives its requester. Keep the reservation and refresh the
        // other mirrors on completion, but never reply to a recycled connection ID.
        for (int i = waiting.Count - 1; i >= 0; i--)
        {
            var item = waiting[i];
            if (item.Peer != peer) continue;
            if (item.Resource == null && item.Lease == null) waiting.RemoveAt(i);
            else waiting[i] = item with { Peer = 0 };
        }
    }

    internal void Clear() { last.Clear(); waiting.Clear(); coordinator.Reset(); }
}

internal static class HostInteractionBus
{
    internal sealed record Outcome(bool Accepted, Func<bool>? Settled = null, Action? Refresh = null,
        object? Resource = null, int? ReleaseTick = null, Func<bool>? Invalidated = null)
    {
        internal static readonly Outcome Denied = new(false);
        internal static readonly Outcome Done = new(true);
    }

    private const string RequestChannel = "rimcoop.interaction.v1", ReplyChannel = "rimcoop.interaction.result.v1";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Handler(Func<int, Map, InteractionOrder, Outcome> Run,
        Func<int, Map, InteractionOrder, TransactionResource[]> Resources, Type? Provider);
    private static readonly Dictionary<string, Handler> Handlers = new(StringComparer.Ordinal);
    internal static IEnumerable<(string Key, Type? Provider)> Registrations =>
        Handlers.Select(item => (item.Key, item.Value.Provider));
    internal static IEnumerable<Type> UnavailableInputs =>
        WindowInputs.Where(x => x.Value == null).Select(x => x.Key)
            .Concat(TargetCommands.Where(x => x.Value == null).Select(x => x.Key));
    private static readonly Dictionary<Type, Func<Window, Dialog_MessageBox, Action?>> Confirmations = new();
    private static readonly Dictionary<Type, Action<Command>?> TargetCommands = new();
    private static readonly Dictionary<Type, Action<Window>?> WindowInputs = new();
    private static readonly HashSet<string> DraftActions = new(StringComparer.Ordinal);
    private static int KeyLimit(string action) => DraftActions.Contains(action) ? 4096 : 160;

    // Reserve the entry point even if an optional provider failed to bind. Never
    // fall back to a native client-side mutation on a partially supported version.
    internal static void RegisterTargetCommand(Type type, Action<Command>? start) => TargetCommands[type] = start;
    internal static bool OwnsTargetCommand(Command cmd) => TargetCommands.ContainsKey(cmd.GetType());
    internal static bool HandleTargetCommand(Command cmd)
    {
        if (!TargetCommands.TryGetValue(cmd.GetType(), out var start)) return false;
        try
        {
            if (start != null && !cmd.Disabled && MirrorWorldBootstrap.IsMirrorWorldReady && !CoopPresenceManager.IsLocalSpectator)
                start(cmd);
            else Notify(InteractionResult.Rejected);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "Interaction.Target", ex);
            Notify(InteractionResult.Rejected);
        }
        return true;
    }

    internal static void RegisterWindowInput(Type window, Action<Window>? handle) => WindowInputs[window] = handle;
    internal static void MarkWindowReplaced(Type window) => WindowInputs.Remove(window);
    internal static void BeforeWindowInput(Window window)
    {
        if (!WindowInputs.TryGetValue(window.GetType(), out var handle) ||
            UnityEngine.Event.current is not { } ev || !(ev.isMouse || ev.isKey)) return;
        if (ev.isKey && ev.keyCode == UnityEngine.KeyCode.Escape) return;
        try
        {
            if (handle != null) { handle(window); return; }
        }
        catch (Exception ex)
        {
            WindowInputs[window.GetType()] = null;
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "Interaction.WindowInput", ex);
        }
        if (ev.type == UnityEngine.EventType.MouseDown) Notify(InteractionResult.Rejected);
        ev.Use();
    }
    private static readonly Dictionary<long, (InteractionOrder Order, long Until, Action? Success)> Pending = new();
    private static readonly InteractionLedger Ledger = new(() => MirrorSyncRuntime.HostPublisher.RequestImmediateFlush());
    private static long nextId;
    private static bool wired;

    internal static bool IsBusy(object resource) => Ledger.IsBusy(resource);

    internal static bool TryPayQuoted(int quoted, int current, Func<bool> pay) =>
        quoted > 0 && quoted == current && pay();

    internal static void Register(string key, Func<int, Map, InteractionOrder, Outcome> handle, bool draft = false,
        Func<int, Map, InteractionOrder, TransactionResource[]>? resources = null, Type? provider = null)
    {
        if (Utf8.GetByteCount(key) is < 1 or > 64) throw new ArgumentException(nameof(key));
        Handlers.Add(key, new(handle, resources ?? ((_, map, _) => [new(key, map.uniqueID)]),
            provider ?? handle.Method.DeclaringType));
        if (draft) DraftActions.Add(key);
        if (wired) return;
        wired = true;
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(RequestChannel, Receive);
        UniversalIntentRouter.Shared.RegisterCustomModClientHandler(ReplyChannel, ReceiveReply);
        RimCoopSession.NetworkPumped += Pump;
        RimCoopSession.HostPeerDisconnected += Ledger.Disconnect;
        RimCoopSession.ClientDisconnected += _ => Pending.Clear();
        CommandSessionBridge.SessionReset += Reset;
    }

    internal static void RegisterConfirmation(Type window, Func<Window, Dialog_MessageBox, Action?> bind) =>
        Confirmations[window] = bind;

    internal static void BindConfirmation(Window parent, Dialog_MessageBox box)
    {
        if (Confirmations.Count == 0 || box.buttonAAction == null) return;
        for (Type? type = parent.GetType(); type != null; type = type.BaseType)
        {
            if (!Confirmations.TryGetValue(type, out var bind)) continue;
            try
            {
                if (bind(parent, box) is { } replacement)
                {
                    var game = Current.Game;
                    long epoch = RimCoopSession.HostEpoch;
                    int generation = RimCoopSession.ClientConnection?.ActiveGeneration ?? 0;
                    ReplaceConfirmation(box, () =>
                    {
                        if (!ReferenceEquals(game, Current.Game) || epoch != RimCoopSession.HostEpoch ||
                            generation != RimCoopSession.ClientConnection?.ActiveGeneration ||
                            !MirrorWorldBootstrap.IsMirrorWorldReady || CoopPresenceManager.IsLocalSpectator ||
                            !parent.IsOpen) { Notify(InteractionResult.Rejected); return; }
                        replacement();
                    });
                }
            }
            catch (Exception ex)
            {
                ReplaceConfirmation(box, () => Notify(InteractionResult.Rejected));
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "Interaction.Bind", ex);
            }
            return;
        }
    }

    internal static void ReplaceConfirmation(Dialog_MessageBox box, Action submit)
    {
        bool sent = false;
        void Once() { if (sent) return; sent = true; submit(); }
        if (box.acceptAction == box.buttonAAction) box.acceptAction = Once;
        box.buttonAAction = Once;
    }

    internal static byte[] Encode(long request, InteractionOrder order)
    {
        if (request <= 0 || order.MapId < 0 || Utf8.GetByteCount(order.Action) is < 1 or > 64 ||
            Utf8.GetByteCount(order.Key) > KeyLimit(order.Action)) throw new InvalidDataException();
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream, Utf8);
        w.Write(request);
        w.Write(order.Action); w.Write(order.MapId); w.Write(order.OwnerId); w.Write(order.SourceId);
        w.Write(order.MemberId); w.Write(order.Expected); w.Write(order.Key); w.Write(order.X); w.Write(order.Z);
        return stream.ToArray();
    }

    internal static bool TryRead(byte[] data, out long request, out InteractionOrder order)
    {
        request = 0; order = default;
        if (data.Length is < 39 or > 4216) return false;
        try
        {
            using var stream = new MemoryStream(data, false);
            using var r = new BinaryReader(stream, Utf8);
            request = r.ReadInt64();
            order = new(r.ReadString(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(),
                r.ReadInt32(), r.ReadInt32(), r.ReadString(), r.ReadInt32(), r.ReadInt32());
            return request > 0 && order.MapId >= 0 && stream.Position == stream.Length &&
                Utf8.GetByteCount(order.Action) is > 0 and <= 64 && Utf8.GetByteCount(order.Key) <= KeyLimit(order.Action);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or FormatException) { return false; }
    }

    internal static bool Submit(InteractionOrder order, Action? success = null)
    {
        if (string.IsNullOrEmpty(order.Action) || order.Key == null ||
            !MirrorWorldBootstrap.IsMirrorWorldReady || CoopPresenceManager.IsLocalSpectator ||
            order.MapId < 0 || Utf8.GetByteCount(order.Key) > KeyLimit(order.Action) ||
            !Handlers.ContainsKey(order.Action) || Pending.Count >= 32 || Pending.Values.Any(p => p.Order == order))
        {
            Notify(InteractionResult.Rejected);
            return false;
        }
        long request = ++nextId;
        if (!CommandSessionBridge.SendCustomModToHost(RequestChannel, Encode(request, order)))
        {
            Notify(InteractionResult.Rejected);
            return false;
        }
        Pending.Add(request, (order, Environment.TickCount64 + 65_000, success));
        return true;
    }

    private static void Receive(int peer, CustomModSyncPayload packet)
    {
        if (!RimCoopSession.IsHost || packet.HostEpoch != RimCoopSession.HostEpoch ||
            !TryRead(packet.Data, out long id, out var order)) return;
        if (!MirrorWorldBootstrap.CanControl(peer) || !PeerPermissionManager.Shared.CanControl(peer) ||
            !Ledger.Claim(peer, id)) { Reply(peer, id, InteractionResult.Rejected); return; }
        var status = InteractionResult.Rejected;
        try
        {
            if (Handlers.TryGetValue(order.Action, out var handler) &&
                EntityLookup.FindMap(order.MapId) is { Disposed: false } map &&
                Current.ProgramState == ProgramState.Playing && Scribe.mode == LoadSaveMode.Inactive)
            {
                using var context = RemoteActionContext.Enter(map, Array.Empty<object>());
                if (context != null)
                {
                    var result = Ledger.Execute(peer, id, Environment.TickCount64, handler.Resources(peer, map, order),
                        () => handler.Run(peer, map, order));
                    if (result == null) return;
                    status = result.Value;
                }
            }
        }
        catch (Exception ex)
        {
            status = InteractionResult.Unknown;
            SyncFaultTracker.RecordCritical(SyncFaultCategory.AuthoritativeExecution, "Interaction.Execute", ex);
        }
        Reply(peer, id, status);
    }

    private static void Reply(int peer, long id, InteractionResult result)
    {
        var bytes = new byte[9];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes, id);
        bytes[8] = (byte)result;
        CommandSessionBridge.SendCustomModToPeer(peer, RimCoopSession.HostEpoch, ReplyChannel, bytes);
    }

    private static void ReceiveReply(CustomModSyncPayload packet)
    {
        if (packet.HostEpoch != RimCoopSession.HostEpoch ||
            packet.Data.Length != 9 || packet.Data[8] > (byte)InteractionResult.Unknown) return;
        long id = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(packet.Data);
        if (!Pending.Remove(id, out var request)) return;
        var result = (InteractionResult)packet.Data[8];
        if (result != InteractionResult.Complete) { Notify(result); return; }
        try { request.Success?.Invoke(); }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "Interaction.ReceiptUI", ex);
        }
    }

    internal static void Notify(InteractionResult result) =>
        UI.RimCoopStatusHud.NotifyToast((result == InteractionResult.Unknown
            ? "RimCoop_InteractionUnknown" : "RimCoop_InteractionRejected").Translate());

    private static void Pump()
    {
        long now = Environment.TickCount64;
        if (RimCoopSession.IsHost && Scribe.mode == LoadSaveMode.Inactive)
            Ledger.Pump(now, Reply, Current.Game?.tickManager?.TicksGame ?? 0);
        if (Pending.Count == 0) return;
        foreach (var pair in Pending)
            if (now >= pair.Value.Until && Pending.Remove(pair.Key)) Notify(InteractionResult.Unknown);
    }

    internal static void Reset() { Ledger.Clear(); Pending.Clear(); }
}
