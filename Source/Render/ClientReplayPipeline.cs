using System.Numerics;
using RimStream.Net;
using RimStream.Sync;
using RimStream.Viewports;
using UnityEngine;
using Waylith.Graphics;
using Waylith.Rendering;
using NumVector3 = System.Numerics.Vector3;
using NumVector4 = System.Numerics.Vector4;
using NumMatrix4x4 = System.Numerics.Matrix4x4;

namespace RimStream.Render;

public sealed class ClientReplayPipeline : IDisposable
{
    private static readonly int TimeId = ShaderPropertyId.GetOrCreate("_Time");
    private static readonly int ScreenParamsId = ShaderPropertyId.GetOrCreate("_ScreenParams");
    private static readonly int ProjectionId = ShaderPropertyId.GetOrCreate("glstate_matrix_projection");
    private static readonly int WorldSpaceCameraPosId = ShaderPropertyId.GetOrCreate("_WorldSpaceCameraPos");
    private static readonly int InverseViewId = ShaderPropertyId.GetOrCreate("unity_MatrixInvV");

    private StreamClientConnection? _conn;
    private readonly ClientCameraControl _cameraControl = new();
    private readonly ClientAssetStore _assets = new();
    private readonly DrawPropertyArena _arena = new(8192);
    private FrameSnapshotPacket? _latestFrame;
    private int _observedGeneration;
    private CameraOffer? _observedOffer;
    private bool _waitingForSource;

    // Do not dispose same-link native assets here: the following frame may reference them.
    private void AwaitSource()
    {
        _latestFrame = null;
        LastReplayedDraws = LastMissingAssets = 0;
        _waitingForSource = true;
    }

    // Local zero-latency camera offset on top of streamed view
    public float PanX { get; set; }
    public float PanZ { get; set; }
    public float ZoomMultiplier { get; set; } = 1f;
    public bool HideMenuBackground { get; set; } = true;

    public bool IsRunning => _conn != null;
    public bool IsConnected => _conn?.IsConnected == true;
    private FrameSnapshotPacket? CurrentSnapshot =>
        _observedGeneration > 0 && _conn?.ActiveGeneration == _observedGeneration ? _latestFrame : null;

    // -1 means no live snapshot or legacy sender (no completeness claim).
    // Necessary, not sufficient, for gameplay input: T4/T5 still require a presented stamp.
    public int SenderDeferredDraws => CurrentSnapshot?.DeferredDraws ?? -1;
    public bool HasFrame => CurrentSnapshot is { } p && (p.Region.HasValue || !(p.DeferredDraws > 0 && p.Draws.Length == 0));
    public string StatusText
    {
        get
        {
            var p = CurrentSnapshot;
            if (p == null && _waitingForSource && _conn?.ActiveGeneration == _observedGeneration && _observedGeneration > 0)
                return _cameraControl.WantsRegion ? "Waiting for requested region (read-only)" : "Waiting for host view";
            if(p?.Region is RegionSource source)
                return source.Kind==RegionContentKind.PartialTerrain ? $"Terrain preview only ({source.Considered} sections; {p.DeferredDraws} deferred), read-only"
                    : "Region unavailable (read-only)";
            if (p is { DeferredDraws: > 0 })
                return p.Draws.Length == 0 ? $"Waiting for assets ({p.DeferredDraws})" : $"Partial ({p.DeferredDraws} deferred)";
            return _conn?.StatusText ?? "Idle";
        }
    }
    public NetStats? Stats => _conn?.Stats;

    public int MeshCount => _assets.MeshCount;
    public int TextureCount => _assets.TextureCount;
    public int FallbackTextureCount => _assets.FallbackTextureCount;
    public int MaterialCount => _assets.MaterialCount;
    public int LastReplayedDraws { get; private set; }
    public int LastMissingAssets { get; private set; }

    public void Connect(string host, int port, Func<int> simLatencyProvider)
    {
        Disconnect();
        PanX = 0f;
        PanZ = 0f;
        ZoomMultiplier = 1f;
        _conn = new StreamClientConnection(host, port, simLatencyProvider);
        Verse.Log.Message($"[RimStream] Client connecting to {host}:{port}...");
    }

