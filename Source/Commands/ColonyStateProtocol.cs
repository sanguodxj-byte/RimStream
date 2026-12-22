using System.Buffers.Binary;
using System.Text;

namespace RimCoop.Commands;

public enum TimeControlAction : byte
{
    TogglePaused = 0,
    SetSpeed = 1
}

public readonly record struct TimeControlPayload(
    long HostEpoch,
    int Sequence,
    TimeControlAction Action,
    byte Speed);

public enum ColonyStateActionKind : byte
{
    WorkPriority = 1,
    Timetable = 2,
    ApparelPolicy = 3,
    FoodPolicy = 4,
    DrugPolicy = 5,
    ReadingPolicy = 6,
    AllowedArea = 7,
    ResearchProject = 8,
    BillStackScribe = 9,
    StorageSettingsScribe = 10,
    /// <summary>Retired: migrated to WorldEventSync.</summary>
    RemoveLetter = 11,
    /// <summary>Retired: migrated to WorldEventSync.</summary>
    AcceptQuest = 12,
    ChoiceLetterOption = 13,
    GuestTrackerScribe = 14,
    CaravanStartPath = 15,
    RemoveMap = 16,
    RoyaltyAddPermit = 17,
    MechanitorTrackerScribe = 18,
    GrowthMomentChoices = 19,
    HoldingPlatformSettings = 20,
    /// <summary>Retired: migrated to UniversalActionRelay.</summary>
    ShipCountdownStart = 21,
    /// <summary>Retired: migrated to UniversalActionRelay.</summary>
    ShipCountdownCancel = 22,
    BeginRitual = 23,
    BeginPsychicRitual = 24,
    TransporterLoad = 25,
    /// <summary>Retired: migrated to UniversalActionRelay.</summary>
    TransporterLaunch = 26,
    /// <summary>Retired: migrated to UniversalActionRelay.</summary>
    AssignBuildingOwner = 27,
    /// <summary>Retired: migrated to UniversalActionRelay.</summary>
    TrainingWanted = 28,
    GearAction = 29,
    AutoSlaughterScribe = 30,
    PolicyDatabaseScribe = 31,
    FormCaravan = 32,
    SplitCaravan = 33,
    RenameTarget = 34,
    RenamePawn = 35,
    PawnAnimalSettings = 36,
    PawnDesignationToggle = 37,
    /// <summary>Retired: migrated to UniversalActionRelay.</summary>
    AutoCutCutNow = 38,
    CompAutoCutScribe = 39,
    FishingZoneSettings = 40,
    ContainerDropThing = 41,
    EnterPortal = 42,
    MedicalDefaultsSync = 43,
    RewardPrefsSync = 44,
    GeneAssemblyStart = 45,
    MechRechargeThresholds = 46,
    BabyAutofeeder = 47,
    DryadCasteChange = 48,
    GlowerColorSync = 49,
    StylingLookChange = 50,
    UniversalMethodRelay = 51,
    UniversalFilterSync = 52,
    ThingCompScribe = 53,
    UniversalGizmoSlider = 54,
    UniversalPawnColumnCheckbox = 55,
    UniversalOrderedJob = 56,
    PawnHediffScribe = 57,
    PawnAppearanceWindowSync = 58,
    PlantDefToGrow = 59,
    ModGlobalComponentScribe = 60,
    OpenRemoteDialogTrade = 61,
    AgentModAction = 62,
    PawnMedicalCareUpdate = 63,
    AreaManagerScribe = 64,
    PlaySettingsToggleSync = 65,
    IdeoManagerScribe = 66,
    ReceiveTraderQuest = 67,
    OpenRemoteDialogStylingStation = 68
}

public enum TradeTraderKind : byte
{
    Pawn = 0,
    PassingShip = 1,
    Settlement = 2
}

public enum TradeOutcome : byte { Rejected, Completed, Unknown }
public readonly record struct TradeResultPayload(long HostEpoch, int Sequence, TradeOutcome Outcome);

public readonly record struct TradeItemDelta(
    int ThingId,
    string DefName,
    int CountToTransfer);

public sealed record TradeExecutePayload(
    long HostEpoch,
    int MapId,
    int Sequence,
    TradeTraderKind TraderKind,
    int TraderId,
    int NegotiatorPawnId,
    bool GiftMode,
    IReadOnlyList<TradeItemDelta> Items,
    int CurrencyToColony = 0,
    int TraderShortfall = 0);

