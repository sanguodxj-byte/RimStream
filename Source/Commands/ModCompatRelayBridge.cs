using System.Collections;
using System.Reflection;
using System.Text;
using System.Xml;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Minimal soft-reflection registration table for third-party systems that intentionally construct
/// closed parallel subsystems outside RimWorld's native abstractions (e.g., non-Verb <c>Vehicles.VehicleTurret</c>
/// sub-objects, frame-polled <c>Input.GetKeyDown</c> hotkey components, or custom global HUD narrator overlays),
/// PLUS engine-wide universal data-layer hooks (<c>CompColorable.SetColor</c>).
/// </summary>
public static class ModCompatRelayBridge
{
    private static bool _patched;

    // Cached Vehicle Framework reflection handles (resolved only if Vehicles.dll is loaded).
    // ARCH-U23: VehicleTurret action targets now use UniversalActionRelay's generic ThingSubObject codec.
    private static Type? _vehiclePawnType;
    private static MethodInfo? _vehicleFormingStartMethod;
    private static MethodInfo? _vehicleFormingStart7Method;
    private static MethodInfo? _vehicleExitMapCreateMethod;
    private static Type? _vehicleDefType;
    private static PropertyInfo? _vehicleDefProp;
    private static PropertyInfo? _vehicleHandlersProp;
    private static MethodInfo? _vehicleAddOrTransferMethod;
    private static FieldInfo? _assignedSeatsField;
    private static PropertyInfo? _allAssignmentsProp;
    private static MethodInfo? _clearAssignmentsMethod;
    private static MethodInfo? _setAssignmentMethod;
    private static ConstructorInfo? _assignedSeatCtor;
    private static FieldInfo? _assignedSeatPawnField;
    private static FieldInfo? _assignedSeatHandlerField;
    private static FieldInfo? _handlerRoleField;
    private static FieldInfo? _handlerVehicleField;
    private static MethodInfo? _handlerCanOperateMethod;
    private static PropertyInfo? _handlerSlotsAvailableProp;
    private static FieldInfo? _roleKeyField;
    private static FieldInfo? _roleHandlingTypesField;
    private static MethodInfo? _boardAllAssignedPawnsMethod;
    private static MethodInfo? _bestExitTileMethod;
    private static MethodInfo? _randomBestExitTileMethod;
    private static FieldInfo? _formationCaravanField;
    private static PropertyInfo? _formationDialogProp;
    private static PropertyInfo? _formationMapProp;
    private static MethodInfo? _formationRecacheMethod;
    private static FieldInfo? _vehicleCaravanPatherField;
    private static MethodInfo? _vehiclePatherStartPathMethod;
    private static FieldInfo? _giddyUpIsMountedField;
    private static MethodInfo? _giddyUpGetExtendedPawnDataMethod;
    private static PropertyInfo? _giddyUpMountProperty;
    private static readonly FieldInfo? VanillaCaravanPatherCaravanField =
        AccessTools.Field(typeof(Caravan_PathFollower), "caravan");

    private static readonly StructVisualAdapterSpec IsekaiCreaturesVfxSpec = new(
        ChannelId: 2,
        Version: 1,
        CollectionField: "_puffs",
        PositionField: "pos",
        ScaleField: "scale",
        StartTimeField: "startTick",
        UsesRealtimeSeconds: false,
        AppearanceField: "effect",
        RegistryTypeFullName: "IsekaiCreatures.Vfx.IsekaiVfxRegistry");

    private static readonly StructVisualAdapterSpec IsekaiLevelingVfxSpec = new(
        ChannelId: 3,
        Version: 1,
        CollectionField: "active",
        PositionField: "pos",
        ScaleField: "radius",
        StartTimeField: "start",
        UsesRealtimeSeconds: true,
        AppearanceField: "color");

    internal const string AManaOdysseyAdapterId = "AManaOdyssey";
    private const string DisableAdaptersEnvVar = "RIMCOOP_DISABLE_ADAPTERS";

    internal enum OptionalAdapterState { NotPresent, Disabled, Active }

    internal sealed record OptionalAdapterRegistration(
        string AdapterId,
        string TargetAssembly,
        string OwnerBridge,
        string[] Dependencies,
        string[] FallbackBehavior,
        string MigrationCondition);

