using System.Numerics;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;

namespace RimStream.Sync;

public sealed class ClientAssetStore : IDisposable
{
    private readonly Dictionary<int, Mesh> _meshes = new();
    private readonly Dictionary<int, Texture2D> _textures = new();
    private readonly Dictionary<int, Material> _materials = new();
    private readonly Dictionary<string, Texture2D> _pathTextureCache = new(StringComparer.OrdinalIgnoreCase);

    public int MeshCount => _meshes.Count;
    public int TextureCount => _textures.Count;
    public int MaterialCount => _materials.Count;
    public int FallbackTextureCount { get; private set; }

    public void ApplyMesh(MeshPacket p)
    {
        var layout = new VertexLayout(p.Attributes);
        var cpu = new CpuMeshData { Bounds = p.Bounds };
        cpu.SetVertexLayout(layout, p.VertexCount);
        for (int i = 0; i < p.VertexStreams.Length && i < layout.StreamCount; i++)
        {
            StreamSerializer.WriteNativeBuffer(cpu.GetVertexStream(i), p.VertexStreams[i]);
        }

        cpu.SetIndexBufferParams(p.IndexCount, p.IndexFormat);
        StreamSerializer.WriteNativeBuffer(cpu.GetIndexBuffer(), p.IndexBytes);
        cpu.SetSubMeshCount(p.SubMeshes.Length);
        for (int i = 0; i < p.SubMeshes.Length; i++)
        {
            cpu.SetSubMesh(i, p.SubMeshes[i]);
        }

        if (!_meshes.TryGetValue(p.MeshId, out var mesh))
        {
            mesh = new Mesh { DebugName = $"RS_Mesh_{p.MeshId}_{p.DebugName}" };
            _meshes[p.MeshId] = mesh;
        }

        mesh.ReplaceCpuStorage(cpu);
    }

    public void ApplyTexture(TexturePacket p)
    {
        Texture2D? tex = null;

        if (!string.IsNullOrEmpty(p.RelativePath))
        {
            if (p.RelativePath.StartsWith("content:", StringComparison.Ordinal))
            {
                string key = p.RelativePath.Substring("content:".Length);
                var unityTex = Verse.ContentFinder<UnityEngine.Texture2D>.Get(key, reportFailure: false);
                tex = unityTex?.CoreTexture;
            }
            else
            {
                string resolved = ResolvePath(p.RelativePath);
                if (_pathTextureCache.TryGetValue(resolved, out var cached))
                {
                    tex = cached;
                }
                else if (File.Exists(resolved))
                {
                    tex = Texture2D.LoadFromFile(resolved);
                    if (tex != null)
                    {
                        _pathTextureCache[resolved] = tex;
                    }
                }
            }
        }

        if (tex == null && p.Level0Bytes.Length > 0)
        {
            tex = new Texture2D(p.Width, p.Height, p.Format, p.Linear, 1, createUninitialized: false)
            {
                Name = $"RS_Tex_{p.TextureId}_{p.Name}",
                filterMode = p.FilterMode,
                wrapMode = p.WrapMode
            };
            if (tex.CpuData != null && tex.CpuData.Levels.Length > 0 && tex.CpuData.Levels[0] != null)
            {
                int copyLen = Math.Min(p.Level0Bytes.Length, tex.CpuData.Levels[0].Length);
                Buffer.BlockCopy(p.Level0Bytes, 0, tex.CpuData.Levels[0], 0, copyLen);
                tex.CpuData.MarkDirty();
                tex.Apply(updateMipmaps: false, makeNoLongerReadable: false);
            }
        }

        if (tex == null)
        {
            FallbackTextureCount++;
            tex = p.Name switch
            {
                "BlackTexture" => UnityEngine.Texture2D.blackTexture.CoreTexture,
                "GrayTexture" => UnityEngine.Texture2D.grayTexture.CoreTexture,
                "LinearGrayTexture" => UnityEngine.Texture2D.linearGrayTexture.CoreTexture,
                "NormalTexture" => UnityEngine.Texture2D.normalTexture.CoreTexture,
                "RedTexture" => Texture2D.redTexture,
                _ => Texture2D.whiteTexture
            };
        }

        _textures[p.TextureId] = tex;
    }

