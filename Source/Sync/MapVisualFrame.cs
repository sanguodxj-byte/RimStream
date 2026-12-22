using System.Text;
using UnityEngine;

namespace RimCoop.Sync;

// Each frame replaces one channel on one map. No type names, delegates, or
// gameplay objects are deserialized. Empty frames retire the last effect.
internal readonly record struct MapVisualFrame(long Epoch, int MapId, int Tick, long Sequence,
    ushort Channel, byte Version, byte[] Body)
{
    internal const int MaxInstances = 256;
    internal const int MaxBody = 128 * 1024;
    private const int Header = 27;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    internal byte[] Encode()
    {
        if (Body.Length > MaxBody) throw new InvalidDataException();
        using var stream = new MemoryStream(Header + Body.Length);
        using var writer = new BinaryWriter(stream);
        writer.Write(Epoch);
        writer.Write(MapId);
        writer.Write(Tick);
        writer.Write(Sequence);
        writer.Write(Channel);
        writer.Write(Version);
        writer.Write(Body);
        return stream.ToArray();
    }

    internal static bool TryRead(byte[] data, long epoch, out MapVisualFrame frame)
    {
        frame = default;
        if (data.Length < Header + 2 || data.Length > Header + MaxBody || epoch <= 0) return false;
        using var stream = new MemoryStream(data, writable: false);
        using var reader = new BinaryReader(stream);
        if (reader.ReadInt64() != epoch) return false;
        int map = reader.ReadInt32(), tick = reader.ReadInt32();
        long seq = reader.ReadInt64();
        ushort channel = reader.ReadUInt16();
        byte version = reader.ReadByte();
        if (map < 0 || tick < 0 || seq <= 0 || channel == 0 || version == 0) return false;
        int count = reader.ReadUInt16();
        if (count > MaxInstances || (count == 0 && data.Length != Header + 2)) return false;
        frame = new(epoch, map, tick, seq, channel, version, data[Header..]);
        return true;
    }

    internal static void WriteName(BinaryWriter writer, string name)
    {
        byte[] bytes = Utf8.GetBytes(name);
        if (bytes.Length is 0 or > 128) throw new InvalidDataException("Invalid effect name");
        writer.Write((byte)bytes.Length);
        writer.Write(bytes);
    }

    internal static string ReadName(BinaryReader reader)
    {
        int length = reader.ReadByte();
        if (length is 0 or > 128 || length > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException();
        return Utf8.GetString(reader.ReadBytes(length));
    }

    internal static float Number(BinaryReader reader, float min = -1000000f, float max = 1000000f)
    {
        float value = reader.ReadSingle();
        return float.IsFinite(value) && value >= min && value <= max ? value : throw new InvalidDataException();
    }

    internal static void WriteVector(BinaryWriter w, Vector3 pos)
    {
        w.Write(pos.x); w.Write(pos.y); w.Write(pos.z);
    }

    internal static Vector3 ReadVector(BinaryReader r) => new(Number(r), Number(r), Number(r));

    internal static void WriteColor(BinaryWriter w, Color color)
    {
        w.Write(color.r); w.Write(color.g); w.Write(color.b); w.Write(color.a);
    }

    internal static Color ReadColor(BinaryReader r) =>
        new(Number(r, -64, 64), Number(r, -64, 64), Number(r, -64, 64), Number(r, -64, 64));
}
