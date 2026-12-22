using UnityEngine;

namespace RimCoop.Sync;

// Only affine transforms and locally identifiable resources cross the wire.
// Keep the original basis vectors (including flips), never reconstruct yaw.
internal readonly record struct MapDraw(ulong Owner, ulong Texture, byte Mesh, byte Shader,
    int Queue, Matrix4x4 Transform, Color Tint, Vector4 UV)
{
    internal const int Floats = 20;
    internal float Value(int i) => i switch
    {
        < 12 => Transform[i],
        12 => Tint.r, 13 => Tint.g, 14 => Tint.b, 15 => Tint.a,
        16 => UV.x, 17 => UV.y, 18 => UV.z, _ => UV.w
    };

    internal bool Valid()
    {
        if (Owner == 0 || Texture == 0 || Mesh is < 1 or > 4 || Shader is < 1 or > 5 ||
            Queue is < 0 or > 5000 || Transform.m30 != 0 || Transform.m31 != 0 ||
            Transform.m32 != 0 || Transform.m33 != 1) return false;
        for (int i = 0; i < Floats; i++)
        {
            float value = Value(i);
            float limit = i is >= 12 and < 16 ? 64f : i < 12 && i % 4 == 3 ? 100000f : 4096f;
            if (!float.IsFinite(value) || MathF.Abs(value) > limit) return false;
        }
        return true;
    }

    internal bool SameResource(in MapDraw other) => Owner == other.Owner && Texture == other.Texture &&
        Mesh == other.Mesh && Shader == other.Shader && Queue == other.Queue;

    internal bool MatchesLocal(in MapDraw local) => SameResource(local) &&
        MathF.Abs(Transform.m03 - local.Transform.m03) <= 0.25f &&
        MathF.Abs(Transform.m23 - local.Transform.m23) <= 0.25f &&
        MathF.Abs(Transform.m13 - local.Transform.m13) <= 0.05f;
}

// Deltas always refer to a full keyframe, never to another droppable delta.
internal static class MapDrawFrame
{
    internal const ushort Update = 4, Draw = 5, GameUpdate = 6;
    internal const byte Version = 1;
    internal const int Limit = 48;
    private const uint Resource = 1u << MapDraw.Floats;
    private const uint All = Resource * 2 - 1;

    internal static byte[] Encode(ReadOnlySpan<MapDraw> draws, long key, ReadOnlySpan<MapDraw> baseline)
    {
        if (draws.Length > Limit || key < 0 || (key != 0 && draws.Length != baseline.Length))
            throw new InvalidDataException();
        if (draws.IsEmpty) return MapVisualAdapter.Empty;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)draws.Length);
        writer.Write(key);
        for (int i = 0; i < draws.Length; i++)
        {
            ref readonly var draw = ref draws[i];
            if (!draw.Valid()) throw new InvalidDataException();
            uint mask = All;
            if (key != 0)
            {
                ref readonly var previous = ref baseline[i];
                mask = draw.SameResource(previous) ? 0u : Resource;
                for (int j = 0; j < MapDraw.Floats; j++)
                    if (draw.Value(j) != previous.Value(j)) mask |= 1u << j;
                writer.Write(mask);
            }
            if ((mask & Resource) != 0)
            {
                writer.Write(draw.Owner);
                writer.Write(draw.Texture);
                writer.Write(draw.Mesh);
                writer.Write(draw.Shader);
                writer.Write((ushort)draw.Queue);
            }
            for (int j = 0; j < MapDraw.Floats; j++)
                if ((mask & (1u << j)) != 0) writer.Write(draw.Value(j));
        }
        return stream.ToArray();
    }

    internal static bool Decode(byte[] body, long key, MapDraw[] baseline, out MapDraw[] result, out bool full)
    {
        result = [];
        full = true;
        try
        {
            using var stream = new MemoryStream(body, false);
            using var reader = new BinaryReader(stream);
            int count = reader.ReadUInt16();
            if (count == 0) return body.Length == 2;
            if (count > Limit) return false;
            long reference = reader.ReadInt64();
            full = reference == 0;
            if (!full && (reference <= 0 || reference != key || baseline.Length != count)) return false;
            var draws = new MapDraw[count];
            Span<float> values = stackalloc float[MapDraw.Floats];
            for (int i = 0; i < count; i++)
            {
                var previous = full ? default : baseline[i];
                uint mask = full ? All : reader.ReadUInt32();
                if (mask > All) return false;
                var draw = (mask & Resource) == 0 ? previous :
                    new MapDraw(reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadByte(),
                        reader.ReadByte(), reader.ReadUInt16(), default, default, default);
                for (int j = 0; j < values.Length; j++)
                    values[j] = (mask & (1u << j)) != 0 ? reader.ReadSingle() : previous.Value(j);
                var matrix = Matrix4x4.identity;
                for (int j = 0; j < 12; j++) matrix[j] = values[j];
                draws[i] = draw with
                {
                    Transform = matrix,
                    Tint = new(values[12], values[13], values[14], values[15]),
                    UV = new(values[16], values[17], values[18], values[19])
                };
                if (!draws[i].Valid()) return false;
            }
            if (stream.Position != stream.Length) return false;
            result = draws;
            return true;
        }
        catch (EndOfStreamException) { return false; }
    }
}
