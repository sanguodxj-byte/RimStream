using System.Buffers.Binary;
using System.Text;

namespace RimStream.Commands;

public readonly record struct GridCell(int X, int Z);

public readonly record struct FloatMenuInvokePayload(
    long HostEpoch,
    int MapId,
    int Sequence,
    int ClickCellX,
    int ClickCellZ,
    int[] SelectedPawnIds,
    string OptionLabel,
    int OptionIndex,
    long OptionKey = 0,
    long LanguageKey = 0);

public readonly record struct GizmoInvokePayload(
    long HostEpoch,
    int MapId,
    int Sequence,
    int[] SelectedThingIds,
    string GizmoTypeName,
    string GizmoLabel,
    float GizmoOrder,
    bool HasTarget,
    int TargetCellX,
    int TargetCellZ,
    int TargetThingId,
    bool IsRightClick = false,
    int RightClickOptionIndex = -1,
    string RightClickOptionLabel = "",
    int SelectedZoneId = -1,
    long CommandKey = 0,
    long OptionKey = 0,
    long LanguageKey = 0);

public readonly record struct DesignatorInvokePayload(
    long HostEpoch,
    int MapId,
    int Sequence,
    string DesignatorTypeName,
    string BuildDefName,
    string StuffDefName,
    byte Rotation,
    int TargetThingId,
    GridCell[] Cells,
    int SelectedAreaId = -1,
    bool IsMultiCell = false,
    int SelectedZoneId = -1,
    int[]? SelectedThingIds = null);

public readonly record struct CustomModSyncPayload(
    long HostEpoch,
    int Sequence,
    string ChannelId,
    byte[] Data);

/// <summary>
/// Bounded binary wire codecs for M4 Phase-2 universal intent funnels:
/// FloatMenuInvoke (33), GizmoInvoke (34), DesignatorInvoke (35), and CustomModSync (40).
/// Zero reflection, strict length caps, HostEpoch-bound.
/// </summary>
public static class UniversalIntentProtocol
{
    public const byte WireVersion = 1;
    public const int MaxSelectedIds = 64;
    public const int MaxLabelBytes = 256;
    public const int MaxTypeNameBytes = 256;
    public const int MaxDefNameBytes = 128;
    public const int MaxChannelIdBytes = 128;
    // One native multi-cell action, including full-map drags, fits in one bounded frame.
    public const int MaxDesignatorCells = 1024 * 1024;
    public const int MaxCustomPayloadBytes = 256 * 1024;

    // ---- FloatMenuInvoke (33) ----

    public static byte[] EncodeFloatMenu(in FloatMenuInvokePayload p)
    {
        if (p.HostEpoch <= 0 || p.MapId < 0 || p.Sequence <= 0) throw new ArgumentOutOfRangeException(nameof(p));
        if (p.SelectedPawnIds == null || p.SelectedPawnIds.Length == 0 || p.SelectedPawnIds.Length > MaxSelectedIds)
            throw new ArgumentOutOfRangeException(nameof(p));
        if (p.OptionIndex < 0 || p.OptionIndex > 4095) throw new ArgumentOutOfRangeException(nameof(p));

        byte[] labelBytes = Encoding.UTF8.GetBytes(p.OptionLabel ?? string.Empty);
        if (labelBytes.Length == 0 || labelBytes.Length > MaxLabelBytes)
            throw new ArgumentOutOfRangeException(nameof(p), "OptionLabel empty or exceeds 256 UTF-8 bytes.");

        int total = 1 + 8 + 4 + 4 + 4 + 4 + 2 + (p.SelectedPawnIds.Length * 4) + 2 + labelBytes.Length + 4;
        bool identity = p.OptionKey != 0 || p.LanguageKey != 0;
        if (identity) total += 16;
        byte[] buf = new byte[total];
        int o = 0;
        buf[o++] = WireVersion;
        WriteI64(buf, ref o, p.HostEpoch);
        WriteI32(buf, ref o, p.MapId);
        WriteI32(buf, ref o, p.Sequence);
        WriteI32(buf, ref o, p.ClickCellX);
        WriteI32(buf, ref o, p.ClickCellZ);
        WriteU16(buf, ref o, (ushort)p.SelectedPawnIds.Length);
        for (int i = 0; i < p.SelectedPawnIds.Length; i++)
            WriteI32(buf, ref o, p.SelectedPawnIds[i]);
        WriteU16(buf, ref o, (ushort)labelBytes.Length);
        labelBytes.CopyTo(buf, o);
        o += labelBytes.Length;
        WriteI32(buf, ref o, p.OptionIndex);
        if (identity)
        {
            WriteI64(buf, ref o, p.OptionKey);
            WriteI64(buf, ref o, p.LanguageKey);
        }
        return buf;
    }

