using System.Runtime.CompilerServices;
using System.Diagnostics;
using RimStream.Net;
using RimStream.Sync;
using RimStream.Viewports;
using Waylith.Rendering;

namespace RimStream.Render;

public sealed class HostCapturePipeline : IDisposable
{
    private StreamHostServer? _server;
    private readonly HostCameraControl _cameraControl = new();
    // PeerId is scoped to the listener and can be reused after Stop/Start.
    // Asset state follows the real connection, never a delayed lifecycle log.
    private readonly ConditionalWeakTable<StreamPeer, PeerAssetState> _peerStates = new();
    private PeerAssetState AssetsFor(StreamPeer peer) => _peerStates.GetValue(peer, static _ => new PeerAssetState());
    private MeshDrawSubmissionSnapshot? _lastSubmissionSnapshot;
    private long _lastSendMs;
    private readonly ConditionalWeakTable<Verse.Map, object> _mapIdentities = new();
    private object MapIdentity(Verse.Map map) => _mapIdentities.GetValue(map, static _ => new object());

    private static FrameReplaceKey ViewKey(object mapIdentity, int source, long epoch, long revision, CameraView view)
        => new(mapIdentity, source, epoch, revision, view.View, view.Projection, view.ViewProjection, view.CullingMask);

    public bool IsRunning => _server != null;
    public int Port => _server?.Port ?? 0;
    public int PeerCount => _server?.PeerCount ?? 0;
    public NetStats? Stats => _server?.Stats;

    public double LastCaptureMs { get; private set; }
    public int LastDynamicDraws { get; private set; }
    public int LastPersistentDraws { get; private set; }
    public int LastSentDraws { get; private set; }

    public void Start(int port, Func<int> simLatencyProvider)
    {
        Stop();
        HostAssetRegistry.EnsureHooked();
        _server = new StreamHostServer(port, simLatencyProvider);
        HookPeerDiagnostics(_server);
        Verse.Log.Message($"[RimStream] Host listening on TCP port {port}.");
    }

    private static void HookPeerDiagnostics(StreamHostServer server)
    {
        server.PeerConnected += id => Verse.Log.Message($"[RimStream] Host:{server.Port} peer #{id} connected.");
        server.PeerDisconnected += id => Verse.Log.Message($"[RimStream] Host:{server.Port} peer #{id} disconnected.");
        server.PeerReconciliationRequired += gap => Verse.Log.Warning(
            $"[RimStream] Host:{server.Port} peer diagnostic gap {gap.GapEpoch}; current transport remains authoritative.");
    }

    public void Stop()
    {
        if (_server != null)
        {
            _server.Dispose();
            _server = null;
        }
        _lastSubmissionSnapshot = null;
    }

    public void OnSubmissionSnapshotCaptured(MeshDrawSubmissionSnapshot snapshot)
    {
        if (_server == null || _server.PeerCount == 0) return;
        _lastSubmissionSnapshot = snapshot;
    }

    public void OnMapFrameCaptured(MeshDrawFrame frame, int targetFps)
    {
        var server = _server;
        if (server == null) return;

        server.Stats.TickWindow();
        CameraMap? cameraMap = null;
        // Read-only map context. Never move the host camera or switch maps for a peer.
        var map = Verse.Current.Game?.CurrentMap;
        if (map != null && !map.Disposed &&
            CameraMap.TryDescribe(map.uniqueID, map.Size.x, map.Size.z, frame.View, out var descriptor))
            cameraMap = descriptor;
        _cameraControl.Pump(server, cameraMap);

        if (server.PeerCount == 0) return;

        long now = Environment.TickCount64;
        int minIntervalMs = targetFps > 0 ? Math.Max(1, 1000 / targetFps) : 33;
        if (now - _lastSendMs < minIntervalMs) return;
        _lastSendMs = now;

        var sw = Stopwatch.StartNew();
        var peers = server.GetPeersSnapshot();
        var snapshot = _lastSubmissionSnapshot;

        int dynCount = snapshot?.CommandCount ?? 0;
        int persCount = frame.PersistentDraws?.Count ?? 0;
        LastDynamicDraws = dynCount;
        LastPersistentDraws = persCount;

        foreach (var peer in peers)
        {
            if (!peer.IsConnected) continue;
            var state = AssetsFor(peer);
            // A peer-only slice is bound to this frame and map, never the local selection.
            if (cameraMap.HasValue && map != null && _cameraControl.TryInspect(peer,out var route) &&
                route is { RegionRequested:true, Current:AppliedView target } && target.Request.MapId==map.uniqueID)
                SendTerrainToPeer(peer,state,frame,map,route,target);
            else SendFrameToPeerWithSource(peer, state, frame, snapshot,
                map != null && !map.Disposed && cameraMap.HasValue ? MapIdentity(map) : null);
        }

        sw.Stop();
        LastCaptureMs = sw.Elapsed.TotalMilliseconds;
    }

