using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using RimStream.Net;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;

namespace RimStream.Sync;

public sealed class PeerAssetState
{
    // Only active during a single capture for this peer. A full/rejected submission
    // remains unresolved. A later capture gets a fresh retry even if frame numbers repeat.
    private bool _attemptScope;
    private readonly Dictionary<int,long> _meshAttempts = new();
    private readonly Dictionary<int,int> _textureAttempts = new(), _materialAttempts = new();
    public readonly struct AssetFrame : IDisposable
    {
        private readonly PeerAssetState _state;
        internal AssetFrame(PeerAssetState state) => _state=state;
        public void Dispose() => _state.EndAssetFrame();
    }
    public AssetFrame BeginAssetFrame()
    {
        if (_attemptScope) throw new InvalidOperationException("Nested per-peer asset capture.");
        _attemptScope=true;
        return new(this);
    }
    private void EndAssetFrame()
    {
        _meshAttempts.Clear(); _textureAttempts.Clear(); _materialAttempts.Clear(); _attemptScope=false;
    }
    private bool Attempt<T>(Dictionary<int,T> tries,int id,T revision) where T:IEquatable<T>
    {
        if (!_attemptScope) return true;
        if (tries.TryGetValue(id,out var known) && known.Equals(revision)) return false;
        tries[id]=revision; return true;
    }
    internal bool TryMesh(int id,long revision)=>Attempt(_meshAttempts,id,revision);
    internal bool TryTexture(int id,int revision)=>Attempt(_textureAttempts,id,revision);
    internal bool TryMaterial(int id,int revision)=>Attempt(_materialAttempts,id,revision);

    public readonly Dictionary<int, long> SentMeshes = new();
    public readonly Dictionary<int, int> SentTextures = new();
    public readonly Dictionary<int, int> SentMaterials = new();
    internal readonly HashSet<int> PendingMeshes = new();
    internal readonly HashSet<int> PendingMaterials = new();
    internal readonly MaterialDeliveryBook MaterialDelivery;
    public PeerAssetState() => MaterialDelivery = new(SentTextures, SentMaterials);
}

public static class HostAssetRegistry
{
    private static readonly ConcurrentDictionary<int, WeakReference<Mesh>> MeshesById = new();
    private static readonly ConcurrentDictionary<int, WeakReference<Material>> MaterialsById = new();
    private static readonly ConditionalWeakTable<Texture, StrongBox<int>> TextureIds = new();
    private static readonly ConditionalWeakTable<Texture, string> ContentKeyByTexture = new();
    private static int _nextTextureId = 1;
    private static int _hooked;
    private static int _contentIndexed;

    public static int TrackedMeshCount => MeshesById.Count;
    public static int TrackedMaterialCount => MaterialsById.Count;

    public static void EnsureContentIndexed()
    {
        if (Interlocked.Exchange(ref _contentIndexed, 1) != 0) return;
        try
        {
            int count = 0;
            foreach (var mod in Verse.LoadedModManager.RunningModsListForReading)
            {
                var holder = mod.GetContentHolder<UnityEngine.Texture2D>();
                if (holder?.contentList == null) continue;
                foreach (var kv in holder.contentList)
                {
                    var core = kv.Value?.CoreTexture;
                    if (core != null)
                    {
                        ContentKeyByTexture.AddOrUpdate(core, "content:" + kv.Key);
                        count++;
                    }
                }
            }
            Verse.Log.Message($"[RimStream] Indexed {count} ContentFinder textures for zero-copy sync.");
        }
        catch (Exception ex)
        {
            Verse.Log.Warning($"[RimStream] Texture content indexing warning: {ex.Message}");
        }
    }

    public static void EnsureHooked()
    {
        if (Interlocked.Exchange(ref _hooked, 1) != 0) return;
        Mesh.UploadRequested += OnMeshUploaded;
        Mesh.ReleaseRequested += OnMeshReleased;
    }

    private static void OnMeshUploaded(Mesh mesh)
    {
        MeshesById[mesh.Id] = new WeakReference<Mesh>(mesh);
    }

    private static void OnMeshReleased(Mesh mesh)
    {
        MeshesById.TryRemove(mesh.Id, out _);
    }

    public static void TrackMesh(Mesh mesh)
    {
        MeshesById[mesh.Id] = new WeakReference<Mesh>(mesh);
    }

    public static bool TryGetMesh(int meshId, out Mesh? mesh)
    {
        if (MeshesById.TryGetValue(meshId, out var weak) && weak.TryGetTarget(out mesh))
        {
            return true;
        }
        mesh = null;
        return false;
    }

    public static void TrackMaterial(Material? mat)
    {
        if (mat != null)
        {
            MaterialsById[mat.Id] = new WeakReference<Material>(mat);
        }
    }

