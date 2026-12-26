using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimCoop.UI;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.UniversalTests;

public sealed class R634FakeSlotGroupRef : ILoadReferenceable
{
    private readonly string _id;
    public R634FakeSlotGroupRef(string id) => _id = id;
    public string GetUniqueLoadID() => _id;
}

public sealed class R634FakeColonistAction
{
    public Pawn? Pawn;
    public FloatMenuOption? Option;
}

public sealed class R634FakeMultiActionClosure
{
    public List<R634FakeColonistAction> Actions = new();
    public void InvokeAll()
    {
        for (int i = 0; i < Actions.Count; i++)
            Actions[i].Option?.action?.Invoke();
    }
}

public sealed class R634FakeUnitGroup : IExposable, ILoadReferenceable
{
    public int Id;
    public string Tag = "Default";

    public R634FakeUnitGroup() { }

    public R634FakeUnitGroup(int id, string tag)
    {
        Id = id;
        Tag = tag;
    }

    public void ExposeData()
    {
        Scribe_Values.Look(ref Id, "id", 0);
        Scribe_Values.Look(ref Tag, "tag", "Default");
    }

    public string GetUniqueLoadID() => "R634UnitGroup_" + Id;
}

public sealed class R634FakeUnitGroupGameComponent : GameComponent
{
    public List<R634FakeUnitGroup> groups = new();
    public R634FakeUnitGroup? selectedGroup;
    public HashSet<R634FakeUnitGroup> selectedGroups = new();
    public Dictionary<string, List<R634FakeUnitGroup>> groupsByTag = new();
    public readonly Dictionary<R634FakeUnitGroup, IntVec3> targetDrawPositions = new();

    public R634FakeUnitGroupGameComponent() { }
    public R634FakeUnitGroupGameComponent(Game game) { }

    public override void ExposeData()
    {
        Scribe_Collections.Look(ref groups, "groups", LookMode.Deep);
        groups ??= new List<R634FakeUnitGroup>();
        if (Scribe.mode == LoadSaveMode.PostLoadInit)
        {
            // Intentionally mirrors HiveCreatureFramework.GameComponent_UnitGroup: appends into
            // lookup dictionaries during PostLoadInit without clearing them first.
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (g == null) continue;
                if (!groupsByTag.TryGetValue(g.Tag, out var list))
                {
                    list = new List<R634FakeUnitGroup>();
                    groupsByTag[g.Tag] = list;
                }
                list.Add(g);
                targetDrawPositions[g] = new IntVec3(g.Id, 0, g.Id);
            }
        }
    }
}

public sealed class R634FakeHediffCompNodeUnit : HediffComp
{
    public List<R634FakeUnitGroup> nodeGroups = new();

    public override void CompExposeData()
    {
        Scribe_Collections.Look(ref nodeGroups, "nodeGroups", LookMode.Reference);
        nodeGroups ??= new List<R634FakeUnitGroup>();
    }
}

public sealed class R634FakeNodeRefCarrier : IExposable
{
    public List<R634FakeUnitGroup> nodeGroups = new();

    public void ExposeData()
    {
        Scribe_Collections.Look(ref nodeGroups, "nodeGroups", LookMode.Reference);
        nodeGroups ??= new List<R634FakeUnitGroup>();
    }
}

public sealed class R634FakeAdaptiveStorageBuilding : Building_Storage
{
    public bool ContentsPacked { get; set; }
    public CellRect OccupiedRect { get; set; }
    public IntVec3 BottomLeftCell { get; set; }
    public int InitializeStoredThingsCalls { get; private set; }

    public void InitializeStoredThings()
    {
        InitializeStoredThingsCalls++;
    }
}

internal static class R634PlaytestBugFixesChecks
{
    private const BindingFlags AllFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static FloatMenuOption MakeHeadlessOption(string label, Action? action = null)
    {
        var opt = Bare<FloatMenuOption>();
        typeof(FloatMenuOption).GetField("labelInt", AllFlags)!.SetValue(opt, label);
        opt.action = action;
        return opt;
    }