    public static bool TryDecodeFloatMenu(ReadOnlySpan<byte> s, out FloatMenuInvokePayload payload)
    {
        payload = default;
        int o = 0;
        if (!ReadVersion(s, ref o)) return false;
        if (!TryReadI64(s, ref o, out long epoch) || epoch <= 0) return false;
        if (!TryReadI32(s, ref o, out int mapId) || mapId < 0) return false;
        if (!TryReadI32(s, ref o, out int seq) || seq <= 0) return false;
        if (!TryReadI32(s, ref o, out int cellX)) return false;
        if (!TryReadI32(s, ref o, out int cellZ)) return false;
        if (!TryReadU16(s, ref o, out ushort pawnCount) || pawnCount == 0 || pawnCount > MaxSelectedIds) return false;

        int[] pawnIds = new int[pawnCount];
        for (int i = 0; i < pawnCount; i++)
        {
            if (!TryReadI32(s, ref o, out pawnIds[i]) || pawnIds[i] < 0) return false;
        }

        if (!TryReadString(s, ref o, MaxLabelBytes, allowEmpty: false, out string label)) return false;
        if (!TryReadI32(s, ref o, out int optIdx) || optIdx < 0 || optIdx > 4095) return false;
        long optionKey = 0, languageKey = 0;
        if (o < s.Length && (!TryReadI64(s, ref o, out optionKey) ||
            !TryReadI64(s, ref o, out languageKey))) return false;
        if (o != s.Length) return false;

        payload = new FloatMenuInvokePayload(epoch, mapId, seq, cellX, cellZ, pawnIds, label, optIdx, optionKey, languageKey);
        return true;
    }

    // ---- GizmoInvoke (34) ----