    private static readonly string[] GlobalVectorNames =
    {
        "_MapSunLightDirection",
        "_WaterCastVectSun",
        "_WaterCastVectMoon"
    };

    private static readonly string[] GlobalFloatNames =
    {
        "_DayPercent",
        "_LightsourceShineIntensity",
        "_LightsourceShineSizeReduction"
    };

    private static SerializedProperty[] CaptureGlobalShaderProps()
    {
        var list = new List<SerializedProperty>(GlobalVectorNames.Length + GlobalFloatNames.Length);
        foreach (string name in GlobalVectorNames)
        {
            int id = ShaderPropertyId.GetOrCreate(name);
            if (GlobalShaderState.TryGetVector(id, out var v))
            {
                list.Add(new SerializedProperty { Name = name, Kind = PropValueKind.Vector, VectorValue = v });
            }
        }
        foreach (string name in GlobalFloatNames)
        {
            int id = ShaderPropertyId.GetOrCreate(name);
            if (GlobalShaderState.TryGetFloat(id, out var f))
            {
                list.Add(new SerializedProperty { Name = name, Kind = PropValueKind.Float, FloatValue = f });
            }
        }
        return list.ToArray();
    }

    private void SendTerrainToPeer(StreamPeer peer,PeerAssetState state,MeshDrawFrame frame,Verse.Map map,
        HostCameraSession route,AppliedView target)
    {
        // Exactly one bounded asset scope on this alternate branch, as on the legacy branch.
        using var assetFrame=state.BeginAssetFrame();
        var camera=frame.View;
        TerrainRegionResult region;
        if(NativeCameraProjector.TryBuild(map.uniqueID,frame.View,target,out var remote))
        {
            camera=remote;
            region=PeerTerrainSource.Collect(map,target);
        }
        else region=new(false,0,0,0,0,Array.Empty<TargetTerrainDraw>());
        var submitted=new List<DrawEntry>(region.Draws.Count);
        foreach(var item in region.Draws)
        {
            HostAssetRegistry.EnsureMeshSynced(item.Mesh,peer,state);
            HostAssetRegistry.EnsureMaterialSynced(item.Material,peer,state);
            submitted.Add(item.Draw);
        }
        var admitted=FrameAdmission.Select(submitted,state,out int deferred);
        LastSentDraws=admitted.Length;
        var stamp=new RegionSource(route.Offer.Epoch,map.uniqueID,target.Request.Revision,route.NextContent(),
            admitted.Length>0?RegionContentKind.PartialTerrain:RegionContentKind.Unavailable,
            checked((ushort)region.Considered),checked((ushort)region.Hidden),checked((ushort)region.Pending),checked((ushort)region.Unsupported));
        var packet=new FrameSnapshotPacket{FrameNumber=frame.FrameNumber,View=camera,SunDirection=frame.SunDirection,
          BackgroundColor=frame.BackgroundColor,GlobalProps=CaptureGlobalShaderProps(),Region=stamp,DeferredDraws=deferred,Draws=admitted};
        peer.TryEnqueueFrame(StreamSerializer.WriteFrame(packet),
            ViewKey(MapIdentity(map), (int)stamp.Kind, stamp.Epoch, stamp.ViewRevision, camera));
    }

    private void SendFrameToPeer(
        StreamPeer peer,
        PeerAssetState state,
        MeshDrawFrame frame,
        MeshDrawSubmissionSnapshot? snapshot)
        => SendFrameToPeerWithSource(peer, state, frame, snapshot, null);

