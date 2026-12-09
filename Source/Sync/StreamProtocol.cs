using System.Numerics;
using System.Runtime.InteropServices;
using Waylith.Graphics.Meshes;
using Waylith.Graphics.Textures;
using Waylith.Rendering;

namespace RimStream.Sync;

public enum PropValueKind : byte
{
    Float = 1,
    Int = 2,
    Vector = 3,
    Color = 4,
    Matrix = 5,
    Texture = 6
}

public struct SerializedProperty
{
    public string Name;
    public PropValueKind Kind;
    public float FloatValue;
    public int IntValue;
    public Vector4 VectorValue;
    public Matrix4x4 MatrixValue;
    public int TextureId;
}

public sealed class MeshPacket
{
    public int MeshId;
    public long Version;
    public string DebugName = string.Empty;
    public int VertexCount;
    public int IndexCount;
    public MeshIndexFormat IndexFormat;
    public MeshBounds Bounds;
    public VertexAttribute[] Attributes = Array.Empty<VertexAttribute>();
    public SubMesh[] SubMeshes = Array.Empty<SubMesh>();
    public byte[][] VertexStreams = Array.Empty<byte[]>();
    public byte[] IndexBytes = Array.Empty<byte>();
}

public sealed class TexturePacket
{
    public int TextureId;
    public int Generation;
    public string Name = string.Empty;
    public string RelativePath = string.Empty;
    public int Width;
    public int Height;
    public LoadedTextureFormat Format;
    public bool Linear;
    public FilterMode FilterMode;
    public TextureWrapMode WrapMode;
    public byte[] Level0Bytes = Array.Empty<byte>();
}

public sealed class MaterialPacket
{
    public int MaterialId;
    public int Version;
    public string DebugName = string.Empty;
    public string ShaderKey = string.Empty;
    public int RenderQueue;
    public string[] Keywords = Array.Empty<string>();
    public SerializedProperty[] Properties = Array.Empty<SerializedProperty>();
}

public struct DrawEntry
{
    public int MeshId;
    public int SubmeshIndex;
    public int MaterialId;
    public Matrix4x4 Matrix;
    public int RenderQueueOverride;
    public int Layer;
    public byte PassId;
    public SerializedProperty[]? Overrides;
}

public sealed class FrameSnapshotPacket
{
    public int FrameNumber;
    public CameraView View;
    public Vector3 SunDirection;
    public Vector4 BackgroundColor;
    public SerializedProperty[] GlobalProps = Array.Empty<SerializedProperty>();
    public DrawEntry[] Draws = Array.Empty<DrawEntry>();
    public RegionSource? Region; // T4 source stamp only, not actual presentation or input eligibility.
    public int DeferredDraws = -1; // -1 = no readiness metadata (legacy).
}

public static class StreamSerializer
{
    public static byte[] WriteMesh(MeshPacket p)
    {
        using var ms = new MemoryStream(4096);
        using var w = new BinaryWriter(ms);
        w.Write(p.MeshId);
        w.Write(p.Version);
        w.Write(p.DebugName ?? string.Empty);
        w.Write(p.VertexCount);
        w.Write(p.IndexCount);
        w.Write((int)p.IndexFormat);
        WriteBounds(w, p.Bounds);

        w.Write(p.Attributes.Length);
        foreach (var a in p.Attributes)
        {
            w.Write((int)a.Semantic);
            w.Write((int)a.Format);
            w.Write(a.Dimension);
            w.Write(a.Stream);
            w.Write(a.OffsetBytes);
        }

        w.Write(p.SubMeshes.Length);
        foreach (var sm in p.SubMeshes)
        {
            w.Write(sm.IndexStart);
            w.Write(sm.IndexCount);
            w.Write(sm.BaseVertex);
            w.Write((int)sm.Topology);
            WriteBounds(w, sm.Bounds);
        }

        w.Write(p.VertexStreams.Length);
        foreach (var vs in p.VertexStreams)
        {
            w.Write(vs.Length);
            w.Write(vs);
        }

        w.Write(p.IndexBytes.Length);
        w.Write(p.IndexBytes);
        return ms.ToArray();
    }

