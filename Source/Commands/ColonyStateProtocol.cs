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

/// <summary>
/// T6-08a classification of restricted config/state edit categories for the 12 *Scribe actions.
/// </summary>
public enum ConfigEditCategory : byte
{
    PureConfig = 0,
    SpecializedConfig = 1,
    DynamicEntityState = 2,
    NonConfigSideEffect = 3
}

public enum ConfigEditMergeMode : byte
{
    Full = 0,
    Diff = 1,
    FullOrDiff = 2
}

public enum ConfigEditConflictPolicy : byte
{
    RevisionAndFieldMerge = 0,
    RejectOnInvisibleLoss = 1,
    HostAuthoritativeOverwrite = 2,
    HostAuthoritativeExecute = 3
}

/// <summary>
/// Explicit scope split for <see cref="ColonyStateActionKind.ModGlobalComponentScribe"/> (60).
/// Scopes 6..8 are non-config side effects and must not be treated as config edits.
/// </summary>
public enum ModGlobalComponentScope : int
{
    GameComponent = 0,
    WorldComponent = 1,
    MapComponent = 2,
    WorldObject = 3,
    PlaySettingsUseWorkPriorities = 4,
    FactionMeta = 5,
    WindowIncident = 6,
    WindowDropPodOrSpawn = 7,
    WindowLaunchThingsOfType = 8
}

public readonly record struct RestrictedConfigDescriptor(
    ColonyStateActionKind Kind,
    ConfigEditCategory Category,
    string TargetIdentity,
    string EditableFields,
    string Preconditions,
    ConfigEditMergeMode MergeMode,
    ConfigEditConflictPolicy ConflictPolicy,
    string SideEffects,
    bool MigratedToSharedPipeline,
    string RetainedReason);

/// <summary>
/// Authoritative T6-08a/08c registry covering all 12 legacy *Scribe action kinds.
/// Preserves all legacy wire IDs and domain-specific validation rules.
/// </summary>
public static class RestrictedConfigCatalog
{
    public const int ExpectedScribeActionCount = 12;

    public static bool IsNonConfigModGlobalScope(int intParam) =>
        intParam is (int)ModGlobalComponentScope.WindowIncident
            or (int)ModGlobalComponentScope.WindowDropPodOrSpawn
            or (int)ModGlobalComponentScope.WindowLaunchThingsOfType;

    public static bool IsConfigModGlobalScope(int intParam) =>
        intParam is >= (int)ModGlobalComponentScope.GameComponent
            and <= (int)ModGlobalComponentScope.FactionMeta;