public readonly record struct ColonyStateActionPayload(
    long HostEpoch,
    int MapId,
    int Sequence,
    ColonyStateActionKind Kind,
    int TargetId,
    int IntParam,
    string DefName,
    string XmlPayload);

/// <summary>
/// Bounded binary codecs for Item 7 (TimeControlRequest = 36) and Item 8 (ColonyStateAction = 37).
/// </summary>
public static class ColonyStateProtocol
{
    public const byte WireVersion = 1;
    public const int MaxDefNameBytes = 128;
    public const int MaxXmlBytes = 4 * 1024 * 1024;

    public static byte[] EncodeTimeControl(in TimeControlPayload p)
    {
        if (p.HostEpoch <= 0 || p.Sequence <= 0 || p.Speed > 4)
            throw new ArgumentOutOfRangeException(nameof(p));
        byte[] buf = new byte[15];
        buf[0] = WireVersion;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(1, 8), p.HostEpoch);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(9, 4), p.Sequence);
        buf[13] = (byte)p.Action;
        buf[14] = p.Speed;
        return buf;
    }

    public static bool TryDecodeTimeControl(ReadOnlySpan<byte> s, out TimeControlPayload payload)
    {
        payload = default;
        if (s.Length != 15 || s[0] != WireVersion) return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(s.Slice(1, 8));
        int seq = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(9, 4));
        byte act = s[13];
        byte speed = s[14];
        if (epoch <= 0 || seq <= 0 || !Enum.IsDefined(typeof(TimeControlAction), act) || speed > 4)
            return false;
        payload = new TimeControlPayload(epoch, seq, (TimeControlAction)act, speed);
        return true;
    }

    public static byte[] EncodeColonyStateAction(in ColonyStateActionPayload p)
    {
        if (p.HostEpoch <= 0 || p.Sequence < 0)
            throw new ArgumentOutOfRangeException(nameof(p));
        byte[] defBytes = Encoding.UTF8.GetBytes(p.DefName ?? string.Empty);
        byte[] xmlBytes = Encoding.UTF8.GetBytes(p.XmlPayload ?? string.Empty);
        if (defBytes.Length > MaxDefNameBytes || xmlBytes.Length > MaxXmlBytes)
            throw new ArgumentOutOfRangeException(nameof(p));

        int total = 1 + 8 + 4 + 4 + 1 + 4 + 4 + 2 + defBytes.Length + 4 + xmlBytes.Length;
        byte[] buf = new byte[total];
        int o = 0;
        buf[o++] = WireVersion;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(o, 8), p.HostEpoch); o += 8;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), p.MapId); o += 4;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), p.Sequence); o += 4;
        buf[o++] = (byte)p.Kind;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), p.TargetId); o += 4;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), p.IntParam); o += 4;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(o, 2), (ushort)defBytes.Length); o += 2;
        if (defBytes.Length > 0) { defBytes.CopyTo(buf, o); o += defBytes.Length; }
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), xmlBytes.Length); o += 4;
        if (xmlBytes.Length > 0) { xmlBytes.CopyTo(buf, o); }
        return buf;
    }

    public static bool TryDecodeColonyStateAction(ReadOnlySpan<byte> s, out ColonyStateActionPayload payload)
    {
        payload = default;
        if (s.Length < 32 || s[0] != WireVersion) return false;
        int o = 1;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(s.Slice(o, 8)); o += 8;
        int mapId = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(o, 4)); o += 4;
        int seq = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(o, 4)); o += 4;
        byte kindByte = s[o++];
        int targetId = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(o, 4)); o += 4;
        int intParam = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(o, 4)); o += 4;
        if (epoch <= 0 || seq < 0 || !Enum.IsDefined(typeof(ColonyStateActionKind), kindByte))
            return false;

        ushort defLen = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(o, 2)); o += 2;
        if (defLen > MaxDefNameBytes || o + defLen + 4 > s.Length) return false;
        string defName = defLen == 0 ? string.Empty : Encoding.UTF8.GetString(s.Slice(o, defLen));
        o += defLen;

        int xmlLen = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(o, 4)); o += 4;
        if (xmlLen < 0 || xmlLen > MaxXmlBytes || o + xmlLen != s.Length) return false;
        string xml = xmlLen == 0 ? string.Empty : Encoding.UTF8.GetString(s.Slice(o, xmlLen));

        payload = new ColonyStateActionPayload(
            epoch, mapId, seq, (ColonyStateActionKind)kindByte, targetId, intParam, defName, xml);
        return true;
    }

    public static byte[] EncodeTradeResult(TradeResultPayload result)
    {
        if (result.HostEpoch <= 0 || result.Sequence <= 0 || !Enum.IsDefined(result.Outcome))
            throw new ArgumentOutOfRangeException(nameof(result));
        var bytes = new byte[14];
        bytes[0] = WireVersion;
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1), result.HostEpoch);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(9), result.Sequence);
        bytes[13] = (byte)result.Outcome;
        return bytes;
    }

    public static bool TryDecodeTradeResult(ReadOnlySpan<byte> bytes, out TradeResultPayload result)
    {
        result = default;
        if (bytes.Length != 14 || bytes[0] != WireVersion) return false;
        result = new(BinaryPrimitives.ReadInt64LittleEndian(bytes[1..]), BinaryPrimitives.ReadInt32LittleEndian(bytes[9..]),
            (TradeOutcome)bytes[13]);
        return result.HostEpoch > 0 && result.Sequence > 0 && Enum.IsDefined(result.Outcome);
    }

    public const int MaxTradeItems = 512;

    public static byte[] EncodeTradeExecute(TradeExecutePayload p)
    {
        if (p.HostEpoch <= 0 || p.Sequence <= 0 || p.TraderShortfall < 0 || p.Items.Count is 0 or > MaxTradeItems)
            throw new ArgumentOutOfRangeException(nameof(p));
        using var ms = new MemoryStream(128 + p.Items.Count * 32);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(WireVersion);
        w.Write(p.HostEpoch);
        w.Write(p.MapId);
        w.Write(p.Sequence);
        w.Write((byte)p.TraderKind);
        w.Write(p.TraderId);
        w.Write(p.NegotiatorPawnId);
        w.Write(p.GiftMode ? (byte)1 : (byte)0);
        w.Write(p.CurrencyToColony);
        w.Write(p.TraderShortfall);
        w.Write((ushort)p.Items.Count);
        for (int i = 0; i < p.Items.Count; i++)
        {
            var item = p.Items[i];
            byte[] defBytes = Encoding.UTF8.GetBytes(item.DefName ?? string.Empty);
            if (defBytes.Length > MaxDefNameBytes)
                throw new ArgumentOutOfRangeException(nameof(p));
            w.Write(item.ThingId);
            w.Write((ushort)defBytes.Length);
            if (defBytes.Length > 0) w.Write(defBytes);
            w.Write(item.CountToTransfer);
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeTradeExecute(ReadOnlySpan<byte> s, out TradeExecutePayload? payload)
    {
        payload = null;
        if (s.Length < 37 || s[0] != WireVersion) return false;
        try
        {
            using var ms = new MemoryStream(s.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            byte ver = r.ReadByte();
            if (ver != WireVersion) return false;
            long epoch = r.ReadInt64();
            int mapId = r.ReadInt32();
            int seq = r.ReadInt32();
            byte traderKindByte = r.ReadByte();
            int traderId = r.ReadInt32();
            int negotiatorId = r.ReadInt32();
            byte giftByte = r.ReadByte();
            int currency = r.ReadInt32();
            int shortfall = r.ReadInt32();
            if (shortfall < 0) return false;
            ushort count = r.ReadUInt16();
            if (epoch <= 0 || seq <= 0 || !Enum.IsDefined(typeof(TradeTraderKind), traderKindByte) || giftByte > 1 || count is 0 or > MaxTradeItems)
                return false;
            var items = new List<TradeItemDelta>(count);
            for (int i = 0; i < count; i++)
            {
                if (ms.Length - ms.Position < 10) return false;
                int thingId = r.ReadInt32();
                ushort defLen = r.ReadUInt16();
                if (defLen > MaxDefNameBytes || ms.Length - ms.Position < defLen + 4) return false;
                string defName = defLen == 0 ? string.Empty : Encoding.UTF8.GetString(r.ReadBytes(defLen));
                int delta = r.ReadInt32();
                items.Add(new TradeItemDelta(thingId, defName, delta));
            }
            if (ms.Position != ms.Length) return false;
            payload = new TradeExecutePayload(epoch, mapId, seq, (TradeTraderKind)traderKindByte, traderId, negotiatorId, giftByte == 1, items, currency, shortfall);
            return true;
        }
        catch { return false; }
    }
}
