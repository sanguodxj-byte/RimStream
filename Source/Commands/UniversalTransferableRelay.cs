using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Universal TransferableOneWay wire serializer &amp; Host-side map reconstructor.
/// Covers Dialog_FormCaravan, Dialog_SplitCaravan, Dialog_LoadTransporters,
/// and any modded transferable-picker dialog using the compact <c>thingId:count;...</c> format.
/// </summary>
public static class UniversalTransferableRelay
{
    private const string MapAction = "transferable.cargo.map";
    private const string WorldAction = "transferable.cargo.world";
    private const string Version = "1";
    private static readonly Dictionary<Type, FieldInfo?> WindowTransferablesCache = new();
    private sealed class CargoWindowBinding
    {
        public required Type WindowType;
        public required IReadOnlyList<MethodInfo> CommitMethods;
        public required FieldInfo TransferablesField;
        public FieldInfo? OwnerField;
        public bool OwnerIsComp;
        public FieldInfo[] WorldOwnerFields = Array.Empty<FieldInfo>();
        public bool[] WorldOwnerIsComp = Array.Empty<bool>();
        public MethodInfo? RecacheCountMethod;
        public bool IsWorldObjectBinding => WorldOwnerFields.Length > 0;
    }

    private static readonly HashSet<MethodBase> PatchedCargoMethods = new();
    private static readonly Dictionary<string, CargoWindowBinding> CargoBindingsByKey = new(StringComparer.Ordinal);
    private static readonly HarmonyMethod SharedAcceptPrefix =
        new(typeof(UniversalTransferableRelay), nameof(CargoWindow_Accept_Prefix));
    private static bool _autoPatched;
    private static bool _transactionsRegistered;
    // Every matched call is completed by ExecuteCargoWindowAccept; there is no second coordinator.
    private static bool _executingMatchedHostCall;
    [ThreadStatic] private static bool _nativeCargoOutcomeUnknown;
    private static readonly HashSet<Window> AwaitingCargoReceipt = new(ReferenceEqualityComparer.Instance);

    public static int RegisteredCargoWindowCount => CargoBindingsByKey.Count;

    public static bool IsRegisteredCargoWindow(Type? winType) =>
        winType != null && CargoBindingsByKey.ContainsKey(winType.FullName ?? winType.Name);
    /// <summary>
    /// ARCH-U9: Automatically discovers and hooks non-core Mod <see cref="Window"/> subclasses that hold
    /// a single <see cref="Thing"/>/<see cref="ThingComp"/> owner field and a <see cref="List{TransferableOneWay}"/>
    /// field, and declare a zero-argument accept/dispatch commit method (e.g., <c>Vehicles.Dialog_LoadCargo.Accept</c>,
    /// <c>GiantCreatureFramework.Dialog_LoadGiantProvisions.TryDispatchLoadJobs</c>,
    /// <c>RatkinUnderground.Dialog_LoadDrillingCargo.TryAccept</c>).
    /// </summary>
    public static void ApplyAll(Harmony harmony)
    {
        if (_autoPatched) return;
        _autoPatched = true;
        EnsureCargoTransactions();

        foreach (var winType in typeof(Window).AllSubclasses())
        {
            if (winType.IsAbstract || !ThingScribeSerializer.IsNonCoreModType(winType))
                continue;
            if (typeof(Dialog_LoadTransporters).IsAssignableFrom(winType) ||
                typeof(Dialog_FormCaravan).IsAssignableFrom(winType) ||
                typeof(Dialog_SplitCaravan).IsAssignableFrom(winType) ||
                typeof(Dialog_EnterPortal).IsAssignableFrom(winType))
                continue;

            TryAutoRegisterCargoWindow(harmony, winType);
        }
    }

    internal static bool TryAutoRegisterCargoWindow(Harmony? harmony, Type winType)
    {
        ArgumentNullException.ThrowIfNull(winType);
        string key = winType.FullName ?? winType.Name;
        if (CargoBindingsByKey.TryGetValue(key, out var existing))
        {
            if (harmony != null)
            {
                for (int i = 0; i < existing.CommitMethods.Count; i++)
                {
                    var m = existing.CommitMethods[i];
                    if (!PatchedCargoMethods.Add(m)) continue;
                    try { harmony.Patch(m, prefix: SharedAcceptPrefix); }
                    catch { PatchedCargoMethods.Remove(m); }
                }
            }
            return true;
        }

        FieldInfo? trField = null;
        FieldInfo? ownerField = null;
        int ownerCount = 0;
        var worldOwnerFields = new List<FieldInfo>(2);

        for (Type? t = winType; t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
        {
            var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                var ft = fields[i].FieldType;
                if (trField == null && typeof(List<TransferableOneWay>).IsAssignableFrom(ft))
                {
                    trField = fields[i];
                }
                else if (typeof(Thing).IsAssignableFrom(ft) || typeof(ThingComp).IsAssignableFrom(ft))
                {
                    ownerField = fields[i];
                    ownerCount++;
                }
                else if (typeof(WorldObject).IsAssignableFrom(ft) || typeof(WorldObjectComp).IsAssignableFrom(ft))
                {
                    worldOwnerFields.Add(fields[i]);
                }
            }
        }

        bool isSingleThingBinding = ownerCount == 1 && worldOwnerFields.Count == 0 && ownerField != null;
        bool isWorldObjectBinding = ownerCount == 0 && worldOwnerFields.Count is 1 or 2;
        if (trField == null || (!isSingleThingBinding && !isWorldObjectBinding))
            return false;

        var commitMethods = FindZeroArgCommitMethods(winType);
        if (commitMethods.Count == 0)
            return false;

        var woFieldArr = isWorldObjectBinding ? worldOwnerFields.ToArray() : Array.Empty<FieldInfo>();
        var woIsCompArr = isWorldObjectBinding
            ? woFieldArr.Select(f => typeof(WorldObjectComp).IsAssignableFrom(f.FieldType)).ToArray()
            : Array.Empty<bool>();

        var binding = new CargoWindowBinding
        {
            WindowType = winType,
            CommitMethods = commitMethods,
            TransferablesField = trField,
            OwnerField = isSingleThingBinding ? ownerField : null,
            OwnerIsComp = isSingleThingBinding && typeof(ThingComp).IsAssignableFrom(ownerField!.FieldType),
            WorldOwnerFields = woFieldArr,
            WorldOwnerIsComp = woIsCompArr,
            RecacheCountMethod = AccessTools.Method(winType, "CountToTransferChanged", Type.EmptyTypes)
        };

        CargoBindingsByKey[key] = binding;

        if (harmony != null)
        {
            for (int i = 0; i < commitMethods.Count; i++)
            {
                var m = commitMethods[i];
                if (!PatchedCargoMethods.Add(m)) continue;
                try
                {
                    harmony.Patch(m, prefix: SharedAcceptPrefix);
                }
                catch (Exception ex)
                {
                    PatchedCargoMethods.Remove(m);
                    Log.Warning($"[RimCoop.Transferable] Skip cargo window patch {key}.{m.Name}: {ex.Message}");
                    if (i == 0)
                    {
                        CargoBindingsByKey.Remove(key);
                        return false;
                    }
                }
            }
        }
        return true;
    }