    public static MeshPacket ReadMesh(byte[] data)
    {
        using var ms = new MemoryStream(data, writable: false);
        using var r = new BinaryReader(ms);
        var p = new MeshPacket
        {
            MeshId = r.ReadInt32(),
            Version = r.ReadInt64(),
            DebugName = r.ReadString(),
            VertexCount = r.ReadInt32(),
            IndexCount = r.ReadInt32(),
            IndexFormat = (MeshIndexFormat)r.ReadInt32(),
            Bounds = ReadBounds(r)
        };

        int attrCount = r.ReadInt32();
        p.Attributes = new VertexAttribute[attrCount];
        for (int i = 0; i < attrCount; i++)
        {
            p.Attributes[i] = new VertexAttribute(
                (VertexAttributeSemantic)r.ReadInt32(),
                (VertexAttributeFormat)r.ReadInt32(),
                r.ReadInt32(),
                r.ReadInt32(),
                r.ReadInt32());
        }

        int smCount = r.ReadInt32();
        p.SubMeshes = new SubMesh[smCount];
        for (int i = 0; i < smCount; i++)
        {
            int idxStart = r.ReadInt32();
            int idxCount = r.ReadInt32();
            int baseVtx = r.ReadInt32();
            var topo = (MeshTopology)r.ReadInt32();
            var b = ReadBounds(r);
            p.SubMeshes[i] = new SubMesh(idxStart, idxCount, topo, baseVtx, b);
        }

        int streamCount = r.ReadInt32();
        p.VertexStreams = new byte[streamCount][];
        for (int i = 0; i < streamCount; i++)
        {
            int len = r.ReadInt32();
            p.VertexStreams[i] = r.ReadBytes(len);
        }

        int idxLen = r.ReadInt32();
        p.IndexBytes = r.ReadBytes(idxLen);
        return p;
    }

    public static byte[] WriteTexture(TexturePacket p)
    {
        using var ms = new MemoryStream(256 + p.Level0Bytes.Length);
        using var w = new BinaryWriter(ms);
        w.Write(p.TextureId);
        w.Write(p.Generation);
        w.Write(p.Name ?? string.Empty);
        w.Write(p.RelativePath ?? string.Empty);
        w.Write(p.Width);
        w.Write(p.Height);
        w.Write((int)p.Format);
        w.Write(p.Linear);
        w.Write((int)p.FilterMode);
        w.Write((int)p.WrapMode);
        w.Write(p.Level0Bytes.Length);
        if (p.Level0Bytes.Length > 0) w.Write(p.Level0Bytes);
        return ms.ToArray();
    }

    public static TexturePacket ReadTexture(byte[] data)
    {
        using var ms = new MemoryStream(data, writable: false);
        using var r = new BinaryReader(ms);
        var p = new TexturePacket
        {
            TextureId = r.ReadInt32(),
            Generation = r.ReadInt32(),
            Name = r.ReadString(),
            RelativePath = r.ReadString(),
            Width = r.ReadInt32(),
            Height = r.ReadInt32(),
            Format = (LoadedTextureFormat)r.ReadInt32(),
            Linear = r.ReadBoolean(),
            FilterMode = (FilterMode)r.ReadInt32(),
            WrapMode = (TextureWrapMode)r.ReadInt32()
        };
        int len = r.ReadInt32();
        p.Level0Bytes = len > 0 ? r.ReadBytes(len) : Array.Empty<byte>();
        return p;
    }

    public static byte[] WriteMaterial(MaterialPacket p)
    {
        using var ms = new MemoryStream(512);
        using var w = new BinaryWriter(ms);
        w.Write(p.MaterialId);
        w.Write(p.Version);
        w.Write(p.DebugName ?? string.Empty);
        w.Write(p.ShaderKey ?? string.Empty);
        w.Write(p.RenderQueue);
        w.Write(p.Keywords.Length);
        foreach (var kw in p.Keywords) w.Write(kw ?? string.Empty);
        w.Write(p.Properties.Length);
        foreach (var prop in p.Properties) WriteProperty(w, prop);
        return ms.ToArray();
    }

