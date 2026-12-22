using UnityEngine;
using Verse;

namespace RimCoop.Sync;

// No network path lookup, remote material construction, or per-instance IDs.
// The same content key must already exist in the local loaded texture catalog.
internal sealed class MapDrawResources
{
    private readonly Dictionary<Texture2D, ulong> keys = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ulong, Texture2D?> textures = new();
    private readonly List<Vector3> vertices = new(4);
    private readonly List<Vector2> uv = new(4);
    private readonly List<int> triangles = new(6);
    private readonly MaterialPropertyBlock block = new();
    private bool indexed;

    internal static ulong Token(string scope, string name)
    {
        const ulong prime = 1099511628211;
        ulong hash = 14695981039346656037;
        foreach (char c in scope) hash = unchecked((hash ^ c) * prime);
        hash = unchecked(hash * prime);
        foreach (char c in name) hash = unchecked((hash ^ c) * prime);
        return hash;
    }

    internal void Add(ulong id, Texture2D texture)
    {
        if (id == 0 || texture is null) return;
        if (textures.TryGetValue(id, out var existing) && !ReferenceEquals(existing, texture))
        {
            if (existing is not null) keys.Remove(existing);
            textures[id] = null;
            return;
        }
        textures[id] = texture;
        if (!keys.TryGetValue(texture, out var old) || id < old) keys[texture] = id;
    }

    private void Index()
    {
        if (indexed) return;
        int capacity = 2;
        foreach (var mod in LoadedModManager.RunningModsListForReading)
            capacity += mod.GetContentHolder<Texture2D>()?.contentList?.Count ?? 0;
        keys.EnsureCapacity(capacity);
        textures.EnsureCapacity(capacity);
        Add(1, Texture2D.whiteTexture);
        Add(2, BaseContent.WhiteTex);
        foreach (var mod in LoadedModManager.RunningModsListForReading)
        {
            var content = mod.GetContentHolder<Texture2D>()?.contentList;
            if (content == null) continue;
            foreach (var (path, texture) in content)
                Add(Token(mod.PackageId, path) & ~MapDrawRegistry.Runtime, texture);
        }
        indexed = true;
    }

    private static Shader? ShaderFor(int id) => id switch
    {
        1 => ShaderDatabase.Transparent,
        2 => ShaderDatabase.TransparentPostLight,
        3 => ShaderDatabase.Mote,
        4 => ShaderDatabase.MoteGlow,
        5 => ShaderDatabase.Cutout,
        _ => null
    };

    internal static bool ReadProperties(MaterialPropertyBlock? properties, ref Color tint, ref Vector4 tiling,
        ref Texture texture)
    {
        if (properties == null) return true;
        if (properties.HasStorageBindings || properties.PropertyCount > 3) return false;
        int recognized = 0;
        int color = Shader.PropertyToID("_Color");
        if (properties.TryGetColor(color, out var c)) { tint = c; recognized++; }
        else if (properties.TryGetVector(color, out var v)) { tint = v; recognized++; }
        if (properties.TryGetVector(Shader.PropertyToID("_MainTex_ST"), out var st)) { tiling = st; recognized++; }
        if (properties.TryGetTexture(Shader.PropertyToID("_MainTex"), out var tex)) { texture = tex; recognized++; }
        return recognized == properties.PropertyCount;
    }