    private static List<MethodInfo> FindZeroArgCommitMethods(Type winType)
    {
        var result = new List<MethodInfo>(2);
        string[] primaryNames = ["Accept", "TryAccept", "TryDispatchLoadJobs", "Confirm", "TryConfirm", "TryTransfer", "DoTransfer"];
        for (int i = 0; i < primaryNames.Length; i++)
        {
            var m = AccessTools.Method(winType, primaryNames[i], Type.EmptyTypes)?.GetDeclaredMember();
            if (m != null && !m.IsAbstract && !m.IsStatic &&
                m.DeclaringType != null && ThingScribeSerializer.IsNonCoreModType(m.DeclaringType) &&
                (m.ReturnType == typeof(void) || m.ReturnType == typeof(bool)))
            {
                result.Add(m);
                break;
            }
        }
        if (result.Count == 0) return result;

        string[] instantDevNames = ["PackInstantly", "DebugLoadInstantly"];
        for (int i = 0; i < instantDevNames.Length; i++)
        {
            var m = AccessTools.Method(winType, instantDevNames[i], Type.EmptyTypes)?.GetDeclaredMember();
            if (m != null && !m.IsAbstract && !m.IsStatic &&
                m.DeclaringType != null && ThingScribeSerializer.IsNonCoreModType(m.DeclaringType) &&
                (m.ReturnType == typeof(void) || m.ReturnType == typeof(bool)) &&
                !result.Contains(m))
            {
                result.Add(m);
            }
        }
        return result;
    }

    private static bool CargoWindow_Accept_Prefix(MethodBase __originalMethod, Window __instance)
    {
        // Invoke can re-enter the Harmony method on the host. Only that exact invocation may run.
        if (_executingMatchedHostCall) return true;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote || __instance == null)
            return true;
        string key = __instance.GetType().FullName ?? __instance.GetType().Name;
        if (!CargoBindingsByKey.TryGetValue(key, out var binding))
            return true;

        if (binding.TransferablesField.GetValue(__instance) is not List<TransferableOneWay> list)
            return false;

        if (binding.IsWorldObjectBinding)
        {
            int count = binding.WorldOwnerFields.Length;
            var woIds = new int[count];
            var compKeys = new string[count];
            bool hasAnyLiveOwner = false;
            for (int i = 0; i < count; i++)
            {
                object? rawOwner = binding.WorldOwnerFields[i].GetValue(__instance);
                if (rawOwner == null)
                {
                    woIds[i] = -1;
                    compKeys[i] = string.Empty;
                    continue;
                }

                if (binding.WorldOwnerIsComp[i])
                {
                    if (rawOwner is not WorldObjectComp woc ||
                        woc.parent == null ||
                        woc.parent.Destroyed ||
                        woc.parent.ID < 0 ||
                        !ReferenceEquals(EntityLookup.FindUniqueWorldObject(woc.parent.ID), woc.parent))
                    {
                        return false;
                    }
                    // Do not make client identity registration a permission gate. The host resolves
                    // the supplied native identity again before taking the resource lease.
                    if (!ComponentIdentity.TryGetUniqueKey(woc.parent.AllComps, woc, out string ck))
                        return false;
                    woIds[i] = woc.parent.ID;
                    compKeys[i] = ck;
                    hasAnyLiveOwner = true;
                }
                else
                {
                    if (rawOwner is not WorldObject wo ||
                        wo.Destroyed ||
                        wo.ID < 0 ||
                        !ReferenceEquals(EntityLookup.FindUniqueWorldObject(wo.ID), wo))
                    {
                        return false;
                    }
                    woIds[i] = wo.ID;
                    compKeys[i] = string.Empty;
                    hasAnyLiveOwner = true;
                }
            }

            if (!hasAnyLiveOwner)
                return false;

            string woPacked = PackTransferables(list);
            SubmitCargo(new(WorldAction, __instance, key, __originalMethod.Name, woIds, compKeys, woPacked));
            return false;
        }

        if (binding.OwnerField == null)
            return false;

        object? rawThingOwner = binding.OwnerField.GetValue(__instance);
        Thing? ownerThing = binding.OwnerIsComp ? (rawThingOwner as ThingComp)?.parent : rawThingOwner as Thing;
        if (ownerThing == null || !ownerThing.Spawned || ownerThing.Map == null)
            return false;