    public static MaterialPacket ReadMaterial(byte[] data)
    {
        using var ms = new MemoryStream(data, writable: false);
        using var r = new BinaryReader(ms);
        var p = new MaterialPacket
        {
            MaterialId = r.ReadInt32(),
            Version = r.ReadInt32(),
            DebugName = r.ReadString(),
            ShaderKey = r.ReadString(),
            RenderQueue = r.ReadInt32()
        };
        int kwCount = r.ReadInt32();
        p.Keywords = new string[kwCount];
        for (int i = 0; i < kwCount; i++) p.Keywords[i] = r.ReadString();
        int propCount = r.ReadInt32();
        p.Properties = new SerializedProperty[propCount];
        for (int i = 0; i < propCount; i++) p.Properties[i] = ReadProperty(r);
        return p;
    }

    public static byte[] WriteFrame(FrameSnapshotPacket p)
    {
        using var ms = new MemoryStream(4096 + p.Draws.Length * 96);
        using var w = new BinaryWriter(ms);
        w.Write(p.FrameNumber);
        WriteMatrix(w, p.View.View);
        WriteMatrix(w, p.View.Projection);
        WriteMatrix(w, p.View.ViewProjection);
        w.Write(p.View.CullingMask);
        WriteVector3(w, p.SunDirection);
        WriteVector4(w, p.BackgroundColor);

        int gpCount = p.GlobalProps?.Length ?? 0;
        w.Write(gpCount);
        for (int i = 0; i < gpCount; i++)
        {
            WriteProperty(w, p.GlobalProps![i]);
        }

        w.Write(p.Draws.Length);
        for (int i = 0; i < p.Draws.Length; i++)
        {
            ref readonly var d = ref p.Draws[i];
            w.Write(d.MeshId);
            w.Write(d.SubmeshIndex);
            w.Write(d.MaterialId);
            WriteMatrix(w, d.Matrix);
            w.Write(d.RenderQueueOverride);
            w.Write(d.Layer);
            w.Write(d.PassId);
            int ovCount = d.Overrides?.Length ?? 0;
            w.Write(ovCount);
            for (int j = 0; j < ovCount; j++)
            {
                WriteProperty(w, d.Overrides![j]);
            }
        }
        if (p.DeferredDraws < -1) throw new InvalidDataException("Invalid deferred draw count.");
        if (p.DeferredDraws >= 0 || p.Region.HasValue)
        {
            int bytes=(p.DeferredDraws>=0 ? 7 : 0)+(p.Region.HasValue ? 3+RegionSource.Length : 0);
            w.Write(0x31585352u); w.Write((byte)1); w.Write((ushort)bytes);
            if(p.DeferredDraws>=0){w.Write((byte)1); w.Write((ushort)4); w.Write(p.DeferredDraws);}
            if(p.Region is RegionSource region)
            {
                if(region.Kind==RegionContentKind.Unavailable && p.Draws.Length!=0)
                    throw new InvalidDataException("Unavailable region cannot contain draws.");
                w.Write(RegionSource.Tag);w.Write(RegionSource.Length);region.Write(w);
            }
        }
        return ms.ToArray();
    }