    public static bool TryGetMaterial(int materialId, out Material? mat)
    {
        if (MaterialsById.TryGetValue(materialId, out var weak) && weak.TryGetTarget(out mat))
        {
            return true;
        }
        mat = null;
        return false;
    }

    public static int GetOrCreateTextureId(Texture tex)
    {
        var box = TextureIds.GetValue(tex, _ => new StrongBox<int>(Interlocked.Increment(ref _nextTextureId)));
        return box.Value;
    }

    public static void EnsureMeshSynced(Mesh mesh, StreamPeer peer, PeerAssetState state)
    {
        TrackMesh(mesh);
        if (state.SentMeshes.TryGetValue(mesh.Id, out long sentVer) && sentVer == mesh.Version)
        {
            state.PendingMeshes.Remove(mesh.Id);
            return;
        }
        state.PendingMeshes.Add(mesh.Id);
        if (!state.TryMesh(mesh.Id,mesh.Version)) return;

        if (!peer.CanEnqueue()) return;
        var cpu = mesh.CpuStorage;
        if (cpu == null || cpu.VertexCount <= 0 || cpu.IndexCount <= 0)
            return;

        int streamCount = cpu.Layout.StreamCount;
        var streams = new byte[streamCount][];
        for (int i = 0; i < streamCount; i++)
        {
            streams[i] = StreamSerializer.CopyNativeBuffer(cpu.GetVertexStream(i));
        }

        var packet = new MeshPacket
        {
            MeshId = mesh.Id,
            Version = mesh.Version,
            DebugName = mesh.DebugName,
            VertexCount = cpu.VertexCount,
            IndexCount = cpu.IndexCount,
            IndexFormat = cpu.IndexFormat,
            Bounds = cpu.Bounds,
            Attributes = cpu.Layout.Attributes.ToArray(),
            SubMeshes = cpu.SubMeshes.ToArray(),
            VertexStreams = streams,
            IndexBytes = StreamSerializer.CopyNativeBuffer(cpu.GetIndexBuffer())
        };

        byte[] payload = StreamSerializer.WriteMesh(packet);
        if (peer.TryEnqueue(PacketType.MeshDefine, payload))
        {
            state.SentMeshes[mesh.Id] = mesh.Version;
            state.PendingMeshes.Remove(mesh.Id);
        }
    }

    public static int EnsureTextureSynced(Texture tex, StreamPeer peer, PeerAssetState state)
    {
        EnsureContentIndexed();
        int texId = GetOrCreateTextureId(tex);
        int gen = tex.ResidencyGeneration;
        if (state.SentTextures.TryGetValue(texId, out int sentGen) && sentGen == gen)
            return texId;

        if (!state.TryTexture(texId,gen)) return 0;
        if (!peer.CanEnqueue()) return 0;
        string relPath = string.Empty;
        byte[] level0 = Array.Empty<byte>();
        var format = LoadedTextureFormat.Rgba32;
        bool linear = false;

        if (ContentKeyByTexture.TryGetValue(tex, out var contentKey) && !string.IsNullOrEmpty(contentKey))
        {
            relPath = contentKey;
        }
        else if (tex is Texture2D t2d)
        {
            if (!string.IsNullOrEmpty(t2d.SourcePath) && File.Exists(t2d.SourcePath))
            {
                relPath = TryMakeGameRelativePath(t2d.SourcePath);
            }

            // Fallback: read CPU pixels (supports runtime/procedural/solid/atlas/packed textures)
            if (string.IsNullOrEmpty(relPath))
            {
                byte[]? mip0 = null;
                try { mip0 = t2d.TryGetCpuMip0(); } catch { }
                if (mip0 != null && mip0.Length > 0)
                {
                    format = LoadedTextureFormat.Rgba32;
                    linear = t2d.CpuData?.Linear ?? false;
                    level0 = mip0;
                }
                else
                {
                    var cpuData = t2d.CpuData;
                    if (cpuData == null)
                    {
                        try { cpuData = t2d.EnsureCpuData(); } catch { }
                    }
                    if (cpuData is { HasData: true } && cpuData.Levels.Length > 0 && cpuData.Levels[0] != null)
                    {
                        format = cpuData.Format;
                        linear = cpuData.Linear;
                        level0 = cpuData.Levels[0];
                    }
                }
            }
        }

        var packet = new TexturePacket
        {
            TextureId = texId,
            Generation = gen,
            Name = tex.Name ?? string.Empty,
            RelativePath = relPath,
            Width = Math.Max(1, tex.width),
            Height = Math.Max(1, tex.height),
            Format = format,
            Linear = linear,
            FilterMode = tex.filterMode,
            WrapMode = tex.wrapMode,
            Level0Bytes = level0
        };

        byte[] payload = StreamSerializer.WriteTexture(packet);
        if (peer.TryEnqueue(PacketType.TextureDefine, payload))
        {
            state.SentTextures[texId] = gen;
            return texId;
        }
        return 0; // no texture in the reliable FIFO; leave it eligible for retry
    }