    public static readonly IReadOnlyList<RestrictedConfigDescriptor> Entries =
    [
        new(
            ColonyStateActionKind.BillStackScribe,
            ConfigEditCategory.SpecializedConfig,
            "Map(MapId).Thing(TargetId):IBillGiver.BillStack",
            "bills[] (recipe, loadID, repeatMode, repeatCount, ingredientFilter)",
            "Valid map & IBillGiver; asymmetric peer cannot lose incompatible recipes/ingredientDefs; well-formed recipes",
            ConfigEditMergeMode.Full,
            ConfigEditConflictPolicy.RejectOnInvisibleLoss,
            "ReconcileOpenBillDialogs; Host unicast correction on reject; broadcast authoritative XML",
            MigratedToSharedPipeline: false,
            RetainedReason: "Recipe/loadID/ingredientFilter validation and open Dialog_BillConfig reconciliation"),
        new(
            ColonyStateActionKind.StorageSettingsScribe,
            ConfigEditCategory.SpecializedConfig,
            "Map(MapId).(Zone|StorageGroup|ThingComp|TurretGunComp|Thing)(TargetId,IntParam,DefName)",
            "priority, filter (allowedDefs, hitPoints, quality)",
            "Valid parent by IntParam 0..4; asymmetric peer cannot lose invisible ThingDefs",
            ConfigEditMergeMode.Full,
            ConfigEditConflictPolicy.RejectOnInvisibleLoss,
            "Notify_SettingsChanged(); MapSubstateKind.Zones/StorageGroups dirty or Thing refresh",
            MigratedToSharedPipeline: false,
            RetainedReason: "Multi-parent resolution (Zone/StorageGroup/ThingComp/TurretGunComp/Thing) and substate dirty hooks"),
        new(
            ColonyStateActionKind.GuestTrackerScribe,
            ConfigEditCategory.DynamicEntityState,
            "Map(MapId).Pawn(TargetId).guest",
            "Pawn_GuestTracker exposed fields",
            "Valid pawn; Host peer entity mutation permission",
            ConfigEditMergeMode.Full,
            ConfigEditConflictPolicy.HostAuthoritativeOverwrite,
            "In-place exposable refresh",
            MigratedToSharedPipeline: false,
            RetainedReason: "Pawn tracker lifecycle with entity mutation permission"),
        new(
            ColonyStateActionKind.MechanitorTrackerScribe,
            ConfigEditCategory.DynamicEntityState,
            "Map(MapId).Pawn(TargetId).mechanitor",
            "Pawn_MechanitorTracker exposed fields (controlGroups, assignments)",
            "Valid mechanitor pawn; Host peer entity mutation permission",
            ConfigEditMergeMode.Full,
            ConfigEditConflictPolicy.HostAuthoritativeOverwrite,
            "In-place exposable refresh",
            MigratedToSharedPipeline: false,
            RetainedReason: "Control-group assignment semantics tied to ExecuteMechanitorControlGroupOnHost"),
        new(
            ColonyStateActionKind.AutoSlaughterScribe,
            ConfigEditCategory.PureConfig,
            "Map(MapId).autoSlaughterManager (TargetId=0, IntParam=0)",
            "configs[] (animal, maxTotal, maxMales, maxMalesYoung, maxFemales, maxFemalesYoung, allowSlaughterPregnant, allowSlaughterBonded)",
            "Valid MapId, TargetId=0, IntParam=0, bounded DTD-free XML, allowed top-level fields only, no invisible Def loss",
            ConfigEditMergeMode.Full,
            ConfigEditConflictPolicy.RevisionAndFieldMerge,
            "Notify_ConfigChanged(); RecordAppliedConfigHash; Host echo & confirmation once",
            MigratedToSharedPipeline: true,
            RetainedReason: string.Empty),
        new(
            ColonyStateActionKind.PolicyDatabaseScribe,
            ConfigEditCategory.PureConfig,
            "Current.Game.(outfitDatabase|foodRestrictionDatabase|drugPolicyDatabase|readingPolicyDatabase) by DefName (MapId=-1, TargetId=0, IntParam=0)",
            "policies/outfits/foodRestrictions/drugPolicies/readingPolicies & nextId",
            "DefName in {apparel,food,drug,reading}, MapId=-1, TargetId=0, IntParam=0, bounded DTD-free XML, allowed top-level fields only, no invisible Def loss",
            ConfigEditMergeMode.Full,
            ConfigEditConflictPolicy.RevisionAndFieldMerge,
            "ReconcilePawnPolicyReferences(DefName); RecordAppliedConfigHash; Host echo & confirmation once",
            MigratedToSharedPipeline: true,
            RetainedReason: string.Empty),
        new(
            ColonyStateActionKind.CompAutoCutScribe,
            ConfigEditCategory.SpecializedConfig,
            "Map(MapId).(Zone|Thing)(TargetId).CompAutoCut",
            "autoCutFilter / enabled state",
            "Valid map & auto-cut owner; domain filter validation",
            ConfigEditMergeMode.Full,
            ConfigEditConflictPolicy.RejectOnInvisibleLoss,
            "Auto-cut designation update",
            MigratedToSharedPipeline: false,
            RetainedReason: "Tied to Zone/PlantGrower auto-cut designation semantics"),
        new(
            ColonyStateActionKind.ThingCompScribe,
            ConfigEditCategory.DynamicEntityState,
            "Map(MapId).ThingWithComps(TargetId).Comp(ComponentIdentity)",
            "Non-core ThingComp top-level diff fields",
            "Unique ComponentIdentity; Host peer entity mutation & dynamic def lifecycle checks",
            ConfigEditMergeMode.FullOrDiff,
            ConfigEditConflictPolicy.RevisionAndFieldMerge,
            "ExposableDiffSession rebase; Host unicast correction on reject",
            MigratedToSharedPipeline: false,
            RetainedReason: "Dynamic ThingComp identity, ExposableDiffSession merge, and open-window rebase"),
        new(
            ColonyStateActionKind.PawnHediffScribe,
            ConfigEditCategory.DynamicEntityState,
            "Map(MapId).Pawn(TargetId).health.hediffSet.Hediff(loadID)",
            "Hediff diff/full creation payload",
            "Valid pawn; loadID merge; Host peer mutation & invisible hediff checks",
            ConfigEditMergeMode.FullOrDiff,
            ConfigEditConflictPolicy.RevisionAndFieldMerge,
            "HostSyncPublisher.PublishPawnCorrection on FULL creation; open pawn hediff baseline sync",
            MigratedToSharedPipeline: false,
            RetainedReason: "Hediff creation/merge assigns authoritative loadID and publishes PawnCorrection"),
        new(
            ColonyStateActionKind.ModGlobalComponentScribe,
            ConfigEditCategory.DynamicEntityState,
            "Scope 0..5 config/state (Game/World/MapComponent, WorldObject, PlaySettings, FactionMeta); Scope 6..8 separated as NonConfigSideEffect",
            "Scope 0..3: component diff XML; Scope 4: useWorkPriorities; Scope 5: FactionMeta; Scope 6..8: incident/spawn/launch",
            "Scope 0..5 validated via ComponentIdentity & MirrorPartialStateGuard; Scope 6..8 routed to UniversalWindowSideEffectRelay",
            ConfigEditMergeMode.FullOrDiff,
            ConfigEditConflictPolicy.RevisionAndFieldMerge,
            "Scope 0..3: TryRefreshModComponentPreservingGizmos & substate dirty; Scope 6..8: side-effect relay execution",
            MigratedToSharedPipeline: false,
            RetainedReason: "Multiplexed legacy ID: scopes 6..8 are non-config side effects separated via ModGlobalComponentScope"),
        new(
            ColonyStateActionKind.AreaManagerScribe,
            ConfigEditCategory.SpecializedConfig,
            "Map(MapId).areaManager",
            "areas[] (ID, label, color, innerGrid)",
            "Valid map & areaManager; non-empty XML",
            ConfigEditMergeMode.Full,
            ConfigEditConflictPolicy.HostAuthoritativeOverwrite,
            "Area CellBoolDrawer.SetDirty(); ReconcilePawnAreaReferences; MapSubstateKind.Areas dirty",
            MigratedToSharedPipeline: false,
            RetainedReason: "Requires CellBoolDrawer dirtying and Pawn area reference reconciliation"),
        new(
            ColonyStateActionKind.IdeoManagerScribe,
            ConfigEditCategory.SpecializedConfig,
            "Find.IdeoManager",
            "ideos, classicMode, FluidIdeo state",
            "Valid IdeoManager; non-empty XML",
            ConfigEditMergeMode.Full,
            ConfigEditConflictPolicy.HostAuthoritativeOverwrite,
            "TryRefreshIdeoManagerInPlace; MapSubstateKind.Ideos dirty; RecordAppliedConfigHash",
            MigratedToSharedPipeline: false,
            RetainedReason: "Complex ideology cross-references and MapSubstateKind.Ideos dirtying")
    ];

    public static bool TryGet(ColonyStateActionKind kind, out RestrictedConfigDescriptor descriptor)
    {
        for (int i = 0; i < Entries.Count; i++)
        {
            if (Entries[i].Kind == kind)
            {
                descriptor = Entries[i];
                return true;
            }
        }
        descriptor = default;
        return false;
    }

    public static bool IsScribeAction(ColonyStateActionKind kind) => TryGet(kind, out _);

    public static bool IsMigratedToSharedPipeline(ColonyStateActionKind kind) =>
        TryGet(kind, out var d) && d.MigratedToSharedPipeline;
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