    private void SendFrameToPeerWithSource(
        StreamPeer peer,
        PeerAssetState state,
        MeshDrawFrame frame,
        MeshDrawSubmissionSnapshot? snapshot,
        object? mapIdentity)
    {
        using var assetFrame = state.BeginAssetFrame();
        var draws = new List<DrawEntry>(
            (snapshot?.CommandCount ?? 0) + (frame.PersistentDraws?.Count ?? 0));

        // A capture candidate can be absent before the normal reliable-queue gate.
        int unresolvedPersistent = 0;
        // 1. Static persistent draws (terrain/buildings/sections)
        if (frame.PersistentDraws != null)
        {
            var persistent = frame.PersistentDraws;
            for (int i = 0; i < persistent.Count; i++)
            {
                var item = persistent[i];
                if (item == null) continue;
                int meshId = item.Mesh.MeshId;
                int matId = item.Binding.MaterialId;

                if (!HostAssetRegistry.TryGetMesh(meshId, out var mesh) || mesh == null ||
                    !HostAssetRegistry.TryGetMaterial(matId, out var mat) || mat == null)
                {
                    unresolvedPersistent++;
                    continue;
                }

                HostAssetRegistry.EnsureMeshSynced(mesh, peer, state);
                HostAssetRegistry.EnsureMaterialSynced(mat, peer, state);

                draws.Add(new DrawEntry
                {
                    MeshId = meshId,
                    SubmeshIndex = item.Mesh.SubmeshIndex,
                    MaterialId = matId,
                    Matrix = item.Matrix,
                    RenderQueueOverride = item.RenderQueue,
                    Layer = item.Layer,
                    PassId = item.PassId,
                    Overrides = null
                });
            }
        }

        // 2. Dynamic per-frame commands (pawns, flecks, overlays, items)
        if (snapshot.HasValue)
        {
            var snap = snapshot.Value;
            var cmds = snap.Commands;
            var arena = snap.PropertyArena;
            int count = snap.CommandCount;

            for (int i = 0; i < count; i++)
            {
                ref readonly var cmd = ref cmds[i];
                if (cmd.Mesh == null || cmd.Material == null) continue;

                HostAssetRegistry.EnsureMeshSynced(cmd.Mesh, peer, state);
                HostAssetRegistry.EnsureMaterialSynced(cmd.Material, peer, state);

                SerializedProperty[]? overrides = null;
                if (!cmd.PropertyRange.IsEmpty)
                {
                    var span = arena.GetProperties(cmd.PropertyRange);
                    if (span.Length > 0)
                    {
                        var list = new List<SerializedProperty>(span.Length);
                        for (int p = 0; p < span.Length; p++)
                        {
                            if (HostAssetRegistry.TryConvertProperty(span[p], peer, state, out var sp))
                            {
                                list.Add(sp);
                            }
                        }
                        if (list.Count > 0) overrides = list.ToArray();
                    }
                }

                draws.Add(new DrawEntry
                {
                    MeshId = cmd.Mesh.Id,
                    SubmeshIndex = cmd.SubmeshIndex,
                    MaterialId = cmd.Material.Id,
                    Matrix = cmd.Matrix,
                    RenderQueueOverride = cmd.RenderQueueOverride,
                    Layer = cmd.Layer,
                    PassId = cmd.PassId,
                    Overrides = overrides
                });
            }
        }

        // Keep every ready draw in order; a permanently absent resource can only defer
        // its own draw, not the whole connection. Explicitly report the missing subset.
        DrawEntry[] accepted = FrameAdmission.Select(draws, state, out int deferred);
        LastSentDraws = accepted.Length;

        var packet = new FrameSnapshotPacket
        {
            FrameNumber = frame.FrameNumber,
            View = frame.View,
            SunDirection = frame.SunDirection,
            BackgroundColor = frame.BackgroundColor,
            GlobalProps = CaptureGlobalShaderProps(),
            Draws = accepted,
            DeferredDraws = deferred + unresolvedPersistent
        };

        byte[] payload = StreamSerializer.WriteFrame(packet);
        if (mapIdentity == null) peer.TryEnqueue(PacketType.FrameSnapshot, payload, dropIfFull: true);
        else peer.TryEnqueueFrame(payload, ViewKey(mapIdentity, 0, 0, 0, frame.View));
    }

    public void Dispose() => Stop();
}