    public static FrameSnapshotPacket ReadFrame(byte[] data)
    {
        using var ms = new MemoryStream(data, writable: false);
        using var r = new BinaryReader(ms);
        int frameNumber = r.ReadInt32();
        var view = ReadMatrix(r);
        var proj = ReadMatrix(r);
        var vp = ReadMatrix(r);
        int mask = r.ReadInt32();
        var sun = ReadVector3(r);
        var bg = ReadVector4(r);

        int gpCount = r.ReadInt32();
        var globalProps = gpCount > 0 ? new SerializedProperty[gpCount] : Array.Empty<SerializedProperty>();
        for (int i = 0; i < gpCount; i++)
        {
            globalProps[i] = ReadProperty(r);
        }

        int count = r.ReadInt32();
        var draws = new DrawEntry[count];
        for (int i = 0; i < count; i++)
        {
            var d = new DrawEntry
            {
                MeshId = r.ReadInt32(),
                SubmeshIndex = r.ReadInt32(),
                MaterialId = r.ReadInt32(),
                Matrix = ReadMatrix(r),
                RenderQueueOverride = r.ReadInt32(),
                Layer = r.ReadInt32(),
                PassId = r.ReadByte()
            };
            int ovCount = r.ReadInt32();
            if (ovCount > 0)
            {
                d.Overrides = new SerializedProperty[ovCount];
                for (int j = 0; j < ovCount; j++)
                {
                    d.Overrides[j] = ReadProperty(r);
                }
            }
            draws[i] = d;
        }

        int deferred=ReadFrameReadiness(r,ms,out var region);
        if(region is {Kind:RegionContentKind.Unavailable} && draws.Length!=0)
            throw new InvalidDataException("Unavailable region cannot contain draws.");
        return new FrameSnapshotPacket
        {
            FrameNumber = frameNumber,
            View = new CameraView(view, proj, vp, mask),
            SunDirection = sun,
            BackgroundColor = bg,
            GlobalProps = globalProps,
            Region = region,
            DeferredDraws = deferred,
            Draws = draws
        };
    }

    // Optional trailer at the end of the *fully consumed* legacy frame body.
    // RSX1, envelope v1, body byte length, repeated (byte tag, ushort length, bytes).
    // Tag 1 = number of deferred draw candidates; leave other tags to coordinated owners.
    private static int ReadFrameReadiness(BinaryReader r, MemoryStream ms, out RegionSource? region)
    {
        region=null;
        if (ms.Position == ms.Length) return -1;
        if (ms.Length - ms.Position < 7 || r.ReadUInt32() != 0x31585352u || r.ReadByte() != 1)
            throw new InvalidDataException("Unknown/short frame extension header.");
        int bytes = r.ReadUInt16();
        if (bytes > 512 || ms.Length - ms.Position != bytes)
            throw new InvalidDataException("Invalid frame extension length.");
        int deferred = -1;
        while (ms.Position != ms.Length)
        {
            if (ms.Length - ms.Position < 3) throw new InvalidDataException("Short frame tag.");
            int tag = r.ReadByte(), len = r.ReadUInt16();
            if (len > ms.Length - ms.Position) throw new InvalidDataException("Short frame tag value.");
            if (tag == 1)
            {
                if (len != 4 || deferred >= 0) throw new InvalidDataException("Invalid/duplicate draw readiness.");
                deferred = r.ReadInt32();
                if (deferred < 0) throw new InvalidDataException("Negative deferred draws.");
            }
            else if(tag==RegionSource.Tag)
            {
                if(region.HasValue || len!=RegionSource.Length)throw new InvalidDataException("Invalid/duplicate region source.");
                region=RegionSource.Read(r);
            }
            else ms.Position += len;
        }
        return deferred;
    }


    private static void WriteProperty(BinaryWriter w, SerializedProperty prop)
    {
        w.Write(prop.Name ?? string.Empty);
        w.Write((byte)prop.Kind);
        switch (prop.Kind)
        {
            case PropValueKind.Float:
                w.Write(prop.FloatValue);
                break;
            case PropValueKind.Int:
                w.Write(prop.IntValue);
                break;
            case PropValueKind.Vector:
            case PropValueKind.Color:
                WriteVector4(w, prop.VectorValue);
                break;
            case PropValueKind.Matrix:
                WriteMatrix(w, prop.MatrixValue);
                break;
            case PropValueKind.Texture:
                w.Write(prop.TextureId);
                break;
        }
    }