    // Registry of all dedicated soft-reflection bridges and their isolation / migration metadata (T6-10b).
    internal static readonly OptionalAdapterRegistration[] OptionalAdapters =
    [
        new(
            AManaOdysseyAdapterId,
            "AManaOdyssey",
            "ManaInteractionBridge / ManaRecipeCodec / ManaTargetPreview / ManaPresentationAdapter / ManaVisualAdapter",
            ["HostInteractionBus", "DynamicDefinitionLifecycle", "UniversalConfigDialogRelay", "MapVisualRegistry", "TargetVisualBridge"],
            ["Skip AManaOdyssey previews/visuals/transactions", "Keep generic action, scribe, and map sync active", "Degrade unsupported custom windows and commands safely"],
            "Physically move ManaTargetPreview.cs and ManaVisualAdapter.cs alongside Mana* files into Source/Adapters/AManaOdyssey/ once outside-lock window opens; keep zero reverse dependencies and zero dedicated Harmony hooks"),
        new(
            "VehicleFramework",
            "Vehicles",
            "ModCompatRelayBridge.ApplyVehicleFrameworkBridge",
            ["UniversalActionRelay", "ColonyDialogAndCaravanSync", "ThingSubObject codec"],
            ["Skip VehiclePawn/VehicleTurret/VehicleCaravan specialized hooks", "Fall back to generic Thing/Pawn sync"],
            "Migrate remaining VehicleCaravan formation/exit reflection once generic CaravanFormation transaction hook covers custom seat assignment"),
        new(
            "GiantCreatureFramework",
            "GiantCreatureFramework",
            "ModCompatRelayBridge.ApplyGiantCreatureFrameworkBridge",
            ["UniversalActionRelay", "RigPoseBridge"],
            ["Skip cockpit/provisions direct actions and rig pose replication", "Keep base Pawn rendering and inventory sync"],
            "Retire direct action entries when ITab/Comp actions are fully covered by generic ThingComp intent relay"),
        new(
            "NivarianStarryRoad",
            "NivarianStarryRoad",
            "ModCompatRelayBridge.ApplyNivarianStarryRoadBridge",
            ["UniversalActionRelay"],
            ["Skip subtitle broadcast relay; keep local dialogue playback"],
            "Replace with generic narrator broadcast capability tag when declared by mod or SDK"),
        new(
            "CharacterStudio",
            "CharacterStudio",
            "ModCompatRelayBridge.ApplyCharacterStudioHotkeyBridge",
            ["UniversalActionRelay.RegisterSelectedPawnSlotAction"],
            ["Skip Q/E/T/F/Z/X/C/V slot cast relay"],
            "Retire when generic selected-pawn hotkey registration moves to ModCapabilityScanner/SDK"),
        new(
            "FluffyWorkTab",
            "WorkTab",
            "ModCompatRelayBridge.ApplyFluffyWorkTabBridge",
            ["UniversalActionRelay"],
            ["Fall back to periodic Pawn_WorkSettings sync"],
            "Retire once generic WorkGiver priority delta covers hourly schedules"),
        new(
            "VanillaExpanded",
            "VFECore / VanillaPsycastsExpanded / PipeSystem",
            "VanillaExpandedCompatBridge",
            ["UniversalActionRelay", "WindowAction"],
            ["Skip specialized ability/pipe/psyring hooks; keep generic comp sync"],
            "Split per-framework adapters into optional adapter directory once T6-10a physical move is unlocked"),
        new(
            "RimTalk",
            "RimTalk",
            "RimTalkCompatBridge",
            ["UniversalActionRelay", "HostServiceExchange"],
            ["Skip RimTalk dialogue/LLM bridge; keep standard colonist interaction"],
            "Isolate into optional adapter folder behind the same enable/disable toggle"),
        new(
            "SustainedSound",
            "Engine / Mod Sustainers",
            "SustainedSoundMirrorBridge",
            ["Harmony", "MapVisualRegistry"],
            ["Skip mirrored sustained sound lifecycles"],
            "Keep as shared presentation bridge once generic audio channel lifecycle (T6-09) completes"),
        new(
            "IsekaiVfx",
            "IsekaiCreatures / IsekaiLeveling",
            "BurstVisualAdapter via MapVisualRegistry",
            ["MapVisualRegistry", "ClientVisualTicker"],
            ["Skip optional burst/aura VFX projection"],
            "Uses declarative StructVisualAdapterSpec config; move spec entries to optional adapter directory once T6-10a physical move is unlocked"),
        new(
            "GiddyUp",
            "GiddyUp",
            "ModCompatRelayBridge.ApplyGiddyUpMirrorNullMountGuard",
            ["Harmony", "MirrorWorldBootstrap"],
            ["Skip GiddyUp StatPart_Riding null-mount guard on Mirror Clients"],
            "Retire when GiddyUp guards null Mount in StatPart_Riding or generic StatPart mirror guard replaces it"),
        new(
            "PerspectiveShift",
            "PerspectiveShift",
            "ModCompatRelayBridge.ApplyPerspectiveShiftBridge",
            ["PeerPossessionRegistry", "DeclarativeStaticPossessionProvider", "UniversalDirectMotionRelay", "UniversalDirectCombatAndJobRelay", "UniversalContainerMutationRelay"],
            ["Skip multi-peer static State.Avatar rotation; fall back to generic direct-motion and container relays"],
            "Retire declarative StaticPossessionBindingSpec entry when mod adopts native multi-peer Avatar slots or ModCapabilityScanner static-possession tag")
    ];

    private static readonly Dictionary<string, bool> AdapterOverridesForTest = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, OptionalAdapterState> AdapterStates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object AdapterStateLock = new();

    internal static bool IsOptionalAdapterEnabled(string adapterId)
    {
        if (string.IsNullOrWhiteSpace(adapterId)) return true;
        lock (AdapterStateLock)
        {
            if (AdapterOverridesForTest.TryGetValue(adapterId, out bool over))
                return over;
        }
        string? raw = Environment.GetEnvironmentVariable(DisableAdaptersEnvVar);
        if (string.IsNullOrWhiteSpace(raw)) return true;
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part == "*" || string.Equals(part, adapterId, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    internal static void SetOptionalAdapterEnabledForTest(string adapterId, bool? enabled)
    {
        lock (AdapterStateLock)
        {
            if (enabled.HasValue) AdapterOverridesForTest[adapterId] = enabled.Value;
            else AdapterOverridesForTest.Remove(adapterId);
        }
    }

    internal static void ResetOptionalAdapterStateForTest()
    {
        lock (AdapterStateLock)
        {
            AdapterOverridesForTest.Clear();
            AdapterStates.Clear();
        }
    }

    internal static OptionalAdapterState GetOptionalAdapterState(string adapterId)
    {
        lock (AdapterStateLock)
            return AdapterStates.TryGetValue(adapterId, out var state) ? state : OptionalAdapterState.NotPresent;
    }

    private static void SetAdapterState(string adapterId, OptionalAdapterState state)
    {
        lock (AdapterStateLock)
            AdapterStates[adapterId] = state;
    }

    internal static OptionalAdapterState TryApplyOptionalAdapter(string adapterId, bool targetPresent, Action apply)
    {
        if (!targetPresent)
        {
            SetAdapterState(adapterId, OptionalAdapterState.NotPresent);
            return OptionalAdapterState.NotPresent;
        }
        if (!IsOptionalAdapterEnabled(adapterId))
        {
            SetAdapterState(adapterId, OptionalAdapterState.Disabled);
            Log.Message($"[RimCoop.ModCompat] Optional adapter '{adapterId}' is disabled; generic sync remains active and adapter-specific hooks are skipped.");
            return OptionalAdapterState.Disabled;
        }
        apply();
        SetAdapterState(adapterId, OptionalAdapterState.Active);
        return OptionalAdapterState.Active;
    }

    internal static OptionalAdapterState ApplyAManaOdysseyAdapter(Assembly? mana) =>
        TryApplyOptionalAdapter(AManaOdysseyAdapterId, mana != null, () =>
        {
            if (!TargetVisualBridge.Register(new ManaTargetPreview(mana!)))
                Log.Warning("[RimCoop.ModCompat] Duplicate target preview provider or channel for AManaOdyssey.");
            MapVisualRegistry.Bind("AManaOdyssey", "ManaOdyssey.Vfx.MapComponent_Vfx", type => new ManaVisualAdapter(type));
            ManaInteractionBridge.Bind(mana!);
            MapVisualRegistry.Bind("AManaOdyssey", "ManaOdyssey.MapComponent_ManaCast", type =>
            {
                var adapter = new ManaPresentationAdapter(type);
                adapter.BindControls();
                return adapter;
            });
        });

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        var loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();
        Assembly? FindLoadedAssembly(string name) =>
            loadedAssemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, name, StringComparison.Ordinal));