    internal bool Capture(ulong owner, Mesh mesh, Matrix4x4 matrix, Material material,
        MaterialPropertyBlock? properties, int queue, out MapDraw draw)
    {
        draw = default;
        var shader = material.shader;
        byte shaderId = 1;
        while (shaderId <= 5 && !ReferenceEquals(shader, ShaderFor(shaderId))) shaderId++;
        if (shader == null || shaderId > 5) return false;
        if (MaterialPool.TryGetRequestForMat(material, out var request) &&
            (request.maskTex != null || request.secondaryTex != null || request.shaderParameters?.Count > 0)) return false;
        var texture = material.mainTexture;
        var tint = material.color;
        var scale = material.mainTextureScale;
        var offset = material.mainTextureOffset;
        var tiling = new Vector4(scale.x, scale.y, offset.x, offset.y);
        if (!ReadProperties(properties, ref tint, ref tiling, ref texture) || texture is not Texture2D tex) return false;
        byte kind;
        if (ReferenceEquals(mesh, MeshPool.plane10)) kind = 1;
        else if (ReferenceEquals(mesh, MeshPool.plane10Flip)) kind = 2;
        else if (ReferenceEquals(mesh, MeshPool.plane10Back)) kind = 3;
        else if (ReferenceEquals(mesh, MeshPool.circle)) kind = 4;
        else
        {
            if (!mesh.isReadable || mesh.vertexCount != 4 || mesh.subMeshCount != 1 || mesh.GetIndexCount(0) != 6) return false;
            mesh.GetVertices(vertices);
            mesh.GetUVs(0, uv);
            mesh.GetTriangles(triangles, 0);
            if (!FlattenQuad(vertices, uv, triangles, ref matrix, ref tiling)) return false;
            kind = 1;
        }
        ulong id = MapDrawRegistry.Key(tex);
        if (id == 0)
        {
            Index();
            if (!keys.TryGetValue(tex, out id)) return false;
        }
        draw = new(owner, id, kind, shaderId, queue == 0 ? material.renderQueue : queue, matrix, tint, tiling);
        return draw.Valid();
    }

    // Collapse standard atlas cells and cropped planes onto a local unit quad.
    internal static bool FlattenQuad(List<Vector3> v, List<Vector2> t, List<int> indices,
        ref Matrix4x4 matrix, ref Vector4 tiling)
    {
        if (v.Count != 4 || t.Count != 4 || indices is not [0, 1, 2, 0, 2, 3] ||
            v[0].x != v[1].x || v[2].x != v[3].x || v[0].z != v[3].z || v[1].z != v[2].z ||
            v[0].y != v[1].y || v[0].y != v[2].y || v[0].y != v[3].y ||
            t[0].x != t[1].x || t[2].x != t[3].x || t[0].y != t[3].y || t[1].y != t[2].y) return false;
        var size = v[2] - v[0];
        size.y = 1;
        matrix *= Matrix4x4.TRS((v[0] + v[2]) * 0.5f, Quaternion.identity, size);
        tiling = new((t[2].x - t[0].x) * tiling.x, (t[2].y - t[0].y) * tiling.y,
            t[0].x * tiling.x + tiling.z, t[0].y * tiling.y + tiling.w);
        return true;
    }

    internal bool Replay(in MapDraw draw)
    {
        bool runtime = (draw.Texture & MapDrawRegistry.Runtime) != 0;
        if (!runtime) Index();
        var texture = runtime ? MapDrawRegistry.Resolve(draw.Texture) : textures.GetValueOrDefault(draw.Texture);
        if (texture == null || !texture || ShaderFor(draw.Shader) is not { } shader) return false;
        var mesh = draw.Mesh switch
        {
            1 => MeshPool.plane10, 2 => MeshPool.plane10Flip,
            3 => MeshPool.plane10Back, 4 => MeshPool.circle, _ => null
        };
        if (mesh == null) return false;
        // Keep short-lived atlases out of the game's permanent material pool.
        var material = MaterialPool.MatFrom(runtime ? Texture2D.whiteTexture : texture, shader, Color.white);
        block.Clear();
        if (runtime) block.SetTexture("_MainTex", texture);
        block.SetColor("_Color", draw.Tint);
        block.SetVector("_MainTex_ST", draw.UV);
        try
        {
            Graphics.DrawMesh(mesh, draw.Transform, material, 0, null, 0, block,
                UnityEngine.Rendering.ShadowCastingMode.On, true, draw.Queue);
        }
        finally { block.Clear(); }
        return true;
    }
}