    public static void EnsureMaterialSynced(Material mat, StreamPeer peer, PeerAssetState state)
    {
        int ver = mat.Version;
        var rawProps = mat.PropertiesForReading;
        // The client binds texture *objects* when it applies a material; a new revision
        // of an existing texture ID replaces the object. Re-emit every material that
        // bound the old object, including shared-texture users with unchanged mat.Version.
        Span<TextureDependency> all = rawProps.Length <= 32
            ? stackalloc TextureDependency[rawProps.Length] : new TextureDependency[rawProps.Length];
        int depCount = 0;
        for (int i = 0; i < rawProps.Length; i++)
        {
            var prop = rawProps[i];
            if (prop.Type != DrawPropertyType.Texture || prop.ReferenceValue is not Texture tex ||
                !ShaderPropertyId.TryGetName(prop.PropertyId, out var name) || string.IsNullOrEmpty(name))
                continue;
            int texId = EnsureTextureSynced(tex, peer, state);
            all[depCount++] = new TextureDependency(texId, tex.ResidencyGeneration);
        }
        var deps = all[..depCount];
        var decision = state.MaterialDelivery.Decide(mat.Id, ver, deps);
        if (decision == MaterialDecision.AlreadyQueued) { state.PendingMaterials.Remove(mat.Id); return; }
        state.PendingMaterials.Add(mat.Id);
        if (decision != MaterialDecision.Send) return;
        if (!state.TryMaterial(mat.Id,ver)) return;
        if (!peer.CanEnqueue()) return;
        int depIndex = 0;
        var props = new List<SerializedProperty>(rawProps.Length);
        for (int i = 0; i < rawProps.Length; i++)
        {
            var prop = rawProps[i];
            if (prop.Type == DrawPropertyType.Texture && prop.ReferenceValue is Texture)
            {
                if (ShaderPropertyId.TryGetName(prop.PropertyId, out var name) && !string.IsNullOrEmpty(name))
                    props.Add(new SerializedProperty { Name = name, Kind = PropValueKind.Texture, TextureId = deps[depIndex++].Id });
            }
            else if (TryConvertProperty(prop, peer, state, out var sp))
                props.Add(sp);
        }

        var packet = new MaterialPacket
        {
            MaterialId = mat.Id,
            Version = ver,
            DebugName = mat.DebugName ?? string.Empty,
            ShaderKey = mat.Shader?.Key ?? string.Empty,
            RenderQueue = mat.RenderQueue,
            Keywords = mat.Keywords.ToArray(),
            Properties = props.ToArray()
        };

        byte[] payload = StreamSerializer.WriteMaterial(packet);
        bool queued = peer.TryEnqueue(PacketType.MaterialDefine, payload);
        state.MaterialDelivery.Finish(mat.Id, ver, deps, queued);
        if (queued) state.PendingMaterials.Remove(mat.Id);
    }

    public static bool TryConvertProperty(DrawProperty prop, StreamPeer peer, PeerAssetState state, out SerializedProperty result)
    {
        result = default;
        if (!ShaderPropertyId.TryGetName(prop.PropertyId, out string name) || string.IsNullOrEmpty(name))
            return false;

        result.Name = name;
        switch (prop.Type)
        {
            case DrawPropertyType.Float:
                result.Kind = PropValueKind.Float;
                result.FloatValue = prop.FloatValue;
                return true;
            case DrawPropertyType.Int:
                result.Kind = PropValueKind.Int;
                result.IntValue = prop.IntValue;
                return true;
            case DrawPropertyType.Vector:
                result.Kind = PropValueKind.Vector;
                result.VectorValue = prop.VectorValue;
                return true;
            case DrawPropertyType.Color:
                result.Kind = PropValueKind.Color;
                result.VectorValue = prop.VectorValue;
                return true;
            case DrawPropertyType.Matrix:
                result.Kind = PropValueKind.Matrix;
                result.MatrixValue = prop.MatrixValue;
                return true;
            case DrawPropertyType.Texture:
                result.Kind = PropValueKind.Texture;
                if (prop.ReferenceValue is Texture tex)
                {
                    result.TextureId = EnsureTextureSynced(tex, peer, state);
                    if (result.TextureId <= 0) result.TextureId = -1; // sender-only sentinel: final frame gate defers this draw
                }
                else
                {
                    result.TextureId = 0;
                }
                return true;
            default:
                return false;
        }
    }

    private static string TryMakeGameRelativePath(string fullPath)
    {
        try
        {
            string baseDir = Path.GetFullPath(AppContext.BaseDirectory);
            string norm = Path.GetFullPath(fullPath);
            if (norm.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetRelativePath(baseDir, norm);
            }
            return norm;
        }
        catch
        {
            return fullPath;
        }
    }
}