        bool hasVehicle = GenTypes.GetTypeInAnyAssembly("Vehicles.VehiclePawn") != null ||
                          GenTypes.GetTypeInAnyAssembly("Vehicles.CompVehicleTurrets") != null ||
                          GenTypes.GetTypeInAnyAssembly("Vehicles.VehicleTurret") != null;
        TryApplyOptionalAdapter("VehicleFramework", hasVehicle, () => ApplyVehicleFrameworkBridge(harmony));

        bool hasGiantCreature = FindLoadedAssembly("GiantCreatureFramework") != null ||
                                GenTypes.GetTypeInAnyAssembly("GiantCreatureFramework.CompGiantCockpit") != null ||
                                GenTypes.GetTypeInAnyAssembly("GiantCreatureFramework.GiantCrewProvisionsUtility") != null;
        TryApplyOptionalAdapter("GiantCreatureFramework", hasGiantCreature, ApplyGiantCreatureFrameworkBridge);

        ApplyAManaOdysseyAdapter(FindLoadedAssembly("AManaOdyssey"));

        bool hasIsekaiCreatures = FindLoadedAssembly("IsekaiCreatures") != null;
        bool hasIsekaiLeveling = FindLoadedAssembly("IsekaiLeveling") != null;
        TryApplyOptionalAdapter("IsekaiVfx", hasIsekaiCreatures || hasIsekaiLeveling, () =>
        {
            if (hasIsekaiCreatures)
                MapVisualRegistry.Bind("IsekaiCreatures", "IsekaiCreatures.Vfx.IsekaiVfxRenderer", type => new BurstVisualAdapter(type, IsekaiCreaturesVfxSpec));
            if (hasIsekaiLeveling)
                MapVisualRegistry.Bind("IsekaiLeveling", "IsekaiLeveling.Effects.AuraPressureFxManager", type => new BurstVisualAdapter(type, IsekaiLevelingVfxSpec));
        });

        TryApplyOptionalAdapter("SustainedSound", targetPresent: true, () => SustainedSoundMirrorBridge.ApplyAll(harmony));

        bool hasNivarian = GenTypes.GetTypeInAnyAssembly("NivarianStarryRoad.NivarianDialogueNarrator") != null;
        TryApplyOptionalAdapter("NivarianStarryRoad", hasNivarian, ApplyNivarianStarryRoadBridge);

        bool hasCharStudio = GenTypes.GetTypeInAnyAssembly("CharacterStudio.Abilities.AbilityHotkeyRuntimeComponent") != null;
        TryApplyOptionalAdapter("CharacterStudio", hasCharStudio, ApplyCharacterStudioHotkeyBridge);

        bool hasFluffyWorkTab = GenTypes.GetTypeInAnyAssembly("WorkTab.Pawn_Extensions") != null;
        TryApplyOptionalAdapter("FluffyWorkTab", hasFluffyWorkTab, ApplyFluffyWorkTabBridge);

        bool hasVanillaExpanded = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.CompAbilities") != null ||
                                  GenTypes.GetTypeInAnyAssembly("VEF.Abilities.Ability") != null ||
                                  GenTypes.GetTypeInAnyAssembly("PipeSystem.Process") != null ||
                                  GenTypes.GetTypeInAnyAssembly("VanillaPsycastsExpanded.Hediff_PsycastAbilities") != null;
        TryApplyOptionalAdapter("VanillaExpanded", hasVanillaExpanded, () => VanillaExpandedCompatBridge.ApplyAll(harmony));

        bool hasRimTalk = GenTypes.GetTypeInAnyAssembly("RimTalk.Service.TalkService") != null;
        TryApplyOptionalAdapter("RimTalk", hasRimTalk, () => RimTalkCompatBridge.ApplyAll(harmony));

        bool hasGiddyUp = AccessTools.TypeByName("GiddyUp.StatPart_Riding") != null &&
                          AccessTools.TypeByName("GiddyUp.ExtendedDataStorage") != null;
        TryApplyOptionalAdapter("GiddyUp", hasGiddyUp, () => ApplyGiddyUpMirrorNullMountGuard(harmony));

        bool hasPerspectiveShift = AccessTools.TypeByName("PerspectiveShift.State") != null &&
                                   AccessTools.TypeByName("PerspectiveShift.Avatar") != null;
        TryApplyOptionalAdapter("PerspectiveShift", hasPerspectiveShift, () => ApplyPerspectiveShiftBridge(harmony));