    public void Disconnect()
    {
        if (_conn != null)
        {
            _conn.Dispose();
            _conn = null;
        }
        _cameraControl.Reset();
        _observedOffer = null;
        _waitingForSource = false;
        _observedGeneration = 0;
        _latestFrame = null;
        _assets.Clear();
        LastMissingAssets = 0;
        LastReplayedDraws = 0;
    }

    public void ResetCameraOffset()
    {
        PanX = 0f;
        PanZ = 0f;
        ZoomMultiplier = 1f;
    }

    private void ObserveGeneration(int generation)
    {
        if (_observedGeneration == generation) return;
        // Called on the render/game thread only: never dispose meshes on a socket thread.
        _latestFrame = null;
        _assets.Clear();
        LastMissingAssets = 0;
        LastReplayedDraws = 0;
        _cameraControl.Reset();
        _observedOffer = null;
        _waitingForSource = false;
        _observedGeneration = generation;
    }

    public void PumpIncoming()
    {
        var conn = _conn;
        if (conn == null) return;
        conn.Stats.TickWindow();
        ObserveGeneration(conn.ActiveGeneration);

        int processed = 0;
        while (processed < 512 && conn.TryDequeue(out var pkt))
        {
            if (pkt == null) break;
            processed++;
            int current = conn.ActiveGeneration;
            ObserveGeneration(current);
            if (pkt.PeerId != current) continue;
            try
            {
                switch (pkt.Type)
                {
                    case PacketType.ClientCamera:
                        if (_cameraControl.ObserveOffer(pkt.Payload) && CameraWire.TryOffer(pkt.Payload, out var next))
                        {
                            if (_observedOffer is CameraOffer old && old != next) AwaitSource();
                            _observedOffer = next;
                        }
                        break;
                    case PacketType.MeshDefine:
                        _assets.ApplyMesh(StreamSerializer.ReadMesh(pkt.Payload));
                        break;
                    case PacketType.TextureDefine:
                        _assets.ApplyTexture(StreamSerializer.ReadTexture(pkt.Payload));
                        break;
                    case PacketType.MaterialDefine:
                        _assets.ApplyMaterial(StreamSerializer.ReadMaterial(pkt.Payload));
                        break;
                    case PacketType.FrameSnapshot:
                        var received=StreamSerializer.ReadFrame(pkt.Payload);
                        if(received.Region is RegionSource source)
                        {
                            if (!_cameraControl.AcceptSource(source)) break;
                        }
                        else if (_cameraControl.WantsRegion) break;
                        _latestFrame = received;
                        _waitingForSource = false;
                        break;
                }
            }
            catch (Exception ex)
            {
                Verse.Log.Warning($"[RimStream] Client packet decode error ({pkt.Type}): {ex.Message}");
            }
        }
        if (_cameraControl.Supported && Screen.width > 0 && Screen.height > 0)
        {
            bool wasRegion = _cameraControl.WantsRegion;
            if (_cameraControl.TrySend(conn, _observedGeneration, PanX, PanZ, ZoomMultiplier,
                (float)Screen.width / Screen.height, Environment.TickCount64) &&
                (wasRegion || _cameraControl.WantsRegion))
                AwaitSource(); // entering, leaving, or actually queuing a different regional revision
        }
    }