    public static byte[] EncodeGizmo(in GizmoInvokePayload p)
    {
        if (p.HostEpoch <= 0 || p.MapId < 0 || p.Sequence <= 0) throw new ArgumentOutOfRangeException(nameof(p));
        if (p.SelectedZoneId < -1) throw new ArgumentOutOfRangeException(nameof(p));
        var selectedIds = p.SelectedThingIds ?? Array.Empty<int>();
        if (selectedIds.Length > MaxSelectedIds || (selectedIds.Length == 0 && p.SelectedZoneId < 0))
            throw new ArgumentOutOfRangeException(nameof(p));

        byte[] typeBytes = Encoding.UTF8.GetBytes(p.GizmoTypeName ?? string.Empty);
        byte[] labelBytes = Encoding.UTF8.GetBytes(p.GizmoLabel ?? string.Empty);
        byte[] rcLabelBytes = Encoding.UTF8.GetBytes(p.RightClickOptionLabel ?? string.Empty);
        if (typeBytes.Length == 0 || typeBytes.Length > MaxTypeNameBytes)
            throw new ArgumentOutOfRangeException(nameof(p), "Invalid GizmoTypeName.");
        if (labelBytes.Length > MaxLabelBytes)
            throw new ArgumentOutOfRangeException(nameof(p), "GizmoLabel exceeds 256 UTF-8 bytes.");
        if (rcLabelBytes.Length > MaxLabelBytes)
            throw new ArgumentOutOfRangeException(nameof(p), "RightClickOptionLabel exceeds 256 UTF-8 bytes.");
        if (p.IsRightClick && (p.RightClickOptionIndex < 0 || rcLabelBytes.Length == 0))
            throw new ArgumentOutOfRangeException(nameof(p), "Right-click Gizmo requires option index and label.");

        int total = 1 + 8 + 4 + 4 + 2 + (selectedIds.Length * 4) +
                    2 + typeBytes.Length + 2 + labelBytes.Length + 4 + 1 + 4 + 4 + 4 +
                    1 + 4 + 2 + rcLabelBytes.Length + 4;
        bool identity = p.CommandKey != 0 || p.OptionKey != 0 || p.LanguageKey != 0;
        if (identity) total += 24;
        byte[] buf = new byte[total];
        int o = 0;
        buf[o++] = WireVersion;
        WriteI64(buf, ref o, p.HostEpoch);
        WriteI32(buf, ref o, p.MapId);
        WriteI32(buf, ref o, p.Sequence);
        WriteU16(buf, ref o, (ushort)selectedIds.Length);
        for (int i = 0; i < selectedIds.Length; i++)
            WriteI32(buf, ref o, selectedIds[i]);
        WriteBytesWithU16(buf, ref o, typeBytes);
        WriteBytesWithU16(buf, ref o, labelBytes);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(o, 4), p.GizmoOrder);
        o += 4;
        buf[o++] = p.HasTarget ? (byte)1 : (byte)0;
        WriteI32(buf, ref o, p.TargetCellX);
        WriteI32(buf, ref o, p.TargetCellZ);
        WriteI32(buf, ref o, p.TargetThingId);
        buf[o++] = p.IsRightClick ? (byte)1 : (byte)0;
        WriteI32(buf, ref o, p.RightClickOptionIndex);
        WriteBytesWithU16(buf, ref o, rcLabelBytes);
        WriteI32(buf, ref o, p.SelectedZoneId);
        if (identity)
        {
            WriteI64(buf, ref o, p.CommandKey);
            WriteI64(buf, ref o, p.OptionKey);
            WriteI64(buf, ref o, p.LanguageKey);
        }
        return buf;
    }

    public static bool TryDecodeGizmo(ReadOnlySpan<byte> s, out GizmoInvokePayload payload)
    {
        payload = default;
        int o = 0;
        if (!ReadVersion(s, ref o)) return false;
        if (!TryReadI64(s, ref o, out long epoch) || epoch <= 0) return false;
        if (!TryReadI32(s, ref o, out int mapId) || mapId < 0) return false;
        if (!TryReadI32(s, ref o, out int seq) || seq <= 0) return false;
        if (!TryReadU16(s, ref o, out ushort idCount) || idCount > MaxSelectedIds) return false;

        int[] ids = idCount == 0 ? Array.Empty<int>() : new int[idCount];
        for (int i = 0; i < idCount; i++)
        {
            if (!TryReadI32(s, ref o, out ids[i]) || ids[i] < 0) return false;
        }

        if (!TryReadString(s, ref o, MaxTypeNameBytes, allowEmpty: false, out string typeName)) return false;
        if (!TryReadString(s, ref o, MaxLabelBytes, allowEmpty: true, out string label)) return false;
        if (o + 4 + 1 + 12 > s.Length) return false;
        float order = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(o, 4));
        o += 4;
        byte hasTargetByte = s[o++];
        if (hasTargetByte > 1) return false;
        if (!TryReadI32(s, ref o, out int tx)) return false;
        if (!TryReadI32(s, ref o, out int tz)) return false;
        if (!TryReadI32(s, ref o, out int targetThingId) || targetThingId < -1) return false;
        if (o + 1 + 4 > s.Length) return false;
        byte isRightClickByte = s[o++];
        if (isRightClickByte > 1) return false;
        if (!TryReadI32(s, ref o, out int rcIndex) || rcIndex < -1) return false;
        if (!TryReadString(s, ref o, MaxLabelBytes, allowEmpty: isRightClickByte == 0, out string rcLabel)) return false;
        if (isRightClickByte == 1 && rcIndex < 0) return false;

        int selectedZoneId = -1;
        if (o < s.Length)
        {
            if (!TryReadI32(s, ref o, out selectedZoneId) || selectedZoneId < -1) return false;
        }
        long commandKey = 0, optionKey = 0, languageKey = 0;
        if (o < s.Length && (!TryReadI64(s, ref o, out commandKey) ||
            !TryReadI64(s, ref o, out optionKey) ||
            !TryReadI64(s, ref o, out languageKey))) return false;
        if (ids.Length == 0 && selectedZoneId < 0) return false;
        if (o != s.Length) return false;

        payload = new GizmoInvokePayload(
            epoch, mapId, seq, ids, typeName, label, order, hasTargetByte == 1, tx, tz, targetThingId,
            isRightClickByte == 1, rcIndex, rcLabel, selectedZoneId, commandKey, optionKey, languageKey);
        return true;
    }

    // ---- DesignatorInvoke (35) ----

    public static byte[] EncodeDesignator(in DesignatorInvokePayload p)
    {
        if (p.HostEpoch <= 0 || p.MapId < 0 || p.Sequence <= 0) throw new ArgumentOutOfRangeException(nameof(p));
        if (p.Rotation > 3) throw new ArgumentOutOfRangeException(nameof(p));
        if (p.SelectedAreaId < -1 || p.SelectedZoneId < -1) throw new ArgumentOutOfRangeException(nameof(p));
        var cells = p.Cells ?? Array.Empty<GridCell>();
        var selectedThings = p.SelectedThingIds ?? Array.Empty<int>();
        if (selectedThings.Length > MaxSelectedIds || Array.Exists(selectedThings, id => id < 0))
            throw new ArgumentOutOfRangeException(nameof(p));
        if (cells.Length > MaxDesignatorCells) throw new ArgumentOutOfRangeException(nameof(p));
        if (p.TargetThingId < -1 || (p.TargetThingId >= 0 ? cells.Length != 0 || p.IsMultiCell : cells.Length == 0))
            throw new ArgumentException("Designator requires either one target Thing or a cell operation.");

        byte[] typeBytes = Encoding.UTF8.GetBytes(p.DesignatorTypeName ?? string.Empty);
        byte[] buildBytes = Encoding.UTF8.GetBytes(p.BuildDefName ?? string.Empty);
        byte[] stuffBytes = Encoding.UTF8.GetBytes(p.StuffDefName ?? string.Empty);
        if (typeBytes.Length == 0 || typeBytes.Length > MaxTypeNameBytes) throw new ArgumentOutOfRangeException(nameof(p));
        if (buildBytes.Length > MaxDefNameBytes || stuffBytes.Length > MaxDefNameBytes) throw new ArgumentOutOfRangeException(nameof(p));

        int total = 1 + 8 + 4 + 4 +
                    2 + typeBytes.Length +
                    2 + buildBytes.Length +
                    2 + stuffBytes.Length +
                    1 + 4 + 4 + 1 + 4 + 2 + (selectedThings.Length * 4) + 4 + (cells.Length * 8);
        byte[] buf = new byte[total];
        int o = 0;
        buf[o++] = WireVersion;
        WriteI64(buf, ref o, p.HostEpoch);
        WriteI32(buf, ref o, p.MapId);
        WriteI32(buf, ref o, p.Sequence);
        WriteBytesWithU16(buf, ref o, typeBytes);
        WriteBytesWithU16(buf, ref o, buildBytes);
        WriteBytesWithU16(buf, ref o, stuffBytes);
        buf[o++] = p.Rotation;
        WriteI32(buf, ref o, p.TargetThingId);
        WriteI32(buf, ref o, p.SelectedAreaId);
        buf[o++] = p.IsMultiCell ? (byte)1 : (byte)0;
        WriteI32(buf, ref o, p.SelectedZoneId);
        WriteU16(buf, ref o, (ushort)selectedThings.Length);
        foreach (int id in selectedThings) WriteI32(buf, ref o, id);
        WriteI32(buf, ref o, cells.Length);
        for (int i = 0; i < cells.Length; i++)
        {
            WriteI32(buf, ref o, cells[i].X);
            WriteI32(buf, ref o, cells[i].Z);
        }
        return buf;
    }

    public static bool TryDecodeDesignator(ReadOnlySpan<byte> s, out DesignatorInvokePayload payload)
    {
        payload = default;
        int o = 0;
        if (!ReadVersion(s, ref o)) return false;
        if (!TryReadI64(s, ref o, out long epoch) || epoch <= 0) return false;
        if (!TryReadI32(s, ref o, out int mapId) || mapId < 0) return false;
        if (!TryReadI32(s, ref o, out int seq) || seq <= 0) return false;
        if (!TryReadString(s, ref o, MaxTypeNameBytes, allowEmpty: false, out string typeName)) return false;
        if (!TryReadString(s, ref o, MaxDefNameBytes, allowEmpty: true, out string buildDef)) return false;
        if (!TryReadString(s, ref o, MaxDefNameBytes, allowEmpty: true, out string stuffDef)) return false;
        if (o + 1 + 4 + 4 + 1 + 4 + 2 + 2 > s.Length) return false;
        byte rot = s[o++];
        if (rot > 3) return false;
        if (!TryReadI32(s, ref o, out int targetThingId) || targetThingId < -1) return false;
        if (!TryReadI32(s, ref o, out int selectedAreaId) || selectedAreaId < -1) return false;
        byte multiCell = s[o++];
        if (multiCell > 1) return false;
        if (!TryReadI32(s, ref o, out int selectedZoneId) || selectedZoneId < -1) return false;
        if (!TryReadU16(s, ref o, out ushort selectionCount) || selectionCount > MaxSelectedIds) return false;
        var selectedThings = new int[selectionCount];
        for (int i = 0; i < selectedThings.Length; i++)
        {
            if (!TryReadI32(s, ref o, out selectedThings[i]) || selectedThings[i] < 0) return false;
        }
        if (!TryReadI32(s, ref o, out int cellCount) || cellCount < 0 || cellCount > MaxDesignatorCells ||
            s.Length - o != cellCount * 8) return false;
        if (targetThingId >= 0 ? cellCount != 0 || multiCell != 0 : cellCount == 0) return false;

        var cells = new GridCell[cellCount];
        for (int i = 0; i < cellCount; i++)
        {
            if (!TryReadI32(s, ref o, out int x) || !TryReadI32(s, ref o, out int z)) return false;
            cells[i] = new GridCell(x, z);
        }
        if (o != s.Length) return false;

        payload = new DesignatorInvokePayload(epoch, mapId, seq, typeName, buildDef, stuffDef, rot, targetThingId,
            cells, selectedAreaId, multiCell != 0, selectedZoneId, selectedThings);
        return true;
    }

    // ---- CustomModSync (40) ----

    public static byte[] EncodeCustomModSync(in CustomModSyncPayload p)
    {
        if (p.HostEpoch <= 0 || p.Sequence <= 0) throw new ArgumentOutOfRangeException(nameof(p));
        byte[] channelBytes = Encoding.UTF8.GetBytes(p.ChannelId ?? string.Empty);
        if (channelBytes.Length == 0 || channelBytes.Length > MaxChannelIdBytes)
            throw new ArgumentOutOfRangeException(nameof(p), "Invalid ChannelId.");
        byte[] data = p.Data ?? Array.Empty<byte>();
        if (data.Length > MaxCustomPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(p), "CustomModSync payload exceeds 256 KiB.");

        int total = 1 + 8 + 4 + 2 + channelBytes.Length + 4 + data.Length;
        byte[] buf = new byte[total];
        int o = 0;
        buf[o++] = WireVersion;
        WriteI64(buf, ref o, p.HostEpoch);
        WriteI32(buf, ref o, p.Sequence);
        WriteBytesWithU16(buf, ref o, channelBytes);
        WriteI32(buf, ref o, data.Length);
        data.CopyTo(buf, o);
        return buf;
    }

    public static bool TryDecodeCustomModSync(ReadOnlySpan<byte> s, out CustomModSyncPayload payload)
    {
        payload = default;
        int o = 0;
        if (!ReadVersion(s, ref o)) return false;
        if (!TryReadI64(s, ref o, out long epoch) || epoch <= 0) return false;
        if (!TryReadI32(s, ref o, out int seq) || seq <= 0) return false;
        if (!TryReadString(s, ref o, MaxChannelIdBytes, allowEmpty: false, out string channelId)) return false;
        if (!TryReadI32(s, ref o, out int dataLen) || dataLen < 0 || dataLen > MaxCustomPayloadBytes) return false;
        if (o + dataLen != s.Length) return false;

        byte[] data = dataLen == 0 ? Array.Empty<byte>() : s.Slice(o, dataLen).ToArray();
        payload = new CustomModSyncPayload(epoch, seq, channelId, data);
        return true;
    }

    // ---- Low-level helpers ----

    private static void WriteI64(byte[] buf, ref int o, long v)
    {
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(o, 8), v);
        o += 8;
    }

    private static void WriteI32(byte[] buf, ref int o, int v)
    {
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), v);
        o += 4;
    }

    private static void WriteU16(byte[] buf, ref int o, ushort v)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(o, 2), v);
        o += 2;
    }

    private static void WriteBytesWithU16(byte[] buf, ref int o, byte[] bytes)
    {
        WriteU16(buf, ref o, (ushort)bytes.Length);
        bytes.CopyTo(buf, o);
        o += bytes.Length;
    }

    private static bool ReadVersion(ReadOnlySpan<byte> s, ref int o)
    {
        if (s.Length < 1 || s[0] != WireVersion) return false;
        o = 1;
        return true;
    }

    private static bool TryReadI64(ReadOnlySpan<byte> s, ref int o, out long v)
    {
        if (o + 8 > s.Length) { v = 0; return false; }
        v = BinaryPrimitives.ReadInt64LittleEndian(s.Slice(o, 8));
        o += 8;
        return true;
    }

    private static bool TryReadI32(ReadOnlySpan<byte> s, ref int o, out int v)
    {
        if (o + 4 > s.Length) { v = 0; return false; }
        v = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(o, 4));
        o += 4;
        return true;
    }

    private static bool TryReadU16(ReadOnlySpan<byte> s, ref int o, out ushort v)
    {
        if (o + 2 > s.Length) { v = 0; return false; }
        v = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(o, 2));
        o += 2;
        return true;
    }

    private static bool TryReadString(ReadOnlySpan<byte> s, ref int o, int maxBytes, bool allowEmpty, out string value)
    {
        value = string.Empty;
        if (!TryReadU16(s, ref o, out ushort len)) return false;
        if (len > maxBytes || (!allowEmpty && len == 0) || o + len > s.Length) return false;
        value = len == 0 ? string.Empty : Encoding.UTF8.GetString(s.Slice(o, len));
        o += len;
        return true;
    }
}
