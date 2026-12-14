using System.Reflection;
using static OfflineSession;
using RimStream.Mirror;
using RimStream.Net;
using RimStream.Sync;
using Verse;

// Same-process simulated endpoints own separate Game/Map and component instances.
// The clock and queue are controllable. Publication, LZ4 framing and client dispatch are real.
internal sealed class OfflineMirrorLink : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly MethodInfo Flush = typeof(HostSyncPublisher).GetMethod("FlushMapSubstates", Private)!;
    private static readonly MethodInfo Poll = typeof(HostSyncPublisher).GetMethod("CheckStatefulModComponents", Private)!;
    private static readonly FieldInfo Binding = typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame",
        BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly StatefulFrameCodec decoder = new();
    private readonly HostSyncPublisher publisher = new();
    private readonly ClientSyncApplier client = new();
    private readonly Game mirrorGame = Bare<Game>();
    private readonly Map mirrorMap = Bare<Map>();
    private readonly List<MapComponent> hostComponents = new(), mirrorComponents = new();
    internal readonly OfflineSession.Fixture Host;

    internal OfflineMirrorLink(OfflineSession.Fixture host)
    {
        Host = host;
        mirrorMap.uniqueID = host.Map.uniqueID;
        typeof(Game).GetField("maps", Private)!.SetValue(mirrorGame, new List<Map> { mirrorMap });
        var field = typeof(Map).GetField("components", Private | BindingFlags.Public)!;
        field.SetValue(host.Map, hostComponents);
        field.SetValue(mirrorMap, mirrorComponents);
    }

    internal (T, T) Add<T>(Func<Map, T> make) where T : MapComponent
    {
        var a = make(Host.Map);
        var b = make(mirrorMap);
        hostComponents.Add(a);
        mirrorComponents.Add(b);
        return (a, b);
    }

    internal void Send(long now, bool force = false)
    {
        Poll.Invoke(publisher, [now, force]);
        Flush.Invoke(publisher, [new[] { Host.Peer }, 708L, now, force]);
    }

    internal string Receive(bool stale = false)
    {
        if (!Host.Queue.TryTake(out var frame)) return "none";
        Require(Host.Queue.Count == 0 && (PacketType)frame[4] == PacketType.MapSubstateScribe, "unexpected packet");
        var bytes = decoder.DecodeBody(frame[5], frame.AsSpan(FrameCodec.HeaderSize));
        Require(SyncWireCodec.TryDecodeMapSubstateScribe(bytes, out var msg) && msg != null, "invalid frame");
        Require(SyncWireCodec.TryUnpackModComponentsXml(msg!.XmlPayload, out var entries), "invalid bundle");
        var previous = Current.Game;
        var oldBinding = Binding.GetValue(null);
        try
        {
            Current.Game = mirrorGame;
            Binding.SetValue(null, new System.WeakReference<Game>(mirrorGame));
            bool handled = client.HandlePacket(stale ? 709 : 708, new IncomingPacket(1, PacketType.MapSubstateScribe, bytes, frame.Length));
            Require(handled != stale, "unexpected epoch handling");
        }
        finally
        {
            Binding.SetValue(null, oldBinding);
            Current.Game = previous;
        }
        return string.Join(",", entries.Select(x => x.Xml.StartsWith("DIFF:", StringComparison.Ordinal) ? "delta" : "full"));
    }

    internal void Step(long now, string expected, bool force = false)
    {
        Send(now, force);
        string actual = Receive();
        Require(actual == expected, $"t={now} expected {expected}, got {actual}");
    }

    public void Dispose() => decoder.Dispose();
}