    public MeshDrawFrame? BuildReplayFrame(int frameNumber, GraphicsDevice graphicsDevice)
    {
        PumpIncoming();
        ObserveGeneration(_conn?.ActiveGeneration ?? 0);
        var snap = HasFrame ? _latestFrame : null;
        if (snap == null) return null;

        GpuTextureService.FlushPendingTextureCommands();
        graphicsDevice.MeshUploads.DrainPendingUploads();

        var maker = MeshDrawSubmission.DrawItemMaker;
        if (maker == null) return null;

        CameraView view = snap.Region.HasValue ? snap.View : ApplyLocalCameraOffset(snap.View);
        PublishGlobals(view, snap.GlobalProps);

        _arena.Clear();
        string globalKeywordKey = UnityEngine.Shader.GlobalKeywordKey;
        var draws = MeshDrawFrame.RentList();
        var persistent = MeshDrawFrame.RentList();
        int missing = 0;

        for (int i = 0; i < snap.Draws.Length; i++)
        {
            ref readonly var d = ref snap.Draws[i];
            if (!_assets.TryGetMesh(d.MeshId, out var mesh) || mesh == null ||
                !_assets.TryGetMaterial(d.MaterialId, out var mat) || mat == null)
            {
                missing++;
                continue;
            }

            DrawPropertyRange propRange = default;
            if (d.Overrides != null && d.Overrides.Length > 0)
            {
                var span = _arena.Allocate(d.Overrides.Length, out propRange);
                for (int p = 0; p < d.Overrides.Length; p++)
                {
                    span[p] = _assets.ConvertOverrideProperty(d.Overrides[p]);
                }
            }

            var cmd = new MeshDrawCommand(
                mesh,
                mat,
                propRange,
                d.Matrix,
                d.SubmeshIndex,
                d.PassId,
                null,
                d.RenderQueueOverride,
                d.Layer,
                null);

            var item = maker.TryMake(in cmd, _arena, globalKeywordKey, i, null, 0);
            if (item != null)
            {
                draws.Add(item);
            }
            else
            {
                missing++;
            }
        }

        LastReplayedDraws = draws.Count;
        LastMissingAssets = missing;

        var frame = MeshDrawFrame.Rent(frameNumber, view, draws, persistent, snap.SunDirection);
        frame.BackgroundColor = snap.BackgroundColor;
        frame.PreserveSceneColor = false;
        return frame;
    }

    private CameraView ApplyLocalCameraOffset(CameraView baseView)
    {
        if (MathF.Abs(PanX) < 0.0001f && MathF.Abs(PanZ) < 0.0001f && MathF.Abs(ZoomMultiplier - 1f) < 0.0001f)
        {
            return baseView;
        }

        // Waylith / UnityStubs uses column-vector matrices (translation in M14/M24/M34, VP = Projection * View)
        var pan = NumMatrix4x4.Identity;
        pan.M14 = -PanX;
        pan.M34 = -PanZ;

        var zoom = NumMatrix4x4.Identity;
        zoom.M11 = ZoomMultiplier;
        zoom.M22 = ZoomMultiplier;

        var view = baseView.View * pan;
        var proj = zoom * baseView.Projection;
        var vp = proj * view;
        return new CameraView(view, proj, vp, baseView.CullingMask);
    }

    private static void PublishGlobals(CameraView view, SerializedProperty[]? globalProps)
    {
        float time = UnityEngine.Time.time;
        float w = Math.Max(1, Screen.width);
        float h = Math.Max(1, Screen.height);
        GlobalShaderState.SetVector(TimeId, new NumVector4(time / 20f, time, time * 2f, time * 3f));
        GlobalShaderState.SetVector(ScreenParamsId, new NumVector4(w, h, 1f + 1f / w, 1f + 1f / h));

        if (NumMatrix4x4.Invert(view.View, out var invView))
        {
            GlobalShaderState.SetMatrix(InverseViewId, invView);
            GlobalShaderState.SetMatrix(ProjectionId, view.Projection);
            GlobalShaderState.SetVector(WorldSpaceCameraPosId, new NumVector4(invView.M14, invView.M24, invView.M34, 1f));
        }

        if (globalProps != null)
        {
            for (int i = 0; i < globalProps.Length; i++)
            {
                ref readonly var gp = ref globalProps[i];
                int id = ShaderPropertyId.GetOrCreate(gp.Name);
                switch (gp.Kind)
                {
                    case PropValueKind.Float:
                        GlobalShaderState.SetFloat(id, gp.FloatValue);
                        break;
                    case PropValueKind.Vector:
                    case PropValueKind.Color:
                        GlobalShaderState.SetVector(id, gp.VectorValue);
                        break;
                    case PropValueKind.Matrix:
                        GlobalShaderState.SetMatrix(id, gp.MatrixValue);
                        break;
                }
            }
        }
    }

    public void Dispose()
    {
        Disconnect();
        _assets.Dispose();
    }
}
