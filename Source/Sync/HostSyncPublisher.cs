#nullable disable warnings
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimWorld;
using RimWorld.Planet;
using RimWorld.Utility;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimCoop.Sync;

/// <summary>
/// HostSyncPublisher coordinator: owns publisher baselines, reliable queues, Reset/NotifyMapRemoved lifecycle, frame scheduler, and peer broadcast primitives.
/// </summary>
public sealed partial class HostSyncPublisher
{

	private static readonly FieldInfo? PatherMovingField = typeof(Pawn_PathFollower).GetField("moving", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? PatherDestinationField = typeof(Pawn_PathFollower).GetField("destination", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? PatherPeModeField = typeof(Pawn_PathFollower).GetField("peMode", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? ResearchCurrentProjField = typeof(ResearchManager).GetField("currentProj", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? ResearchProgressField = typeof(ResearchManager).GetField("progress", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? ResearchTechprintsField = typeof(ResearchManager).GetField("techprints", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? ResearchAnomalyKnowledgeField = typeof(ResearchManager).GetField("anomalyKnowledge", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? ResearchCurrentAnomalyKnowledgeProjectsField = typeof(ResearchManager).GetField("currentAnomalyKnowledgeProjects", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? ResearchTabInfoVisibilityField = typeof(ResearchManager).GetField("tabInfoVisibility", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CaravanPatherMovingField = typeof(Caravan_PathFollower).GetField("moving", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	internal static readonly FieldInfo? CaravanPatherPausedField = typeof(Caravan_PathFollower).GetField("paused", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CaravanPatherDestTileField = typeof(Caravan_PathFollower).GetField("destTile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	private static readonly FieldInfo? CaravanPatherNextTileField = typeof(Caravan_PathFollower).GetField("nextTile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	private static readonly FieldInfo? CaravanPatherCostLeftField = typeof(Caravan_PathFollower).GetField("nextTileCostLeft", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	private static readonly FieldInfo? CaravanPatherCostTotalField = typeof(Caravan_PathFollower).GetField("nextTileCostTotal", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	private static readonly FieldInfo? TransporterTraveledPctField = typeof(TravellingTransporters).GetField("traveledPct", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	private static readonly FieldInfo? ZoneHiddenField = typeof(Zone).GetField("hidden", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompAssignableUninstalledPawnsField = typeof(CompAssignableToPawn).GetField("uninstalledAssignedPawns", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	private static readonly FieldInfo? IdeoStyleForThingDefField = typeof(IdeoStyleTracker).GetField("styleForThingDef", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompHatcherGestateProgressField = typeof(CompHatcher).GetField("gestateProgress", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompBiosculpterCurrentCycleKeyField = typeof(CompBiosculpterPod).GetField("currentCycleKey", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompBiosculpterCurrentCycleTicksField = typeof(CompBiosculpterPod).GetField("currentCycleTicksRemaining", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompBiosculpterBiotunedToField = typeof(CompBiosculpterPod).GetField("biotunedTo", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompBiosculpterLiquifiedNutritionField = typeof(CompBiosculpterPod).GetField("liquifiedNutrition", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompBiosculpterAutoAgeReversalField = typeof(CompBiosculpterPod).GetField("autoAgeReversal", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? MechChargerCurrentlyChargingMechField = typeof(Building_MechCharger).GetField("currentlyChargingMech", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? MechChargerWasteProducedField = typeof(Building_MechCharger).GetField("wasteProduced", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? MechChargerWireExtensionTicksField = typeof(Building_MechCharger).GetField("wireExtensionTicks", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? GeneExtractorTicksRemainingField = typeof(Building_GeneExtractor).GetField("ticksRemaining", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? GeneExtractorPowerCutTicksField = typeof(Building_GeneExtractor).GetField("powerCutTicks", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? SubcoreScannerFabTicksLeftField = typeof(Building_SubcoreScanner).GetField("fabricationTicksLeft", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? SubcoreScannerInitScannerField = typeof(Building_SubcoreScanner).GetField("initScanner", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? GrowthVatEmbryoStarvationField = typeof(Building_GrowthVat).GetField("embryoStarvation", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompAtomizerTicksAtomizedField = typeof(CompAtomizer).GetField("ticksAtomized", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompRechargeableTicksUntilChargedField = typeof(CompRechargeable).GetField("ticksUntilCharged", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? GravEngineNameField = typeof(Building_GravEngine).GetField("gravshipName", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompPowerPlantWindBlockedCellsField = typeof(CompPowerPlantWind).GetField("windPathBlockedCells", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? TurretBurstCooldownField = typeof(Building_TurretGun).GetField("burstCooldownTicksLeft", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? TurretBurstWarmupField = typeof(Building_TurretGun).GetField("burstWarmupTicksLeft", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? TurretHoldFireField = typeof(Building_TurretGun).GetField("holdFire", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? TurretBurstActivatedField = typeof(Building_TurretGun).GetField("burstActivated", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? BuildingTrapAutoRearmField = typeof(Building_Trap).GetField("autoRearm", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? PawnStoryHairColorField = typeof(Pawn_StoryTracker).GetField("hairColor", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompTempRuinablePercentField = typeof(CompTemperatureRuinable).GetField("ruinedPercent", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? BillLoadIdField = typeof(Bill).GetField("loadID", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? PawnOutfitCurPolicyField = typeof(Pawn_OutfitTracker).GetField("curApparelPolicy", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? PawnFoodCurPolicyField = typeof(Pawn_FoodRestrictionTracker).GetField("curPolicy", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? PawnDrugCurPolicyField = typeof(Pawn_DrugPolicyTracker).GetField("curPolicy", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? PawnReadingCurPolicyField = typeof(Pawn_ReadingTracker).GetField("curPolicy", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompLongRangeTargetMineableField = typeof(CompLongRangeMineralScanner).GetField("targetMineable", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompScannerDaysWorkingField = typeof(CompScanner).GetField("daysWorkingSinceLastFinding", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? PawnFlightStateField = typeof(Pawn_FlightTracker).GetField("flightState", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? PawnFlightLerpTickField = typeof(Pawn_FlightTracker).GetField("lerpTick", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CreepEntryLordEndedField = typeof(Pawn_CreepJoinerTracker).GetField("entryLordEnded", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CreepTriggeredDownsideField = typeof(Pawn_CreepJoinerTracker).GetField("triggeredDownside", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CreepTriggeredAggressiveField = typeof(Pawn_CreepJoinerTracker).GetField("triggeredAggressive", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CreepTriggeredRejectionField = typeof(Pawn_CreepJoinerTracker).GetField("triggeredRejection", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CreepHasLeftField = typeof(Pawn_CreepJoinerTracker).GetField("hasLeft", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CreepDuplicatedField = typeof(Pawn_CreepJoinerTracker).GetField("duplicated", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? MusicalInstrumentCurrentPlayerField = typeof(Building_MusicalInstrument).GetField("currentPlayer", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompHackableLockedOutUntilField = typeof(CompHackable).GetField("lockedOutUntilTick", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompHackableLockedOutPermField = typeof(CompHackable).GetField("lockedOutPermanently", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompInteractableCooldownTicksField = typeof(CompInteractable).GetField("cooldownTicks", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompInteractableActiveTicksField = typeof(CompInteractable).GetField("activeTicks", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompSendSignalOnMotionTicksUntilEnabledField = typeof(CompSendSignalOnMotion).GetField("ticksUntilEnabled", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompSpawnerTicksUntilSpawnField = typeof(CompSpawner).GetField("ticksUntilSpawn", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompSpawnerPawnChosenKindField = typeof(CompSpawnerPawn).GetField("chosenKind", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompSpawnerHivesNextSpawnTickField = typeof(CompSpawnerHives).GetField("nextHiveSpawnTick", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompToxifierPollutingProgressField = typeof(CompToxifier).GetField("pollutingProgressTicks", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompPlantHarmRadiusAgeField = typeof(CompPlantHarmRadius).GetField("plantHarmAge", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompFireOverlayStartedGrowingField = typeof(CompFireOverlayBase).GetField("startedGrowingAtTick", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompDeepDrillLastUsedTickField = typeof(CompDeepDrill).GetField("lastUsedTick", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompTransporterNotifiedCantLoadMoreField = typeof(CompTransporter).GetField("notifiedCantLoadMore", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompHibernatableEndStartupTickField = typeof(CompHibernatable).GetField("endStartupTick", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompTerrainPumpProgressTicksField = typeof(CompTerrainPump).GetField("progressTicks", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? AreaInnerGridField = typeof(Area).GetField("innerGrid", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? BoolGridArrField = typeof(BoolGrid).GetField("arr", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompProjectileInterceptorShutDownField = typeof(CompProjectileInterceptor).GetField("shutDown", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompProjectileInterceptorStunnerField = typeof(CompProjectileInterceptor).GetField("stunner", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? CompTreeConnectionDryadsField = typeof(CompTreeConnection).GetField("dryads", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? StanceWarmupDrawAimPieField = typeof(Stance_Warmup).GetField("drawAimPie", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? StanceBusyPieSizeFactorField = typeof(Stance_Busy).GetField("pieSizeFactor", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? HiddenItemsDefsField = typeof(HiddenItemsManager).GetField("hiddenItemDefs", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? TrainingWantedField = typeof(Pawn_TrainingTracker).GetField("wantedTrainables", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? TrainingStepsField = typeof(Pawn_TrainingTracker).GetField("steps", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? TrainingLearnedField = typeof(Pawn_TrainingTracker).GetField("learned", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? HistoryEventsAffectingFactionField = typeof(HistoryEventsManager).GetField("eventsAffectingFaction", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly Dictionary<Type, bool> StatefulModCompTypeCache = new Dictionary<Type, bool>();

	private static readonly Dictionary<Type, bool> ParameterlessWindowCtorCache = new Dictionary<Type, bool>();

	private static readonly Dictionary<Type, (FieldInfo PatherField, PropertyInfo MovingProp)?> CustomWorldPatherCache = new Dictionary<Type, (FieldInfo, PropertyInfo)?>();

	private static readonly Dictionary<Type, FieldInfo?> CustomWorldTraveledPctCache = new Dictionary<Type, FieldInfo>();

	public const byte PassiveModHudScope = 3;

	public const string PassiveModHudEntryKey = "__RimCoop.PassiveModHudWindows__";

	public const long CoreSubstatePollIntervalMs = 150L;

	private readonly Dictionary<int, int> _poseCursor = new Dictionary<int, int>();

	private readonly Dictionary<int, PawnPoseEntry> _lastPawnPoses = new Dictionary<int, PawnPoseEntry>();

	private readonly Dictionary<int, MentalStateDef?> _lastPawnMentalStates = new Dictionary<int, MentalStateDef>();

	private readonly Dictionary<int, PawnPathDestSnapshot> _lastPawnPathDests = new Dictionary<int, PawnPathDestSnapshot>();

	private readonly Dictionary<int, (Stance? StanceRef, byte Flags, int TargetThingId, short TargetX, short TargetZ)> _lastPawnAimStances = new Dictionary<int, (Stance, byte, int, short, short)>();

	private readonly Dictionary<int, WorkProgressSnapshot> _lastWorkProgressBars = new Dictionary<int, WorkProgressSnapshot>();

	private readonly HashSet<int> _seenWorkProgressBarKeys = new HashSet<int>();

	private readonly List<int> _staleWorkProgressBarKeys = new List<int>();

	private readonly object _gridGate = new object();

	private Dictionary<int, List<GridDeltaEntry>> _pendingGrids = new Dictionary<int, List<GridDeltaEntry>>();

	private Dictionary<int, List<GridDeltaEntry>> _spareGrids = new Dictionary<int, List<GridDeltaEntry>>();

	private bool _hasPendingGrids;

	private readonly Dictionary<int, Dictionary<(short X, short Z, GridDeltaKind Kind), int>> _pendingGridCoalesceIndex = new Dictionary<int, Dictionary<(short, short, GridDeltaKind), int>>();

	private readonly Dictionary<int, List<DesignationDeltaEntry>> _pendingDesignations = new Dictionary<int, List<DesignationDeltaEntry>>();

	private readonly Dictionary<int, int> _particleCounts = new Dictionary<int, int>();

	private readonly Dictionary<int, List<VisualEventEntry>> _pendingVisuals = new Dictionary<int, List<VisualEventEntry>>();

	private readonly Dictionary<int, Dictionary<int, HashSet<int>>> _peerMissedPosePawns = new Dictionary<int, Dictionary<int, HashSet<int>>>();

	private readonly HashSet<int> _activePeerIdsScratch = new HashSet<int>();

	private readonly List<int> _stalePeerIdsScratch = new List<int>();

	private readonly HashSet<int> _spawnedPawnIdsScratch = new HashSet<int>();

	private readonly HashSet<int> _congestedPosePeersScratch = new HashSet<int>();

	private readonly List<PawnPoseEntry> _peerCatchupPosesScratch = new List<PawnPoseEntry>(64);

	private readonly List<int> _staleMissedPawnIdsScratch = new List<int>(16);

	private readonly Queue<(int MapId, Thing Thing)> _pendingSpawns = new Queue<(int, Thing)>();

	private readonly Queue<(int MapId, Thing Thing)> _pendingRefreshes = new Queue<(int, Thing)>();

	private readonly HashSet<(int MapId, int ThingId)> _pendingRefreshKeys = new HashSet<(int, int)>();

	private readonly Dictionary<(int MapId, int ThingId), ulong> _lastRefreshHash = new Dictionary<(int, int), ulong>();

	private readonly Dictionary<(int MapId, int ThingId), ulong> _lastCoreStructSig = new Dictionary<(int, int), ulong>();

	private readonly Dictionary<(int MapId, int ThingId), ulong> _lastCoreVisualSig = new Dictionary<(int, int), ulong>();

	private readonly Dictionary<(int MapId, int ThingId), long> _lastCoreVisualScanMs = new Dictionary<(int, int), long>();

	private readonly Dictionary<(int MapId, int ThingId), ulong> _lastPawnTradeInvSig = new Dictionary<(int, int), ulong>();

	private readonly Dictionary<int, int> _colonistCompCursor = new Dictionary<int, int>();

	private readonly Dictionary<(int MapId, int ThingId, int CompIndex), ulong> _lastColonistCompHash = new Dictionary<(int, int, int), ulong>();

	private readonly Dictionary<(int MapId, int ThingId, int CompIndex), ulong> _lastColonistCompFastDigest = new Dictionary<(int, int, int), ulong>();

	private readonly Dictionary<(int MapId, int ThingId), (ulong NeedsSig, ulong HediffSig, ulong SkillsSig, ulong MemoriesSig, ulong AbilitiesSig, ulong EntropySig, string JobReport)> _lastColonistVitalsSig = new Dictionary<(int, int), (ulong, ulong, ulong, ulong, ulong, ulong, string)>();

	private readonly Dictionary<(int MapId, int ThingId), long> _lastColonistCompPushMs = new Dictionary<(int, int), long>();

	private const long ColonistCompPushMinIntervalMs = 1000L;

	private readonly Dictionary<(int MapId, int PawnId), PatientSample> _patients = new Dictionary<(int, int), PatientSample>();

	private readonly HashSet<(int MapId, int PawnId)> _observedPatients = new HashSet<(int, int)>();

	private readonly HashSet<(int MapId, MapSubstateKind Kind)> _pendingMapSubstates = new HashSet<(int, MapSubstateKind)>();

	private readonly Dictionary<(int MapId, MapSubstateKind Kind), ulong> _lastSubstateHash = new Dictionary<(int, MapSubstateKind), ulong>();

	private readonly Dictionary<(int MapId, MapSubstateKind Kind), ulong> _lastPolledCoreSubstateSig = new Dictionary<(int, MapSubstateKind), ulong>();

	private readonly Dictionary<(int MapId, MapSubstateKind Kind), long> _lastSubstateSentMs = new Dictionary<(int, MapSubstateKind), long>();

	private readonly Dictionary<int, string> _pendingWorkReservations = new Dictionary<int, string>();

	private readonly ModComponentBaselines _componentBaselines = new ModComponentBaselines();

	private readonly Dictionary<int, int> _componentCursor = new Dictionary<int, int>();

	private int _lastSliceMap = int.MinValue;

	private readonly Dictionary<string, int> _lastResearchProgressBits = new Dictionary<string, int>(StringComparer.Ordinal);

	private string? _lastResearchCurProjDefName;

	private ulong _lastResearchStructuralSig;

	private bool _hasResearchBaseline;

	private long _lastFullResearchSyncMs;

	private ulong _lastWorldObjectsMoveSig;

	private bool _hasWorldObjectsMoveSig;

	private ulong _lastWorldObjectsMovePayloadHash;

	private bool _hasWorldObjectsMovePayloadHash;

	private bool _worldObjectsFullSyncPending;

	private bool _caravanPoseBaselinePending;

	private string? _lastPublishedPassiveModHuds;

	private string _latestPolledPassiveModHuds = string.Empty;

	private long _lastCoreSubstatePollMs;

	private readonly Dictionary<(int MapId, int ThingId), CachedThingXmlEntry> _cachedDirtyScanXml = new Dictionary<(int, int), CachedThingXmlEntry>();

	private readonly Dictionary<(int MapId, int ThingId), ulong> _lastDirtyScanFastDigest = new Dictionary<(int, int), ulong>();

	private readonly Dictionary<(int MapId, int ThingId), CachedThingXmlEntry> _inspectSerializeCache = new Dictionary<(int, int), CachedThingXmlEntry>();

	private readonly Dictionary<(int MapId, int ThingId), long> _lastDirtyScanMsByThing = new Dictionary<(int, int), long>();

	private readonly Queue<ThingDespawnMessage> _pendingDespawns = new Queue<ThingDespawnMessage>();

	private readonly Queue<string> _recentSpawns = new Queue<string>();

	private readonly List<AuthenticatedPeer> _publishPeersScratch = new List<AuthenticatedPeer>(8);

	private readonly List<AuthenticatedPeer> _readyPeersScratch = new List<AuthenticatedPeer>(8);

	private readonly List<AuthenticatedPeer> _readyVisualPeersScratch = new List<AuthenticatedPeer>(8);

	private readonly List<AuthenticatedPeer> _nonReadyPeersScratch = new List<AuthenticatedPeer>(8);

	private readonly List<VisualEventEntry> _nonTransientVisualsScratch = new List<VisualEventEntry>(16);

	private readonly LoadAdaptiveBudgetController _budgetController = new LoadAdaptiveBudgetController();

	private readonly PeerViewportScheduler _viewportScheduler = new PeerViewportScheduler();

	private readonly List<PawnPoseEntry> _peerPoseFilterScratch = new List<PawnPoseEntry>(64);

	private readonly HashSet<int> _combatPawnIdsScratch = new HashSet<int>();

	public LoadAdaptiveBudgetController BudgetController => _budgetController;

	public PeerViewportScheduler ViewportScheduler => _viewportScheduler;

	public SyncBudgetSnapshot CurrentBudget { get; private set; } = new SyncBudgetSnapshot(
		SyncLoadTier.Normal,
		IsFallbackFixedBudget: true,
		SingleSlowPeerOnly: false,
		PoseIntervalMs: 33L,
		DistantPoseIntervalMs: 150L,
		MapDrawIntervalMs: 50L,
		DirtyScanMaxEntitiesPerFrame: 12,
		DirtyScanBudgetMs: 1.0,
		RefreshBatchLimit: 32,
		RefreshBudgetMs: 1.5,
		MinReliableRefreshesPerFrame: LoadAdaptiveBudgetController.HardMinReliableRefreshesPerFrame,
		MinTargetedRepairsPerCycle: LoadAdaptiveBudgetController.HardMinTargetedRepairsPerCycle,
		MaxReliableWaitMs: LoadAdaptiveBudgetController.HardMaxReliableWaitMs,
		MaxRepairWaitMs: LoadAdaptiveBudgetController.HardMaxRepairWaitMs,
		MaxVerifyWaitMs: LoadAdaptiveBudgetController.HardMaxVerifyWaitMs);

	private const int MaxRecentSpawnLogs = 16;

	private int _dirtyScanMapIndex;

	private int _dirtyScanThingIndex;

	private int _coreVisualScanMapIndex;

	private int _coreVisualScanThingIndex;

	private int _coreVisualScanFrameEvaluated;

	private int _coreVisualScanFrameTriggered;

	private long _dirtyScanFrameWindowMs;

	private int _dirtyScanFrameEvaluated;

	private double _dirtyScanFrameElapsedMs;

	private double _coreVisualScanFrameElapsedMs;

	private int _lastImmediatePoseHostTick = -1;

	private long _lastImmediatePoseFlushMs;

	private int _lastPublishedTick = -1;

	private byte _lastPublishedSpeed = byte.MaxValue;

	private int _lastPublishedMapId = int.MinValue;

	private long _lastPoseFlushMs;

	private long _lastTickFlushMs;

	private long _lastWorldObjectsCheckMs;

	private long _lastWorldObjectsPulseMs;

	private long _lastModComponentsPulseMs;

	private long _lastWorkProgressPollMs;

	private bool _forcePoseFlush;

	private bool _hadMovingWorldObjectsLastPulse;

	private bool _isFlushingLifecycle;

	public const long PoseIntervalMs = 33L;

	public const long TickKeepaliveMs = 250L;

	public const long WorkProgressPollIntervalMs = 200L;

	public const long ModComponentsPulseMs = 1500L;

	public const long DirtyScanCooldownMs = 750L;

	public const double DirtyScanBudgetMs = 1.0;

	public const int DirtyScanMaxEntitiesPerFrame = 12;

	public const long SharedFrameBudgetWindowMs = 16L;

	public const long InspectSerializeCacheTtlMs = 50L;

	public const string ModComponentDiffPrefix = "DIFF:";

	public const string WorldObjectMovePrefix = "WORLDMOVE:";

	public const string ResearchDeltaPrefix = "RESDELTA:";

	public const long ResearchFullReconcileIntervalMs = 15000L;

	public const long SubstateCoalesceMs = 150L;

	private readonly MapVisualPublisher _mapVisuals = new MapVisualPublisher();

	public const int MaxPendingSpawns = 8192;

	public const int MaxPendingRefreshes = 8192;

	public const int MaxPendingDespawns = 16384;

	public const int MaxPendingDesignationsPerMap = 16384;

	public const int MaxPendingGridDeltasPerMap = 131072;

	private readonly HashSet<int> _stagedArrivals = new HashSet<int>();

	private (ulong Factions, ulong Battles, ulong Relations, ulong World, ulong Ideos, ulong FactionRelations)? _referenceBaseline;

	private readonly Dictionary<(int, MapSubstateKind), ulong> _failedSubstates = new Dictionary<(int, MapSubstateKind), ulong>();

	private (Pawn Pawn, Map Map, int Tick, byte[] Payload)? lastInspect;

	private static readonly Dictionary<Type, CustomWorldPatherMeta?> CustomWorldPatherMetaCache = new Dictionary<Type, CustomWorldPatherMeta>();

	private static readonly FieldInfo? RoyaltyFavorField = typeof(Pawn_RoyaltyTracker).GetField("favor", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? PawnIdeoCertaintyIntField = typeof(Pawn_IdeoTracker).GetField("certaintyInt", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? PawnGuestRecruitableField = typeof(Pawn_GuestTracker).GetField("recruitable", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? EntityCodexHiddenCategoriesField = typeof(EntityCodex).GetField("hiddenCategories", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? EntityCodexHiddenEntriesField = typeof(EntityCodex).GetField("hiddenEntries", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? EntityCodexDiscoveredEntitiesField = typeof(EntityCodex).GetField("discoveredEntities", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? GasGridDensityField = typeof(GasGrid).GetField("gasDensity", BindingFlags.Instance | BindingFlags.NonPublic);

	internal static readonly FieldInfo? RoomVacuumField = typeof(Room).GetField("vacuum", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo? GameConditionMapBrightnessTrackerField = typeof(GameConditionManager).GetField("mapBrightnessTracker", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly PropertyInfo? MapBrightnessCurBrightnessProp = GameConditionMapBrightnessTrackerField?.FieldType.GetProperty("CurBrightness", BindingFlags.Instance | BindingFlags.Public);

	public long ComponentYields { get; private set; }

	public long RefreshYields { get; private set; }

	public double LastComponentSliceMs { get; private set; }

	public double LastRefreshMs { get; private set; }

	public double LastPublishMs { get; private set; }

	public double LastPoseMs { get; private set; }

	public double LastSubstateMs { get; private set; }

	public int PendingRefreshCount => _pendingRefreshes.Count;

	public int SpawnsEnqueued { get; private set; }

	public int SpawnsSent { get; private set; }

	public int SpawnsSkipped { get; private set; }

	public int SpawnsSerializeFailed { get; private set; }

	public int DespawnsSent { get; private set; }

	public int PosesBatchesSent { get; private set; }

	public int PoseSendSucceeded { get; private set; }

	public int PoseSendDropped { get; private set; }

	public int SubstatesSent { get; private set; }

	public int SubstatesDeduplicated { get; private set; }

	public int SubstatesEncodeFailed { get; private set; }

	public int RefreshesDeduplicated { get; private set; }

	public int DirtyScanEvaluated { get; private set; }

	public int DirtyScanTriggered { get; private set; }

	public int DirtyScanFastDigestSkips { get; private set; }

	public int DirtyScanXmlSerializations { get; private set; }

	public int DirtyScanXmlReused { get; private set; }

	public int InspectSerializeCacheHits { get; private set; }

	public int WorldObjectMoveChecks { get; private set; }

	public int WorldObjectMoveDeltasSent { get; private set; }

	public int ResearchDeltasSent { get; private set; }

	public int ReliableQueueOverflows { get; private set; }

	public int RefreshesDropped { get; private set; }

	public int DespawnsDropped { get; private set; }

	public int GridDeltasDropped { get; private set; }

	public int DesignationsDropped { get; private set; }

	public long CurrentPoseIntervalMs { get; private set; } = 33L;

	public string RecentSpawnsSummary
	{
		get
		{
			if (_recentSpawns.Count != 0)
			{
				return string.Join("; ", _recentSpawns);
			}
			return "none";
		}
	}

	internal MapVisualPublisher MapVisuals => _mapVisuals;

	private static bool ShouldPublish => IsPublishStateReady(RimCoopSession.IsHost, RimCoopSession.HostEpoch, RimCoopSession.AuthenticatedPeerCount, Current.ProgramState, Current.Game != null, MirrorSyncRuntime.IsApplyingRemote, LongEventHandler.AnyEventNowOrWaiting, ShortDisconnectReplayService.Shared.HasActiveResumeWindow(Environment.TickCount64));

	public int ReferenceBatchesSent { get; private set; }

	internal static bool IsPublishStateReady(bool isHost, long hostEpoch, int authenticatedPeerCount, ProgramState programState, bool hasCurrentGame, bool isApplyingRemote, bool anyLongEventActive, bool hasActiveResumeWindow = false)
	{
		if (isHost && hostEpoch > 0 && (authenticatedPeerCount > 0 || hasActiveResumeWindow) && programState == ProgramState.Playing && hasCurrentGame && !isApplyingRemote)
		{
			return !anyLongEventActive;
		}
		return false;
	}

	internal static int ResolveCurrentSingleMapId()
	{
		List<Map>? maps = Current.Game?.Maps;
		if (maps == null || maps.Count != 1 || maps[0] == null || maps[0].Disposed)
		{
			return -1;
		}
		return maps[0].uniqueID;
	}

	internal static void SyncHostReplayWorldBinding()
	{
		if (!RimCoopSession.IsHost || RimCoopSession.HostEpoch <= 0)
		{
			return;
		}
		ShortDisconnectReplayService.Shared.BindHostWorld(
			RimCoopSession.ServerId,
			RimCoopSession.HostEpoch,
			MirrorWorldBootstrap.CurrentWorldRevision,
			ResolveCurrentSingleMapId());
	}

	public void Reset()
	{
		ResetPublisher(newWorld: true);
	}

	private void ResetPublisher(bool newWorld)
	{
		_referenceBaseline = null;
		_hasKnownHostWorldPawnIndex = false;
		_knownHostWorldPawnDeadById.Clear();
		_scratchHostWorldPawnDeadById.Clear();
		_hasKnownBattleIndex = false;
		_knownBattleSigs.Clear();
		_scratchBattleSigs.Clear();
		_hasKnownRelationIndex = false;
		_knownRelationSigs.Clear();
		_scratchRelationSigs.Clear();
		_hasKnownIdeoIndex = false;
		_knownIdeoSigs.Clear();
		_scratchIdeoSigs.Clear();
		_hasSentAutoRecorderGroupsBaseline = false;
		_lastSentAutoRecorderGroupsSig = 0uL;
			_lastSentAutoRecorderGroupsMs = 0L;
		_stagedArrivals.Clear();
		_mapVisuals.Reset(newWorld);
		if (newWorld)
		{
			MapDrawRelay.ResetResources();
			SectorIntegrityReconciler.Shared.Reset();
			TargetedIntegrityRepairer.Shared.Reset();
		}
		_poseCursor.Clear();
		_lastPawnPoses.Clear();
		_lastPawnMentalStates.Clear();
		_lastPawnPathDests.Clear();
		_lastPawnAimStances.Clear();
		_lastWorkProgressBars.Clear();
		_seenWorkProgressBarKeys.Clear();
		_staleWorkProgressBarKeys.Clear();
		_lastWorkProgressPollMs = 0L;
		lock (_gridGate)
		{
			_pendingGrids.Clear();
			_spareGrids.Clear();
			_pendingGridCoalesceIndex.Clear();
			_hasPendingGrids = false;
		}
		_pendingDesignations.Clear();
		_particleCounts.Clear();
		_pendingVisuals.Clear();
		_peerMissedPosePawns.Clear();
		_activePeerIdsScratch.Clear();
		_stalePeerIdsScratch.Clear();
		_spawnedPawnIdsScratch.Clear();
		_congestedPosePeersScratch.Clear();
		_peerCatchupPosesScratch.Clear();
		_staleMissedPawnIdsScratch.Clear();
		_pendingSpawns.Clear();
		_pendingRefreshes.Clear();
		_pendingRefreshKeys.Clear();
		_lastRefreshHash.Clear();
		_lastCoreStructSig.Clear();
		_lastCoreVisualSig.Clear();
		_lastCoreVisualScanMs.Clear();
		_lastPawnTradeInvSig.Clear();
		_colonistCompCursor.Clear();
		_lastColonistCompHash.Clear();
		_lastColonistCompFastDigest.Clear();
		_lastColonistVitalsSig.Clear();
		_lastColonistCompPushMs.Clear();
		if (newWorld)
		{
			_patients.Clear();
		}
		_observedPatients.Clear();
		_pendingMapSubstates.Clear();
		_lastSubstateHash.Clear();
		if (newWorld)
		{
			_failedSubstates.Clear();
		}
		_lastPolledCoreSubstateSig.Clear();
		_pendingWorkReservations.Clear();
		_lastSubstateSentMs.Clear();
		_componentBaselines.Clear();
		_componentCursor.Clear();
		_lastSliceMap = int.MinValue;
		long num = (RefreshYields = 0L);
		long componentYields = num;
		ComponentYields = componentYields;
		double num3 = (LastSubstateMs = 0.0);
		double num5 = num3;
		num3 = (LastPublishMs = num5);
		double num7 = num3;
		num3 = (LastPoseMs = num7);
		double num9 = num3;
		num3 = (LastComponentSliceMs = num9);
		double lastRefreshMs = num3;
		LastRefreshMs = lastRefreshMs;
		_lastResearchProgressBits.Clear();
		_lastResearchCurProjDefName = null;
		_lastResearchStructuralSig = 0uL;
		_hasResearchBaseline = false;
		_lastFullResearchSyncMs = 0L;
		_lastWorldObjectsMoveSig = 0uL;
		_hasWorldObjectsMoveSig = false;
		_lastWorldObjectsMovePayloadHash = 0uL;
		_hasWorldObjectsMovePayloadHash = false;
		_worldObjectsFullSyncPending = false;
		_caravanPoseBaselinePending = false;
		_lastPublishedPassiveModHuds = null;
		_latestPolledPassiveModHuds = string.Empty;
		_lastCoreSubstatePollMs = 0L;
		_cachedDirtyScanXml.Clear();
		_lastDirtyScanFastDigest.Clear();
		EndInspectBatch();
		_inspectSerializeCache.Clear();
		_lastDirtyScanMsByThing.Clear();
		_dirtyScanMapIndex = 0;
		_dirtyScanThingIndex = 0;
		_coreVisualScanMapIndex = 0;
		_coreVisualScanThingIndex = 0;
		_coreVisualScanFrameEvaluated = 0;
		_coreVisualScanFrameTriggered = 0;
		_dirtyScanFrameWindowMs = 0L;
		_dirtyScanFrameEvaluated = 0;
		_dirtyScanFrameElapsedMs = 0.0;
		_coreVisualScanFrameElapsedMs = 0.0;
		_lastImmediatePoseHostTick = -1;
		_lastImmediatePoseFlushMs = 0L;
		_pendingDespawns.Clear();
		ClearAllPeerCompatibilityQueues();
			_recentSpawns.Clear();
		_lastPublishedTick = -1;
		_lastPublishedSpeed = byte.MaxValue;
		_lastPublishedMapId = int.MinValue;
		_lastWorldObjectsCheckMs = 0L;
		_lastWorldObjectsPulseMs = 0L;
		_lastModComponentsPulseMs = 0L;
		_forcePoseFlush = false;
		_hadMovingWorldObjectsLastPulse = false;
		_publishPeersScratch.Clear();
		_budgetController.Reset();
		_viewportScheduler.Reset();
		SpawnsEnqueued = 0;
		SpawnsSent = 0;
		SpawnsSkipped = 0;
		SpawnsSerializeFailed = 0;
		DespawnsSent = 0;
		PosesBatchesSent = 0;
		PoseSendSucceeded = 0;
		PoseSendDropped = 0;
		SubstatesSent = 0;
		SubstatesDeduplicated = 0;
		SubstatesEncodeFailed = 0;
		RefreshesDeduplicated = 0;
		DirtyScanEvaluated = 0;
		DirtyScanTriggered = 0;
		DirtyScanFastDigestSkips = 0;
		DirtyScanXmlSerializations = 0;
		DirtyScanXmlReused = 0;
		InspectSerializeCacheHits = 0;
		WorldObjectMoveChecks = 0;
		WorldObjectMoveDeltasSent = 0;
		ResearchDeltasSent = 0;
		ReliableQueueOverflows = 0;
		RefreshesDropped = 0;
		DespawnsDropped = 0;
		GridDeltasDropped = 0;
		DesignationsDropped = 0;
		CurrentPoseIntervalMs = 33L;
	}

	private static void RemoveMapDictEntries<TKey, TVal>(Dictionary<TKey, TVal> dict, Func<TKey, bool> predicate) where TKey : notnull
	{
		if (dict.Count == 0)
		{
			return;
		}
		List<TKey> list = null;
		foreach (TKey key in dict.Keys)
		{
			if (predicate(key))
			{
				(list ?? (list = new List<TKey>())).Add(key);
			}
		}
		if (list != null)
		{
			for (int i = 0; i < list.Count; i++)
			{
				dict.Remove(list[i]);
			}
		}
	}

	private static void RemoveMapHashEntries<TKey>(HashSet<TKey> set, Func<TKey, bool> predicate)
	{
	if (set.Count == 0)
	{
	return;
	}
	List<TKey> list = null;
	foreach (TKey item in set)
	{
	if (predicate(item))
	{
	(list ?? (list = new List<TKey>())).Add(item);
	}
	}
	if (list != null)
	{
	for (int i = 0; i < list.Count; i++)
	{
	set.Remove(list[i]);
	}
	}
	}

		private static void PruneQueueEntries<T>(Queue<T> queue, Func<T, bool> shouldRemove)
		{
			int count = queue.Count;
			if (count == 0)
			{
				return;
			}
			for (int i = 0; i < count; i++)
			{
				T item = queue.Dequeue();
				if (!shouldRemove(item))
				{
					queue.Enqueue(item);
				}
			}
		}

	public void NotifyMapRemoved(int mapId)
	{
		_poseCursor.Remove(mapId);
		lock (_gridGate)
		{
			_pendingGrids.Remove(mapId);
			_spareGrids.Remove(mapId);
			_pendingGridCoalesceIndex.Remove(mapId);
			_hasPendingGrids = _pendingGrids.Count > 0;
		}
		_pendingDesignations.Remove(mapId);
		_particleCounts.Remove(mapId);
		_pendingVisuals.Remove(mapId);
		_mapVisuals.RemoveMap(mapId);
		_pendingWorkReservations.Remove(mapId);
		_colonistCompCursor.Remove(mapId);
			_componentCursor.Remove(mapId);
			_componentBaselines.RemoveMap(mapId);
			PruneQueueEntries(_pendingSpawns, ((int MapId, Thing Thing) item) => item.MapId == mapId);
			PruneQueueEntries(_pendingRefreshes, ((int MapId, Thing Thing) item) => item.MapId == mapId);
			PruneQueueEntries(_pendingDespawns, (ThingDespawnMessage item) => item.MapId == mapId);
				PrunePeerCompatibilityQueuesForMap(mapId);
		foreach (Dictionary<int, HashSet<int>> value in _peerMissedPosePawns.Values)
		{
			value.Remove(mapId);
		}
		RemoveMapHashEntries(_pendingRefreshKeys, ((int MapId, int ThingId) k) => k.MapId == mapId);
		RemoveMapDictEntries(_lastRefreshHash, ((int MapId, int ThingId) k) => k.MapId == mapId);
		RemoveMapDictEntries(_lastCoreStructSig, ((int MapId, int ThingId) k) => k.MapId == mapId);
		RemoveMapDictEntries(_lastCoreVisualSig, ((int MapId, int ThingId) k) => k.MapId == mapId);
		RemoveMapDictEntries(_lastCoreVisualScanMs, ((int MapId, int ThingId) k) => k.MapId == mapId);
		RemoveMapDictEntries(_lastPawnTradeInvSig, ((int MapId, int ThingId) k) => k.MapId == mapId);
		RemoveMapDictEntries(_lastColonistCompHash, ((int MapId, int ThingId, int CompIndex) k) => k.MapId == mapId);
		RemoveMapDictEntries(_lastColonistVitalsSig, ((int MapId, int ThingId) k) => k.MapId == mapId);
		RemoveMapDictEntries(_lastColonistCompPushMs, ((int MapId, int ThingId) k) => k.MapId == mapId);
		RemoveMapDictEntries(_patients, ((int MapId, int PawnId) k) => k.MapId == mapId);
		RemoveMapHashEntries(_observedPatients, ((int MapId, int PawnId) k) => k.MapId == mapId);
		RemoveMapHashEntries(_pendingMapSubstates, ((int MapId, MapSubstateKind Kind) k) => k.MapId == mapId);
		RemoveMapDictEntries(_lastSubstateHash, ((int MapId, MapSubstateKind Kind) k) => k.MapId == mapId);
		RemoveMapDictEntries(_lastPolledCoreSubstateSig, ((int MapId, MapSubstateKind Kind) k) => k.MapId == mapId);
		RemoveMapDictEntries(_lastSubstateSentMs, ((int MapId, MapSubstateKind Kind) k) => k.MapId == mapId);
		RemoveMapDictEntries(_cachedDirtyScanXml, ((int MapId, int ThingId) k) => k.MapId == mapId);
			RemoveMapDictEntries(_lastDirtyScanFastDigest, ((int MapId, int ThingId) k) => k.MapId == mapId);
		RemoveMapDictEntries(_inspectSerializeCache, ((int MapId, int ThingId) k) => k.MapId == mapId);
		RemoveMapDictEntries(_lastDirtyScanMsByThing, ((int MapId, int ThingId) k) => k.MapId == mapId);
		RemoveMapDictEntries(_failedSubstates, ((int, MapSubstateKind) k) => k.Item1 == mapId);
		if (_lastWorkProgressBars.Count > 0)
		{
			List<int> list = null;
			foreach (KeyValuePair<int, WorkProgressSnapshot> lastWorkProgressBar in _lastWorkProgressBars)
			{
				if (lastWorkProgressBar.Value.MapId == mapId)
				{
					(list ?? (list = new List<int>())).Add(lastWorkProgressBar.Key);
				}
			}
			if (list != null)
			{
				for (int num = 0; num < list.Count; num++)
				{
					_lastWorkProgressBars.Remove(list[num]);
				}
			}
		}
		if (lastInspect.HasValue)
		{
			Map item = lastInspect.Value.Map;
			if (item != null && item.uniqueID == mapId)
			{
				lastInspect = null;
			}
		}
		if (_lastPublishedMapId == mapId)
		{
			_lastPublishedMapId = int.MinValue;
		}
		SectorIntegrityReconciler.Shared.NotifyMapRemoved(mapId);
		ShortDisconnectReplayService.Shared.NotifyHostMapTopologyChanged(ResolveCurrentSingleMapId());
	}

	internal void DiscardPendingForAddedMapBeforeIncrementalSnapshot(int addedMapId)
	{
		NotifyMapRemoved(addedMapId);
		_pendingMapSubstates.Remove((-1, MapSubstateKind.WorldObjects));
	}

	private void RecordReliableQueueOverflow(string queueName, int cap)
	{
		ReliableQueueOverflows++;
		MirrorWorldBootstrap.ResyncAllReadyPeers();
		if (ReliableQueueOverflows <= 4 || ReliableQueueOverflows % 256 == 0)
		{
			Log.Warning($"[RimCoop.Sync.Host] Reliable pending queue '{queueName}' reached cap={cap} (totalOverflows={ReliableQueueOverflows}).");
		}
	}

	public void FlushFrame(long nowMs)
	{
		FlushFrame(nowMs, drainLifecycle: false);
	}

	internal void FlushBeforeSnapshot(long nowMs)
	{
		FlushFrame(nowMs, drainLifecycle: true);
	}

	internal void FlushForReplayResume(long nowMs)
	{
		if (!ShouldPublish || Current.Game == null)
		{
			return;
		}
		FlushFrame(nowMs, drainLifecycle: false);
		if (_pendingRefreshes.Count > 0)
		{
			FlushThingRefreshes(Array.Empty<AuthenticatedPeer>(), RimCoopSession.HostEpoch, _pendingRefreshes.Count);
		}
	}

	internal void ForceImmediateTickAndPoseFlush(long nowMs)
	{
		_lastTickFlushMs = 0;
		_forcePoseFlush = true;
		FlushFrame(nowMs, drainLifecycle: false);
	}

	internal (bool Sent, int ExtraBytes) TrySendOnePassCatchupRepairs(
		int peerId,
		Map hostMap,
		IReadOnlyList<EntityIntegrityDiff> diffs,
		long nowMs)
	{
		if (!RimCoopSession.IsHost || hostMap == null || hostMap.Disposed || diffs.Count == 0)
		{
			return (false, 0);
		}
		long epoch = RimCoopSession.HostEpoch;
		var framesToSend = new List<byte[]>(diffs.Count);
		var rawPayloads = new List<(int ThingId, byte[] Raw, ulong Hash)>(diffs.Count);
		int totalPayloadBytes = 0;
		for (int i = 0; i < diffs.Count; i++)
		{
			Thing? thing = diffs[i].HostThing;
			if (thing == null || !thing.Spawned || thing.Map != hostMap)
			{
				return (false, 0);
			}
			if (!ThingScribeSerializer.TrySerializeThing(thing, out string xml))
			{
				return (false, 0);
			}
			var msg = new ThingScribeMessage(
				epoch,
				hostMap.uniqueID,
				thing.thingIDNumber,
				(short)thing.Position.x,
				(short)thing.Position.z,
				thing.Rotation.AsByte,
				xml);
			byte[] raw = SyncWireCodec.EncodeThingScribe(msg);
			totalPayloadBytes += raw.Length;
			if (totalPayloadBytes > ShortDisconnectReplayService.MaxCatchupRepairPayloadBytes)
			{
			return (false, 0);
			}
			rawPayloads.Add((thing.thingIDNumber, raw, ComputeFnv1a64(xml)));
			}

			SyncHostReplayWorldBinding();
			for (int i = 0; i < rawPayloads.Count; i++)
			{
				var item = rawPayloads[i];
				long seq = ShortDisconnectReplayService.Shared.AppendHostStateFrame(
					PacketType.ThingRefreshScribe,
					hostMap.uniqueID,
					item.Raw,
					nowMs);
				SectorIntegrityReconciler.Shared.RecordAuthoritativeEntityMutation(hostMap.uniqueID, item.ThingId, seq);
				// Do NOT overwrite shared _lastRefreshHash during a single-peer catchup repair:
				// other already-ready peers have not received this targeted ResumeFrame, so preserving
				// the shared dirty baseline ensures normal multi-peer refreshes are never suppressed.
			}

			// Advance contiguous watermark on any other already-ready peers so their sequence baseline stays current.
			// The catching-up peer itself receives these contiguous journal frames via CatchupPhase.SendingRepairFrames
			// inside ShortDisconnectReplayService.PumpSingleSession before EncodeVerifyRequest(isRepairReverify: true).
			if (rawPayloads.Count > 0)
			{
				var peersSnapshot = RimCoopSession.GetAuthenticatedPeersSnapshot();
				if (peersSnapshot.Count > 1)
				{
					byte[] watermark = ShortDisconnectReplayService.Shared.EncodeHostWatermark();
					for (int i = 0; i < peersSnapshot.Count; i++)
					{
						int otherId = peersSnapshot[i].PeerId;
						if (otherId != peerId && MirrorWorldBootstrap.IsPeerReady(otherId))
						{
							RimCoopSession.TrySendToPeer(otherId, PacketType.ReplayResumeSync, watermark, dropIfFull: false);
						}
					}
				}
			}
			return (rawPayloads.Count > 0, 0);
	}

	internal void NotifySnapshotStarted()
	{
		_mapVisuals.Invalidate();
		_caravanPoseBaselinePending = true;
		foreach (var (key, pawnPoseEntry2) in _lastPawnPoses)
		{
			if (pawnPoseEntry2.Visual != default(PawnRenderInputs))
			{
				_lastPawnPoses.Remove(key);
			}
		}
		if (!string.IsNullOrEmpty(_latestPolledPassiveModHuds) || !string.IsNullOrEmpty(_lastPublishedPassiveModHuds))
		{
			_lastPublishedPassiveModHuds = null;
			_pendingMapSubstates.Add((-1, MapSubstateKind.ModComponents));
		}
		_forcePoseFlush = true;
	}

	public void RequestImmediateFlush()
	{
	RequestImmediateFlushAt(NetClock.NowMs);
	}

	internal void RequestImmediateFlushAt(long nowMs)
	{
	 if (ShouldPublish)
	 {
	  _lastReferenceSigPollMs = 0L;
	  int curTick = (Current.Game?.tickManager?.TicksGame).GetValueOrDefault();
	  // Coalesce multiple RequestImmediateFlush calls within the same <= 1ms frame slice (PERF-11),
	 // while never letting periodic 33ms background pose flushes suppress an explicit player-command pose/substate flush.
	  if (_lastImmediatePoseFlushMs == 0L ||
	     curTick != _lastImmediatePoseHostTick ||
	     nowMs - _lastImmediatePoseFlushMs >= 2L)
	 {
					_forcePoseFlush = true;
					_lastImmediatePoseFlushMs = nowMs;
					_lastImmediatePoseHostTick = curTick;
					_lastCoreSubstatePollMs = 0L;
				}
				FlushFrame(nowMs, drainLifecycle: false);
			}
		}

	private const int MaxLifecycleDespawnsPerWorldEvent = 64;
	private const int MaxLifecycleSpawnsPerWorldEvent = 16;
	private const int MaxLifecycleRefreshesPerWorldEvent = 32;

	internal void FlushPendingLifecycleBeforeWorldEvent()
	{
		if (_isFlushingLifecycle || !ShouldPublish || Current.Game == null)
		{
			return;
		}
		_isFlushingLifecycle = true;
		try
		{
			IReadOnlyList<AuthenticatedPeer> authenticatedPeersSnapshot = RimCoopSession.GetAuthenticatedPeersSnapshot();
			if (authenticatedPeersSnapshot.Count == 0)
			{
				return;
			}
			List<AuthenticatedPeer> list = new List<AuthenticatedPeer>(authenticatedPeersSnapshot.Count);
			for (int i = 0; i < authenticatedPeersSnapshot.Count; i++)
			{
				if (MirrorWorldBootstrap.CanPublish(authenticatedPeersSnapshot[i].PeerId))
				{
					list.Add(authenticatedPeersSnapshot[i]);
				}
			}
			if (list.Count != 0)
			{
				long hostEpoch = RimCoopSession.HostEpoch;
				long started = Stopwatch.GetTimestamp();
				CoalescePendingRefreshesForWorldEvent();
				FlushThingDespawns(list, Math.Min(_pendingDespawns.Count, MaxLifecycleDespawnsPerWorldEvent));
				if (PublishReferences(list, hostEpoch))
				{
					FlushThingSpawns(list, hostEpoch, Math.Min(_pendingSpawns.Count, MaxLifecycleSpawnsPerWorldEvent));
					if (_pendingRefreshes.Count > 0)
					{
						DrainRefreshes(list, hostEpoch, Math.Min(_pendingRefreshes.Count, MaxLifecycleRefreshesPerWorldEvent), started);
					}
				}
			}
		}
		finally
		{
			_isFlushingLifecycle = false;
		}
	}

	private void CoalescePendingRefreshesForWorldEvent()
	{
		if (_pendingRefreshes.Count == 0 || (_pendingDespawns.Count == 0 && _pendingSpawns.Count == 0))
		{
			return;
		}

		HashSet<(int MapId, int ThingId)>? superseded = null;
		foreach (var despawn in _pendingDespawns)
		{
			(superseded ??= new HashSet<(int, int)>()).Add((despawn.MapId, despawn.ThingId));
		}
		foreach (var spawn in _pendingSpawns)
		{
			if (spawn.Thing != null)
			{
				(superseded ??= new HashSet<(int, int)>()).Add((spawn.MapId, spawn.Thing.thingIDNumber));
			}
		}
		if (superseded == null || superseded.Count == 0)
		{
			return;
		}

		int originalCount = _pendingRefreshes.Count;
		for (int i = 0; i < originalCount; i++)
		{
			var item = _pendingRefreshes.Dequeue();
			var key = (item.MapId, item.Thing?.thingIDNumber ?? -1);
			if (superseded.Contains(key))
			{
				_pendingRefreshKeys.Remove(key);
				_cachedDirtyScanXml.Remove(key);
				RefreshesDeduplicated++;
				continue;
			}
			_pendingRefreshes.Enqueue(item);
		}
	}

	private void FlushFrame(long nowMs, bool drainLifecycle)
	{
		if (!ShouldPublish || Current.Game == null)
		{
			return;
		}
		SyncHostReplayWorldBinding();
		_publishPeersScratch.Clear();
		_readyPeersScratch.Clear();
		_readyVisualPeersScratch.Clear();
		IReadOnlyList<AuthenticatedPeer> authenticatedPeersSnapshot = RimCoopSession.GetAuthenticatedPeersSnapshot();
		for (int i = 0; i < authenticatedPeersSnapshot.Count; i++)
		{
			AuthenticatedPeer peer = authenticatedPeersSnapshot[i];
			if (MirrorWorldBootstrap.CanPublish(peer.PeerId))
			{
				_publishPeersScratch.Add(peer);
				if (MirrorWorldBootstrap.IsPeerReady(peer.PeerId))
				{
					_readyVisualPeersScratch.Add(peer);
				}
			}
			if (MirrorWorldBootstrap.CanControl(peer.PeerId))
			{
				_readyPeersScratch.Add(peer);
			}
		}
		bool hasResumeWindow = !drainLifecycle && ShortDisconnectReplayService.Shared.HasActiveResumeWindow(nowMs);
		if (_publishPeersScratch.Count == 0 && !hasResumeWindow)
		{
			if (drainLifecycle)
			{
				ResetPublisher(newWorld: false);
			}
			return;
		}
		long timestamp = Stopwatch.GetTimestamp();
		long hostEpoch = RimCoopSession.HostEpoch;
		int pawnCountForBudget = CountSpawnedPawns();
		CurrentBudget = _budgetController.Evaluate(new LoadTelemetrySample(
		NowMs: nowMs,
		 PawnCount: pawnCountForBudget,
		 MainThreadSyncMs: LastPublishMs,
		 ActualTps: double.NaN,
		 TargetTps: double.NaN,
		OldestBacklogAgeMs: _pendingRefreshes.Count > 0 ? Math.Min(2000L, _pendingRefreshes.Count * 15L) : 0L,
		MaxHealthyPeerQueuedBytes: -1L,
		SlowPeerCount: _lastFlushCongestedPeerCount,
		TotalPeerCount: _publishPeersScratch.Count,
		HasMetrics: LastPublishMs > 0.0));
		_mapVisuals.Draws.SampleIntervalMs = CurrentBudget.MapDrawIntervalMs;
		if (_readyVisualPeersScratch.Count > 0)
		{
		FlushTickSync(_readyVisualPeersScratch, hostEpoch, nowMs);
		}
		FlushThingDespawns(_publishPeersScratch, drainLifecycle ? _pendingDespawns.Count : 64);
		if (PublishReferences(_publishPeersScratch, hostEpoch, nowMs, drainLifecycle))
		{
		FlushThingSpawns(_publishPeersScratch, hostEpoch, drainLifecycle ? _pendingSpawns.Count : 16);
		if (_publishPeersScratch.Count > 0)
		{
		CurrentPoseIntervalMs = CurrentBudget.PoseIntervalMs;
		if (_forcePoseFlush || nowMs - _lastPoseFlushMs >= CurrentPoseIntervalMs)
		 {
		  _immediatePoseReliable = _forcePoseFlush;
		  _forcePoseFlush = false;
		 _lastPoseFlushMs = nowMs;
		  long timestamp4 = Stopwatch.GetTimestamp();
		  try
		  {
		  FlushPawnPoses(_publishPeersScratch, hostEpoch);
		 }
		 finally
		  {
		   _immediatePoseReliable = false;
		  }
		  LastPoseMs = Stopwatch.GetElapsedTime(timestamp4).TotalMilliseconds;
		 }
		}
		if (!drainLifecycle)
		{
		 ScanModThingsForDirtyState(nowMs);
		 ScanCoreVisualThingsForDirtyState(nowMs);
		}
		if (drainLifecycle)
		{
		 FlushThingRefreshes(_publishPeersScratch, hostEpoch, _pendingRefreshes.Count);
		}
		else if (_pendingRefreshes.Count != 0)
		{
		 long timestamp2 = Stopwatch.GetTimestamp();
		 DrainRefreshes(_publishPeersScratch, hostEpoch, CurrentBudget.RefreshBatchLimit, timestamp2);
		 LastRefreshMs = Stopwatch.GetElapsedTime(timestamp2).TotalMilliseconds;
		}
		long timestamp3 = Stopwatch.GetTimestamp();
		PollCoreSubstateVersions(nowMs, _publishPeersScratch, drainLifecycle);
		CheckMovingWorldObjects(nowMs);
		CheckStatefulModComponents(nowMs, drainLifecycle);
		FlushMapSubstates(_publishPeersScratch, hostEpoch, nowMs, drainLifecycle);
		LastSubstateMs = Stopwatch.GetElapsedTime(timestamp3).TotalMilliseconds;
		if (!drainLifecycle && _caravanPoseBaselinePending && _publishPeersScratch.Count > 0)
		{
		FlushCaravanPoseBaseline(_publishPeersScratch, hostEpoch);
		}
		FlushGridDeltas(_publishPeersScratch, hostEpoch);
		FlushDesignationDeltas(_publishPeersScratch, hostEpoch);
		if (_publishPeersScratch.Count > 0)
		{
		if (!drainLifecycle)
						{
							PollWorkProgressBars(nowMs);
						}
					FlushVisualEvents(_publishPeersScratch, hostEpoch);
					if (!drainLifecycle && _readyVisualPeersScratch.Count > 0)
					{
						_mapVisuals.Flush(_readyVisualPeersScratch, hostEpoch, nowMs);
					}
				}
			if (!drainLifecycle && _readyPeersScratch.Count > 0)
			{
				SectorIntegrityReconciler.Shared.TickHostProbes(
					nowMs,
					hostEpoch,
					MirrorWorldBootstrap.CurrentWorldRevision,
					ShortDisconnectReplayService.Shared.CurrentHostStateSeq,
					_readyPeersScratch,
					static (pid, pt, bytes) => RimCoopSession.TrySendToPeer(pid, pt, bytes, dropIfFull: true));
			}
			LastPublishMs = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
		}
	}

	internal static byte ComputeEffectiveSyncedTimeSpeed(TimeSpeed curTimeSpeed, bool isEffectivelyPaused, bool forcedNormalSpeed = false)
	{
		if (isEffectivelyPaused)
		{
			return 0;
		}
		if (forcedNormalSpeed && (int)curTimeSpeed > 1)
		{
			return 1;
		}
		return (byte)curTimeSpeed;
	}

	internal void SendCurrentTickSyncToPeer(int peerId)
	{
		TickManager tickManager = Current.Game?.tickManager;
		if (!ShouldPublish || tickManager == null || peerId <= 0)
		{
			return;
		}
		TimeSlower slower = tickManager.slower;
		bool forcedNormalSpeed = slower != null && slower.ForcedNormalSpeed && tickManager.TickRateMultiplier <= 1.05f;
		byte b = ComputeEffectiveSyncedTimeSpeed(tickManager.CurTimeSpeed, tickManager.Paused, forcedNormalSpeed);
		int num = Current.Game.CurrentMap?.uniqueID ?? (-1);
		byte[] payload = SyncWireCodec.EncodeTickSync(new TickSyncMessage(RimCoopSession.HostEpoch, tickManager.TicksGame, b, num));
		RimCoopSession.TrySendToPeer(peerId, PacketType.TickSync, payload, dropIfFull: true);
	}

	private void FlushTickSync(IReadOnlyList<AuthenticatedPeer> peers, long epoch, long nowMs)
	{
		TickManager tickManager = Current.Game.tickManager;
		if (tickManager != null)
		{
			int ticksGame = tickManager.TicksGame;
			TimeSlower slower = tickManager.slower;
			bool forcedNormalSpeed = slower != null && slower.ForcedNormalSpeed && tickManager.TickRateMultiplier <= 1.05f;
			byte b = ComputeEffectiveSyncedTimeSpeed(tickManager.CurTimeSpeed, tickManager.Paused, forcedNormalSpeed);
			int num = Current.Game.CurrentMap?.uniqueID ?? (-1);
			if (ticksGame != _lastPublishedTick || b != _lastPublishedSpeed || num != _lastPublishedMapId || nowMs - _lastTickFlushMs >= 250)
			{
				_lastPublishedTick = ticksGame;
				_lastPublishedSpeed = b;
				_lastPublishedMapId = num;
				_lastTickFlushMs = nowMs;
				byte[] payload = SyncWireCodec.EncodeTickSync(new TickSyncMessage(epoch, ticksGame, b, num));
				Broadcast(peers, PacketType.TickSync, payload, dropIfFull: true);
			}
		}
	}

	private static void Broadcast(IReadOnlyList<AuthenticatedPeer> peers, PacketType type, byte[] payload, bool dropIfFull)
	{
		BroadcastCount(peers, type, payload, dropIfFull);
	}

	internal static byte[]? RecordStatePacketInReplayJournal(
	 PacketType type,
	byte[] payload,
	int peerCount,
	long nowMs,
	out bool recordedInJournal)
	{
	recordedInJournal = false;
	if (!ShortDisconnectReplayService.IsReplayableStatePacket(type) ||
	(peerCount <= 0 && !ShortDisconnectReplayService.Shared.HasActiveResumeWindow(nowMs)))
	{
	return null;
	}
	SyncHostReplayWorldBinding();
	int packetMapId = ExtractPacketMapId(type, payload);
	long seq = ShortDisconnectReplayService.Shared.AppendHostStateFrame(type, packetMapId, payload, nowMs);
	recordedInJournal = true;
	if (TryExtractPacketEntityTarget(type, payload, out int entityMapId, out int entityThingId))
	{
	SectorIntegrityReconciler.Shared.RecordAuthoritativeEntityMutation(entityMapId, entityThingId, seq);
	}
			return peerCount > 0 ? ShortDisconnectReplayService.Shared.EncodeHostWatermark() : null;
		}

		private static int BroadcastCount(IReadOnlyList<AuthenticatedPeer> peers, PacketType type, byte[] payload, bool dropIfFull)
		{
			long nowMs = Environment.TickCount64;
			bool recordedInJournal = false;
			byte[]? watermark = !dropIfFull
				? RecordStatePacketInReplayJournal(type, payload, peers.Count, nowMs, out recordedInJournal)
				: null;

		int num = 0;
		for (int i = 0; i < peers.Count; i++)
		{
		int peerId = peers[i].PeerId;
		if (RimCoopSession.TrySendToPeer(peerId, type, payload, dropIfFull))
		{
		if (watermark != null && MirrorWorldBootstrap.IsPeerReady(peerId))
		{
		RimCoopSession.TrySendToPeer(peerId, PacketType.ReplayResumeSync, watermark, dropIfFull: false);
		}
		num++;
		}
		else if (!dropIfFull)
		{
		RimCoopSession.HostServer?.DisconnectPeer(peerId);
		}
		}
		return num == 0 && peers.Count == 0 && recordedInJournal ? 1 : num;
	}

	private static int ExtractPacketMapId(PacketType type, ReadOnlySpan<byte> payload)
	{
		if (payload.Length >= 12 &&
			type is PacketType.ThingSpawnScribe
				or PacketType.ThingRefreshScribe
				or PacketType.ThingDespawn
				or PacketType.PawnInspectSync
				or PacketType.GridDelta
				or PacketType.DesignationDelta
				or PacketType.MapSubstateScribe)
		{
			return System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4));
		}
		return Current.Game?.CurrentMap?.uniqueID ?? (-1);
	}

	private static bool TryExtractPacketEntityTarget(PacketType type, ReadOnlySpan<byte> payload, out int mapId, out int thingId)
	{
		if (payload.Length >= 16 &&
			type is PacketType.ThingSpawnScribe
				or PacketType.ThingRefreshScribe
				or PacketType.ThingDespawn
				or PacketType.PawnInspectSync)
		{
			mapId = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4));
			thingId = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(12, 4));
			return mapId >= 0 && thingId >= 0;
		}
		mapId = -1;
		thingId = -1;
		return false;
	}

	private static Map? FindMapById(int mapId)
	{
		return EntityLookup.FindMap(mapId);
	}

	private static Thing? FindThingById(Map map, int thingId)
	{
		return EntityLookup.FindThingOnMap(map, thingId);
	}
}