    private static T Bare<T>() where T : class =>
        (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"R634 check failed: {message}");
    }

    internal static void Run(Action<string, Action> run)
    {
        run("R634_BillRepeatModeAndDropdown_DetectsMutationsAndPropagatesSubmenuTarget",
            VerifyBillRepeatModeSignatureAndSubmenuPropagation);
        run("R634_WrappedMapFloatMenu_UnwrapsAchtungStyleMultiActionsAndMergesPawns",
            VerifyWrappedMapFloatMenuUnwrapping);
        run("R634_ModComponentNestedReferenceables_IndexesCrossRefsClearsDictsAndRebindsHediffComps",
            VerifyModComponentNestedReferenceablesRefreshAndRebind);
        run("R634_SpawnedCustomStorageBuilding_InPlaceRefreshReinvokesInitializeStoredThings",
            VerifySpawnedStorageBuildingInPlaceReinit);
        run("R634_MultiMapSnapshotThroughput_And_HostSyncProgressBanners",
            VerifyMultiMapSnapshotThroughputAndHostBanners);
        run("R634_WorldMapCaravanPawnReplacement_RebindsIdeoRolesAbilitiesAndFactionLeader",
            VerifyWorldMapCaravanPawnRoleAndLeaderRebind);
    }

    private static void VerifyBillRepeatModeSignatureAndSubmenuPropagation()
    {
        var stack = Bare<BillStack>();
        var bills = new List<Bill>();
        typeof(BillStack).GetField("bills", AllFlags)!.SetValue(stack, bills);

        var repeatCountDef = new BillRepeatModeDef { defName = "RepeatCount" };
        var targetCountDef = new BillRepeatModeDef { defName = "TargetCount" };
        var foreverDef = new BillRepeatModeDef { defName = "Forever" };

        var bestStockpileDef = new BillStoreModeDef { defName = "BestStockpile" };
        var specificStockpileDef = new BillStoreModeDef { defName = "SpecificStockpile" };

        var bill = Bare<Bill_Production>();
        bill.billStack = stack;
        bill.repeatMode = repeatCountDef;
        bill.repeatCount = 1;
        bill.targetCount = 10;
        bill.hpRange = FloatRange.ZeroToOne;
        bill.qualityRange = QualityRange.All;
        typeof(Bill_Production).GetField("storeMode", AllFlags)!.SetValue(bill, bestStockpileDef);
        bills.Add(bill);

        ulong sigRepeat1 = ColonyStateSync.ComputeBillStackSignature(stack);

        bill.repeatMode = targetCountDef;
        ulong sigTarget = ColonyStateSync.ComputeBillStackSignature(stack);
        Require(sigTarget != sigRepeat1, "RepeatMode RepeatCount -> TargetCount must change bill signature.");

        bill.repeatMode = foreverDef;
        ulong sigForever = ColonyStateSync.ComputeBillStackSignature(stack);
        Require(sigForever != sigTarget && sigForever != sigRepeat1, "RepeatMode -> Forever must change bill signature.");

        typeof(Bill_Production).GetField("storeMode", AllFlags)!.SetValue(bill, specificStockpileDef);
        ulong sigSpecificStore = ColonyStateSync.ComputeBillStackSignature(stack);
        Require(sigSpecificStore != sigForever, "StoreMode mutation must change bill signature.");

        var zone1 = Bare<Zone_Stockpile>();
        zone1.ID = 101;
        var slotGroup1 = Bare<SlotGroup>();
        slotGroup1.parent = zone1;
        var zone2 = Bare<Zone_Stockpile>();
        zone2.ID = 102;
        var slotGroup2 = Bare<SlotGroup>();
        slotGroup2.parent = zone2;
        typeof(Bill_Production).GetField("storeGroup", AllFlags)!.SetValue(bill, slotGroup1);
        ulong sigZone1 = ColonyStateSync.ComputeBillStackSignature(stack);
        typeof(Bill_Production).GetField("storeGroup", AllFlags)!.SetValue(bill, slotGroup2);
        ulong sigZone2 = ColonyStateSync.ComputeBillStackSignature(stack);
        Require(sigZone1 != sigSpecificStore && sigZone2 != sigZone1, "StoreGroup slot target mutation must change bill signature.");

        typeof(Bill_Production).GetField("playerCustomName", AllFlags)!.SetValue(bill, "Fine Meals Batch");
        ulong sigRenamed = ColonyStateSync.ComputeBillStackSignature(stack);
        Require(sigRenamed != sigZone2, "Custom bill label mutation must change bill signature.");

        var workerPawn = Bare<Pawn>();
        workerPawn.thingIDNumber = 515;
        typeof(Bill).GetField("pawnRestriction", AllFlags)!.SetValue(bill, workerPawn);
        ulong sigRestricted = ColonyStateSync.ComputeBillStackSignature(stack);
        Require(sigRestricted != sigRenamed, "PawnRestriction mutation must change bill signature.");

        // Verify nested FloatMenu (e.g. FloatSubMenu opened while hovering parent FloatMenu) inherits BillDropdownTarget.
        var parentMenu = Bare<FloatMenu>();
        var parentOpt = MakeHeadlessOption("Take to stockpile...", null);
        typeof(FloatMenu).GetField("options", AllFlags)!.SetValue(parentMenu, new List<FloatMenuOption> { parentOpt });
        ColonyStateSync.TagBillDropdownMenu(parentMenu, new ColonyStateSync.BillDropdownTarget(9, 4401));

        var childMenu = Bare<FloatMenu>();
        var childOpt = MakeHeadlessOption("Stockpile 2", () => { });
        typeof(FloatMenu).GetField("options", AllFlags)!.SetValue(childMenu, new List<FloatMenuOption> { childOpt });

        var scope = ColonyStateSync.BeginBillWindowGuiScope(parentMenu);
        try
        {
            ColonyStateSync.TagBillDropdownMenu(childMenu);
        }
        finally
        {
            ColonyStateSync.EndBillWindowGuiScope(scope);
        }

        var inherited = ColonyStateSync.TryGetMenuBillDropdownTarget(childMenu);
        Require(inherited != null && inherited.MapId == 9 && inherited.GiverThingId == 4401,
            "Child FloatMenu opened during parent bill FloatMenu OnGUI must inherit BillDropdownTarget.");

        // Verify DiscardDeferredRefreshAndClearSuppression clears inspect suppression so authoritative BillStack applies cleanly.
        var applier = new ClientSyncApplier();
        applier.SuppressInspectRefresh(4401, 5000);
        Require(applier.IsInspectSuppressed(4401, Environment.TickCount64), "Expected inspect suppression to be active.");
        applier.DiscardDeferredRefreshAndClearSuppression(4401);
        Require(!applier.IsInspectSuppressed(4401, Environment.TickCount64),
            "DiscardDeferredRefreshAndClearSuppression must clear inspect suppression immediately.");
    }

    private static void VerifyWrappedMapFloatMenuUnwrapping()
    {
        var innerOpt1 = MakeHeadlessOption("Pick up Simple meal x4", () => { });
        var innerOpt2 = MakeHeadlessOption("Pick up Simple meal x4", () => { });
        UniversalIntentPatches.TagMapFloatMenuOptionForTest(
            innerOpt1,
            mapId: 5,
            cellX: 22,
            cellZ: 31,
            pawnIds: new[] { 201 },
            optionIndex: 0,
            targetThingId: 8801,
            clickX: 22.5f,
            clickZ: 31.5f);
        UniversalIntentPatches.TagMapFloatMenuOptionForTest(
            innerOpt2,
            mapId: 5,
            cellX: 22,
            cellZ: 31,
            pawnIds: new[] { 202 },
            optionIndex: 0,
            targetThingId: 8801,
            clickX: 22.5f,
            clickZ: 31.5f);

        var p1 = Bare<Pawn>();
        p1.thingIDNumber = 201;
        var p2 = Bare<Pawn>();
        p2.thingIDNumber = 202;

        var closure = new R634FakeMultiActionClosure();
        closure.Actions.Add(new R634FakeColonistAction { Pawn = p1, Option = innerOpt1 });
        closure.Actions.Add(new R634FakeColonistAction { Pawn = p2, Option = innerOpt2 });

        var wrappedOpt = MakeHeadlessOption("Pick up Simple meal x4 (2x)", closure.InvokeAll);
        var menu = Bare<FloatMenu>();
        typeof(FloatMenu).GetField("options", AllFlags)!.SetValue(menu, new List<FloatMenuOption> { wrappedOpt });

        int propagated = UniversalIntentPatches.PropagateWrappedFloatMenuOrigins(menu);
        Require(propagated == 1, $"Expected 1 wrapped option propagated, got {propagated}.");

        bool resolved = UniversalIntentPatches.TryGetTaggedMapFloatMenuOriginForTest(
            wrappedOpt,
            out int mapId,
            out int[] pawnIds,
            out string canonicalLabel,
            out long optionKey);
        Require(resolved, "Wrapped map FloatMenuOption must resolve tagged origin.");
        Require(mapId == 5, $"Expected mapId=5, got {mapId}.");
        Require(canonicalLabel == "Pick up Simple meal x4",
            $"Expected canonical inner label 'Pick up Simple meal x4', got '{canonicalLabel}'.");
        Require(optionKey == IntentIdentity.OptionKey(innerOpt1),
            "Wrapped option must preserve inner OptionKey.");
        Require(pawnIds.SequenceEqual(new[] { 201, 202 }),
            $"Expected merged pawn IDs [201,202], got [{string.Join(",", pawnIds)}].");
    }

    private static void VerifyModComponentNestedReferenceablesRefreshAndRebind()
    {
        var prevGame = Current.Game;
        try
        {
            var map = CreateBareMap(11);
            var game = Bare<Game>();
            game.uniqueIDsManager = new UniqueIDsManager();
            typeof(Game).GetField("maps", AllFlags)!.SetValue(game, new List<Map> { map });
            game.currentMapIndex = 0;
            typeof(Map).GetField("mapIndexOrState", AllFlags)?.SetValue(map, (sbyte)0);

            var unitComp = new R634FakeUnitGroupGameComponent();
            var initialGroup = new R634FakeUnitGroup(1, "Assault");
            unitComp.groups.Add(initialGroup);
            unitComp.selectedGroup = initialGroup;
            unitComp.selectedGroups.Add(initialGroup);
            unitComp.groupsByTag["Assault"] = new List<R634FakeUnitGroup> { initialGroup };
            unitComp.targetDrawPositions[initialGroup] = new IntVec3(1, 0, 1);

            game.components = new List<GameComponent> { unitComp };
            Current.Game = game;

            // Attach a spawned Pawn whose HediffComp holds initialGroup via LookMode.Reference.
            var pawn = Bare<Pawn>();
            pawn.thingIDNumber = 601;
            pawn.def = new ThingDef { defName = "R634TestPawn", category = ThingCategory.Pawn };
            typeof(Thing).GetField("mapIndexOrState", AllFlags)!.SetValue(pawn, (sbyte)0);
            var health = Bare<Pawn_HealthTracker>();
            var hediffSet = Bare<HediffSet>();
            hediffSet.hediffs = new List<Hediff>();
            health.hediffSet = hediffSet;
            pawn.health = health;
            var hediff = new HediffWithComps { pawn = pawn, def = new HediffDef { defName = "R634NodeHediff" } };
            var nodeComp = new R634FakeHediffCompNodeUnit { parent = hediff };
            nodeComp.nodeGroups.Add(initialGroup);
            hediff.comps = new List<HediffComp> { nodeComp };
            pawn.health.hediffSet.hediffs.Add(hediff);
            ((List<Pawn>)typeof(MapPawns).GetField("pawnsSpawned", AllFlags)!.GetValue(map.mapPawns)!).Add(pawn);

            ThingScribeSerializer.InvalidateLiveCrossReferenceCache();

            // Simulate negative cache poisoning when a Pawn packet mentioning R634UnitGroup_2 arrived before ModComponents.
            var preMissingCarrier = new R634FakeNodeRefCarrier();
            preMissingCarrier.nodeGroups.Add(new R634FakeUnitGroup(2, "Recon"));
            Require(ThingScribeSerializer.TrySerializeExposable(preMissingCarrier, out string preMissingXml),
                "Failed to serialize preMissingCarrier.");
            var unresolvedLoad = new R634FakeNodeRefCarrier();
            ThingScribeSerializer.TryRefreshExposableInPlace(unresolvedLoad, preMissingXml, map);
            Require(unresolvedLoad.nodeGroups.All(static g => g == null),
                "Before component owns group 2, reference should be unresolved.");

            // Now add group 2 on Host component and serialize authoritative component snapshot.
            unitComp.groups.Add(new R634FakeUnitGroup(2, "Recon"));
            Require(ThingScribeSerializer.TrySerializeExposable(unitComp, out string compXml),
                "Failed to serialize R634FakeUnitGroupGameComponent.");

            // Refresh component twice to prove lookup dicts do not accumulate duplicates and references rebind cleanly.
            Require(ClientSyncApplier.TryRefreshModComponentPreservingGizmos(unitComp, compXml, map),
                "First TryRefreshModComponentPreservingGizmos failed.");
            Require(ClientSyncApplier.TryRefreshModComponentPreservingGizmos(unitComp, compXml, map),
                "Second TryRefreshModComponentPreservingGizmos failed.");

            Require(unitComp.groups.Count == 2, $"Expected 2 groups, got {unitComp.groups.Count}.");
            var latestGroup = unitComp.groups[0];
            var latestGroup2 = unitComp.groups[1];
            Require(!ReferenceEquals(latestGroup, initialGroup), "Deep refresh should have instantiated a fresh group object.");
            Require(unitComp.groupsByTag.TryGetValue("Assault", out var tagged) && tagged.Count == 1 && ReferenceEquals(tagged[0], latestGroup),
                $"Derived groupsByTag dictionary must not accumulate duplicates across refreshes (count={unitComp.groupsByTag["Assault"].Count}).");
            Require(unitComp.targetDrawPositions.Count == 2 && unitComp.targetDrawPositions.ContainsKey(latestGroup),
                $"Readonly targetDrawPositions dictionary must be cleared and repopulated cleanly (count={unitComp.targetDrawPositions.Count}).");
            Require(ReferenceEquals(unitComp.selectedGroup, latestGroup),
                "selectedGroup single reference must rebind by GetUniqueLoadID.");
            Require(unitComp.selectedGroups.Count == 1 && unitComp.selectedGroups.Contains(latestGroup),
                "selectedGroups set must rebind by GetUniqueLoadID.");
            Require(nodeComp.nodeGroups.Count == 1 && ReferenceEquals(nodeComp.nodeGroups[0], latestGroup),
                "Live Pawn HediffComp nested LookMode.Reference list must rebind to the refreshed group instance.");

            // Verify subsequent Scribe LookMode.Reference resolution via ComponentReferences resolves BOTH R634UnitGroup_1 and previously negatively-cached R634UnitGroup_2!
            var carrier = new R634FakeNodeRefCarrier();
            carrier.nodeGroups.Add(latestGroup);
            carrier.nodeGroups.Add(latestGroup2);
            Require(ThingScribeSerializer.TrySerializeExposable(carrier, out string carrierXml),
                "Failed to serialize R634FakeNodeRefCarrier.");

            var loadedCarrier = new R634FakeNodeRefCarrier();
            Require(ThingScribeSerializer.TryRefreshExposableInPlace(loadedCarrier, carrierXml, map),
                "Failed to deserialize R634FakeNodeRefCarrier.");
            Require(loadedCarrier.nodeGroups.Count == 2 &&
                    ReferenceEquals(loadedCarrier.nodeGroups[0], latestGroup) &&
                    ReferenceEquals(loadedCarrier.nodeGroups[1], latestGroup2),
                "ComponentReferences must unambiguously resolve refreshed groups (and clear negative cache) without stale-vs-fresh ambiguity.");
        }
        finally
        {
            ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
            Current.Game = prevGame;
        }
    }

    private static void VerifySpawnedStorageBuildingInPlaceReinit()
    {
        var prevGame = Current.Game;
        try
        {
            var map = CreateBareMap(12);
            var game = Bare<Game>();
            game.uniqueIDsManager = new UniqueIDsManager();
            typeof(Game).GetField("maps", AllFlags)!.SetValue(game, new List<Map> { map });
            game.currentMapIndex = 0;
            typeof(Map).GetField("mapIndexOrState", AllFlags)?.SetValue(map, (sbyte)0);
            Current.Game = game;

            var storage = Bare<R634FakeAdaptiveStorageBuilding>();
            storage.def = new ThingDef
            {
                defName = "R634StoragePit",
                category = ThingCategory.Building,
                size = new IntVec2(2, 2)
            };
            storage.thingIDNumber = 7101;
            typeof(Thing).GetField("mapIndexOrState", AllFlags)!.SetValue(storage, (sbyte)0);
            typeof(Thing).GetField("positionInt", AllFlags)!.SetValue(storage, new IntVec3(10, 0, 14));
            typeof(Thing).GetField("rotationInt", AllFlags)!.SetValue(storage, Rot4.North);

            storage.ContentsPacked = false;
            bool reinitOk = ThingScribeSerializer.TryReinitializeSpawnedStorageBuildingAfterInPlaceRefresh(storage, map);
            Require(reinitOk, "Expected spawned unpacked custom Building_Storage to reinitialize stored things.");
            Require(storage.InitializeStoredThingsCalls == 1,
                $"Expected InitializeStoredThingsCalls == 1, got {storage.InitializeStoredThingsCalls}.");
            Require(storage.OccupiedRect.Width == 2 && storage.OccupiedRect.Height == 2,
                $"Expected 2x2 OccupiedRect, got {storage.OccupiedRect}.");
            Require(storage.BottomLeftCell == storage.OccupiedRect.Min,
                $"Expected BottomLeftCell={storage.OccupiedRect.Min}, got {storage.BottomLeftCell}.");

            storage.ContentsPacked = true;
            bool packedResult = ThingScribeSerializer.TryReinitializeSpawnedStorageBuildingAfterInPlaceRefresh(storage, map);
            Require(!packedResult && storage.InitializeStoredThingsCalls == 1,
                "Packed custom Building_Storage (ContentsPacked == true) must not invoke InitializeStoredThings.");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void VerifyMultiMapSnapshotThroughputAndHostBanners()
    {
        Require(MirrorWorldBootstrap.LiveSnapshotChunksPerPump >= 24,
            $"LiveSnapshotChunksPerPump must be >= 24 (6 MiB/pump), got {MirrorWorldBootstrap.LiveSnapshotChunksPerPump}.");
        Require(StreamPeer.MaxSnapshotStreamQueuedRawBytes >= 8L * 1024 * 1024,
            $"MaxSnapshotStreamQueuedRawBytes must be >= 8 MiB, got {StreamPeer.MaxSnapshotStreamQueuedRawBytes}.");

        byte[] payload = new byte[4 * SnapshotProtocol.DefaultChunkSize];
        var sender = new SnapshotSender();
        sender.QueueSnapshot(1, 900L, 120, payload);
        Require(sender.TryGetPeerProgress01(1, out float p0) && Math.Abs(p0 - 0f) < 0.001f,
            $"Initial snapshot peer progress must be 0, got {p0}.");

        sender.Pump((_, _, _) => true, maxChunksPerPeer: 2);
        Require(sender.TryGetPeerProgress01(1, out float pHalf) && Math.Abs(pHalf - 0.5f) < 0.001f,
            $"Half-pumped snapshot peer progress must be 0.5, got {pHalf}.");
        Require(Math.Abs(sender.GetAggregateProgress01() - 0.5f) < 0.001f,
            "Aggregate progress must reflect active peer chunk progress.");

        sender.Pump((_, _, _) => true, maxChunksPerPeer: 4);
        Require(!sender.TryGetPeerProgress01(1, out _) && sender.ActiveTransferCount == 0,
            "Completed snapshot transfer must clear from SnapshotSender.");

        var bannerStreaming = RimCoopStatusHud.EvaluateHudBannerState(
            RimCoopRole.Host,
            isCurrentGameMirror: false,
            isClientConnected: false,
            isClientAuthenticated: false,
            isReceivingSnapshot: false,
            isMirrorWorldLoading: false,
            isMirrorWorldReady: false,
            isLocalSpectator: false,
            snapshotProgress01: 0f,
            isHostStreamingSnapshot: true,
            isHostWaitingPeerLoad: false,
            hostSyncProgress01: 0.476f,
            out int hostPct);
        Require(bannerStreaming == HudBannerKind.HostSyncingPeers && hostPct == 48,
            $"Expected HostSyncingPeers at 48%, got {bannerStreaming} ({hostPct}%).");

        var bannerWaiting = RimCoopStatusHud.EvaluateHudBannerState(
            RimCoopRole.Host,
            isCurrentGameMirror: false,
            isClientConnected: false,
            isClientAuthenticated: false,
            isReceivingSnapshot: false,
            isMirrorWorldLoading: false,
            isMirrorWorldReady: false,
            isLocalSpectator: false,
            snapshotProgress01: 0f,
            isHostStreamingSnapshot: false,
            isHostWaitingPeerLoad: true,
            hostSyncProgress01: 1f,
            out int waitPct);
        Require(bannerWaiting == HudBannerKind.HostWaitingPeerLoad && waitPct == 100,
            $"Expected HostWaitingPeerLoad at 100%, got {bannerWaiting} ({waitPct}%).");
    }

    private static void VerifyWorldMapCaravanPawnRoleAndLeaderRebind()
    {
        var prevGame = Current.Game;
        try
        {
            var game = Bare<Game>();
            game.uniqueIDsManager = new UniqueIDsManager();
            typeof(Game).GetField("maps", AllFlags)!.SetValue(game, new List<Map>());

            var world = Bare<World>();
            var factionMgr = new FactionManager();
            var playerFaction = Bare<Faction>();
            playerFaction.loadID = 1;
            playerFaction.def = new FactionDef { defName = "R634PlayerColony", isPlayer = true };
            ((List<Faction>)typeof(FactionManager).GetField("allFactions", AllFlags)!.GetValue(factionMgr)!).Add(playerFaction);
            typeof(FactionManager).GetField("ofPlayer", AllFlags)?.SetValue(factionMgr, playerFaction);
            world.factionManager = factionMgr;

            var ideoMgr = new IdeoManager();
            var liveIdeo = Bare<Ideo>();
            liveIdeo.id = 42;
            var staleDeserializedIdeo = Bare<Ideo>();
            staleDeserializedIdeo.id = 42;
            var precepts = new List<Precept>();
            typeof(Ideo).GetField("precepts", AllFlags)!.SetValue(liveIdeo, precepts);
            ((List<Ideo>)typeof(IdeoManager).GetField("ideos", AllFlags)!.GetValue(ideoMgr)!).Add(liveIdeo);
            world.ideoManager = ideoMgr;

            var pawnDef = new ThingDef
            {
                defName = "R634Human",
                category = ThingCategory.Pawn,
                race = new RaceProperties { intelligence = Intelligence.Humanlike }
            };

            Pawn MakeColonistInstance(int id, Ideo assignedIdeo)
            {
                var p = Bare<Pawn>();
                p.def = pawnDef;
                p.thingIDNumber = id;
                typeof(Thing).GetField("mapIndexOrState", AllFlags)!.SetValue(p, (sbyte)-1);
                typeof(Thing).GetField("factionInt", AllFlags)!.SetValue(p, playerFaction);
                p.ideo = new Pawn_IdeoTracker(p);
                typeof(Pawn_IdeoTracker).GetField("ideo", AllFlags)!.SetValue(p.ideo, assignedIdeo);
                return p;
            }

            var oldLeaderPawn = MakeColonistInstance(777, liveIdeo);
            var oldSpecialistPawn = MakeColonistInstance(778, liveIdeo);
            playerFaction.leader = oldLeaderPawn;

            var roleSingle = Bare<Precept_RoleSingle>();
            roleSingle.ideo = liveIdeo;
            roleSingle.def = new PreceptDef { defName = "R634LeaderRole", leaderRole = true };
            var roleVerb = Bare<Verb_CastAbility>();
            roleVerb.verbProps = new VerbProperties { isPrimary = true };
            roleVerb.caster = oldLeaderPawn;
            var roleAbility = Bare<Ability>();
            roleAbility.pawn = oldLeaderPawn;
            var verbTracker = new VerbTracker(roleAbility);
            typeof(VerbTracker).GetField("verbs", AllFlags)!.SetValue(verbTracker, new List<Verb> { roleVerb });
            typeof(Ability).GetField("verbTracker", AllFlags)!.SetValue(roleAbility, verbTracker);
            roleSingle.chosenPawn = new IdeoRoleInstance(roleSingle)
            {
                pawn = oldLeaderPawn,
                abilities = new List<Ability> { roleAbility }
            };
            precepts.Add(roleSingle);

            var roleMulti = Bare<Precept_RoleMulti>();
            roleMulti.ideo = liveIdeo;
            roleMulti.def = new PreceptDef { defName = "R634SpecialistRole" };
            roleMulti.chosenPawns = new List<IdeoRoleInstance>
            {
                new(roleMulti) { pawn = oldSpecialistPawn }
            };
            var cachedMultiList = new List<IdeoRoleInstance>
            {
                new(roleMulti) { pawn = oldLeaderPawn }
            };
            typeof(Precept_RoleMulti).GetField("chosenPawnsCache", AllFlags)!.SetValue(roleMulti, cachedMultiList);
            precepts.Add(roleMulti);

            ThingScribeSerializer.RememberRecentlyDespawnedPawn(oldLeaderPawn);
            ThingScribeSerializer.RememberRecentlyDespawnedPawn(oldSpecialistPawn);

            // Simulate WorldObjects Scribe refresh instantiating brand-new Pawn instances inside a Caravan.
            var newCaravanLeader = MakeColonistInstance(777, staleDeserializedIdeo);
            var newCaravanSpecialist = MakeColonistInstance(778, staleDeserializedIdeo);

            var caravan = Bare<Caravan>();
            caravan.ID = 300;
            caravan.def = new WorldObjectDef { defName = "Caravan" };
            typeof(WorldObject).GetField("factionInt", AllFlags)!.SetValue(caravan, playerFaction);
            caravan.pawns = new ThingOwner<Pawn>(caravan);
            ((List<Pawn>)typeof(ThingOwner<Pawn>).GetField("innerList", AllFlags)!.GetValue(caravan.pawns)!).Add(newCaravanLeader);
            ((List<Pawn>)typeof(ThingOwner<Pawn>).GetField("innerList", AllFlags)!.GetValue(caravan.pawns)!).Add(newCaravanSpecialist);

            var holder = Bare<WorldObjectsHolder>();
            typeof(WorldObjectsHolder).GetField("worldObjects", AllFlags)!.SetValue(holder, new List<WorldObject> { caravan });
            typeof(WorldObjectsHolder).GetField("caravans", AllFlags)!.SetValue(holder, new List<Caravan> { caravan });
            world.worldObjects = holder;

            game.World = world;
            Current.Game = game;

            ThingScribeSerializer.ReconcileRefreshedWorldObjects(holder);

            Require(ReferenceEquals(newCaravanLeader.Ideo, liveIdeo),
                "Caravan pawn Ideo reference must rebind to live Find.IdeoManager instance.");
            Require(roleSingle.IsAssigned(newCaravanLeader) && !roleSingle.IsAssigned(oldLeaderPawn),
                "Precept_RoleSingle.chosenPawn must rebind to new Caravan Pawn instance.");
            Require(ReferenceEquals(roleAbility.pawn, newCaravanLeader) && ReferenceEquals(roleVerb.caster, newCaravanLeader),
                "Role-granted Ability.pawn and Verb.caster must rebind to new Caravan Pawn instance.");
            Require(roleMulti.IsAssigned(newCaravanSpecialist) && !roleMulti.IsAssigned(oldSpecialistPawn),
                "Precept_RoleMulti.chosenPawns must rebind to new Caravan Pawn instance.");
            Require(ReferenceEquals(cachedMultiList[0].pawn, newCaravanLeader),
                "Precept_RoleMulti.chosenPawnsCache must also rebind to new Caravan Pawn instance.");
            Require(ReferenceEquals(playerFaction.leader, newCaravanLeader),
                "Faction.leader must rebind to new Caravan Pawn instance.");
            Require(!ThingScribeSerializer.TryConsumeRecentlyDespawnedDifferentPawn(newCaravanLeader.GetUniqueLoadID(), newCaravanLeader),
                "RecentlyDespawnedPawns must evict the stale map pawn once the Caravan pawn arrives.");
        }
        finally
        {
            ThingScribeSerializer.ClearRecentlyDespawnedPawns();
            ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
            Current.Game = prevGame;
        }
    }

    private static Map CreateBareMap(int mapId, int size = 32)
    {
        var map = Bare<Map>();
        map.uniqueID = mapId;
        map.info = new MapInfo { Size = new IntVec3(size, 1, size) };
        map.cellIndices = new CellIndices(map);
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        map.listerBuildings = new ListerBuildings();
        map.thingGrid = new ThingGrid(map);
        map.mapPawns = Bare<MapPawns>();
        typeof(MapPawns).GetField("map", AllFlags)?.SetValue(map.mapPawns, map);
        typeof(MapPawns).GetField("pawnsSpawned", AllFlags)?.SetValue(map.mapPawns, new List<Pawn>());
        return map;
    }
}