        string ownerKey = string.Empty;
        if (rawThingOwner is ThingComp comp)
        {
            if (comp.parent == null || !ComponentIdentity.TryGetUniqueKey(comp.parent.AllComps, comp, out ownerKey))
                return false;
        }
        string packed = PackTransferables(list);
        SubmitCargo(new(MapAction, __instance, key, __originalMethod.Name,
            new[] { ownerThing.thingIDNumber }, new[] { ownerKey }, packed, ownerThing.Map.uniqueID));
        return false;
    }

    // Local callers resolve their live holder; only scalar identities enter HostInteractions.
    public static void ExecuteCargoWindowAccept(string windowTypeFullName, string commitMethodName, Thing ownerThing, string ownerCompTypeName, string packedEntries)
    {
        if (ownerThing == null || !ownerThing.Spawned || ownerThing.Map == null) return;
        string ownerKey = ownerCompTypeName ?? "";
        if (string.IsNullOrEmpty(ownerKey)) return;
        if (ownerThing is ThingWithComps owner)
        {
            var candidates = owner.AllComps.Where(c => c != null &&
                (c.GetType().FullName == ownerCompTypeName ||
                 ComponentIdentity.TryGetUniqueKey(owner.AllComps, c, out string key) && key == ownerCompTypeName)).ToArray();
            if (candidates.Length == 1)
            {
                SubmitCargo(new(MapAction, null, windowTypeFullName, commitMethodName,
                    new[] { ownerThing.thingIDNumber }, new[] { ownerKey }, packedEntries,
                    ownerThing.Map.uniqueID));
                return;
            }
        }
        // Direct Thing holders have no component identity. A type-name-only request is never
        // allowed to select one of several same-typed components on the host.
        if (CargoBindingsByKey.TryGetValue(windowTypeFullName, out var binding) &&
            binding.OwnerField != null && !binding.OwnerIsComp && binding.OwnerField.FieldType.IsInstanceOfType(ownerThing))
            SubmitCargo(new(MapAction, null, windowTypeFullName, commitMethodName,
                new[] { ownerThing.thingIDNumber }, new[] { "" }, packedEntries,
                ownerThing.Map.uniqueID));
    }

    internal sealed record CargoSubmission(string Action, Window? Window, string WindowKey, string Method,
        int[] OwnerIds, string[] ComponentKeys, string Packed, int SourceMapId = -1);

    private sealed class HostCargoSnapshot
    {
        internal required CargoSubmission Request;
        internal required CargoWindowBinding Binding;
        internal required MethodInfo Method;
        internal required TransactionResource[] Resources;
        internal required ContainerMemberRegistration[] Members;
        internal Thing? OwnerThing;
        internal ThingComp? OwnerComponent;
        internal WorldObject[] WorldOwners = Array.Empty<WorldObject>();
        internal object?[] ResolvedOwners = Array.Empty<object?>();
        internal long Epoch;
        internal bool CommitAttempted;
    }

    private static void EnsureCargoTransactions()
    {
        if (_transactionsRegistered) return;
        _transactionsRegistered = true;
        HostTransactions.Register(MapAction, (peer, map, order) => PrepareCargo(peer, map, order, false), largeKey: true);
        HostTransactions.Register(WorldAction, (peer, map, order) => PrepareCargo(peer, map, order, true), largeKey: true);
    }

    private static bool SubmitCargo(CargoSubmission submission)
    {
        EnsureCargoTransactions();
        bool world = submission.Action == WorldAction;
        if ((!world && submission.Action != MapAction) || submission.Window != null && !submission.Window.IsOpen ||
            submission.Window != null && !AwaitingCargoReceipt.Add(submission.Window)) return false;
        Window? nativeWindow = submission.Window;
        try
        {
            int routeMapId = world
                ? Find.CurrentMap?.uniqueID ?? Find.AnyPlayerHomeMap?.uniqueID ??
                  Current.Game?.Maps?.FirstOrDefault(m => m != null && !m.Disposed)?.uniqueID ?? -1
                : submission.SourceMapId;
            if (routeMapId < 0 || !CargoRequestCodec.TryOrder(submission.Action, routeMapId, submission.WindowKey,
                    submission.Method, submission.OwnerIds, submission.ComponentKeys, submission.Packed,
                    RimCoopSession.HostEpoch, out var order))
            {
                if (nativeWindow != null) AwaitingCargoReceipt.Remove(nativeWindow);
                return false;
            }
            void Succeeded()
            {
                if (nativeWindow == null) return;
                AwaitingCargoReceipt.Remove(nativeWindow);
                if (nativeWindow.IsOpen) nativeWindow.Close();
            }
            void Failed(InteractionResult result)
            {
                if (nativeWindow != null) AwaitingCargoReceipt.Remove(nativeWindow);
                // A lost/unknown receipt never re-sends and never closes the native manifest.
                HostInteractionBus.Notify(result);
            }
            // These actions are registered through HostTransactions and execute exclusively as
            // HostMutationPlans. This existing client exchange supplies the required failure receipt.
            if (!HostInteractionBus.Submit(order, Succeeded, failure: Failed))
            {
                if (nativeWindow != null) AwaitingCargoReceipt.Remove(nativeWindow);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            if (nativeWindow != null) AwaitingCargoReceipt.Remove(nativeWindow);
            global::RimCoop.Sync.SyncFaultTracker.RecordRecoverable(
                global::RimCoop.Sync.SyncFaultCategory.Serialization, "UniversalTransferableRelay.SubmitCargo", ex);
            return false;
        }
    }

    private static bool TryReadCargo(Map route, InteractionOrder order, bool world, out CargoSubmission request)
    {
        request = null!;
        if (route == null || route.Disposed || order.Action != (world ? WorldAction : MapAction) ||
            !CargoRequestCodec.TryRead(order, world, RimCoopSession.HostEpoch, out request)) return false;
        return (world || request.SourceMapId == route.uniqueID) && Current.Game?.Maps?.Contains(route) == true;
    }

    private static HostMutationPlan DeniedCargo(Map map)
    {
        var resource = new TransactionResource("container.rejected", map?.uniqueID ?? 0);
        return new HostMutationPlan([resource], Array.Empty<HostMutationInput>(), Array.Empty<HostMutationTarget>(), 0,
            () => "cargo-unavailable", () => throw new InvalidOperationException("denied cargo must not commit"))
        {
            Invalidated = () => map?.Disposed != false
        };
    }

    private static HostMutationPlan PrepareCargo(int peer, Map map, InteractionOrder order, bool world)
    {
        if (!ResolveCargo(peer, map, order, world, out var snapshot)) return DeniedCargo(map);
        return new HostMutationPlan(snapshot.Resources,
            snapshot.Members.Select(member => new HostMutationInput(
                TransactionResource.Entity(member.ThingId), member.HostMember,
                ContainerTransferPlan.StableResourceId(member.Revision), member.AvailableCount, member.Count)).ToArray(),
            snapshot.OwnerThing is { } owner
                ? new[] { new HostMutationTarget(
                    new TransactionResource("container.map.holder", owner.thingIDNumber),
                    (object?)snapshot.OwnerComponent ?? owner, 0, owner.thingIDNumber) }
                : snapshot.Request.OwnerIds.Where(id => id > 0).Distinct().Select(id => new HostMutationTarget(
                    new TransactionResource("container.world.holder", id),
                    snapshot.ResolvedOwners[snapshot.Request.OwnerIds.IndexOf(id)], 0, id)).ToArray(), 0,
            () => CargoStillCurrent(peer, map, order, world, snapshot) ? null : "cargo-changed",
            () => CommitCargo(peer, map, order, world, snapshot))
        {
            // The world-object root being alive is not proof that the native window moved anything.
            VerifyResult = () => snapshot.CommitAttempted && CargoCommitVerified(map, snapshot),
            Invalidated = () => map.Disposed || snapshot.Epoch != RimCoopSession.HostEpoch ||
                !CargoLifecycleValid(map, snapshot) || snapshot.CommitAttempted && !CargoCommitVerified(map, snapshot)
        };
    }

    private static bool CanUseCargo(int peer, Thing thing)
    {
        if (thing == null || thing.Destroyed || thing.def == null ||
            MirrorPartialStateGuard.ClassifyDefOnHost(peer, thing.def) != DefDegradationReason.None ||
            !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peer, thing)) return false;
        foreach (var comp in (thing as ThingWithComps)?.AllComps ?? Enumerable.Empty<ThingComp>())
            if (MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peer, comp.GetType()) != DefDegradationReason.None)
                return false;
        return true;
    }

    private static bool CanUseCargo(int peer, WorldObject world)
    {
        if (world == null || world.Destroyed || world.def == null ||
            MirrorPartialStateGuard.ClassifyDefOnHost(peer, world.def) != DefDegradationReason.None ||
            !MirrorInteractionGuard.CanPeerMutateWorldObjectOnHost(peer, world)) return false;
        return world.AllComps.All(comp => comp != null &&
            MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peer, comp.GetType()) == DefDegradationReason.None);
    }

    private static bool CanAccessIndex(int peer, CargoWindowBinding binding, MethodInfo method)
    {
        for (Type? type = binding.WindowType; type != null && type != typeof(Window); type = type.BaseType)
            if (MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peer, type) != DefDegradationReason.None) return false;
        return method.IsPublic && !method.IsStatic && !method.IsAbstract &&
            MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peer, method.DeclaringType) == DefDegradationReason.None;
    }

    private static TransactionResource[] CargoResources(Map route, CargoSubmission request, int[] memberIds)
    {
        var resources = new Dictionary<(string Domain, int Id), TransactionResource>();
        void Add(TransactionResource resource) => resources[(resource.Domain, resource.Id)] = resource;
        Add(new("container.map.lifecycle", route.uniqueID));
        Add(request.Action == MapAction ? new("container.map.holder", request.OwnerIds[0])
            : new("container.world.lifecycle", 0));
        if (request.Action == WorldAction)
            foreach (int id in request.OwnerIds.Where(id => id >= 0).Distinct()) Add(new("container.world.holder", id));
        foreach (int id in memberIds.Distinct()) Add(TransactionResource.Entity(id));
        for (int i = 0; i < request.ComponentKeys.Length; i++)
            if (!string.IsNullOrEmpty(request.ComponentKeys[i]))
                Add(new(request.Action == MapAction ? "container.component" : "container.world.component",
                    ContainerTransferPlan.StableResourceId(request.Action + "/" + request.OwnerIds[i] + "/" + request.ComponentKeys[i])));
        return resources.Values.OrderBy(r => r.Domain, StringComparer.Ordinal).ThenBy(r => r.Id).ToArray();
    }

    private static bool ResolveCargo(int peer, Map route, InteractionOrder order, bool world, out HostCargoSnapshot snapshot)
    {
        snapshot = null!;
        if (!TryReadCargo(route, order, world, out var request) ||
            !CargoBindingsByKey.TryGetValue(request.WindowKey, out var binding) ||
            ResolveCommitMethod(binding, request.Method) is not { } method || !CanAccessIndex(peer, binding, method))
            return false;
        HostCargoSnapshot candidate = new() { Request = request, Binding = binding, Method = method,
            Resources = Array.Empty<TransactionResource>(), Members = Array.Empty<ContainerMemberRegistration>(),
            Epoch = RimCoopSession.HostEpoch };
        if (world)
        {
            if (!binding.IsWorldObjectBinding || binding.WorldOwnerFields.Length != request.OwnerIds.Length) return false;
            candidate.ResolvedOwners = new object?[request.OwnerIds.Length];
            var owners = new List<WorldObject>(request.OwnerIds.Length);
            for (int i = 0; i < request.OwnerIds.Length; i++)
            {
                if (request.OwnerIds[i] == -1)
                {
                    if (!string.IsNullOrEmpty(request.ComponentKeys[i])) return false;
                    continue;
                }
                if (EntityLookup.FindUniqueWorldObject(request.OwnerIds[i]) is not { Destroyed: false } owner ||
                    !CanUseCargo(peer, owner) || request.SourceMapId == owner.ID) return false;
                if (!owners.Any(existing => ReferenceEquals(existing, owner))) owners.Add(owner);
                var field = binding.WorldOwnerFields[i];
                if (binding.WorldOwnerIsComp[i])
                {
                    if (string.IsNullOrEmpty(request.ComponentKeys[i]) ||
                        ComponentIdentity.Resolve(owner.AllComps, request.ComponentKeys[i]) is not { } comp ||
                        !ReferenceEquals(comp.parent, owner) || !field.FieldType.IsInstanceOfType(comp)) return false;
                    candidate.ResolvedOwners[i] = comp;
                }
                else
                {
                    if (!string.IsNullOrEmpty(request.ComponentKeys[i]) || !field.FieldType.IsInstanceOfType(owner)) return false;
                    candidate.ResolvedOwners[i] = owner;
                }
            }
            if (owners.Count == 0) return false;
            candidate.WorldOwners = owners.ToArray();
            ReconstructWorldObjectTransferables(owners, request.Packed, out var items, out _);
            if (!ValidateResolvedCargo(request.Packed, items)) return false;
            var members = RegisterCargo(peer, items);
            if (members == null) return false;
            candidate.Members = members;
            candidate.Resources = CargoResources(route, request, items.Select(t => t.things[0].thingIDNumber).ToArray());
        }
        else
        {
            if (request.OwnerIds.Length != 1 || request.OwnerIds[0] <= 0 || binding.OwnerField == null) return false;
            var owner = EntityLookup.FindThingOnMap(route, request.OwnerIds[0]);
            if (owner == null || !owner.Spawned || !ReferenceEquals(owner.Map, route) || !CanUseCargo(peer, owner) ||
                !binding.OwnerField.FieldType.IsInstanceOfType(owner) && !binding.OwnerIsComp) return false;
            if (binding.OwnerIsComp)
            {
                if (owner is not ThingWithComps holder || string.IsNullOrEmpty(request.ComponentKeys[0]) ||
                    ComponentIdentity.Resolve(holder, request.ComponentKeys[0]) is not { } comp ||
                    !ReferenceEquals(comp.parent, owner) || !binding.OwnerField.FieldType.IsInstanceOfType(comp)) return false;
                candidate.OwnerComponent = comp;
            }
            else if (!string.IsNullOrEmpty(request.ComponentKeys[0])) return false;
            ReconstructMapTransferables(route, request.Packed, out var items, out _);
            if (!ValidateResolvedCargo(request.Packed, items)) return false;
            var members = RegisterCargo(peer, items);
            if (members == null) return false;
            candidate.OwnerThing = owner;
            candidate.Members = members;
            if (binding.OwnerIsComp &&
                ComponentIdentity.Resolve((ThingWithComps)owner, request.ComponentKeys[0]) is { } nativeComp &&
                !ReferenceEquals(nativeComp, candidate.OwnerComponent)) return false;
            candidate.Resources = CargoResources(route, request, items.Select(t => t.things[0].thingIDNumber).ToArray());
        }
        if (candidate.Resources.Length is 0 or > 32) return false;
        snapshot = candidate;
        return true;
    }

    private static ContainerMemberRegistration[]? RegisterCargo(int peer, List<TransferableOneWay> items)
    {
        var result = new ContainerMemberRegistration[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            var thing = items[i].things[0];
            if (!CanUseCargo(peer, thing) || !ContainerTransferPlan.TryRegister(thing, items[i].CountToTransfer, out result[i]))
                return null;
        }
        return result;
    }

    private static bool CargoStillCurrent(int peer, Map map, InteractionOrder order, bool world, HostCargoSnapshot expected)
    {
        if (!CargoLifecycleValid(map, expected) || !ResolveCargo(peer, map, order, world, out var actual) ||
            !ReferenceEquals(expected.Binding, actual.Binding) || expected.Method != actual.Method ||
            !ReferenceEquals(expected.OwnerThing, actual.OwnerThing) ||
            !ReferenceEquals(expected.OwnerComponent, actual.OwnerComponent) ||
            expected.Members.Length != actual.Members.Length || expected.WorldOwners.Length != actual.WorldOwners.Length ||
            expected.ResolvedOwners.Length != actual.ResolvedOwners.Length) return false;
        for (int i = 0; i < expected.Members.Length; i++)
            if (!expected.Members[i].Matches(actual.Members[i])) return false;
        for (int i = 0; i < expected.WorldOwners.Length; i++)
            if (!ReferenceEquals(expected.WorldOwners[i], actual.WorldOwners[i])) return false;
        for (int i = 0; i < expected.ResolvedOwners.Length; i++)
            if (!ReferenceEquals(expected.ResolvedOwners[i], actual.ResolvedOwners[i])) return false;
        return true;
    }

    private static bool CargoLifecycleValid(Map route, HostCargoSnapshot expected) =>
        !route.Disposed && expected.Epoch == RimCoopSession.HostEpoch &&
        (expected.OwnerThing == null || expected.OwnerThing.Spawned && ReferenceEquals(expected.OwnerThing.Map, route) &&
            ReferenceEquals(EntityLookup.FindThingOnMap(route, expected.OwnerThing.thingIDNumber), expected.OwnerThing)) &&
        (expected.OwnerComponent == null || ReferenceEquals(expected.OwnerComponent.parent, expected.OwnerThing)) &&
        expected.WorldOwners.All(owner => !owner.Destroyed &&
            ReferenceEquals(EntityLookup.FindUniqueWorldObject(owner.ID), owner));

    private static HostMutationCommitResult CommitCargo(int peer, Map map, InteractionOrder order, bool world, HostCargoSnapshot expected)
    {
        _nativeCargoOutcomeUnknown = false;
        if (!CargoStillCurrent(peer, map, order, world, expected)) return HostMutationCommitResult.NotCommitted;
        // This flag belongs to this exact two-pass snapshot. A rejected stale re-resolution never
        // makes a later verification mistake old source presence for a completed transfer.
        expected.CommitAttempted = true;
        bool accepted = world
            ? TryExecuteWorldCargoWindowAccept(expected.Request.WindowKey, expected.Request.Method,
                expected.Request.OwnerIds, expected.Request.ComponentKeys, expected.Request.Packed)
            : TryExecuteCargoWindowAccept(expected.Request.WindowKey, expected.Request.Method, expected.OwnerThing!,
                expected.Request.ComponentKeys[0], expected.Request.Packed);
        return accepted ? HostMutationCommitResult.Committed : _nativeCargoOutcomeUnknown
            ? HostMutationCommitResult.Unknown : HostMutationCommitResult.NotCommitted;
    }

    private static bool CargoCommitVerified(Map route, HostCargoSnapshot expected)
    {
        if (!CargoLifecycleValid(route, expected)) return false;
        var roots = expected.OwnerThing != null
            ? [expected.OwnerThing]
            : expected.WorldOwners.Cast<object>();
        if (IndexCargoHolders(roots) is not { } current) return false;
        var sourceIds = expected.Members.Select(member => member.ThingId).ToHashSet();
        foreach (var member in expected.Members)
        {
            bool Have(Thing? candidate, int count, out string owner)
            {
                owner = string.Empty;
                return candidate != null && !candidate.Destroyed && candidate.stackCount == count &&
                    candidate.def?.defName == member.Definition && ContainerTransferPlan.TryDescribeSource(candidate, out var address) &&
                    (owner = address.StableIdentity).Length > 0;
            }
            bool Own(Thing? candidate, int count, bool oldOwner) =>
                Have(candidate, count, out string owner) && (oldOwner ? owner == member.ExpectedOwner : owner != member.ExpectedOwner);

            current.TryGetValue(member.ThingId, out var original);
            if (Own(original, member.AvailableCount - member.Count, oldOwner: true)) continue;
            if (!current.Values.Any(thing => !sourceIds.Contains(thing.thingIDNumber) &&
                    thing.thingIDNumber != member.ThingId && Own(thing, member.Count, oldOwner: false)))
                return false;
        }
        return true;
    }

    // This is a post-commit ownership witness, bounded just like request reconstruction. It deliberately
    // supports the exact SplitOff/full-stack destination move; no generic native bool means permission to
    // infer a consumption, arbitrary merge or a different valid capacity from an unchanged source.
    private static Dictionary<int, Thing>? IndexCargoHolders(IEnumerable<object> roots)
    {
        var result = new Dictionary<int, Thing>();
        var queue = new Queue<object>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var children = new List<IThingHolder>();
        void Enqueue(object? root)
        {
            if (root == null || !seen.Add(root)) return;
            queue.Enqueue(root);
        }
        foreach (object root in roots)
        {
            Enqueue(root);
            switch (root)
            {
                case WorldObject world when world.AllComps != null:
                    foreach (var comp in world.AllComps) Enqueue(comp);
                    break;
                case ThingWithComps thing when thing.AllComps != null:
                    foreach (var comp in thing.AllComps) Enqueue(comp);
                    break;
            }
        }
        try
        {
            while (queue.TryDequeue(out object? root))
            {
                if (seen.Count > 4096 || root == null) return null;
                if (root is Thing thing)
                {
                    if (!thing.Destroyed && thing.stackCount > 0 && thing.thingIDNumber > 0 &&
                        result.TryGetValue(thing.thingIDNumber, out var prior) && !ReferenceEquals(prior, thing)) return null;
                    if (thing.thingIDNumber > 0) result[thing.thingIDNumber] = thing;
                }
                if (root is not IThingHolder holder) continue;
                if (holder.GetDirectlyHeldThings() is { } held)
                    foreach (Thing item in held) Enqueue(item);
                children.Clear();
                holder.GetChildHolders(children);
                foreach (var child in children) Enqueue(child);
            }
            return result;
        }
        catch { return null; }
    }

    private static bool InvokeNative(MethodInfo method, Window stub)
    {
        bool previous = _executingMatchedHostCall;
        _executingMatchedHostCall = true;
        try
        {
            object? result = method.Invoke(stub, Array.Empty<object>());
            if (result is false) _nativeCargoOutcomeUnknown = true;
            return result is not false;
        }
        catch (Exception ex)
        {
            _nativeCargoOutcomeUnknown = true;
            // Reflection has crossed the native invocation boundary. Do not roll back,
            // replay or report a proved-unchanged denial; the receipt stays unknown.
            global::RimCoop.Sync.SyncFaultTracker.RecordCritical(
                global::RimCoop.Sync.SyncFaultCategory.AuthoritativeExecution,
                "UniversalTransferableRelay.InvokeNative", ex.InnerException ?? ex);
            Console.Error.WriteLine("[T504-DIAG] " + ex);
            return false;
        }
        finally { _executingMatchedHostCall = previous; }
    }

    internal static bool TryExecuteCargoWindowAccept(string windowTypeFullName, string commitMethodName,
        Thing? ownerThing, string ownerCompTypeName, string packedEntries)
    {
        if (ownerThing == null || !ownerThing.Spawned || ownerThing.Map == null ||
            !ReferenceEquals(RimCoop.Core.EntityLookup.FindThingOnMap(ownerThing.Map, ownerThing.thingIDNumber), ownerThing))
            return false;
        if (!CargoBindingsByKey.TryGetValue(windowTypeFullName, out var binding) || binding.OwnerField == null)
            return false;

        MethodInfo? commitMethod = ResolveCommitMethod(binding, commitMethodName);
        if (commitMethod == null) return false;
        object? resolvedOwner = ownerThing;
        if (binding.OwnerIsComp)
        {
            if (ownerThing is not ThingWithComps twc) return false;
            var foundComp = ComponentIdentity.Resolve(twc, ownerCompTypeName);
            if (foundComp == null || !binding.OwnerField.FieldType.IsInstanceOfType(foundComp)) return false;
            resolvedOwner = foundComp;
        }

        ReconstructMapTransferables(ownerThing.Map, packedEntries, out var reconstructed, out _);
        var stub = (Window)RuntimeHelpers.GetUninitializedObject(binding.WindowType);
        binding.OwnerField.SetValue(stub, resolvedOwner);
        binding.TransferablesField.SetValue(stub, reconstructed);
        try { binding.RecacheCountMethod?.Invoke(stub, Array.Empty<object>()); } catch { return false; }
        if (!ValidateResolvedCargo(packedEntries, reconstructed)) return false;
        if (!InvokeNative(commitMethod, stub)) return false;
        if (RimCoopSession.IsHost)
        {
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(ownerThing, ownerThing.Map);
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(ownerThing.Map, MapSubstateKind.ModComponents);
        }
        return true;
    }

    public static void ExecuteWorldCargoWindowAccept(
        string windowTypeFullName,
        string commitMethodName,
        int[] worldObjectIds,
        string[] ownerCompKeys,
        string packedEntries)
    {
        SubmitCargo(new(WorldAction, null, windowTypeFullName, commitMethodName,
            worldObjectIds, ownerCompKeys, packedEntries));
    }

    internal static bool TryExecuteWorldCargoWindowAccept(
        string windowTypeFullName,
        string commitMethodName,
        int[]? worldObjectIds,
        string[]? ownerCompKeys,
        string packedEntries)
    {
        if (string.IsNullOrEmpty(windowTypeFullName) ||
            worldObjectIds == null ||
            ownerCompKeys == null ||
            worldObjectIds.Length != ownerCompKeys.Length)
        {
            return false;
        }
        if (!CargoBindingsByKey.TryGetValue(windowTypeFullName, out var binding) ||
            !binding.IsWorldObjectBinding ||
            binding.WorldOwnerFields.Length != worldObjectIds.Length)
        {
            return false;
        }

        var resolvedOwners = new object?[worldObjectIds.Length];
        var involvedWorldObjects = new List<WorldObject>(worldObjectIds.Length);
        for (int i = 0; i < worldObjectIds.Length; i++)
        {
            int woId = worldObjectIds[i];
            if (woId <= 0)
            {
                if (woId != -1 || !string.IsNullOrEmpty(ownerCompKeys[i])) return false;
                resolvedOwners[i] = null;
                continue;
            }

            var wo = EntityLookup.FindUniqueWorldObject(woId);
            if (wo == null || wo.Destroyed)
                return false;

            if (!involvedWorldObjects.Contains(wo))
                involvedWorldObjects.Add(wo);

            if (binding.WorldOwnerIsComp[i])
            {
                var comp = ComponentIdentity.Resolve(wo.AllComps, ownerCompKeys[i]);
                if (comp == null || comp.parent != wo || !binding.WorldOwnerFields[i].FieldType.IsInstanceOfType(comp))
                    return false;
                resolvedOwners[i] = comp;
            }
            else
            {
                if (!binding.WorldOwnerFields[i].FieldType.IsInstanceOfType(wo))
                    return false;
                resolvedOwners[i] = wo;
            }
        }

        if (involvedWorldObjects.Count == 0)
            return false;

        ReconstructWorldObjectTransferables(involvedWorldObjects, packedEntries, out var reconstructed, out _);

        MethodInfo? commitMethod = ResolveCommitMethod(binding, commitMethodName);
        if (commitMethod == null) return false;
        var stub = (Window)RuntimeHelpers.GetUninitializedObject(binding.WindowType);
        for (int i = 0; i < resolvedOwners.Length; i++)
            binding.WorldOwnerFields[i].SetValue(stub, resolvedOwners[i]);
        binding.TransferablesField.SetValue(stub, reconstructed);
        try { binding.RecacheCountMethod?.Invoke(stub, Array.Empty<object>()); } catch { return false; }
        if (!ValidateResolvedCargo(packedEntries, reconstructed)) return false;
        if (!InvokeNative(commitMethod, stub)) return false;

        if (RimCoopSession.IsHost)
        {
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
        }
        return true;
    }

    private static MethodInfo? ResolveCommitMethod(CargoWindowBinding binding, string commitMethodName)
    {
        for (int i = 0; i < binding.CommitMethods.Count; i++)
        {
            if (string.Equals(binding.CommitMethods[i].Name, commitMethodName, StringComparison.Ordinal))
                return binding.CommitMethods[i];
        }
        return null;
    }

    private static bool ValidateResolvedCargo(string packedEntries, List<TransferableOneWay> reconstructed)
    {
        var requested = ParseStrictEntries(packedEntries);
        if (requested.Count == 0 || requested.Count > 32 || reconstructed.Count != requested.Count) return false;
        var ids = new HashSet<int>();
        for (int i = 0; i < requested.Count; i++)
        {
            var (thingId, count) = requested[i];
            if (thingId <= 0 || !ids.Add(thingId)) return false;
            var entry = reconstructed[i];
            if (entry == null || entry.things is not { Count: 1 } things || things[0] == null ||
                things[0].thingIDNumber != thingId || entry.CountToTransfer != count ||
                !ContainerTransferPlan.TryRegister(things[0], count, out var registration) ||
                !ContainerTransferPlan.Matches(things[0], registration)) return false;
        }
        return true;
    }

    public static bool TryExtractWindowTransferables(Window? window, out List<TransferableOneWay>? transferables)
    {
        transferables = null;
        if (window == null) return false;

        var type = window.GetType();
        if (!WindowTransferablesCache.TryGetValue(type, out var field))
        {
            for (Type? t = type; t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < declared.Length; i++)
                {
                    if (typeof(List<TransferableOneWay>).IsAssignableFrom(declared[i].FieldType))
                    {
                        field = declared[i];
                        break;
                    }
                }
                if (field != null) break;
            }
            WindowTransferablesCache[type] = field;
        }

        if (field == null) return false;
        transferables = field.GetValue(window) as List<TransferableOneWay>;
        return transferables != null;
    }

    public static bool TryPackWindowTransferables(Window? window, out string packed)
    {
        packed = string.Empty;
        if (!TryExtractWindowTransferables(window, out var list) || list == null)
            return false;
        packed = PackTransferables(list);
        return true;
    }
    public static void AppendSelectedTransferables(StringBuilder sb, List<TransferableOneWay> transferables)
    {
        ArgumentNullException.ThrowIfNull(sb);
        if (transferables == null) return;

        bool first = true;
        for (int i = 0; i < transferables.Count; i++)
        {
            var t = transferables[i];
            if (t == null || t.CountToTransfer <= 0 || t.things == null || t.things.Count == 0) continue;
            int remaining = t.CountToTransfer;
            for (int j = 0; j < t.things.Count && remaining > 0; j++)
            {
                var thing = t.things[j];
                if (thing == null) continue;
                int take = Math.Min(remaining, thing.stackCount);
                if (take <= 0) continue;
                if (!first) sb.Append(';');
                first = false;
                sb.Append(thing.thingIDNumber).Append(':').Append(take);
                remaining -= take;
            }
        }
    }

    public static string PackTransferables(List<TransferableOneWay> transferables)
    {
        var sb = new StringBuilder(256);
        AppendSelectedTransferables(sb, transferables);
        return sb.ToString();
    }

    private static List<(int ThingId, int Count)> ParseStrictEntries(string entriesSegment)
    {
        var result = new List<(int ThingId, int Count)>();
        if (string.IsNullOrEmpty(entriesSegment)) return result;
        string[] fields = entriesSegment.Split(';');
        if (fields.Length > 32) return new();
        var ids = new HashSet<int>();
        foreach (string entry in fields)
        {
            string[] pair = entry.Split(':');
            if (pair.Length != 2 || !int.TryParse(pair[0], out int thingId) || thingId <= 0 || !ids.Add(thingId) ||
                !int.TryParse(pair[1], out int count) || count <= 0 || entry != thingId + ":" + count)
                return new();
            result.Add((thingId, count));
        }
        return result;
    }

    public static List<(int ThingId, int Count)> ParseEntries(string entriesSegment)
    {
        var result = new List<(int ThingId, int Count)>();
        if (string.IsNullOrEmpty(entriesSegment)) return result;

        foreach (string entry in entriesSegment.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = entry.IndexOf(':');
            if (colon <= 0) continue;
            if (!int.TryParse(entry.Substring(0, colon), out int thingId)) continue;
            if (!int.TryParse(entry.Substring(colon + 1), out int count) || count <= 0) continue;
            result.Add((thingId, count));
        }
        return result;
    }

    /// <summary>
    /// Shared spectator-safe submission helper for map cargo dialogs (caravan, transporter, portal).
    /// Emits <c>RimCoop_SendFailed</c> locally on transport failure for non-spectator clients.
    /// </summary>
    internal static bool SubmitMapCargoAction(
        int mapId,
        ColonyStateActionKind kind,
        int targetId,
        int intParam,
        string defName,
        string payload)
    {
        if (CoopPresenceManager.IsLocalSpectator)
            return false;
        bool sent = ColonyStateSync.SendClientStateAction(mapId, kind, targetId, intParam, defName, payload);
        if (!sent)
            ColonyStateSync.NotifyClientSendFailed();
        return sent;
    }

    /// <summary>
    /// Reconstructs and merges transferable stacks from <c>thingId:count;...</c> using a caller-supplied
    /// resolver without any artificial stack count cap (preserves transporter multi-stack loading).
    /// </summary>
    internal static List<TransferableOneWay> BuildMergedTransferables(
        string entriesSegment,
        Func<int, Thing?> resolveThing,
        TransferAsOneMode mode = TransferAsOneMode.PodsOrCaravanPacking)
    {
        ArgumentNullException.ThrowIfNull(resolveThing);
        var hostTransferables = new List<TransferableOneWay>();
        var addedThings = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
        foreach (var (thingId, count) in ParseEntries(entriesSegment))
        {
            var thing = resolveThing(thingId);
            if (thing == null || thing.Destroyed || !addedThings.Add(thing)) continue;
            int clamped = Math.Clamp(count, 0, thing.stackCount);
            if (clamped <= 0) continue;

            var tow = TransferableUtility.TransferableMatching(thing, hostTransferables, mode);
            if (tow == null)
            {
                tow = new TransferableOneWay();
                hostTransferables.Add(tow);
            }
            tow.things.Add(thing);
            tow.AdjustBy(clamped);
        }
        return hostTransferables;
    }

    public static void ReconstructMapTransferables(
        Map map,
        string entriesSegment,
        out List<TransferableOneWay> transferables,
        out List<Pawn> pawns)
    {
        transferables = new List<TransferableOneWay>();
        pawns = new List<Pawn>();
        if (map == null || string.IsNullOrEmpty(entriesSegment)) return;

        var candidates = new Dictionary<int, Thing>();
        var singleIdentity = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<IThingHolder>();
        var children = new List<IThingHolder>();
        bool valid = true;

        void EnqueueHolder(IThingHolder? holder)
        {
            if (holder != null && seen.Add(holder)) queue.Enqueue(holder);
        }
        void IndexThing(Thing? thing)
        {
            if (thing == null || thing.Destroyed) return;
            if (thing is Pawn pawn)
            {
                EnqueueHolder(pawn.inventory);
                EnqueueHolder(pawn.equipment);
                EnqueueHolder(pawn.apparel);
            }
            if (thing is ThingWithComps { AllComps: { } comps })
                for (int i = 0; i < comps.Count; i++) EnqueueHolder(comps[i] as IThingHolder);
            if (thing.thingIDNumber <= 0) return;
            if (candidates.TryGetValue(thing.thingIDNumber, out var old) && !ReferenceEquals(old, thing))
                valid = false;
            else
            {
                candidates[thing.thingIDNumber] = thing;
                singleIdentity.Add(thing);
            }
        }

        EnqueueHolder(map);
        if (map.listerThings?.AllThings is { } listed)
            for (int i = 0; i < listed.Count; i++) IndexThing(listed[i]);
        // Keep the vanilla corpse inventory candidates, but combine them with the generic holder graph.
        if (map.listerThings?.ThingsInGroup(ThingRequestGroup.Corpse) is { } corpses)
            for (int i = 0; i < corpses.Count; i++)
                if (corpses[i] is Corpse { InnerPawn: { } innerPawn }) IndexThing(innerPawn);
        while (valid && queue.TryDequeue(out var holder))
        {
            if (seen.Count > 4096) { valid = false; break; }
            children.Clear();
            try
            {
                var held = holder.GetDirectlyHeldThings();
                if (held != null) for (int i = 0; i < held.Count; i++) IndexThing(held[i]);
                holder.GetChildHolders(children);
            }
            catch (Exception ex)
            {
                global::RimCoop.Sync.SyncFaultTracker.RecordRecoverable(
                    global::RimCoop.Sync.SyncFaultCategory.OptionalReflection,
                    "UniversalTransferableRelay.IndexThings", ex);
                valid = false;
                break;
            }
            for (int i = 0; i < children.Count; i++) EnqueueHolder(children[i]);
        }
        if (valid) valid = candidates.Count == singleIdentity.Count;
        if (valid) TryBuildTransferables(candidates, entriesSegment, out transferables, out pawns);
    }

    private static bool TryBuildTransferables(IReadOnlyDictionary<int, Thing> candidates,
        string packedEntries, out List<TransferableOneWay> transferables, out List<Pawn> pawns)
    {
        transferables = new List<TransferableOneWay>();
        pawns = new List<Pawn>();
        var entries = ParseStrictEntries(packedEntries);
        if (entries.Count == 0 || entries.Count > 32) return false;
        var requested = new HashSet<int>();
        foreach (var (thingId, count) in entries)
        {
            if (thingId <= 0 || count <= 0 || !requested.Add(thingId) ||
                !candidates.TryGetValue(thingId, out var thing) || thing.Destroyed || thing.stackCount < count ||
                !ContainerTransferPlan.TryRegister(thing, count, out var registration) ||
                !ContainerTransferPlan.Matches(thing, registration))
            {
                transferables.Clear(); pawns.Clear();
                return false;
            }
            var entry = new TransferableOneWay();
            entry.things.Add(thing);
            entry.AdjustTo(count);
            if (entry.CountToTransfer != count)
            {
                transferables.Clear(); pawns.Clear();
                return false;
            }
            transferables.Add(entry);
            if (thing is Pawn pawn) pawns.Add(pawn);
        }
        return true;
    }

    private static TransferableOneWay? CreateStrictOneWay(Thing member, int count)
    {
        if (!TryBuildTransferables(new Dictionary<int, Thing> { [member.thingIDNumber] = member },
            member.thingIDNumber + ":" + count, out var resolved, out _))
            return null;
        return resolved.Count == 1 ? resolved[0] : null;
    }

    internal static Thing? FindHeldThingOnMapPawns(Map? map, int thingId)
    {
        var allPawns = map?.mapPawns?.AllPawnsSpawned;
        if (allPawns != null)
        {
            for (int i = 0; i < allPawns.Count; i++)
            {
                var p = allPawns[i];
                if (p == null) continue;
                var carried = p.carryTracker?.CarriedThing;
                if (carried != null && carried.thingIDNumber == thingId)
                    return carried;
                var inv = p.inventory?.innerContainer;
                if (inv == null) continue;
                for (int j = 0; j < inv.Count; j++)
                {
                    if (inv[j]?.thingIDNumber == thingId)
                        return inv[j];
                }
            }
        }

        // #179-R1: Dialog_FormCaravan (Reform) also lists gear/inventory held by spawned Corpses.
        var corpses = map?.listerThings?.ThingsInGroup(ThingRequestGroup.Corpse);
        if (corpses != null)
        {
            for (int i = 0; i < corpses.Count; i++)
            {
                if (corpses[i] is not Corpse { InnerPawn: { } innerPawn })
                    continue;
                var inv = innerPawn.inventory?.innerContainer;
                if (inv != null)
                {
                    for (int j = 0; j < inv.Count; j++)
                    {
                        if (inv[j]?.thingIDNumber == thingId)
                            return inv[j];
                    }
                }
                var worn = innerPawn.apparel?.WornApparel;
                if (worn != null)
                {
                    for (int j = 0; j < worn.Count; j++)
                    {
                        if (worn[j]?.thingIDNumber == thingId)
                            return worn[j];
                    }
                }
                var equip = innerPawn.equipment?.AllEquipmentListForReading;
                if (equip != null)
                {
                    for (int j = 0; j < equip.Count; j++)
                    {
                        if (equip[j]?.thingIDNumber == thingId)
                            return equip[j];
                    }
                }
            }
        }
        return null;
    }

    public static void ReconstructWorldObjectTransferables(
        IReadOnlyList<WorldObject> worldObjects,
        string entriesSegment,
        out List<TransferableOneWay> transferables,
        out List<Pawn> pawns)
    {
        transferables = new List<TransferableOneWay>();
        pawns = new List<Pawn>();
        if (worldObjects == null || worldObjects.Count == 0 || string.IsNullOrEmpty(entriesSegment))
            return;

        var entries = ParseStrictEntries(entriesSegment);
        if (entries.Count == 0) return;
        TryBuildTransferables(IndexWorldThings(worldObjects), entriesSegment, out transferables, out pawns);
    }

    private static Dictionary<int, Thing> IndexWorldThings(IReadOnlyList<WorldObject> worldObjects)
    {
        var thingsById = new Dictionary<int, Thing>();
        var duplicateIds = new HashSet<int>();
        var queue = new Queue<IThingHolder>();
        var seen = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
        bool truncated = false;

        void EnqueueHolder(IThingHolder? holder)
        {
            if (holder != null && seen.Add(holder))
                queue.Enqueue(holder);
        }

        void IndexThing(Thing? t)
        {
            if (t == null || t.Destroyed || t.stackCount <= 0) return;
            if (t.thingIDNumber >= 0)
            {
                if (thingsById.TryGetValue(t.thingIDNumber, out var existing) && !ReferenceEquals(existing, t))
                    duplicateIds.Add(t.thingIDNumber);
                else
                    thingsById[t.thingIDNumber] = t;
            }
            EnqueueHolder(t as IThingHolder);
            if (t is Pawn p)
            {
                EnqueueHolder(p.inventory);
                EnqueueHolder(p.equipment);
                EnqueueHolder(p.apparel);
            }
            if (t is ThingWithComps twc && twc.AllComps != null)
            {
                for (int i = 0; i < twc.AllComps.Count; i++)
                    EnqueueHolder(twc.AllComps[i] as IThingHolder);
            }
        }

        for (int i = 0; i < worldObjects.Count; i++)
        {
            var wo = worldObjects[i];
            if (wo == null || wo.Destroyed) continue;
            EnqueueHolder(wo as IThingHolder);
            if (wo.AllComps != null)
            {
                for (int c = 0; c < wo.AllComps.Count; c++)
                    EnqueueHolder(wo.AllComps[c] as IThingHolder);
            }
            if (wo is Caravan caravan && caravan.pawns != null)
            {
                var caravanPawns = caravan.PawnsListForReading;
                if (caravanPawns != null)
                {
                    for (int p = 0; p < caravanPawns.Count; p++)
                        IndexThing(caravanPawns[p]);
                }
            }
        }

        var children = new List<IThingHolder>();
        while (queue.TryDequeue(out var holder))
        {
            if (seen.Count > 4096)
            {
                truncated = true;
                break;
            }
            children.Clear();
            try
            {
                var held = holder.GetDirectlyHeldThings();
                if (held != null)
                {
                    for (int i = 0; i < held.Count; i++)
                        IndexThing(held[i]);
                }
                holder.GetChildHolders(children);
            }
            catch (Exception ex)
            {
                global::RimCoop.Sync.SyncFaultTracker.RecordRecoverable(
                    global::RimCoop.Sync.SyncFaultCategory.OptionalReflection,
                    "UniversalTransferableRelay.IndexWorldThings", ex);
                truncated = true;
                continue;
            }
            for (int i = 0; i < children.Count; i++)
                EnqueueHolder(children[i]);
        }

        foreach (int id in duplicateIds) thingsById.Remove(id);
        if (truncated) thingsById.Clear();
        return thingsById;
    }

    public static string PackTilePair(PlanetTile startTile, PlanetTile destTile)
    {
        bool hasWorldGrid = Find.World?.grid != null;
        int stId = startTile.Valid ? startTile.tileId : -1;
        int stLayer = startTile.Valid && hasWorldGrid ? (startTile.Layer?.LayerID ?? 0) : 0;
        int dtId = destTile.Valid ? destTile.tileId : -1;
        int dtLayer = destTile.Valid && hasWorldGrid ? (destTile.Layer?.LayerID ?? 0) : 0;
        return $"{stId},{stLayer},{dtId},{dtLayer}";
    }

    public static bool TryUnpackTilePair(string header, out PlanetTile startTile, out PlanetTile destTile)
    {
        startTile = PlanetTile.Invalid;
        destTile = PlanetTile.Invalid;
        if (string.IsNullOrEmpty(header)) return false;

        string[] hdr = header.Split(',');
        if (hdr.Length < 4) return false;
        if (!int.TryParse(hdr[0], out int stId) ||
            !int.TryParse(hdr[1], out int stLayer) ||
            !int.TryParse(hdr[2], out int dtId) ||
            !int.TryParse(hdr[3], out int dtLayer))
        {
            return false;
        }

        startTile = stId >= 0 ? new PlanetTile(stId, stLayer) : PlanetTile.Invalid;
        destTile = dtId >= 0 ? new PlanetTile(dtId, dtLayer) : PlanetTile.Invalid;
        return true;
    }
}