    public void ApplyMaterial(MaterialPacket p)
    {
        Shader shader = ShaderRegistry.Resolve(p.ShaderKey);
        if (!_materials.TryGetValue(p.MaterialId, out var mat) || mat.Shader != shader)
        {
            mat = new Material(shader, $"RS_Mat_{p.MaterialId}_{p.DebugName}");
            _materials[p.MaterialId] = mat;
        }

        mat.RenderQueue = p.RenderQueue;
        foreach (var kw in p.Keywords)
        {
            if (!string.IsNullOrWhiteSpace(kw))
            {
                mat.EnableKeyword(kw);
            }
        }

        foreach (var prop in p.Properties)
        {
            ApplyPropertyToMaterial(mat, prop);
        }
    }

    public bool TryGetMesh(int id, out Mesh? mesh) => _meshes.TryGetValue(id, out mesh);
    public bool TryGetMaterial(int id, out Material? mat) => _materials.TryGetValue(id, out mat);
    public bool TryGetTexture(int id, out Texture2D? tex) => _textures.TryGetValue(id, out tex);

    public DrawProperty ConvertOverrideProperty(SerializedProperty sp)
    {
        int propId = ShaderPropertyId.GetOrCreate(sp.Name);
        return sp.Kind switch
        {
            PropValueKind.Float => DrawProperty.Float(propId, sp.FloatValue),
            PropValueKind.Int => DrawProperty.Int(propId, sp.IntValue),
            PropValueKind.Vector => DrawProperty.Vector(propId, sp.VectorValue),
            PropValueKind.Color => DrawProperty.Color(propId, sp.VectorValue),
            PropValueKind.Matrix => DrawProperty.Matrix(propId, sp.MatrixValue),
            PropValueKind.Texture => DrawProperty.Texture(propId, sp.TextureId > 0 && _textures.TryGetValue(sp.TextureId, out var t) ? t : Texture2D.whiteTexture),
            _ => DrawProperty.Int(propId, 0)
        };
    }

    private void ApplyPropertyToMaterial(Material mat, SerializedProperty sp)
    {
        int propId = ShaderPropertyId.GetOrCreate(sp.Name);
        switch (sp.Kind)
        {
            case PropValueKind.Float:
                mat.SetFloat(propId, sp.FloatValue);
                break;
            case PropValueKind.Int:
                mat.SetInt(propId, sp.IntValue);
                break;
            case PropValueKind.Vector:
                mat.SetVector(propId, sp.VectorValue);
                break;
            case PropValueKind.Color:
                mat.SetColor(propId, sp.VectorValue);
                break;
            case PropValueKind.Matrix:
                mat.SetMatrix(propId, sp.MatrixValue);
                break;
            case PropValueKind.Texture:
                mat.SetTexture(propId, sp.TextureId > 0 && _textures.TryGetValue(sp.TextureId, out var t) ? t : Texture2D.whiteTexture);
                break;
        }
    }

    private static string ResolvePath(string relOrAbs)
    {
        if (Path.IsPathRooted(relOrAbs)) return relOrAbs;
        return Path.Combine(AppContext.BaseDirectory, relOrAbs);
    }

    public void Clear()
    {
        foreach (var m in _meshes.Values)
        {
            try { m.Dispose(); } catch { }
        }
        _meshes.Clear();
        _materials.Clear();
        _textures.Clear();
        _pathTextureCache.Clear(); // Resolved paths are not content identities across hosts.
        FallbackTextureCount = 0;
    }

    public void Dispose() => Clear();
}
