using System.Buffers.Binary;
using System.Text;

namespace RimCoop.Commands;

public enum RemotePromptKind : byte
{
    FloatMenuOpen = 1,
    FloatMenuSelect = 2,
    SliderOpen = 3,
    SliderConfirm = 4,
    MapTargetOpen = 5,
    MapTargetConfirm = 6,
    WorldTargetOpen = 7,
    WorldTargetConfirm = 8,
    LocalGizmoReplay = 9,
    LocalFloatMenuReplay = 10,
    MessageBoxOpen = 11,
    MessageBoxResponse = 12,
    CameraJump = 13,
    MapTargetPreview = 14
}

public readonly record struct RemoteCameraJump(
    long HostEpoch,
    byte TargetKind,
    int MapId,
    int ThingId,
    int CellX,
    int CellZ,
    int WorldObjectId,
    int TileId,
    int LayerId,
    bool IsSelect,
    byte MovementMode);

public readonly record struct RemoteMenuOptionDto(
    string Label,
    bool Disabled,
    string Tooltip);

public sealed record RemoteFloatMenuOpen(
    long HostEpoch,
    long PromptSessionId,
    int MapId,
    int[] TargetThingIds,
    string Title,
    RemoteMenuOptionDto[] Options,
    bool GivesColonistOrders = false,
    bool VanishIfMouseDistant = true);

public readonly record struct RemoteFloatMenuSelect(
    long HostEpoch,
    long PromptSessionId,
    int OptionIndex);

public sealed record RemoteSliderOpen(
    long HostEpoch,
    long PromptSessionId,
    int MapId,
    int[] TargetThingIds,
    int From,
    int To,
    int StartingValue,
    float RoundTo,
    float ExtraBottomSpace,
    string FormatTemplate,
    int[] SampleValues,
    string[] SampleTexts);

public readonly record struct RemoteSliderConfirm(
    long HostEpoch,
    long PromptSessionId,
    int Value);

public sealed record RemoteTargetingParamsDto(
    ulong Flags,
    int ThingCategory,
    int MapBoundsContractedBy,
    int TargetSpecificThingId,
    int CasterPawnId,
    int[] OnlyTargetFactionIds);

public sealed record RemoteMapTargetOpen(
    long HostEpoch,
    long PromptSessionId,
    int MapId,
    int[] TargetThingIds,
    RemoteTargetingParamsDto Params,
    TargetVisualHint? Visual = null);

public sealed record TargetVisualHint(ushort Channel, string Definition, int StartX = -1, int StartZ = -1);

public readonly record struct RemoteMapTargetConfirm(
    long HostEpoch,
    long PromptSessionId,
    int CellX,
    int CellZ,
    int TargetThingId);

public sealed record RemoteWorldTargetOpen(
    long HostEpoch,
    long PromptSessionId,
    int MapId,
    int[] TargetThingIds,
    bool CanTargetTiles,
    bool CloseWorldTabWhenFinished,
    int OriginTileId,
    int OriginLayerId,
    bool ShowCancelButton);

public readonly record struct RemoteWorldTargetConfirm(
    long HostEpoch,
    long PromptSessionId,
    int TileId,
    int LayerId,
    int WorldObjectId);

public sealed record RemoteLocalGizmoReplay(
    long HostEpoch,
    int MapId,
    int[] SelectedThingIds,
    string GizmoTypeName,
    string GizmoLabel,
    float GizmoOrder,
    bool IsRightClick,
    int RightClickOptionIndex,
    string RightClickOptionLabel,
    long CommandKey = 0,
    long OptionKey = 0,
    long LanguageKey = 0);

public sealed record RemoteLocalFloatMenuReplay(
    long HostEpoch,
    int MapId,
    int ClickCellX,
    int ClickCellZ,
    int[] SelectedPawnIds,
    string OptionLabel,
    int OptionIndex,
    long OptionKey = 0,
    long LanguageKey = 0,
    int TargetThingId = -1,
    float ClickX = float.NaN,
    float ClickZ = float.NaN,
    int ChainedOptionIndex = -1,
    string ChainedOptionLabel = "",
    long ChainedOptionKey = 0,
    long ChainedLanguageKey = 0);

public sealed record RemoteMessageBoxOpen(
    long HostEpoch,
    long PromptSessionId,
    int MapId,
    int[] TargetThingIds,
    string Text,
    string Title,
    string ButtonAText,
    string ButtonBText,
    bool ButtonADestructive,
    bool HasButtonB,
    bool HasCancelAction);

public readonly record struct RemoteMessageBoxResponse(
    long HostEpoch,
    long PromptSessionId,
    byte Choice);

/// <summary>
/// Bounded binary wire codec for G2 remote prompt bridging (RemotePromptSync = 43):
/// Host-captured FloatMenu / Dialog_Slider open requests and Client option/value replies.
/// Pure C# (no Unity runtime dependency) for offline verification.
/// </summary>
public static class RemotePromptProtocol
{
    public const byte WireVersion = 1;
    public const int MaxTargetIds = 64;
    public const int MaxOptions = 512;
    public const int MaxTitleBytes = 512;
    public const int MaxLabelBytes = 512;
    public const int MaxTooltipBytes = 2048;
    public const int MaxMessageTextBytes = 4096;
    public const int MaxTemplateBytes = 512;
    public const int MaxSliderSamples = 257;
    public const int MaxTargetFactions = 16;

