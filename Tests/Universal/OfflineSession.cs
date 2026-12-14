using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using Verse;

// Single-threaded synthetic session. Entry and cleanup touch shared game statics.
internal static class OfflineSession
{
    internal const BindingFlags All = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
    internal static readonly Type Session = typeof(RimStreamSession);
    internal static readonly Type Bootstrap = typeof(MirrorWorldBootstrap);
    internal static readonly ModManifest Mods = new("1.7", [new ModEntry("review", "review", new string('a', 64))]);

    internal static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static T Bare<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    internal static T Read<T>(Type type, string name, object? target = null) => (T)type.GetField(name, All)!.GetValue(target)!;

    internal static void Set(Type type, string name, object? value, object? target = null)
    {
        if (type.GetField(name, All) is { } field) field.SetValue(target, value);
        else type.GetProperty(name, All)!.SetValue(target, value);
    }

    internal static StreamPeer FakePeer(BlockingCollection<byte[]> queue, StatefulFrameCodec codec)
    {
        var peer = Bare<StreamPeer>();
        Set(typeof(StreamPeer), "_sendQueue", queue, peer);
        Set(typeof(StreamPeer), "_sendGate", new object(), peer);
        Set(typeof(StreamPeer), "_codec", codec, peer);
        Set(typeof(StreamPeer), "_stats", new NetStats(), peer);
        return peer;
    }

    internal sealed record Fixture(HostHandshakeCoordinator Host, AuthenticatedPeer Peer, Map Map,
        ConcurrentDictionary<int, StreamPeer> Peers, BlockingCollection<byte[]> Queue);

    internal static void WithHost(Action<Fixture> test)
    {
        var game = Current.Game;
        var state = Current.ProgramState;
        using var queue = new BlockingCollection<byte[]>(256);
        using var codec = new StatefulFrameCodec();
        try
        {
            var map = Bare<Map>();
            map.uniqueID = 9;
            Current.Game = Bare<Game>();
            Set(typeof(Game), "maps", new List<Map> { map }, Current.Game);
            Current.ProgramState = ProgramState.Playing;
            var server = Bare<StreamHostServer>();
            var peers = new ConcurrentDictionary<int, StreamPeer>();
            Set(typeof(StreamHostServer), "_peers", peers, server);
            var host = new HostHandshakeCoordinator(Guid.NewGuid(), 708, Mods);
            var peer = new AuthenticatedPeer(1, Guid.NewGuid(), "review", 0, Guid.NewGuid());
            Read<Dictionary<int, AuthenticatedPeer>>(typeof(HostHandshakeCoordinator), "_authenticated", host)[1] = peer;
            peers[1] = FakePeer(queue, codec);
            Set(Session, "Role", RimStreamRole.Host);
            Set(Session, "HostServer", server);
            Set(Session, "_hostHandshake", host);
            Set(Bootstrap, "_hostWorld", Current.Game);
            test(new(host, peer, map, peers, queue));
        }
        finally
        {
            Set(Session, "HostServer", null);
            RimStreamSession.StopAll();
            Current.Game = game;
            Current.ProgramState = state;
        }
    }
}