        SuppressRenderDrivenTickSchedulers();
    }

    private static void ApplyGiddyUpMirrorNullMountGuard(Harmony harmony)
    {
        var statPartType = AccessTools.TypeByName("GiddyUp.StatPart_Riding");
        var storageType = AccessTools.TypeByName("GiddyUp.ExtendedDataStorage");
        var storageUtilityType = AccessTools.TypeByName("GiddyUp.StorageUtility");
        var extendedPawnDataType = AccessTools.TypeByName("GiddyUp.ExtendedPawnData");
        if (statPartType == null || storageType == null || storageUtilityType == null || extendedPawnDataType == null)
            return;

        var transformValue = AccessTools.DeclaredMethod(statPartType, "TransformValue", new[] { typeof(StatRequest), typeof(float).MakeByRefType() });
        var isMountedField = AccessTools.Field(storageType, "isMounted");
        var getExtendedPawnData = AccessTools.Method(storageUtilityType, "GetExtendedPawnData", new[] { typeof(Pawn) });
        var mountProperty = AccessTools.Property(extendedPawnDataType, "Mount");
        if (transformValue == null || isMountedField == null || getExtendedPawnData == null || mountProperty == null)
            return;

        _giddyUpIsMountedField = isMountedField;
        _giddyUpGetExtendedPawnDataMethod = getExtendedPawnData;
        _giddyUpMountProperty = mountProperty;

        harmony.Patch(
            transformValue,
            prefix: new HarmonyMethod(typeof(ModCompatRelayBridge), nameof(GiddyUp_StatPart_Riding_TransformValue_Prefix)) { priority = Priority.First });
    }

    private static bool GiddyUp_StatPart_Riding_TransformValue_Prefix(StatRequest req)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;

        if (req.Thing is not Pawn pawn)
            return true;

        if (_giddyUpIsMountedField?.GetValue(null) is not HashSet<int> isMounted || !isMounted.Contains(pawn.thingIDNumber))
            return true;

        object? pawnData = _giddyUpGetExtendedPawnDataMethod?.Invoke(null, new object[] { pawn });
        object? mount = pawnData != null ? _giddyUpMountProperty?.GetValue(pawnData) : null;
        if (mount != null)
            return true;

        Log.WarningOnce(
            $"[RimCoop.Mirror] Skipped GiddyUp.StatPart_Riding.TransformValue for pawn '{pawn.LabelShortCap}' ({pawn.thingIDNumber}) because ExtendedDataStorage.isMounted contained its ID while Mount was null.",
            7841399);
        return false;
    }

    internal static List<MethodInfo> SuppressRenderDrivenTickSchedulers(
        Assembly? targetAssemblyOverride = null,
        bool dryRunForTest = false) =>
        RenderSideEffectSuppressor.SuppressRenderDrivenTickSchedulers(targetAssemblyOverride, dryRunForTest);


    private static void ApplyCharacterStudioHotkeyBridge()
    {
        // ARCH-U13: Frame-level Input.GetKeyDown(Q/E/T/F/Z/X/C/V) selected-pawn slot cast relay (1-line declarative hook)
        var hotkeyCompType = GenTypes.GetTypeInAnyAssembly("CharacterStudio.Abilities.AbilityHotkeyRuntimeComponent");
        if (hotkeyCompType == null) return;

        var tryCastSlot = AccessTools.Method(hotkeyCompType, "TryCastForSelectedPawn");
        if (tryCastSlot != null &&
            UniversalActionRelay.RegisterSelectedPawnSlotAction(tryCastSlot, injectHostTicksGameLastArg: true, mode: RelayMode.HostOnly))
        {
            Log.Message("[RimCoop.ModCompat] CharacterStudio selected-pawn hotkey slot relay activated.");
        }
    }

    private static void ApplyFluffyWorkTabBridge()
    {
        // ARCH-U17: Instant zero-latency cell sync for Fluffy Work Tab fine-grained WorkGiverDef / hourly priorities
        var pawnExtType = GenTypes.GetTypeInAnyAssembly("WorkTab.Pawn_Extensions");
        if (pawnExtType == null) return;

        int registered = 0;
        if (UniversalActionRelay.TryRegisterHostOnly(pawnExtType, "SetPriority",
            [typeof(Pawn), typeof(WorkGiverDef), typeof(int), typeof(int), typeof(bool)])) registered++;
        if (UniversalActionRelay.TryRegisterHostOnly(pawnExtType, "SetPriority",
            [typeof(Pawn), typeof(WorkGiverDef), typeof(int), typeof(List<int>)])) registered++;
        if (registered > 0)
            Log.Message($"[RimCoop.ModCompat] Fluffy WorkTab fine-grained priority relay activated ({registered} hooks).");
    }
    private static void ApplyNivarianStarryRoadBridge()
    {
        var narratorType = GenTypes.GetTypeInAnyAssembly("NivarianStarryRoad.NivarianDialogueNarrator");
        if (narratorType == null) return;

        var method = AccessTools.Method(
            narratorType,
            "QueueDialogue",
            new[] { typeof(string), typeof(string), typeof(SoundDef), typeof(int) });
        if (method != null && UniversalActionRelay.Register(method, RelayMode.HostAndBroadcast))
            Log.Message("[RimCoop.ModCompat] NivarianStarryRoad dialogue subtitle relay activated.");
    }

    private static void ApplyGiantCreatureFrameworkBridge()
    {
        RigPoseBridge.Register();
        int registered = 0;
        var cockpitType = GenTypes.GetTypeInAnyAssembly("GiantCreatureFramework.CompGiantCockpit");
        if (cockpitType != null)
        {
            if (UniversalActionRelay.TryRegisterHostOnly(cockpitType, "EjectAll", new[] { typeof(bool) })) registered++;
            if (UniversalActionRelay.TryRegisterHostOnly(cockpitType, "EjectSeat", new[] { typeof(int), typeof(bool) })) registered++;
        }

        // ITab_GiantProvisions direct cargo/consumption actions (Dialog_LoadGiantProvisions is auto-covered by ARCH-U9)
        var provUtilType = GenTypes.GetTypeInAnyAssembly("GiantCreatureFramework.GiantCrewProvisionsUtility");
        if (provUtilType != null)
        {
            if (UniversalActionRelay.TryRegisterHostOnly(provUtilType, "DropAllGiantCargoOnMap", new[] { typeof(Pawn) })) registered++;
            if (UniversalActionRelay.TryRegisterHostOnly(provUtilType, "TryManualConsume", new[] { typeof(Pawn), typeof(Thing) })) registered++;
        }

        if (registered > 0)
            Log.Message($"[RimCoop.ModCompat] GiantCreatureFramework soft relay bridge activated ({registered} hooks).");
    }

    private static void ApplyVehicleFrameworkBridge(Harmony harmony)
    {
        var vehiclePawnType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehiclePawn");
        var compTurretsType = GenTypes.GetTypeInAnyAssembly("Vehicles.CompVehicleTurrets");
        var turretType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehicleTurret");

        if (vehiclePawnType == null && compTurretsType == null && turretType == null)
            return;

        _vehiclePawnType = vehiclePawnType;
        int registered = 0;

        // 1. VehiclePawn embark / disembark / cargo actions (VehiclePawn inherits Pawn -> native Thing codec)
        if (vehiclePawnType != null)
        {
            if (UniversalActionRelay.TryRegisterHostOnly(vehiclePawnType, "BoardPawn", new[] { typeof(Pawn) })) registered++;
            if (UniversalActionRelay.TryRegisterHostOnly(vehiclePawnType, "DisembarkPawn", new[] { typeof(Pawn) })) registered++;
            if (UniversalActionRelay.TryRegisterHostOnly(vehiclePawnType, "DisembarkAll", Type.EmptyTypes)) registered++;
            if (UniversalActionRelay.TryRegisterHostOnly(vehiclePawnType, "DisembarkAllFromInventory", Type.EmptyTypes)) registered++;
            if (UniversalActionRelay.TryRegisterHostOnly(vehiclePawnType, "AddOrTransfer", new[] { typeof(Thing), typeof(int) })) registered++;
        }

        // 2. CompVehicleTurrets deployment toggle (inherits ThingComp -> native ThingComp codec)
        if (compTurretsType != null)
        {
            if (UniversalActionRelay.TryRegisterHostOnly(compTurretsType, "ToggleDeployment", Type.EmptyTypes)) registered++;
        }

        // 3. VehicleTurret targeting & auto-target toggle (ARCH-U23: generic ThingSubObject receiver resolution)
        if (turretType != null)
        {
            registered += BindTurretSubObjectMethods(turretType);
        }

        // 4. MOD-03: VehicleCaravan formation, map exit & world pathing (Vehicles.World.*)
        _vehicleDefType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehicleDef");
        if (vehiclePawnType != null)
        {
            _vehicleDefProp = AccessTools.Property(vehiclePawnType, "VehicleDef");
            _vehicleHandlersProp = AccessTools.Property(vehiclePawnType, "Handlers");
            _vehicleAddOrTransferMethod = AccessTools.Method(vehiclePawnType, "AddOrTransfer", new[] { typeof(Thing), typeof(int) });
        }

        var handlerType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehicleRoleHandler");
        var roleType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehicleRole");
        if (handlerType != null)
        {
            _handlerRoleField = AccessTools.Field(handlerType, "role");
            _handlerVehicleField = AccessTools.Field(handlerType, "vehicle");
            _handlerCanOperateMethod = AccessTools.Method(handlerType, "CanOperateRole", new[] { typeof(Pawn) });
            _handlerSlotsAvailableProp = AccessTools.Property(handlerType, "AreSlotsAvailable");
        }
        if (roleType != null)
        {
            _roleKeyField = AccessTools.Field(roleType, "key");
            _roleHandlingTypesField = AccessTools.Field(roleType, "handlingTypes");
        }

        var assignedSeatType = GenTypes.GetTypeInAnyAssembly("Vehicles.AssignedSeat");
        if (assignedSeatType != null && handlerType != null)
        {
            _assignedSeatCtor = AccessTools.Constructor(assignedSeatType, new[] { typeof(Pawn), handlerType });
            _assignedSeatPawnField = AccessTools.Field(assignedSeatType, "pawn");
            _assignedSeatHandlerField = AccessTools.Field(assignedSeatType, "handler");
        }

        var vehicleAssignmentType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehicleAssignment");
        if (vehicleAssignmentType != null && assignedSeatType != null)
        {
            _allAssignmentsProp = AccessTools.Property(vehicleAssignmentType, "AllAssignments");
            _clearAssignmentsMethod = AccessTools.Method(vehicleAssignmentType, "Clear", Type.EmptyTypes);
            _setAssignmentMethod = AccessTools.Method(vehicleAssignmentType, "SetAssignment", new[] { assignedSeatType });
        }

        var formingUtilType = GenTypes.GetTypeInAnyAssembly("Vehicles.World.VehicleCaravanFormingUtility");
        if (formingUtilType != null)
        {
            foreach (var m in formingUtilType.GetMethods(BindingFlags.Static | BindingFlags.Public))
            {
                if (m.Name != "StartFormingCaravan") continue;
                int pLen = m.GetParameters().Length;
                if (pLen == 5)
                    _vehicleFormingStartMethod = m;
                else if (pLen == 7)
                    _vehicleFormingStart7Method = m;
            }
            if (_vehicleFormingStart7Method != null)
            {
                var parameters = _vehicleFormingStart7Method.GetParameters();
                int meeting = Array.FindIndex(parameters, p => p.Name == "meetingPoint");
                int exit = Array.FindIndex(parameters, p => p.Name == "exitSpot");
                int start = Array.FindIndex(parameters, p => p.Name == "startingTile");
                int dest = Array.FindIndex(parameters, p => p.Name == "destinationTile");
                if (meeting >= 0 && exit >= 0 && start >= 0 && dest >= 0 &&
                    UniversalActionRelay.CaptureMirrorInput(_vehicleFormingStart7Method, (_, args) =>
                    {
                        CaptureFormation((IntVec3)args[meeting]!, (IntVec3)args[exit]!,
                            (PlanetTile)args[start]!, (PlanetTile)args[dest]!);
                        return null;
                    })) registered++;
            }
        }

        var caravanHelperType = GenTypes.GetTypeInAnyAssembly("Vehicles.CaravanHelper");
        if (caravanHelperType != null)
        {
            _assignedSeatsField = AccessTools.Field(caravanHelperType, "assignedSeats");
            _boardAllAssignedPawnsMethod = AccessTools.Method(caravanHelperType, "BoardAllAssignedPawns", Type.EmptyTypes);
            _vehicleExitMapCreateMethod = AccessTools.Method(
                caravanHelperType,
                "ExitMapAndCreateVehicleCaravan",
                new[] { typeof(IEnumerable<Pawn>), typeof(Faction), typeof(PlanetTile), typeof(PlanetTile), typeof(PlanetTile), typeof(bool) });
            foreach (var m in caravanHelperType.GetMethods(BindingFlags.Static | BindingFlags.Public))
            {
                if (m.Name == "BestExitTileToGoTo" && m.GetParameters().Length == 3)
                    _bestExitTileMethod = m;
                else if (m.Name == "RandomBestExitTileFrom" && m.GetParameters().Length == 2)
                    _randomBestExitTileMethod = m;
            }
        }

        var caravanFormationType = GenTypes.GetTypeInAnyAssembly("Vehicles.World.CaravanFormation");
        var formationInfoType = GenTypes.GetTypeInAnyAssembly("Vehicles.World.FormationInfo");
        if (caravanFormationType != null)
        {
            _formationCaravanField = AccessTools.Field(caravanFormationType, "formation");
            var reformInstantly = AccessTools.Method(caravanFormationType, "ReformInstantly", Type.EmptyTypes);
            if (reformInstantly != null)
            {
                if (UniversalActionRelay.CaptureMirrorInput(reformInstantly, (_, _) =>
                {
                    CaptureReformation();
                    return null;
                })) registered++;
            }
        }
        if (formationInfoType != null)
        {
            _formationDialogProp = AccessTools.Property(formationInfoType, "Dialog");
            _formationMapProp = AccessTools.Property(formationInfoType, "Map");
            _formationRecacheMethod = AccessTools.Method(formationInfoType, "RecacheTransferables", Type.EmptyTypes);
        }

        var vehicleCaravanType = GenTypes.GetTypeInAnyAssembly("Vehicles.World.VehicleCaravan");
        var vehiclePatherType = GenTypes.GetTypeInAnyAssembly("Vehicles.World.VehicleCaravan_PathFollower");
        if (vehicleCaravanType != null)
        {
            _vehicleCaravanPatherField = AccessTools.Field(vehicleCaravanType, "vehiclePather");
        }
        if (vehiclePatherType != null)
        {
            var startPath = AccessTools.Method(
                vehiclePatherType,
                "StartPath",
                new[] { typeof(PlanetTile), typeof(CaravanArrivalAction), typeof(bool), typeof(bool) });
            var stopDead = AccessTools.Method(vehiclePatherType, "StopDead", Type.EmptyTypes);
            var setPaused = AccessTools.PropertySetter(vehiclePatherType, "Paused");
            _vehiclePatherStartPathMethod = startPath;

            if (startPath != null && UniversalActionRelay.Register(startPath, RelayMode.HostOnly)) registered++;
            if (stopDead != null && UniversalActionRelay.Register(stopDead, RelayMode.HostOnly)) registered++;
            if (setPaused != null && UniversalActionRelay.Register(setPaused, RelayMode.HostOnly)) registered++;

            var vanillaStartPath = AccessTools.Method(
                typeof(Caravan_PathFollower),
                nameof(Caravan_PathFollower.StartPath),
                new[] { typeof(PlanetTile), typeof(CaravanArrivalAction), typeof(bool), typeof(bool) });
            if (vanillaStartPath != null && _vehicleCaravanPatherField != null && _vehiclePatherStartPathMethod != null)
            {
                if (UniversalActionRelay.RegisterDispatchOverride(vanillaStartPath, TryRouteCustomPath)) registered++;
            }
        }

        if (registered > 0)
            Log.Message($"[RimCoop.ModCompat] Vehicle Framework soft relay bridge activated ({registered} hooks).");
    }

    internal static int BindTurretSubObjectMethods(Type turretType)
    {
        if (!UniversalActionRelay.IsThingSubObjectCandidateType(turretType))
            return 0;

        int count = 0;
        var setTarget = AccessTools.Method(turretType, "SetTarget", [typeof(LocalTargetInfo)]);
        if (setTarget != null && UniversalActionRelay.Register(setTarget, RelayMode.HostOnly))
            count++;

        var setAutoTarget = AccessTools.PropertySetter(turretType, "AutoTarget");
        if (setAutoTarget != null && UniversalActionRelay.Register(setAutoTarget, RelayMode.HostOnly))
            count++;

        return count;
    }

    internal static bool HasVehiclePawn(IReadOnlyList<Pawn> pawns)
    {
        if (_vehiclePawnType == null || pawns == null)
            return false;
        for (int i = 0; i < pawns.Count; i++)
        {
            if (pawns[i] != null && _vehiclePawnType.IsInstanceOfType(pawns[i]))
                return true;
        }
        return false;
    }

    internal static void NotifyRecacheClientVehicleFormation()
    {
        try
        {
            object? formation = _formationCaravanField?.GetValue(null);
            if (formation != null)
                _formationRecacheMethod?.Invoke(formation, null);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ModCompatRelayBridge.Catch1", ex);
        }
    }

    internal static string PackClientAssignedSeatsCsv()
    {
        if (_assignedSeatsField == null || _allAssignmentsProp == null ||
            _assignedSeatPawnField == null || _assignedSeatHandlerField == null ||
            _handlerVehicleField == null || _handlerRoleField == null || _roleKeyField == null)
        {
            return string.Empty;
        }

        try
        {
            object? seatsObj = _assignedSeatsField.GetValue(null);
            if (seatsObj == null || _allAssignmentsProp.GetValue(seatsObj) is not IDictionary dict || dict.Count == 0)
                return string.Empty;

            var sb = new StringBuilder(64);
            foreach (DictionaryEntry entry in dict)
            {
                object? assignedSeat = entry.Value;
                if (assignedSeat == null) continue;
                var pawn = _assignedSeatPawnField.GetValue(assignedSeat) as Pawn;
                object? handler = _assignedSeatHandlerField.GetValue(assignedSeat);
                if (pawn == null || handler == null) continue;
                var veh = _handlerVehicleField.GetValue(handler) as Thing;
                object? role = _handlerRoleField.GetValue(handler);
                string? roleKey = role != null ? _roleKeyField.GetValue(role) as string : null;
                if (veh == null || string.IsNullOrWhiteSpace(roleKey)) continue;

                if (sb.Length > 0) sb.Append(',');
                sb.Append(pawn.thingIDNumber).Append(':').Append(veh.thingIDNumber).Append(':').Append(roleKey);
            }
            return sb.ToString();
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ModCompatRelayBridge.Catch2", ex);
            return string.Empty;
        }
    }

    internal static bool TryStartFormingVehicleCaravan(
        Map map,
        List<Pawn> pawns,
        List<TransferableOneWay> transferables,
        IntVec3 meetingPoint,
        IntVec3 exitSpot,
        PlanetTile startingTile,
        PlanetTile destinationTile,
        List<(int PawnId, int VehicleId, string RoleKey)> seatEntries)
    {
        if (_vehicleFormingStartMethod == null || !HasVehiclePawn(pawns))
            return false;

        try
        {
            PopulateHostAssignedSeats(pawns, seatEntries);
            PlanetTile effectiveStart = ResolveValidVehicleExitTile(map, pawns, startingTile, destinationTile);
            if (!effectiveStart.Valid)
                return false;

            _vehicleFormingStartMethod.Invoke(
                null,
                new object[] { transferables, meetingPoint, exitSpot, effectiveStart, destinationTile });
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.ModCompat] VehicleCaravanFormingUtility.StartFormingCaravan failed: {ex.Message}");
            return false;
        }
        finally
        {
            ClearHostAssignedSeats();
        }
    }

    internal static bool TryExitMapAndCreateVehicleCaravan(
        Map map,
        List<Pawn> pawns,
        List<TransferableOneWay> transferables,
        Faction faction,
        PlanetTile directionTile,
        PlanetTile destinationTile,
        List<(int PawnId, int VehicleId, string RoleKey)> seatEntries)
    {
        if (_vehicleExitMapCreateMethod == null || !HasVehiclePawn(pawns))
            return false;

        try
        {
            PopulateHostAssignedSeats(pawns, seatEntries);
            _boardAllAssignedPawnsMethod?.Invoke(null, null);
            TransferCargoToVehiclesOrPawns(pawns, transferables);

            PlanetTile validDirection = ResolveValidVehicleExitTile(map, pawns, directionTile, destinationTile);
            if (!validDirection.Valid)
                validDirection = map.Tile;

            _vehicleExitMapCreateMethod.Invoke(
                null,
                new object[] { pawns, faction, map.Tile, validDirection, destinationTile, true });
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.ModCompat] CaravanHelper.ExitMapAndCreateVehicleCaravan failed: {ex.Message}");
            return false;
        }
        finally
        {
            ClearHostAssignedSeats();
        }
    }

    private static void PopulateHostAssignedSeats(
        List<Pawn> pawns,
        List<(int PawnId, int VehicleId, string RoleKey)> seatEntries)
    {
        ClearHostAssignedSeats();
        if (_assignedSeatsField == null || _setAssignmentMethod == null || _assignedSeatCtor == null ||
            _vehiclePawnType == null || _vehicleHandlersProp == null)
        {
            return;
        }

        object? seatsObj = _assignedSeatsField.GetValue(null);
        if (seatsObj == null) return;

        var assignedPawnIds = new HashSet<int>();
        for (int i = 0; i < seatEntries.Count; i++)
        {
            var (pawnId, vehId, roleKey) = seatEntries[i];
            Pawn? pawn = pawns.FirstOrDefault(p => p != null && p.thingIDNumber == pawnId && !_vehiclePawnType.IsInstanceOfType(p));
            Pawn? veh = pawns.FirstOrDefault(p => p != null && p.thingIDNumber == vehId && _vehiclePawnType.IsInstanceOfType(p));
            if (pawn == null || veh == null) continue;

            object? handler = FindVehicleHandler(veh, pawn, roleKey, requireMovement: false);
            if (handler == null) continue;

            object seat = _assignedSeatCtor.Invoke(new object[] { pawn, handler });
            _setAssignmentMethod.Invoke(seatsObj, new object[] { seat });
            assignedPawnIds.Add(pawn.thingIDNumber);
        }

        // Ensure every selected vehicle has at least one capable movement operator assigned if available
        var candidateOperators = pawns
            .Where(p => p != null && !_vehiclePawnType.IsInstanceOfType(p) && !p.Downed && !p.Dead && !assignedPawnIds.Contains(p.thingIDNumber))
            .ToList();

        int opIdx = 0;
        for (int i = 0; i < pawns.Count && opIdx < candidateOperators.Count; i++)
        {
            var veh = pawns[i];
            if (veh == null || !_vehiclePawnType.IsInstanceOfType(veh)) continue;
            bool hasAssignedForVehicle = seatEntries.Any(s => s.VehicleId == veh.thingIDNumber && assignedPawnIds.Contains(s.PawnId));
            if (hasAssignedForVehicle) continue;

            while (opIdx < candidateOperators.Count)
            {
                var candidate = candidateOperators[opIdx++];
                object? moveHandler = FindVehicleHandler(veh, candidate, null, requireMovement: true)
                    ?? FindVehicleHandler(veh, candidate, null, requireMovement: false);
                if (moveHandler != null)
                {
                    object seat = _assignedSeatCtor.Invoke(new object[] { candidate, moveHandler });
                    _setAssignmentMethod.Invoke(seatsObj, new object[] { seat });
                    assignedPawnIds.Add(candidate.thingIDNumber);
                    break;
                }
            }
        }
    }

    private static object? FindVehicleHandler(Pawn vehicle, Pawn candidate, string? exactRoleKey, bool requireMovement)
    {
        if (_vehicleHandlersProp?.GetValue(vehicle) is not IEnumerable handlers)
            return null;

        foreach (var h in handlers)
        {
            if (h == null) continue;
            object? role = _handlerRoleField?.GetValue(h);
            if (!string.IsNullOrEmpty(exactRoleKey))
            {
                string? key = role != null ? _roleKeyField?.GetValue(role) as string : null;
                if (!string.Equals(key, exactRoleKey, StringComparison.Ordinal))
                    continue;
            }
            if (requireMovement && role != null && _roleHandlingTypesField != null)
            {
                int flags = Convert.ToInt32(_roleHandlingTypesField.GetValue(role));
                if ((flags & 1) == 0) // HandlingType.Movement == 1
                    continue;
            }
            if (_handlerSlotsAvailableProp != null && _handlerSlotsAvailableProp.GetValue(h) is false)
                continue;
            if (_handlerCanOperateMethod != null && _handlerCanOperateMethod.Invoke(h, new object[] { candidate }) is false)
                continue;
            return h;
        }
        return null;
    }

    private static void ClearHostAssignedSeats()
    {
        try
        {
            object? seatsObj = _assignedSeatsField?.GetValue(null);
            if (seatsObj != null)
                _clearAssignmentsMethod?.Invoke(seatsObj, null);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ModCompatRelayBridge.Catch3", ex);
        }
    }

    private static PlanetTile ResolveValidVehicleExitTile(
        Map map,
        List<Pawn> pawns,
        PlanetTile requestedStartTile,
        PlanetTile destinationTile)
    {
        if (requestedStartTile.Valid && requestedStartTile != map.Tile)
            return requestedStartTile;

        try
        {
            if (_vehicleDefType != null && _vehicleDefProp != null && (_bestExitTileMethod != null || _randomBestExitTileMethod != null))
            {
                var listType = typeof(List<>).MakeGenericType(_vehicleDefType);
                var defsList = (IList)Activator.CreateInstance(listType)!;
                for (int i = 0; i < pawns.Count; i++)
                {
                    if (pawns[i] != null && _vehiclePawnType!.IsInstanceOfType(pawns[i]))
                    {
                        object? vdef = _vehicleDefProp.GetValue(pawns[i]);
                        if (vdef != null && !defsList.Contains(vdef))
                            defsList.Add(vdef);
                    }
                }

                if (defsList.Count > 0)
                {
                    if (destinationTile.Valid && _bestExitTileMethod != null &&
                        _bestExitTileMethod.Invoke(null, new object[] { defsList, destinationTile, map }) is PlanetTile best &&
                        best.Valid && best != map.Tile)
                    {
                        return best;
                    }
                    if (_randomBestExitTileMethod != null &&
                        _randomBestExitTileMethod.Invoke(null, new object[] { defsList, map }) is PlanetTile rnd &&
                        rnd.Valid && rnd != map.Tile)
                    {
                        return rnd;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ModCompatRelayBridge.Catch4", ex);
        }

        PlanetTile vanillaExit = CaravanExitMapUtility.RandomBestExitTileFrom(map);
        return vanillaExit.Valid ? vanillaExit : requestedStartTile;
    }

    private static void TransferCargoToVehiclesOrPawns(List<Pawn> pawns, List<TransferableOneWay> transferables)
    {
        if (transferables.Count == 0) return;
        Pawn? firstVehicle = _vehiclePawnType != null
            ? pawns.FirstOrDefault(p => p != null && _vehiclePawnType.IsInstanceOfType(p))
            : null;
        var humanPawns = _vehiclePawnType != null
            ? pawns.Where(p => p != null && !_vehiclePawnType.IsInstanceOfType(p)).ToList()
            : pawns;

        for (int i = 0; i < transferables.Count; i++)
        {
            var tr = transferables[i];
            if (tr == null || tr.CountToTransfer <= 0 || !tr.HasAnyThing || tr.AnyThing is Pawn)
                continue;
            TransferableUtility.TransferNoSplit(
                tr.things,
                tr.CountToTransfer,
                (thing, toTake) =>
                {
                    if (firstVehicle != null && _vehicleAddOrTransferMethod != null)
                    {
                        _vehicleAddOrTransferMethod.Invoke(firstVehicle, new object[] { thing, toTake });
                    }
                    else if (humanPawns.Count > 0)
                    {
                        var owner = CaravanInventoryUtility.FindPawnToMoveInventoryTo(thing, humanPawns, null);
                        if (owner?.inventory?.innerContainer != null)
                            owner.inventory.innerContainer.TryAddOrTransfer(thing, toTake);
                        else
                            thing.Destroy();
                    }
                });
        }
    }

    private static Dialog_FormCaravan? GetActiveClientVehicleFormDialog(out Map? formationMap)
    {
        formationMap = null;
        try
        {
            object? formation = _formationCaravanField?.GetValue(null);
            if (formation != null)
            {
                formationMap = _formationMapProp?.GetValue(formation) as Map;
                if (_formationDialogProp?.GetValue(formation) is Dialog_FormCaravan dlg)
                    return dlg;
            }
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ModCompatRelayBridge.Catch5", ex);
        }
        return Find.WindowStack?.WindowOfType<Dialog_FormCaravan>();
    }

    private static void CaptureFormation(
        in IntVec3 meetingPoint,
        in IntVec3 exitSpot,
        in PlanetTile startingTile,
        in PlanetTile destinationTile)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return;

        var dlg = GetActiveClientVehicleFormDialog(out var formationMap);
        ColonyDialogAndCaravanSync.InterceptFormCaravanFromModBridge(
            dlg,
            formationMap,
            null,
            startingTile,
            destinationTile,
            mode: 0,
            meetingPoint,
            exitSpot);
    }

    private static void CaptureReformation()
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return;

        NotifyRecacheClientVehicleFormation();
        var dlg = GetActiveClientVehicleFormDialog(out var formationMap);
        ColonyDialogAndCaravanSync.InterceptFormCaravanFromModBridge(
            dlg,
            formationMap,
            null,
            PlanetTile.Invalid,
            PlanetTile.Invalid,
            mode: 1,
            IntVec3.Invalid,
            IntVec3.Invalid);
    }

    private static bool TryResolveCustomCaravanPather(Caravan? caravan, out object? customPather, out MethodInfo? startPathMethod)
    {
        customPather = null;
        startPathMethod = null;
        if (caravan == null) return false;

        if (_vehicleCaravanPatherField != null && _vehiclePatherStartPathMethod != null &&
            _vehicleCaravanPatherField.DeclaringType?.IsInstanceOfType(caravan) == true)
        {
            customPather = _vehicleCaravanPatherField.GetValue(caravan);
            startPathMethod = _vehiclePatherStartPathMethod;
            return customPather != null;
        }

        // Generic hierarchy fallback for any derived non-core Caravan holding a custom path follower with StartPath(4).
        var caravanType = caravan.GetType();
        if (!ThingScribeSerializer.IsNonCoreModType(caravanType))
            return false;

        for (Type? cur = caravanType; cur != null && cur != typeof(Caravan) && cur != typeof(object); cur = cur.BaseType)
        {
            var fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                var ft = fields[i].FieldType;
                if (ft == typeof(Caravan_PathFollower) || ft.IsValueType || !ThingScribeSerializer.IsNonCoreModType(ft))
                    continue;
                var candidateStart = AccessTools.Method(ft, "StartPath", [typeof(PlanetTile), typeof(CaravanArrivalAction), typeof(bool), typeof(bool)]);
                if (candidateStart == null) continue;
                customPather = fields[i].GetValue(caravan);
                if (customPather != null)
                {
                    startPathMethod = candidateStart;
                    return true;
                }
            }
        }
        return false;
    }

    internal static bool TryRouteCustomPath(object? tracker, object?[]? args)
    {
        if (tracker is not Caravan_PathFollower ||
            VanillaCaravanPatherCaravanField?.GetValue(tracker) is not Caravan caravan ||
            !TryResolveCustomCaravanPather(caravan, out var custom, out var startPath))
        {
            return false;
        }
        startPath!.Invoke(custom, args);
        return true;
    }

    internal static bool TryStartCustomCaravanPath(Caravan? caravan, PlanetTile destTile)
    {
        if (caravan == null || !destTile.Valid || !TryResolveCustomCaravanPather(caravan, out var vp, out var startPath))
            return false;

        startPath!.Invoke(vp, [destTile, null, true, true]);
        return true;
    }

    private static void ApplyPerspectiveShiftBridge(Harmony harmony)
    {
        var stateType = AccessTools.TypeByName("PerspectiveShift.State");
        var avatarType = AccessTools.TypeByName("PerspectiveShift.Avatar");
        if (stateType == null || avatarType == null)
            return;

        var spec = new StaticPossessionBindingSpec(
            ProviderId: "PerspectiveShift",
            StateType: stateType,
            AvatarType: avatarType,
            AvatarStaticFieldName: "Avatar",
            AvatarPawnFieldName: "pawn",
            LastAvatarPawnFieldName: "lastAvatarPawn",
            DrawingGizmosFlagFieldName: "DrawingTopRightGizmos",
            CameraLockNullableFieldName: "CameraLockPosition",
            SetAvatarMethodName: "SetAvatar",
            ClearAvatarMethodName: "ClearAvatar",
            AvatarTickMethodName: "Tick",
            CleanupPawnMethodName: "CleanupPawnState",
            SharedPawnSetFieldName: "seekAtWillPawns",
            ForcedInteractionFieldName: "forcedInteraction",
            SkipDialogFieldName: "skipDialog",
            AvatarInteractingDoorFieldName: "interactingDoor",
            AvatarDrawGizmosMethodName: "DrawPlayerGizmos",
            AvatarGizmoBoundsFieldName: "gizmoBounds");

        PeerPossessionRegistry.Shared.RegisterProvider(new DeclarativeStaticPossessionProvider(spec, harmony));
        UniversalIntentPatches.RegisterLocalOnlyGizmoPredicate(static cmd =>
            UnityEngine.Event.current?.button == 1 &&
            string.Equals(cmd.GetType().Name, "Command_FulfillNeeds", StringComparison.Ordinal));
        Log.Message("[RimCoop.ModCompat] PerspectiveShift declarative possession provider activated.");
    }
}