    public static bool TryPeekKind(ReadOnlySpan<byte> data, out RemotePromptKind kind)
    {
        kind = default;
        if (data.Length < 2 || data[0] != WireVersion) return false;
        byte k = data[1];
        if (!Enum.IsDefined(typeof(RemotePromptKind), k)) return false;
        kind = (RemotePromptKind)k;
        return true;
    }

    public static byte[] EncodeFloatMenuOpen(RemoteFloatMenuOpen msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        if (msg.HostEpoch <= 0 || msg.PromptSessionId <= 0 || msg.MapId < -1)
            throw new ArgumentOutOfRangeException(nameof(msg));
        var targetIds = msg.TargetThingIds ?? Array.Empty<int>();
        var options = msg.Options ?? Array.Empty<RemoteMenuOptionDto>();
        if (targetIds.Length > MaxTargetIds || options.Length == 0 || options.Length > MaxOptions)
            throw new ArgumentOutOfRangeException(nameof(msg));

        using var ms = new MemoryStream(256);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(WireVersion);
        w.Write((byte)RemotePromptKind.FloatMenuOpen);
        w.Write(msg.HostEpoch);
        w.Write(msg.PromptSessionId);
        w.Write(msg.MapId);
        w.Write((ushort)targetIds.Length);
        for (int i = 0; i < targetIds.Length; i++)
            w.Write(targetIds[i]);
        WriteBoundedUtf8(w, msg.Title, MaxTitleBytes);
        w.Write((ushort)options.Length);
        for (int i = 0; i < options.Length; i++)
        {
            WriteBoundedUtf8(w, options[i].Label, MaxLabelBytes);
            w.Write(options[i].Disabled ? (byte)1 : (byte)0);
            WriteBoundedUtf8(w, options[i].Tooltip, MaxTooltipBytes);
        }
        byte menuFlags = (byte)((msg.GivesColonistOrders ? 1 : 0) | (msg.VanishIfMouseDistant ? 2 : 0));
        w.Write(menuFlags);
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeFloatMenuOpen(ReadOnlySpan<byte> data, out RemoteFloatMenuOpen? msg)
    {
        msg = null;
        if (!TryPeekKind(data, out var kind) || kind != RemotePromptKind.FloatMenuOpen) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            r.ReadByte();
            r.ReadByte();

            long epoch = r.ReadInt64();
            long sessionId = r.ReadInt64();
            int mapId = r.ReadInt32();
            if (epoch <= 0 || sessionId <= 0 || mapId < -1) return false;

            ushort targetCount = r.ReadUInt16();
            if (targetCount > MaxTargetIds) return false;
            var targetIds = targetCount == 0 ? Array.Empty<int>() : new int[targetCount];
            for (int i = 0; i < targetCount; i++)
            {
                targetIds[i] = r.ReadInt32();
                if (targetIds[i] < 0) return false;
            }

            if (!TryReadBoundedUtf8(r, MaxTitleBytes, out string title)) return false;
            ushort optCount = r.ReadUInt16();
            if (optCount == 0 || optCount > MaxOptions) return false;
            var options = new RemoteMenuOptionDto[optCount];
            for (int i = 0; i < optCount; i++)
            {
                if (!TryReadBoundedUtf8(r, MaxLabelBytes, out string label)) return false;
                byte disabledByte = r.ReadByte();
                if (disabledByte > 1) return false;
                if (!TryReadBoundedUtf8(r, MaxTooltipBytes, out string tooltip)) return false;
                options[i] = new RemoteMenuOptionDto(label, disabledByte == 1, tooltip);
            }

            bool givesColonistOrders = false;
            bool vanishIfMouseDistant = true;
            if (ms.Position < ms.Length)
            {
                byte menuFlags = r.ReadByte();
                if ((menuFlags & ~0x03) != 0) return false;
                givesColonistOrders = (menuFlags & 0x01) != 0;
                vanishIfMouseDistant = (menuFlags & 0x02) != 0;
            }
            if (ms.Position != ms.Length) return false;
            msg = new RemoteFloatMenuOpen(epoch, sessionId, mapId, targetIds, title, options, givesColonistOrders, vanishIfMouseDistant);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeFloatMenuSelect(in RemoteFloatMenuSelect reply)
    {
        if (reply.HostEpoch <= 0 || reply.PromptSessionId <= 0 || reply.OptionIndex < 0 || reply.OptionIndex >= MaxOptions)
            throw new ArgumentOutOfRangeException(nameof(reply));

        byte[] buf = new byte[2 + 8 + 8 + 4];
        buf[0] = WireVersion;
        buf[1] = (byte)RemotePromptKind.FloatMenuSelect;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(2, 8), reply.HostEpoch);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(10, 8), reply.PromptSessionId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(18, 4), reply.OptionIndex);
        return buf;
    }