// Scalar manifest codec. This DTO deliberately has no Thing, holder, Window or delegate field.
// It is carried in InteractionOrder.Key; the wire ceiling matches HostInteractionBus.DraftKeyLimit.
internal static class CargoRequestCodec
{
    internal const int MaxEncodedKeyBytes = HostInteractionBus.DraftKeyLimit;
    private const int MaxRawBytes = (MaxEncodedKeyBytes / 4) * 3;

    internal static bool TryOrder(string action, int routeMapId, string window, string method, int[] owners,
        string[] components, string packed, long epoch, out InteractionOrder order)
    {
        order = default;
        bool world;
        switch (action)
        {
            case "transferable.cargo.map": world = false; break;
            case "transferable.cargo.world": world = true; break;
            default: return false;
        }
        if (routeMapId < 0 || epoch <= 0 || !TryEncode(world, world ? -1 : routeMapId, window, method,
                owners, components, packed, epoch, out string key)) return false;
        order = new(action, routeMapId, owners[0], owners.Length > 1 ? owners[1] : 0,
            Expected: ContainerTransferPlan.Hash32(packed), Key: key);
        return true;
    }

    internal static bool TryRead(InteractionOrder order, bool world, long epoch,
        out UniversalTransferableRelay.CargoSubmission request)
    {
        request = null!;
        if (epoch <= 0 || order.Action != (world ? "transferable.cargo.world" : "transferable.cargo.map")) return false;
        if (string.IsNullOrEmpty(order.Key) || Encoding.UTF8.GetByteCount(order.Key) > MaxEncodedKeyBytes) return false;
        try
        {
            byte[] bytes = Convert.FromBase64String(order.Key);
            if (bytes.Length is 0 or > MaxRawBytes) return false;
            using var stream = new MemoryStream(bytes, false);
            using var reader = new BinaryReader(stream, Encoding.UTF8, false);
            bool expectedWorld = reader.ReadByte() == 1;
            int sourceMap = reader.ReadInt32();
            long quotedEpoch = reader.ReadInt64();
            string window = reader.ReadString();
            string method = reader.ReadString();
            int count = reader.ReadInt32();
            if (expectedWorld != world || quotedEpoch != epoch || count is < 1 or > 2 ||
                (world ? sourceMap != -1 : sourceMap != order.MapId) || stream.Position >= stream.Length) return false;
            var owners = new int[count];
            var components = new string[count];
            for (int i = 0; i < count; i++)
            {
                owners[i] = reader.ReadInt32();
                components[i] = reader.ReadString();
                if (owners[i] < 0 && components[i].Length != 0 || Encoding.UTF8.GetByteCount(components[i]) > 512) return false;
            }
            string packed = reader.ReadString();
            if (stream.Position != stream.Length || order.OwnerId != owners[0] ||
                order.SourceId != (owners.Length > 1 ? owners[1] : 0) ||
                order.Expected != ContainerTransferPlan.Hash32(packed) ||
                owners.Any(id => id == 0) || Encoding.UTF8.GetByteCount(window) is < 1 or > 256 ||
                Encoding.UTF8.GetByteCount(method) is < 1 or > 128 ||
                Encoding.UTF8.GetByteCount(packed) is < 1 or > 2048) return false;
            if (!TryEncode(world, sourceMap, window, method, owners, components, packed, epoch, out string canonical) ||
                !string.Equals(canonical, order.Key, StringComparison.Ordinal)) return false;
            request = new(order.Action, null, window, method, owners, components, packed, sourceMap);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or IOException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    private static bool TryEncode(bool world, int sourceMap, string window, string method, int[] owners,
        string[] components, string packed, long epoch, out string key)
    {
        key = "";
        if (epoch <= 0 || owners == null || components == null || owners.Length is < 1 or > 2 ||
            owners.Length != components.Length || string.IsNullOrEmpty(window) || string.IsNullOrEmpty(method) ||
            string.IsNullOrEmpty(packed) || owners.Any(id => id == 0) || world && sourceMap != -1 || !world && sourceMap < 0 ||
            Encoding.UTF8.GetByteCount(window) > 256 || Encoding.UTF8.GetByteCount(method) > 128 ||
            Encoding.UTF8.GetByteCount(packed) > 2048)
            return false;
        try
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(world ? (byte)1 : (byte)0);
                writer.Write(sourceMap);
                writer.Write(epoch);
                // Explicitly mask arbitrary reflection invocation: both strings must resolve in the
                // host's already registered binding tables before any reconstruction or mutation.
                writer.Write(window);
                writer.Write(method);
                writer.Write(owners.Length);
                for (int i = 0; i < owners.Length; i++)
                {
                    if (owners[i] < 0 && !string.IsNullOrEmpty(components[i]) || components[i] == null ||
                        Encoding.UTF8.GetByteCount(components[i]) > 512) return false;
                    writer.Write(owners[i]);
                    writer.Write(components[i]);
                }
                writer.Write(packed);
            }
            if (stream.Length > MaxRawBytes) return false;
            key = Convert.ToBase64String(stream.ToArray());
            if (Encoding.UTF8.GetByteCount(key) > MaxEncodedKeyBytes) { key = ""; return false; }
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or OverflowException)
        {
            return false;
        }
    }
}