    private static SerializedProperty ReadProperty(BinaryReader r)
    {
        var prop = new SerializedProperty
        {
            Name = r.ReadString(),
            Kind = (PropValueKind)r.ReadByte()
        };
        switch (prop.Kind)
        {
            case PropValueKind.Float:
                prop.FloatValue = r.ReadSingle();
                break;
            case PropValueKind.Int:
                prop.IntValue = r.ReadInt32();
                break;
            case PropValueKind.Vector:
            case PropValueKind.Color:
                prop.VectorValue = ReadVector4(r);
                break;
            case PropValueKind.Matrix:
                prop.MatrixValue = ReadMatrix(r);
                break;
            case PropValueKind.Texture:
                prop.TextureId = r.ReadInt32();
                break;
        }
        return prop;
    }

    private static void WriteBounds(BinaryWriter w, MeshBounds b)
    {
        w.Write(b.MinX);
        w.Write(b.MinY);
        w.Write(b.MinZ);
        w.Write(b.MaxX);
        w.Write(b.MaxY);
        w.Write(b.MaxZ);
    }

    private static MeshBounds ReadBounds(BinaryReader r) =>
        new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

    private static void WriteVector3(BinaryWriter w, Vector3 v)
    {
        w.Write(v.X); w.Write(v.Y); w.Write(v.Z);
    }

    private static Vector3 ReadVector3(BinaryReader r) =>
        new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

    private static void WriteVector4(BinaryWriter w, Vector4 v)
    {
        w.Write(v.X); w.Write(v.Y); w.Write(v.Z); w.Write(v.W);
    }

    private static Vector4 ReadVector4(BinaryReader r) =>
        new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

    private static void WriteMatrix(BinaryWriter w, Matrix4x4 m)
    {
        w.Write(m.M11); w.Write(m.M12); w.Write(m.M13); w.Write(m.M14);
        w.Write(m.M21); w.Write(m.M22); w.Write(m.M23); w.Write(m.M24);
        w.Write(m.M31); w.Write(m.M32); w.Write(m.M33); w.Write(m.M34);
        w.Write(m.M41); w.Write(m.M42); w.Write(m.M43); w.Write(m.M44);
    }

    private static Matrix4x4 ReadMatrix(BinaryReader r) => new(
        r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(),
        r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(),
        r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(),
        r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

    public static unsafe byte[] CopyNativeBuffer(NativeByteBuffer buf)
    {
        int len = buf.LengthBytes;
        if (len <= 0 || !buf.IsCreated) return Array.Empty<byte>();
        byte[] result = new byte[len];
        Marshal.Copy(buf.Pointer, result, 0, len);
        return result;
    }

    public static unsafe void WriteNativeBuffer(NativeByteBuffer buf, byte[] data)
    {
        buf.Resize(data.Length);
        if (data.Length > 0 && buf.IsCreated)
        {
            Marshal.Copy(data, 0, buf.Pointer, data.Length);
        }
    }
}


public enum RegionContentKind : byte { PartialTerrain=1, Unavailable=2 }
public readonly record struct RegionSource(long Epoch,int MapId,long ViewRevision,long ContentFrame,
    RegionContentKind Kind,ushort Considered,ushort Hidden,ushort Pending,ushort Unsupported)
{
    public const byte Tag=2;
    public const ushort Length=37;
    public bool Interactive=>false;
    public bool Valid=>Epoch>0&&MapId>=0&&ViewRevision>0&&ContentFrame>0&&
      Kind is RegionContentKind.PartialTerrain or RegionContentKind.Unavailable &&
      (long)Hidden+Pending+Unsupported<=Considered;
    internal void Write(BinaryWriter w)
    {
        if(!Valid)throw new InvalidDataException("Invalid region source.");
        w.Write(Epoch);w.Write(MapId);w.Write(ViewRevision);w.Write(ContentFrame);w.Write((byte)Kind);
        w.Write(Considered);w.Write(Hidden);w.Write(Pending);w.Write(Unsupported);
    }
    internal static RegionSource Read(BinaryReader r)
    {
        var s=new RegionSource(r.ReadInt64(),r.ReadInt32(),r.ReadInt64(),r.ReadInt64(),(RegionContentKind)r.ReadByte(),
            r.ReadUInt16(),r.ReadUInt16(),r.ReadUInt16(),r.ReadUInt16());
        if(!s.Valid)throw new InvalidDataException("Invalid region source.");
        return s;
    }
}