    public static bool TryDecodeFloatMenuSelect(ReadOnlySpan<byte> data, out RemoteFloatMenuSelect reply)
    {
        reply = default;
        if (data.Length != 22 || !TryPeekKind(data, out var kind) || kind != RemotePromptKind.FloatMenuSelect)
            return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(2, 8));
        long sessionId = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(10, 8));
        int idx = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
        if (epoch <= 0 || sessionId <= 0 || idx < 0 || idx >= MaxOptions) return false;
        reply = new RemoteFloatMenuSelect(epoch, sessionId, idx);
        return true;
    }

    public static byte[] EncodeSliderOpen(RemoteSliderOpen msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        if (msg.HostEpoch <= 0 || msg.PromptSessionId <= 0 || msg.MapId < -1)
            throw new ArgumentOutOfRangeException(nameof(msg));
        var targetIds = msg.TargetThingIds ?? Array.Empty<int>();
        var sampleVals = msg.SampleValues ?? Array.Empty<int>();
        var sampleTexts = msg.SampleTexts ?? Array.Empty<string>();
        if (targetIds.Length > MaxTargetIds || sampleVals.Length > MaxSliderSamples || sampleVals.Length != sampleTexts.Length)
            throw new ArgumentOutOfRangeException(nameof(msg));

        using var ms = new MemoryStream(256);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(WireVersion);
        w.Write((byte)RemotePromptKind.SliderOpen);
        w.Write(msg.HostEpoch);
        w.Write(msg.PromptSessionId);
        w.Write(msg.MapId);
        w.Write((ushort)targetIds.Length);
        for (int i = 0; i < targetIds.Length; i++)
            w.Write(targetIds[i]);
        w.Write(msg.From);
        w.Write(msg.To);
        w.Write(msg.StartingValue);
        w.Write(msg.RoundTo);
        w.Write(msg.ExtraBottomSpace);
        WriteBoundedUtf8(w, msg.FormatTemplate, MaxTemplateBytes);
        w.Write((ushort)sampleVals.Length);
        for (int i = 0; i < sampleVals.Length; i++)
        {
            w.Write(sampleVals[i]);
            WriteBoundedUtf8(w, sampleTexts[i], MaxLabelBytes);
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeSliderOpen(ReadOnlySpan<byte> data, out RemoteSliderOpen? msg)
    {
        msg = null;
        if (!TryPeekKind(data, out var kind) || kind != RemotePromptKind.SliderOpen) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            r.ReadByte();
            r.ReadByte();

            long epoch = r.ReadInt64();
            long sessionId = r.ReadInt64();
            int mapId = r.ReadInt32();
            if (epoch <= 0 || sessionId <= 0 || mapId < -1) return false;

            ushort targetCount = r.ReadUInt16();
            if (targetCount > MaxTargetIds) return false;
            var targetIds = targetCount == 0 ? Array.Empty<int>() : new int[targetCount];
            for (int i = 0; i < targetCount; i++)
            {
                targetIds[i] = r.ReadInt32();
                if (targetIds[i] < 0) return false;
            }

            int from = r.ReadInt32();
            int to = r.ReadInt32();
            int startingValue = r.ReadInt32();
            float roundTo = r.ReadSingle();
            float extraBottomSpace = r.ReadSingle();
            if (float.IsNaN(roundTo) || float.IsInfinity(roundTo) ||
                float.IsNaN(extraBottomSpace) || float.IsInfinity(extraBottomSpace))
                return false;

            if (!TryReadBoundedUtf8(r, MaxTemplateBytes, out string template)) return false;
            ushort sampleCount = r.ReadUInt16();
            if (sampleCount > MaxSliderSamples) return false;
            var sampleVals = sampleCount == 0 ? Array.Empty<int>() : new int[sampleCount];
            var sampleTexts = sampleCount == 0 ? Array.Empty<string>() : new string[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                sampleVals[i] = r.ReadInt32();
                if (!TryReadBoundedUtf8(r, MaxLabelBytes, out sampleTexts[i])) return false;
            }

            if (ms.Position != ms.Length) return false;
            msg = new RemoteSliderOpen(epoch, sessionId, mapId, targetIds, from, to, startingValue, roundTo,
                extraBottomSpace, template, sampleVals, sampleTexts);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeSliderConfirm(in RemoteSliderConfirm reply)
    {
        if (reply.HostEpoch <= 0 || reply.PromptSessionId <= 0)
            throw new ArgumentOutOfRangeException(nameof(reply));

        byte[] buf = new byte[2 + 8 + 8 + 4];
        buf[0] = WireVersion;
        buf[1] = (byte)RemotePromptKind.SliderConfirm;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(2, 8), reply.HostEpoch);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(10, 8), reply.PromptSessionId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(18, 4), reply.Value);
        return buf;
    }

    public static bool TryDecodeSliderConfirm(ReadOnlySpan<byte> data, out RemoteSliderConfirm reply)
    {
        reply = default;
        if (data.Length != 22 || !TryPeekKind(data, out var kind) || kind != RemotePromptKind.SliderConfirm)
            return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(2, 8));
        long sessionId = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(10, 8));
        int val = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
        if (epoch <= 0 || sessionId <= 0) return false;
        reply = new RemoteSliderConfirm(epoch, sessionId, val);
        return true;
    }

    public static byte[] EncodeMapTargetOpen(RemoteMapTargetOpen msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        ArgumentNullException.ThrowIfNull(msg.Params);
        if (msg.HostEpoch <= 0 || msg.PromptSessionId <= 0 || msg.MapId < 0)
            throw new ArgumentOutOfRangeException(nameof(msg));
        var targetIds = msg.TargetThingIds ?? Array.Empty<int>();
        var factionIds = msg.Params.OnlyTargetFactionIds ?? Array.Empty<int>();
        if (targetIds.Length > MaxTargetIds || factionIds.Length > MaxTargetFactions)
            throw new ArgumentOutOfRangeException(nameof(msg));

        using var ms = new MemoryStream(128);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(WireVersion);
        w.Write((byte)RemotePromptKind.MapTargetOpen);
        w.Write(msg.HostEpoch);
        w.Write(msg.PromptSessionId);
        w.Write(msg.MapId);
        w.Write((ushort)targetIds.Length);
        for (int i = 0; i < targetIds.Length; i++)
            w.Write(targetIds[i]);
        w.Write(msg.Params.Flags);
        w.Write(msg.Params.ThingCategory);
        w.Write(msg.Params.MapBoundsContractedBy);
        w.Write(msg.Params.TargetSpecificThingId);
        w.Write(msg.Params.CasterPawnId);
        w.Write((ushort)factionIds.Length);
        for (int i = 0; i < factionIds.Length; i++)
            w.Write(factionIds[i]);
        if (msg.Visual is { } hint)
        {
            if (hint.Channel == 0 || string.IsNullOrEmpty(hint.Definition) || Encoding.UTF8.GetByteCount(hint.Definition) > 128)
                throw new ArgumentException("Invalid target preview");
            w.Write(hint.Channel);
            WriteBoundedUtf8(w, hint.Definition, 128);
            w.Write(hint.StartX);
            w.Write(hint.StartZ);
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeMapTargetOpen(ReadOnlySpan<byte> data, out RemoteMapTargetOpen? msg)
    {
        msg = null;
        if (!TryPeekKind(data, out var kind) || kind != RemotePromptKind.MapTargetOpen) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            r.ReadByte();
            r.ReadByte();

            long epoch = r.ReadInt64();
            long sessionId = r.ReadInt64();
            int mapId = r.ReadInt32();
            if (epoch <= 0 || sessionId <= 0 || mapId < 0) return false;

            ushort targetCount = r.ReadUInt16();
            if (targetCount > MaxTargetIds) return false;
            var targetIds = targetCount == 0 ? Array.Empty<int>() : new int[targetCount];
            for (int i = 0; i < targetCount; i++)
            {
                targetIds[i] = r.ReadInt32();
                if (targetIds[i] < 0) return false;
            }

            ulong flags = r.ReadUInt64();
            int thingCategory = r.ReadInt32();
            int mapBoundsContractedBy = r.ReadInt32();
            int specificThingId = r.ReadInt32();
            int casterPawnId = r.ReadInt32();
            if (mapBoundsContractedBy < 0 || mapBoundsContractedBy > 256) return false;

            ushort factionCount = r.ReadUInt16();
            if (factionCount > MaxTargetFactions) return false;
            var factionIds = factionCount == 0 ? Array.Empty<int>() : new int[factionCount];
            for (int i = 0; i < factionCount; i++)
                factionIds[i] = r.ReadInt32();

            TargetVisualHint? hint = null;
            if (ms.Position < ms.Length)
            {
                ushort channel = r.ReadUInt16();
                if (channel == 0 || !TryReadBoundedUtf8(r, 128, out var name) || name.Length == 0) return false;
                int x = r.ReadInt32(), z = r.ReadInt32();
                if (x < -1 || z < -1 || (x == -1) != (z == -1)) return false;
                hint = new(channel, name, x, z);
            }
            if (ms.Position != ms.Length) return false;
            var dto = new RemoteTargetingParamsDto(flags, thingCategory, mapBoundsContractedBy, specificThingId, casterPawnId, factionIds);
            msg = new RemoteMapTargetOpen(epoch, sessionId, mapId, targetIds, dto, hint);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeMapTargetConfirm(in RemoteMapTargetConfirm reply) =>
        EncodeMapPoint(reply, RemotePromptKind.MapTargetConfirm);

    internal static byte[] EncodeMapTargetPreview(in RemoteMapTargetConfirm point) =>
        EncodeMapPoint(point, RemotePromptKind.MapTargetPreview);

    private static byte[] EncodeMapPoint(in RemoteMapTargetConfirm reply, RemotePromptKind kind)
    {
        if (reply.HostEpoch <= 0 || reply.PromptSessionId <= 0)
            throw new ArgumentOutOfRangeException(nameof(reply));

        byte[] buf = new byte[30];
        buf[0] = WireVersion;
        buf[1] = (byte)kind;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(2, 8), reply.HostEpoch);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(10, 8), reply.PromptSessionId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(18, 4), reply.CellX);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(22, 4), reply.CellZ);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(26, 4), reply.TargetThingId);
        return buf;
    }

    public static bool TryDecodeMapTargetConfirm(ReadOnlySpan<byte> data, out RemoteMapTargetConfirm reply) =>
        TryDecodeMapPoint(data, RemotePromptKind.MapTargetConfirm, out reply);

    internal static bool TryDecodeMapTargetPreview(ReadOnlySpan<byte> data, out RemoteMapTargetConfirm point) =>
        TryDecodeMapPoint(data, RemotePromptKind.MapTargetPreview, out point) && point.TargetThingId >= -1;

    private static bool TryDecodeMapPoint(ReadOnlySpan<byte> data, RemotePromptKind expected, out RemoteMapTargetConfirm reply)
    {
        reply = default;
        if (data.Length != 30 || !TryPeekKind(data, out var kind) || kind != expected)
            return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(2, 8));
        long sessionId = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(10, 8));
        int cx = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
        int cz = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4));
        int tid = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(26, 4));
        if (epoch <= 0 || sessionId <= 0) return false;
        reply = new RemoteMapTargetConfirm(epoch, sessionId, cx, cz, tid);
        return true;
    }

    public static byte[] EncodeWorldTargetOpen(RemoteWorldTargetOpen msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        if (msg.HostEpoch <= 0 || msg.PromptSessionId <= 0)
            throw new ArgumentOutOfRangeException(nameof(msg));
        var targetIds = msg.TargetThingIds ?? Array.Empty<int>();
        if (targetIds.Length > MaxTargetIds)
            throw new ArgumentOutOfRangeException(nameof(msg));

        using var ms = new MemoryStream(96);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(WireVersion);
        w.Write((byte)RemotePromptKind.WorldTargetOpen);
        w.Write(msg.HostEpoch);
        w.Write(msg.PromptSessionId);
        w.Write(msg.MapId);
        w.Write((ushort)targetIds.Length);
        for (int i = 0; i < targetIds.Length; i++)
            w.Write(targetIds[i]);
        w.Write(msg.CanTargetTiles ? (byte)1 : (byte)0);
        w.Write(msg.CloseWorldTabWhenFinished ? (byte)1 : (byte)0);
        w.Write(msg.OriginTileId);
        w.Write(msg.OriginLayerId);
        w.Write(msg.ShowCancelButton ? (byte)1 : (byte)0);
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeWorldTargetOpen(ReadOnlySpan<byte> data, out RemoteWorldTargetOpen? msg)
    {
        msg = null;
        if (!TryPeekKind(data, out var kind) || kind != RemotePromptKind.WorldTargetOpen) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            r.ReadByte();
            r.ReadByte();

            long epoch = r.ReadInt64();
            long sessionId = r.ReadInt64();
            int mapId = r.ReadInt32();
            if (epoch <= 0 || sessionId <= 0) return false;

            ushort targetCount = r.ReadUInt16();
            if (targetCount > MaxTargetIds) return false;
            var targetIds = targetCount == 0 ? Array.Empty<int>() : new int[targetCount];
            for (int i = 0; i < targetCount; i++)
            {
                targetIds[i] = r.ReadInt32();
                if (targetIds[i] < 0) return false;
            }

            byte canTiles = r.ReadByte();
            byte closeTab = r.ReadByte();
            int originTile = r.ReadInt32();
            int originLayer = r.ReadInt32();
            byte showCancel = r.ReadByte();
            if (canTiles > 1 || closeTab > 1 || showCancel > 1) return false;

            if (ms.Position != ms.Length) return false;
            msg = new RemoteWorldTargetOpen(
                epoch, sessionId, mapId, targetIds,
                canTiles == 1, closeTab == 1, originTile, originLayer, showCancel == 1);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeWorldTargetConfirm(in RemoteWorldTargetConfirm reply)
    {
        if (reply.HostEpoch <= 0 || reply.PromptSessionId <= 0)
            throw new ArgumentOutOfRangeException(nameof(reply));

        byte[] buf = new byte[30];
        buf[0] = WireVersion;
        buf[1] = (byte)RemotePromptKind.WorldTargetConfirm;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(2, 8), reply.HostEpoch);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(10, 8), reply.PromptSessionId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(18, 4), reply.TileId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(22, 4), reply.LayerId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(26, 4), reply.WorldObjectId);
        return buf;
    }

    public static bool TryDecodeWorldTargetConfirm(ReadOnlySpan<byte> data, out RemoteWorldTargetConfirm reply)
    {
        reply = default;
        if (data.Length != 30 || !TryPeekKind(data, out var kind) || kind != RemotePromptKind.WorldTargetConfirm)
            return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(2, 8));
        long sessionId = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(10, 8));
        int tileId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
        int layerId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4));
        int woId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(26, 4));
        if (epoch <= 0 || sessionId <= 0) return false;
        reply = new RemoteWorldTargetConfirm(epoch, sessionId, tileId, layerId, woId);
        return true;
    }

    /// <summary>
    /// Samples slider labels on the Host: exact per-integer mapping when range &lt;= 257,
    /// numeric template extraction when detectable, or uniform anchor samples otherwise.
    /// </summary>
    public static void BuildSliderTextModel(
        int from,
        int to,
        Func<int, string>? textGetter,
        out string formatTemplate,
        out int[] sampleValues,
        out string[] sampleTexts)
    {
        formatTemplate = string.Empty;
        sampleValues = Array.Empty<int>();
        sampleTexts = Array.Empty<string>();
        if (textGetter == null) return;

        int min = Math.Min(from, to);
        int max = Math.Max(from, to);
        long span = (long)max - min + 1L;
        if (span <= MaxSliderSamples)
        {
            int count = (int)span;
            sampleValues = new int[count];
            sampleTexts = new string[count];
            for (int i = 0; i < count; i++)
            {
                int v = min + i;
                sampleValues[i] = v;
                sampleTexts[i] = TruncateUtf8(SafeGetText(textGetter, v), MaxLabelBytes);
            }
            return;
        }

        string sMin = SafeGetText(textGetter, min);
        string sMax = SafeGetText(textGetter, max);
        int mid = min + (int)((span - 1) / 2);
        string sMid = SafeGetText(textGetter, mid);
        if (TryExtractNumericTemplate(min, sMin, mid, sMid, max, sMax, out string template))
        {
            formatTemplate = TruncateUtf8(template, MaxTemplateBytes);
            return;
        }

        const int anchorCount = MaxSliderSamples;
        sampleValues = new int[anchorCount];
        sampleTexts = new string[anchorCount];
        for (int i = 0; i < anchorCount; i++)
        {
            int v = i == anchorCount - 1 ? max : min + (int)(((span - 1) * i) / (anchorCount - 1));
            sampleValues[i] = v;
            sampleTexts[i] = TruncateUtf8(SafeGetText(textGetter, v), MaxLabelBytes);
        }
    }

    public static string ResolveSliderText(RemoteSliderOpen msg, int value)
    {
        if (!string.IsNullOrEmpty(msg.FormatTemplate))
        {
            try
            {
                return string.Format(msg.FormatTemplate, value);
            }
            catch
            {
                return value.ToString();
            }
        }

        var vals = msg.SampleValues;
        var texts = msg.SampleTexts;
        if (vals.Length == 0 || texts.Length != vals.Length)
            return value.ToString();

        int idx = Array.BinarySearch(vals, value);
        if (idx >= 0) return texts[idx];

        int insert = ~idx;
        if (insert <= 0) return texts[0];
        if (insert >= vals.Length) return texts[^1];

        long dLeft = Math.Abs((long)value - vals[insert - 1]);
        long dRight = Math.Abs((long)vals[insert] - value);
        return dLeft <= dRight ? texts[insert - 1] : texts[insert];
    }

    private static string SafeGetText(Func<int, string> textGetter, int val)
    {
        try
        {
            return textGetter(val) ?? val.ToString();
        }
        catch
        {
            return val.ToString();
        }
    }

    private static bool TryExtractNumericTemplate(
        int min, string sMin,
        int mid, string sMid,
        int max, string sMax,
        out string template)
    {
        template = string.Empty;
        string minStr = min.ToString();
        string midStr = mid.ToString();
        string maxStr = max.ToString();
        if (minStr == midStr || minStr == maxStr || midStr == maxStr) return false;

        int searchFrom = 0;
        while (true)
        {
            int idx = sMin.IndexOf(minStr, searchFrom, StringComparison.Ordinal);
            if (idx < 0) return false;

            string prefix = sMin[..idx];
            string suffix = sMin[(idx + minStr.Length)..];
            string candidate = prefix.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal)
                             + "{0}"
                             + suffix.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);

            if (string.Equals(prefix + midStr + suffix, sMid, StringComparison.Ordinal) &&
                string.Equals(prefix + maxStr + suffix, sMax, StringComparison.Ordinal))
            {
                template = candidate;
                return true;
            }
            searchFrom = idx + 1;
        }
    }

    public static byte[] EncodeLocalGizmoReplay(RemoteLocalGizmoReplay msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        if (msg.HostEpoch <= 0 || msg.MapId < -1)
            throw new ArgumentOutOfRangeException(nameof(msg));
        var selectedIds = msg.SelectedThingIds ?? Array.Empty<int>();
        if (selectedIds.Length == 0 || selectedIds.Length > MaxTargetIds)
            throw new ArgumentOutOfRangeException(nameof(msg));

        using var ms = new MemoryStream(128);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(WireVersion);
        w.Write((byte)RemotePromptKind.LocalGizmoReplay);
        w.Write(msg.HostEpoch);
        w.Write(msg.MapId);
        w.Write((ushort)selectedIds.Length);
        for (int i = 0; i < selectedIds.Length; i++) w.Write(selectedIds[i]);
        WriteBoundedUtf8(w, msg.GizmoTypeName, MaxLabelBytes);
        WriteBoundedUtf8(w, msg.GizmoLabel, MaxLabelBytes);
        w.Write(msg.GizmoOrder);
        w.Write(msg.IsRightClick);
        w.Write(msg.RightClickOptionIndex);
        WriteBoundedUtf8(w, msg.RightClickOptionLabel, MaxLabelBytes);
        if (msg.CommandKey != 0 || msg.OptionKey != 0 || msg.LanguageKey != 0)
        {
            w.Write(msg.CommandKey);
            w.Write(msg.OptionKey);
            w.Write(msg.LanguageKey);
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeLocalGizmoReplay(ReadOnlySpan<byte> data, out RemoteLocalGizmoReplay? msg)
    {
        msg = null;
        if (!TryPeekKind(data, out var kind) || kind != RemotePromptKind.LocalGizmoReplay)
            return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);
            r.ReadByte();
            r.ReadByte();
            long epoch = r.ReadInt64();
            int mapId = r.ReadInt32();
            ushort idCount = r.ReadUInt16();
            if (epoch <= 0 || mapId < -1 || idCount == 0 || idCount > MaxTargetIds)
                return false;
            var ids = new int[idCount];
            for (int i = 0; i < idCount; i++) ids[i] = r.ReadInt32();
            if (!TryReadBoundedUtf8(r, MaxLabelBytes, out string typeName)) return false;
            if (!TryReadBoundedUtf8(r, MaxLabelBytes, out string label)) return false;
            float order = r.ReadSingle();
            bool isRightClick = r.ReadBoolean();
            int rcIdx = r.ReadInt32();
            if (!TryReadBoundedUtf8(r, MaxLabelBytes, out string rcLabel)) return false;
            long commandKey = 0, optionKey = 0, languageKey = 0;
            if (ms.Position < ms.Length)
            {
                commandKey = r.ReadInt64();
                optionKey = r.ReadInt64();
                languageKey = r.ReadInt64();
            }
            if (ms.Position != ms.Length) return false;
            msg = new RemoteLocalGizmoReplay(epoch, mapId, ids, typeName, label, order, isRightClick, rcIdx, rcLabel, commandKey, optionKey, languageKey);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeLocalFloatMenuReplay(RemoteLocalFloatMenuReplay msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        if (msg.HostEpoch <= 0 || msg.MapId < 0 || msg.OptionIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(msg));
        var pawnIds = msg.SelectedPawnIds ?? Array.Empty<int>();
        if (pawnIds.Length == 0 || pawnIds.Length > MaxTargetIds)
            throw new ArgumentOutOfRangeException(nameof(msg));

        using var ms = new MemoryStream(128);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(WireVersion);
        w.Write((byte)RemotePromptKind.LocalFloatMenuReplay);
        w.Write(msg.HostEpoch);
        w.Write(msg.MapId);
        w.Write(msg.ClickCellX);
        w.Write(msg.ClickCellZ);
        w.Write((ushort)pawnIds.Length);
        for (int i = 0; i < pawnIds.Length; i++) w.Write(pawnIds[i]);
        WriteBoundedUtf8(w, msg.OptionLabel, MaxLabelBytes);
        w.Write(msg.OptionIndex);
        bool hasExtended = msg.TargetThingId >= 0 ||
            (float.IsFinite(msg.ClickX) && float.IsFinite(msg.ClickZ)) ||
            msg.ChainedOptionIndex >= 0 ||
            !string.IsNullOrEmpty(msg.ChainedOptionLabel) ||
            msg.ChainedOptionKey != 0 ||
            msg.ChainedLanguageKey != 0;
        if (hasExtended || msg.OptionKey != 0 || msg.LanguageKey != 0)
        {
            w.Write(msg.OptionKey);
            w.Write(msg.LanguageKey);
        }
        if (hasExtended)
        {
            w.Write(msg.TargetThingId);
            w.Write(float.IsFinite(msg.ClickX) ? msg.ClickX : float.NaN);
            w.Write(float.IsFinite(msg.ClickZ) ? msg.ClickZ : float.NaN);
            w.Write(msg.ChainedOptionIndex);
            WriteBoundedUtf8(w, msg.ChainedOptionLabel, MaxLabelBytes);
            w.Write(msg.ChainedOptionKey);
            w.Write(msg.ChainedLanguageKey);
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeLocalFloatMenuReplay(ReadOnlySpan<byte> data, out RemoteLocalFloatMenuReplay? msg)
    {
        msg = null;
        if (!TryPeekKind(data, out var kind) || kind != RemotePromptKind.LocalFloatMenuReplay)
            return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);
            r.ReadByte();
            r.ReadByte();
            long epoch = r.ReadInt64();
            int mapId = r.ReadInt32();
            int cx = r.ReadInt32();
            int cz = r.ReadInt32();
            ushort count = r.ReadUInt16();
            if (epoch <= 0 || mapId < 0 || count == 0 || count > MaxTargetIds)
                return false;
            var pawnIds = new int[count];
            for (int i = 0; i < count; i++)
            {
                pawnIds[i] = r.ReadInt32();
                if (pawnIds[i] < 0) return false;
            }
            if (!TryReadBoundedUtf8(r, MaxLabelBytes, out string label)) return false;
            int optIdx = r.ReadInt32();
            long optionKey = 0, languageKey = 0;
            if (ms.Position < ms.Length)
            {
                optionKey = r.ReadInt64();
                languageKey = r.ReadInt64();
            }
            int targetThingId = -1;
            float clickX = float.NaN, clickZ = float.NaN;
            int chainedOptIdx = -1;
            string chainedOptLabel = string.Empty;
            long chainedOptKey = 0, chainedLangKey = 0;
            if (ms.Position < ms.Length)
            {
                targetThingId = r.ReadInt32();
                if (targetThingId < -1) return false;
                clickX = r.ReadSingle();
                clickZ = r.ReadSingle();
                chainedOptIdx = r.ReadInt32();
                if (chainedOptIdx < -1) return false;
                if (!TryReadBoundedUtf8(r, MaxLabelBytes, out chainedOptLabel)) return false;
                chainedOptKey = r.ReadInt64();
                chainedLangKey = r.ReadInt64();
            }
            if (optIdx < 0 || ms.Position != ms.Length) return false;
            msg = new RemoteLocalFloatMenuReplay(
                epoch, mapId, cx, cz, pawnIds, label, optIdx, optionKey, languageKey,
                targetThingId, clickX, clickZ, chainedOptIdx, chainedOptLabel, chainedOptKey, chainedLangKey);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeMessageBoxOpen(RemoteMessageBoxOpen msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        if (msg.HostEpoch <= 0 || msg.PromptSessionId <= 0 || msg.MapId < -1)
            throw new ArgumentOutOfRangeException(nameof(msg));
        var targetIds = msg.TargetThingIds ?? Array.Empty<int>();
        if (targetIds.Length > MaxTargetIds)
            throw new ArgumentOutOfRangeException(nameof(msg));

        using var ms = new MemoryStream(256);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(WireVersion);
        w.Write((byte)RemotePromptKind.MessageBoxOpen);
        w.Write(msg.HostEpoch);
        w.Write(msg.PromptSessionId);
        w.Write(msg.MapId);
        w.Write((ushort)targetIds.Length);
        for (int i = 0; i < targetIds.Length; i++) w.Write(targetIds[i]);
        WriteBoundedUtf8(w, msg.Text, MaxMessageTextBytes);
        WriteBoundedUtf8(w, msg.Title, MaxTitleBytes);
        WriteBoundedUtf8(w, msg.ButtonAText, MaxLabelBytes);
        WriteBoundedUtf8(w, msg.ButtonBText, MaxLabelBytes);
        w.Write(msg.ButtonADestructive);
        w.Write(msg.HasButtonB);
        w.Write(msg.HasCancelAction);
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeMessageBoxOpen(ReadOnlySpan<byte> data, out RemoteMessageBoxOpen? msg)
    {
        msg = null;
        if (!TryPeekKind(data, out var kind) || kind != RemotePromptKind.MessageBoxOpen)
            return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);
            r.ReadByte();
            r.ReadByte();
            long epoch = r.ReadInt64();
            long sessionId = r.ReadInt64();
            int mapId = r.ReadInt32();
            ushort idCount = r.ReadUInt16();
            if (epoch <= 0 || sessionId <= 0 || mapId < -1 || idCount > MaxTargetIds)
                return false;
            var ids = new int[idCount];
            for (int i = 0; i < idCount; i++) ids[i] = r.ReadInt32();
            if (!TryReadBoundedUtf8(r, MaxMessageTextBytes, out string text)) return false;
            if (!TryReadBoundedUtf8(r, MaxTitleBytes, out string title)) return false;
            if (!TryReadBoundedUtf8(r, MaxLabelBytes, out string btnAText)) return false;
            if (!TryReadBoundedUtf8(r, MaxLabelBytes, out string btnBText)) return false;
            bool destructive = r.ReadBoolean();
            bool hasBtnB = r.ReadBoolean();
            bool hasCancel = r.ReadBoolean();
            if (ms.Position != ms.Length) return false;
            msg = new RemoteMessageBoxOpen(epoch, sessionId, mapId, ids, text, title, btnAText, btnBText, destructive, hasBtnB, hasCancel);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeMessageBoxResponse(in RemoteMessageBoxResponse msg)
    {
        if (msg.HostEpoch <= 0 || msg.PromptSessionId <= 0 || msg.Choice > 2)
            throw new ArgumentOutOfRangeException(nameof(msg));
        byte[] buf = new byte[1 + 1 + 8 + 8 + 1];
        buf[0] = WireVersion;
        buf[1] = (byte)RemotePromptKind.MessageBoxResponse;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(2, 8), msg.HostEpoch);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(10, 8), msg.PromptSessionId);
        buf[18] = msg.Choice;
        return buf;
    }

    public static bool TryDecodeMessageBoxResponse(ReadOnlySpan<byte> data, out RemoteMessageBoxResponse msg)
    {
        msg = default;
        if (data.Length != 19 || !TryPeekKind(data, out var kind) || kind != RemotePromptKind.MessageBoxResponse)
            return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(2, 8));
        long sessionId = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(10, 8));
        byte choice = data[18];
        if (epoch <= 0 || sessionId <= 0 || choice > 2)
            return false;
        msg = new RemoteMessageBoxResponse(epoch, sessionId, choice);
        return true;
    }

    public static byte[] EncodeCameraJump(in RemoteCameraJump msg)
    {
        if (msg.HostEpoch <= 0 || msg.TargetKind > 3 || msg.MovementMode > 1)
            throw new ArgumentOutOfRangeException(nameof(msg));
        byte[] buf = new byte[41];
        buf[0] = WireVersion;
        buf[1] = (byte)RemotePromptKind.CameraJump;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(2, 8), msg.HostEpoch);
        buf[10] = msg.TargetKind;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(11, 4), msg.MapId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(15, 4), msg.ThingId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(19, 4), msg.CellX);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(23, 4), msg.CellZ);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(27, 4), msg.WorldObjectId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(31, 4), msg.TileId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(35, 4), msg.LayerId);
        buf[39] = msg.IsSelect ? (byte)1 : (byte)0;
        buf[40] = msg.MovementMode;
        return buf;
    }

    public static bool TryDecodeCameraJump(ReadOnlySpan<byte> data, out RemoteCameraJump msg)
    {
        msg = default;
        if (data.Length != 41 || !TryPeekKind(data, out var kind) || kind != RemotePromptKind.CameraJump)
            return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(2, 8));
        byte targetKind = data[10];
        int mapId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(11, 4));
        int thingId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(15, 4));
        int cellX = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(19, 4));
        int cellZ = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(23, 4));
        int worldObjectId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(27, 4));
        int tileId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(31, 4));
        int layerId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(35, 4));
        byte isSelectByte = data[39];
        byte moveMode = data[40];
        if (epoch <= 0 || targetKind > 3 || isSelectByte > 1 || moveMode > 1)
            return false;
        msg = new RemoteCameraJump(epoch, targetKind, mapId, thingId, cellX, cellZ, worldObjectId, tileId, layerId, isSelectByte == 1, moveMode);
        return true;
    }

    private static void WriteBoundedUtf8(BinaryWriter w, string? value, int maxBytes)
    {
        string truncated = TruncateUtf8(value ?? string.Empty, maxBytes);
        byte[] bytes = truncated.Length == 0 ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(truncated);
        w.Write((ushort)bytes.Length);
        if (bytes.Length > 0) w.Write(bytes);
    }

    private static bool TryReadBoundedUtf8(BinaryReader r, int maxBytes, out string value)
    {
        value = string.Empty;
        ushort len = r.ReadUInt16();
        if (len > maxBytes) return false;
        if (len == 0) return true;
        byte[] bytes = r.ReadBytes(len);
        if (bytes.Length != len) return false;
        value = Encoding.UTF8.GetString(bytes);
        return true;
    }

    private static string TruncateUtf8(string value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        if (utf8.Length <= maxBytes) return value;
        int len = maxBytes;
        while (len > 0 && (utf8[len - 1] & 0xC0) == 0x80) len--;
        if (len > 0 && (utf8[len - 1] & 0x80) != 0) len--;
        return Encoding.UTF8.GetString(utf8, 0, len);
    }
}
