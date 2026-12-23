using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop;
using RimCoop.Commands;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

internal static class ContainerTransferChecks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Run(Action<string, Action> run)
    {
        run("T504_EndpointShape_MapWorldRootAndCell", EndpointShape);
        run("T504_TrueWorldAndMapRoots_NestedRoundTrip", RealHolderAddresses);
        run("T504_UniqueComponent_DuplicateAndStaleIdRejected", UniqueComponents);
        run("T504_NativeMember_CountOwnerAndEquipmentRevision", NativeMemberRegistration);
        run("T504_FullSplitPlaceDismiss_Validation", FourTransferModes);
        run("T504_UnreachableAndPlacementFailure_NoRemovalFirst", RefusalBeforeMutation);
        run("T504_TwoPeersSameMember_DifferentMembersAndHolders", ResourceContention);
        run("T504_LastSeat_SlotAndSharedCapacity", SeatAndCapacity);
        run("T504_CommitBreakFlow_NoCompensatingRetry", InterruptionsAndOwnership);
        run("T504_MapChangeDisconnectDestroy_PreservesMembership", SessionBoundaries);
        run("T504_ExistingInputs_NormalizedWithoutRepeat", NormalizedInputs);
        run("T504_ProductionWorldWindow_NativeCommitAndStrictManifest", ProductionWorldWindow);
        run("T504_ProductionMapWindow_NativeCommitAndLedgerReceipt", ProductionMapWindowLedger);
        run("T504_HostMutation_TwoPassAndSingleNativeCommit", HostPlanNativeCommit);
        run("T504_ManifestScanner_DuplicateIdAndTruncationRejected", ManifestScanner);
        run("T504_SourceFiles_ProductionBindingWithoutModHook", SourceAudit);
    }

    private static ContainerTransferEndpoint Source(int id = 101) =>
        new(ContainerTransferScope.Map, 7, 901, "Unique.Container", "T:77", SlotKey: "slot-a");

    private static ContainerMemberRegistration Member(ContainerTransferEndpoint owner, int id = 101,
        int available = 10, int count = 4, string? revision = null) =>
        new(id, "Synthetic.T504", count, revision ?? Hash($"member:{id}:{available}:{owner.StableIdentity}"),
            owner.StableIdentity, available);

    private static ContainerMemberObservation Observation(ContainerMemberRegistration member) =>
        new(true, member.ThingId, member.ExpectedOwner, member.AvailableCount, member.Revision);

    private static ContainerTransferPlan Make(ContainerTransferMode mode, ContainerTransferEndpoint? source = null,
        ContainerTransferEndpoint? destination = null, ContainerMemberRegistration? member = null)
    {
        var from = source ?? Source();
        var registration = member ?? Member(from, count: mode is ContainerTransferMode.Handover
            or ContainerTransferMode.Dismiss ? 10 : 4);
        Check(ContainerTransferPlan.TryCreate(mode, from, destination, registration, out var plan), "plan rejected");
        return plan!;
    }

    private static void EndpointShape()
    {
        var world = new ContainerTransferEndpoint(ContainerTransferScope.World, -1, 17, "Holder", "R:Nested|A");
        Check(world.IsValid && world.RootId == 17 && world.MapId == -1, "world root");
        Check(ComponentReferences.ResolveHolder(null!, A(world)) == null, "unregistered world accepted");
        var cell = new ContainerTransferEndpoint(ContainerTransferScope.Map, 7, 901, X: 3, Z: 4,
            ChangesSharedState: false);
        Check(cell.IsMapPosition && cell.StableIdentity.Contains(":901:"), "native source root lost at cell");
        Check(!new ContainerTransferEndpoint(ContainerTransferScope.World, 0, 17).IsValid, "world has map");
        Check(!new ContainerTransferEndpoint(ContainerTransferScope.Map, 7, 901, X: 3).IsValid, "partial cell");
        Check(!new ContainerTransferEndpoint(ContainerTransferScope.Map, 7, 901, "C", X: 3, Z: 4).IsValid,
            "component cell path is ambiguous");
        Check(ContainerTransferPlan.StableHash("a") != ContainerTransferPlan.StableHash("b"), "hash identity");
    }

    private static void RealHolderAddresses()
    {
        using var fixture = new NativeHolderFixture();
        string directKey = ComponentIdentity.Key(fixture.Cargo);
        var directEndpoint = new ContainerTransferEndpoint(ContainerTransferScope.World, -1, fixture.Root.ID, directKey, "");
        Check(ComponentReferences.TryDescribeHolder(fixture.Member.holdingOwner!.Owner!, out ComponentHolderAddress expectedAddress),
            $"cannot describe world component: {fixture.Root.ID}, {directKey}");
        Check(expectedAddress.World && expectedAddress.RootId == fixture.Root.ID &&
            !string.IsNullOrEmpty(expectedAddress.ComponentKey), "wrong world/component root");
        Check(ReferenceEquals(ComponentReferences.ResolveHolder(Current.Game, expectedAddress), fixture.Cargo),
            "holder address did not round trip");
        Check(ReferenceEquals(ComponentReferences.ResolveHolder(Current.Game, A(directEndpoint)), fixture.Cargo), "root not registered");
        ComponentReferences.TryDescribeHolder(fixture.NestedMember.holdingOwner!.Owner!, out ComponentHolderAddress nested);
        Check(nested.NestedPath.Contains("R:", StringComparison.Ordinal), $"nested path missing R: {nested}");
        Check(ReferenceEquals(ComponentReferences.ResolveHolder(Current.Game, nested), fixture.NestedMember.holdingOwner.Owner),
            $"nested address not resolved: endpoint={nested}, comp={ComponentIdentity.Key(fixture.EquipmentPocket)}");
        bool mapDescribed = ComponentReferences.TryDescribeHolder(fixture.MapMember.holdingOwner!.Owner!, out ComponentHolderAddress mapAddress);
        Check(fixture.Map.listerThings.AllThings.Any(t => t.thingIDNumber == 707 && t.Spawned), "unregistered map root");
        Check(mapDescribed &&
            mapAddress.World == false && mapAddress.MapId == fixture.Map.uniqueID &&
            ReferenceEquals(ComponentReferences.ResolveHolder(Current.Game, mapAddress), fixture.MapMember.holdingOwner.Owner),
            "map component path did not round trip");
        fixture.Game.Maps!.Remove(fixture.Map);
        Check(ComponentReferences.ResolveHolder(Current.Game, mapAddress) == null, "destroyed map resolved");
        fixture.Game.Maps.Add(fixture.Map);
        Check(ReferenceEquals(ComponentReferences.ResolveHolder(Current.Game, mapAddress), fixture.MapMember.holdingOwner.Owner),
            "remount did not recover existing authoritative owner");
    }

    private static void UniqueComponents()
    {
        using var fixture = new NativeHolderFixture();
        var duplicate = new NativeCargoComp { parent = fixture.Root, Identity = "source" };
        duplicate.Inner = new ThingOwner<Thing>(duplicate);
        fixture.Root.AllComps.Add(duplicate);
        Check(!ComponentReferences.TryDescribeHolder(fixture.Cargo, out _), "duplicate component identity was accepted");
        duplicate.Identity = "second";
        Check(ComponentReferences.TryDescribeHolder(duplicate, out _), "distinct stable component identity rejected");
        var staleSecondKey = ComponentIdentity.Key(duplicate);
        fixture.Root.AllComps.Remove(duplicate);
        Check(ComponentReferences.ResolveHolder(Current.Game,
            A(new ContainerTransferEndpoint(ContainerTransferScope.World, -1, fixture.Root.ID, staleSecondKey, ""))) == null,
            "stale second component path resolved");
        Check(ComponentReferences.TryDescribeHolder(fixture.Cargo, out ComponentHolderAddress endpoint), "unique component not restored");
        int oldRoot = fixture.Root.ID;
        fixture.Root.ID = oldRoot + 500;
        Check(ComponentReferences.ResolveHolder(Current.Game, endpoint) == null &&
            !ContainerTransferPlan.Matches(fixture.Member, Member(E(endpoint), id: fixture.Member.thingIDNumber, available: 45, count: 45)),
            "old world root id resolved");
        fixture.Root.ID = oldRoot;
        var different = new ContainerTransferEndpoint(ContainerTransferScope.World, endpoint.MapId, endpoint.RootId,
            endpoint.ComponentKey + "not-the-registered-key", endpoint.NestedPath);
        Check(ComponentReferences.ResolveHolder(Current.Game, A(different)) == null, "unregistered component key accepted");
    }

    private static void NativeMemberRegistration()
    {
        using var fixture = new NativeHolderFixture();
        ContainerMemberRegistration expected = default;
        Check(ContainerTransferPlan.Observe(fixture.Member).Exists &&
            ContainerTransferPlan.TryRegister(fixture.Member, 20, out expected), "native registration");
        Check(expected.AvailableCount == 45 && expected.Revision.Length == 64, "native count/revision missing");
        Check(ContainerTransferPlan.Matches(fixture.Member, expected), "same native member mismatch");
        fixture.Member.stackCount = 25;
        Check(!ContainerTransferPlan.Matches(fixture.Member, expected), "native partial stack drift accepted");
        fixture.Member.stackCount = 45;
        fixture.Member.thingIDNumber++;
        Check(!ContainerTransferPlan.Matches(fixture.Member, expected), "old member id accepted");
        fixture.Member.thingIDNumber--;
        ContainerMemberRegistration equipmentQuote = default;
        Check(ContainerTransferPlan.TryDescribeSource(fixture.NestedMember, out var before) &&
            ContainerTransferPlan.TryRegister(fixture.NestedMember, 2, out equipmentQuote), "nested equipment path");
        fixture.EquipmentPocket.Inner.InnerListForReading.Remove(fixture.NestedMember);
        fixture.Equipment.Inner.InnerListForReading.Add(fixture.NestedMember);
        fixture.NestedMember.holdingOwner = fixture.Equipment.Inner;
        Check(ContainerTransferPlan.Observe(fixture.NestedMember).Exists &&
            !ContainerTransferPlan.Matches(fixture.NestedMember, equipmentQuote),
            "equipment ownership change retained an old revision");
    }

    private static void FourTransferModes()
    {
        using var fixture = new NativeHolderFixture();
        var (source, destination) = fixture.CargoEndpoints();
        var member = ContainerTransferPlan.Observe(fixture.Member);
        Check(ContainerTransferPlan.TryCreate(ContainerTransferMode.Handover, source, destination, member, out var full) &&
            full.Mode == ContainerTransferMode.Handover, "full handover");
        Check(ContainerTransferPlan.TryCreate(ContainerTransferMode.SplitStack, source, destination,
            member with { Count = 20 }, out var split) && split.Member.Count == 20, "partial split");
        Check(!ContainerTransferPlan.TryCreate(ContainerTransferMode.Handover, source, destination,
            member with { Count = 20 }, out _), "partial handover not registered as a split");
        Check(!ContainerTransferPlan.TryCreate(ContainerTransferMode.SplitStack, source, destination,
            member, out _), "full stack treated as split");
        Check(ContainerTransferPlan.TryCreate(fixture.MapMember, 4, null,
            new ContainerPlaceEndpoint(ContainerTransferScope.Map, fixture.Map.uniqueID, 3, 4), out var place) &&
            place.Mode == ContainerTransferMode.Place, "place");
        Check(ContainerTransferPlan.TryCreate(ContainerTransferMode.Dismiss, source, null, member, out var dismissed) &&
            dismissed.Destination == null, "dismiss");
        Check(!ContainerTransferPlan.TryCreate(ContainerTransferMode.Dismiss, source, destination,
            member, out _), "dismiss acquired a destination");
    }

    private static void RefusalBeforeMutation()
    {
        using var fixture = new NativeHolderFixture();
        int commits = 0, refresh = 0;
        foreach (var state in new[] { "blocked-cell", "full-container", "wrong-owner", "wrong-count", "old-id" })
        {
            Check(ContainerTransferPlan.TryCreate(fixture.MapMember, 4, null,
                new ContainerPlaceEndpoint(ContainerTransferScope.Map, fixture.Map.uniqueID, 9, 9), out var current), "native place");
            var observation = Observation(current.Member);
            if (state == "wrong-owner") observation = observation with { ExpectedOwner = "m:7:999::" };
            if (state == "wrong-count") observation = observation with { AvailableCount = observation.AvailableCount - 1 };
            if (state == "old-id") observation = observation with { ThingId = observation.ThingId + 1 };
            var result = current.Begin(() => observation, () => state is not ("blocked-cell" or "full-container"),
                () => { commits++; return true; }, null, () => refresh++);
            Check(!result.Accepted && !result.IsUnknown && current.Phase == ContainerTransferPhase.Rejected,
                $"{state} accepted before validation");
        }
        Check(commits == 0 && fixture.MapMember.stackCount == 8 && refresh == 0, "failed placement removed or split an item");
    }

    private static void ResourceContention()
    {
        using var fixture = new NativeHolderFixture();
        var first = fixture.Handover(fixture.Member, fixture.Destination);
        var same = fixture.Handover(fixture.Member, fixture.Destination);
        using (var peerA = new ReservationProbe(first.Resources()))
            Check(!peerA.TryAcquire(same.Resources()), "two peers reserved same member");
        var split = fixture.Split(fixture.Member, 20, fixture.Destination);
        var other = fixture.Split(fixture.AlternateMember, 20, fixture.Destination);
        using (var one = new ReservationProbe(split.Resources()))
        {
            Check(!one.TryAcquire(other.Resources()), "unknown shared target capacity was not serialized");
            var independent = fixture.Split(fixture.AlternateMember, 20, fixture.AlternateCargo);
            Check(one.TryAcquire(independent.Resources()), "independent holder/capacity roots blocked");
        }
        using (var owner = new ReservationProbe(split.Resources()))
            Check(!owner.TryAcquire(first.Resources()), "same member/holder bypassed an exclusive lease");
    }

    private static void SeatAndCapacity()
    {
        using var fixture = new NativeHolderFixture();
        Check(ComponentReferences.TryDescribeHolder(fixture.Destination, out ComponentHolderAddress targetAddress), "last seat target");
        var target = E(targetAddress) with { SlotKey = "last-seat", CapacityKey = "holder:910|trip:4|shared:capacity" };
        var a = fixture.FullTransfer(fixture.Member, target, ContainerTransferMode.Handover);
        var b = fixture.FullTransfer(fixture.AlternateMember, target, ContainerTransferMode.Handover);
        using (var reservation = new ReservationProbe(a.Resources()))
            Check(!reservation.TryAcquire(b.Resources()), "last seat was double-booked");
        var c = fixture.FullTransfer(fixture.AlternateMember, target with { SlotKey = "different-slot" }, ContainerTransferMode.Handover);
        Check(CanShare(a.Resources(), c.Resources(), "container.holder"), "destination holder not reserved: " + Keys(a.Resources()) + " / " + Keys(c.Resources()));
        Check(CanShare(a.Resources(), c.Resources(), "container.capacity"), "shared capacity has different identities");
        using (var reservation = new ReservationProbe(a.Resources()))
            Check(!reservation.TryAcquire(c.Resources()), "different slot bypassed shared capacity");
        var place = fixture.FullTransfer(fixture.MapMember,
            new ContainerTransferEndpoint(ContainerTransferScope.Map, fixture.Map.uniqueID,
                fixture.Member.thingIDNumber + 5000, X: 4, Z: 4), ContainerTransferMode.Place);
        var resources = place.Resources();
        Check(resources.Length == resources.Select(r => (r.Domain, r.Id)).Distinct().Count(), "duplicate reservation keys");
        fixture.AlternateMember.stackCount--;
        Check(!c.Revalidate(), "stack revision was not rechecked after first preparation");
    }

    private static void InterruptionsAndOwnership()
    {
        using var fixture = new NativeHolderFixture();
        for (int point = 0; point <= 3; point++)
        {
            var plan = fixture.Split(fixture.Member, 20, fixture.Destination);
            int commits = 0;
            var outcome = plan.Begin(() => Observation(plan.Member), () => point != 0,
                () => { commits++; if (point == 1) throw new InvalidOperationException("commit boundary"); return true; },
                () => point == 3, () => { });
            if (outcome.Accepted && outcome.Settled != null && point == 3) outcome.Settled();
            Check(commits == (point == 0 ? 0 : 1), "non-atomic or repeated split commit");
            Check(point switch { 0 => plan.Phase == ContainerTransferPhase.Rejected,
                1 => plan.Phase == ContainerTransferPhase.Unknown && outcome.IsUnknown,
                2 => plan.Phase == ContainerTransferPhase.Waiting && outcome.Settled != null,
                _ => plan.Phase == ContainerTransferPhase.Complete }, "invalid interruption transition");
            if (plan.Phase == ContainerTransferPhase.Unknown)
                Check(!plan.Begin(() => Observation(plan.Member), () => true, () => { commits++; return true; },
                    null, () => { }).Accepted && commits == 1, "unknown operation compensated/retried");
        }
        var expected = new Dictionary<int, int> { [101] = 10, [102] = 8 };
        var legal = new[] { new ContainerOwnership(101, "m:1:12::", 10),
            new ContainerOwnership(102, "w:-1:77:C:T:2", 8) };
        Check(ContainerTransferPlan.HasSingleLegalOwnership(legal, expected), "legal count");
        Check(!ContainerTransferPlan.HasSingleLegalOwnership(legal.Append(new ContainerOwnership(101, "other", 10)), expected),
            "two owners accepted");
        Check(!ContainerTransferPlan.HasSingleLegalOwnership(legal.Take(1), expected), "lost member/count");
        Check(!ContainerTransferPlan.HasSingleLegalOwnership(legal.Append(new ContainerOwnership(103, "other", 1)), expected),
            "unknown member accepted");
        Check(!ContainerTransferPlan.HasSingleLegalOwnership(new[] { legal[0] with { Count = 6 }, legal[1] }, expected),
            "split count did not conserve full request");
    }

    private static void SessionBoundaries()
    {
        using var fixture = new NativeHolderFixture();
        ContainerTransferPlan.TryDescribeSource(fixture.Member, out var oldMap);
        Check(ContainerTransferPlan.TryRegister(fixture.Member, 45, out var member), "cached native member");
        Check(ContainerTransferPlan.ReconcileVisibleMembers(new[] { member },
            Array.Empty<ContainerMemberRegistration>(), oldMap.StableIdentity, false, out var delta) &&
            delta.Single().ThingId == member.ThingId, "visible-empty/cache trim deleted member");
        Check(ContainerTransferPlan.ReconcileVisibleMembers(new[] { member },
            Array.Empty<ContainerMemberRegistration>(), oldMap.StableIdentity, true, out var complete) &&
            complete.Count == 0, "complete authoritative holder snapshot failed to remove member");
        Check(!member.Matches(Observation(member) with { ExpectedOwner = (oldMap with { MapId = 8 }).StableIdentity }),
            "cross-map owner substitution");
        Check(ContainerTransferPlan.TryCreate(fixture.MapMember, 4, null,
            new ContainerPlaceEndpoint(ContainerTransferScope.Map, fixture.Map.uniqueID, 2, 2), out var plan), "map plan");
        var pending = plan.Begin(() => Observation(plan.Member), () => true, () => true,
            () => false, () => throw new Exception("must not refresh yet"),
            new object(), releaseTick: 500, invalidated: () => !fixture.Game.Maps!.Contains(fixture.Map));
        Check(pending.Accepted && pending.Resource != null, "delayed map lease was not accepted");
        fixture.Game.Maps!.Remove(fixture.Map);
        Check(!fixture.Game.Maps.Contains(fixture.Map) && pending.Invalidated!(), "destroyed map not invalidated");
        Check(!pending.Settled!(), "destroyed map incorrectly answered a settled result");
        Check(plan.Phase == ContainerTransferPhase.Unknown, "map destruction did not become Unknown");
        Check(plan.Member.HostMember != null, "map destruction cleared cached membership");
        Check(!ContainerTransferPlan.TryRegister(fixture.MapMember, 4, out _), "destroyed root still selectable");
        Check(!ContainerTransferPlan.ReconcileVisibleMembers(new[] { member, member },
            Array.Empty<ContainerMemberRegistration>(), oldMap.StableIdentity, false, out _), "duplicate ledger accepted");
    }

    private static void NormalizedInputs()
    {
        var order = new InteractionOrder("test.container", 7, 3, 4, 101, 10, Hash("member"), 2, 3);
        foreach (var shape in new[] { ContainerTransferInput.DirectTarget, ContainerTransferInput.ContextMenu,
            ContainerTransferInput.WindowRow, ContainerTransferInput.DragDrop, ContainerTransferInput.LoadManifest })
        {
            var completed = new List<InteractionResult>();
            bool Send(InteractionOrder candidate, Action? success, Action<InteractionResult>? failure,
                InteractionResult result = InteractionResult.Complete)
            {
                Check(candidate == order, "changed existing order");
                Check(success != null && failure != null, "missing terminal callbacks");
                if (result == InteractionResult.Complete) success!(); else failure!(result);
                completed.Add(result);
                return true;
            }
            Check(!ContainerTransferSubmission.Submit(shape, order, true, (_, _, _) =>
            throw new Exception("terminal native manifest bypassed the generic guard")),
            "native manifest dispatched by generic input adapter");
        Check(ContainerTransferSubmission.Submit(shape, order, false,
                (request, success, failure) => Send(request, success, failure)), "normalized input refused");
            Action<InteractionResult>? finish = null;
            var inflight = typeof(ContainerTransferSubmission).GetField("InFlight", All)!.GetValue(null) as System.Collections.IEnumerable;
            var pendingInflight = inflight?.Cast<object>() ?? [];
            Check(!inflight!.Cast<object>().Any(), "an earlier test left a transaction in flight");
            Check(ContainerTransferSubmission.Submit(shape, order, false, (request, success, firstFailure) =>
            {
                finish = firstFailure;
                Check(!ContainerTransferSubmission.Submit(ContainerTransferInput.LoadManifest,
                    request, false, (candidate, retry, reject) => Send(candidate, retry, reject)), "in-flight manifest dispatched again");
                return true;
            }), "first pending input refused");
            Check(finish != null, "pending request received no receipt binding");
            var pendingOrder = order with { Key = order.Key + ":next" };
            Action<InteractionResult>? secondReceipt = null;
            Check(ContainerTransferSubmission.Submit(shape, pendingOrder, false, (_, success, secondFailure) =>
            {
                secondReceipt = secondFailure;
                Check(!ContainerTransferSubmission.Submit(shape, order, false,
                    (request, retry, reject) => { success?.Invoke(); return true; }),
                    "different order escaped the original window's local in-flight guard");
                return true;
            }), "different ownership/order incorrectly shared a receipt");
            Check(secondReceipt != null, "second pending request received no independent receipt binding");
            finish!(InteractionResult.Unknown);
            secondReceipt!(InteractionResult.Unknown);
            Check(completed.SequenceEqual([InteractionResult.Complete]),
                "terminal native order reported success or dispatched a second request");
            Check(ContainerTransferSubmission.Submit(shape, order, false,
                    (request, success, failure) => Send(request, success, failure)),
                $"unknown receipt left an infinite retry guard: {string.Join(";", pendingInflight)}");
            Check(completed.SequenceEqual([InteractionResult.Complete, InteractionResult.Complete]),
                "unknown outcome completed the wrong request: " + string.Join(",", completed));
            bool rejected = ContainerTransferSubmission.Submit(shape, order, true,
                (_, _, _) => throw new Exception("native manifest handled by its host transaction"));
            Check(!rejected, "terminal native manifest was auto-retried by the generic input adapter");
        }
    }

    private static void ProductionWorldWindow()
    {
        using var fixture = new NativeHolderFixture();
        var before = ContainerTransferPlan.Observe(fixture.Member);
        Check(before.Exists && UniversalTransferableRelay.TryAutoRegisterCargoWindow(null,
            typeof(NativeTransferWindow)), "production window registration");
        string key = ComponentIdentity.Key(fixture.Cargo);
        UniversalTransferableRelay.ReconstructWorldObjectTransferables(new[] { fixture.Root },
            $"{fixture.Member.thingIDNumber}:20", out var replayed, out var loadedPawns);

        Check(replayed.Count == 1 && replayed[0].CountToTransfer == 20 && loadedPawns.Count == 0,
            "strict world replay manifest");
        bool accepted = UniversalTransferableRelay.TryExecuteWorldCargoWindowAccept(typeof(NativeTransferWindow).FullName!,
            "DoTransfer", new[] { fixture.Root.ID }, new[] { key }, $"{fixture.Member.thingIDNumber}:20");
        bool unknown = (bool)typeof(UniversalTransferableRelay).GetField("_nativeCargoOutcomeUnknown", All)!.GetValue(null)!;
        Check(accepted, $"native production call refused (unknown={unknown}, commits={NativeTransferWindow.CommitCount}, " +
            $"source={fixture.Member.stackCount}, destination={fixture.Destination.Inner.Count})");
        Check(fixture.Destination.Inner.InnerListForReading.Any(t => !ReferenceEquals(t, fixture.Member) &&
            t.stackCount == 20) && fixture.Member.stackCount == 25, "native split not committed");
        var moved = fixture.Destination.Inner.InnerListForReading.Single(t => !ReferenceEquals(t, fixture.Member));
        bool registered = ContainerTransferPlan.TryRegister(moved, 20, out var movedRegistration);

        Check(registered && ContainerTransferPlan.Matches(moved, movedRegistration) &&
            ReferenceEquals(moved.ParentHolder, fixture.Destination), "native split ownership/count invalid");
        Check(moved.thingIDNumber != fixture.Member.thingIDNumber && fixture.Member.stackCount != before.AvailableCount,
            "stale Thing ID/revision accepted after split");
        Check(ContainerTransferPlan.Observe(fixture.Member).Revision != before.Revision, "split kept source revision");
        var savedCommit = NativeTransferWindow.CommitCount;
        Check(!UniversalTransferableRelay.TryExecuteWorldCargoWindowAccept(typeof(NativeTransferWindow).FullName!,
            "OtherCommit", new[] { fixture.Root.ID }, new[] { key }, $"{fixture.Member.thingIDNumber}:5") &&
            NativeTransferWindow.CommitCount == savedCommit, "wrong production commit method accepted");
        Check(!UniversalTransferableRelay.TryExecuteWorldCargoWindowAccept(typeof(NativeTransferWindow).FullName!,
            "DoTransfer", new[] { fixture.Root.ID }, new[] { key }, "99998:5") &&
            NativeTransferWindow.CommitCount == savedCommit, "old id selected a clipped member");
        Check(!UniversalTransferableRelay.TryExecuteWorldCargoWindowAccept(typeof(NativeTransferWindow).FullName!,
            "DoTransfer", new[] { fixture.Root.ID }, new[] { key }, $"{fixture.Member.thingIDNumber}:999") &&
            NativeTransferWindow.CommitCount == savedCommit, "over-request clamped instead of refused");
        Check(!UniversalTransferableRelay.TryExecuteWorldCargoWindowAccept(typeof(NativeTransferWindow).FullName!,
            "DoTransfer", new[] { fixture.Root.ID }, new[] { key },
            $"{fixture.Member.thingIDNumber}:1;{fixture.Member.thingIDNumber}:2") &&
            NativeTransferWindow.CommitCount == savedCommit, "same member listed twice");
        // The native commit above is a real reflection invocation and split, not an offline callback substitute.
    }

    private static void ProductionMapWindowLedger()
    {
        using var fixture = new NativeHolderFixture();
        var pendingHolders = new Queue<IThingHolder>();
        pendingHolders.Enqueue(fixture.Map);
        var seenHolders = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
        while (pendingHolders.TryDequeue(out var pending))
        {
            if (!seenHolders.Add(pending)) continue;
            try
            {
                var children = new List<IThingHolder>();
                pending.GetChildHolders(children);
                foreach (var child in children) pendingHolders.Enqueue(child);
            }
            catch (Exception ex) { throw new Exception($"Map holder fixture at {pending.GetType().FullName}: {ex}", ex); }
        }
        Check(UniversalTransferableRelay.TryAutoRegisterCargoWindow(null, typeof(NativeMapWindow)), "map binding");
        UniversalTransferableRelay.ApplyAll(new Harmony("rimcoop.task5-04.cargo-registration"));
        string comp = ComponentIdentity.Key(fixture.MapCargo);
        string window = typeof(NativeMapWindow).FullName!;
        Check(UniversalTransferableRelay.TryExecuteCargoWindowAccept(window, "DoTransfer",
            fixture.MapRoot, comp, $"{fixture.MapMember.thingIDNumber}:4"), "map native execution refused");
        Check(fixture.MapMember.stackCount == 4 && fixture.MapDestination.Inner.InnerListForReading.Single().stackCount == 4 &&
            !ReferenceEquals(fixture.MapDestination.Inner.InnerListForReading.Single(), fixture.MapMember), "map native quantity/identity");
        object manifest = new RimCoop.Net.ModManifest("1.7.0", new List<RimCoop.Net.ModEntry>
            { new("core.fixture", "Fixture Core", new string('a', 64)) }, new string('b', 64));
        typeof(RimCoop.Core.RimCoopSession).GetField("_cachedLocalManifest", All)!.SetValue(null, manifest);
        RimCoop.Core.RimCoopSession.StartHost(0, loopbackOnly: true);
        Check(CargoRequestCodec.TryOrder("transferable.cargo.map", fixture.Map.uniqueID, window, "DoTransfer",
            [fixture.MapRoot.thingIDNumber], [comp], $"{fixture.MapMember.thingIDNumber}:3",
            RimCoop.Core.RimCoopSession.HostEpoch, out var order), "map scalar codec");
        var registered = (System.Collections.IDictionary?)typeof(HostInteractionBus).GetField("Handlers", All)!.GetValue(null);
        object? registration = registered?["transferable.cargo.map"];
        var prepare = (Func<int, Map, InteractionOrder, HostMutationPlan>?)(registration?.GetType().GetProperty("Plan")?.GetValue(registration));
        Check(prepare != null, "map cargo has no registered production mutation handler: " +
            $"registration={registration}, properties={string.Join(",", registration?.GetType().GetProperties(All).Select(p => $"{p.Name}:{p.PropertyType.FullName}") ?? [])}, " +
            $"registered={string.Join(",", HostInteractionBus.Registrations)}");
        var ledger = new InteractionLedger();
        int before = NativeMapWindow.CommitCount;
        var first = ledger.ExecutePlanned(4, 41, Environment.TickCount64, fixture.Map, order.Action, order.Key, true,
            () => prepare!(4, fixture.Map, order));
        var duplicate = ledger.ExecutePlanned(4, 42, Environment.TickCount64, fixture.Map, order.Action, order.Key, true,
            () => prepare!(4, fixture.Map, order));
        Check(first == InteractionResult.Complete && duplicate == InteractionResult.Complete &&
            NativeMapWindow.CommitCount == before + 1 && fixture.MapMember.stackCount == 1 &&
            fixture.MapDestination.Inner.InnerListForReading.Sum(t => t.stackCount) == 7,
            $"registered map plan/receipt: {first}/{duplicate}, commits={NativeMapWindow.CommitCount - before}, reason={ledger.LastDenialReason}");
        Check(CargoRequestCodec.TryOrder("transferable.cargo.map", fixture.Map.uniqueID, window, "DoTransfer",
            [fixture.MapRoot.thingIDNumber], [comp], $"{fixture.MapMember.thingIDNumber}:999",
            RimCoop.Core.RimCoopSession.HostEpoch, out var denied), "denied scalar codec");
        Check(ledger.ExecutePlanned(4, 43, Environment.TickCount64, fixture.Map, denied.Action, denied.Key, true,
            () => prepare!(4, fixture.Map, denied)) == InteractionResult.Rejected && NativeMapWindow.CommitCount == before + 1,
            "missing quantity was silently clipped or rejected as Complete");
    }

    private static void HostPlanNativeCommit()
    {
        using var fixture = new NativeHolderFixture();
        Check(UniversalTransferableRelay.TryAutoRegisterCargoWindow(null, typeof(NativeTransferWindow)), "planned production binding");
        object manifest = new RimCoop.Net.ModManifest("1.7.0", new List<RimCoop.Net.ModEntry> { new("core.fixture", "Fixture Core", new string('a', 64)) }, new string('b', 64));
        typeof(RimCoop.Core.RimCoopSession).GetField("_cachedLocalManifest", All)!.SetValue(null, manifest);
        RimCoop.Core.RimCoopSession.StartHost(0, loopbackOnly: true);
        string comp = ComponentIdentity.Key(fixture.Cargo);
        string entries = $"{fixture.Member.thingIDNumber}:20";
        int before = NativeTransferWindow.CommitCount;
        bool permitted = true;
        bool Prepared(out HostMutationPlan? plan)
        {
            var transfer = fixture.Split(fixture.Member, 20, fixture.Destination);
            return ContainerTransferPlan.TryPrepareHostMutation([transfer], () => permitted,
                () => UniversalTransferableRelay.TryExecuteWorldCargoWindowAccept(typeof(NativeTransferWindow).FullName!,
                    "DoTransfer", [fixture.Root.ID], [comp], entries)
                    ? HostMutationCommitResult.Committed : HostMutationCommitResult.NotCommitted,
                out plan,
                verify: () =>
                {
                    var moved = fixture.Destination.Inner.InnerListForReading.SingleOrDefault(thing =>
                        !ReferenceEquals(thing, fixture.Member));
                    return fixture.Member.stackCount == 25 && moved is { thingIDNumber: > 0, stackCount: 20 } &&
                        moved.thingIDNumber != fixture.Member.thingIDNumber && moved.def == fixture.Member.def &&
                        ContainerTransferPlan.TryDescribeSource(moved, out var actualOwner) &&
                        actualOwner.StableIdentity == transfer.Destination!.Value.StableIdentity;
                },
                changes: () => new() { SourceStacks = [fixture.Member],
                    CustomRefresh = () => MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects) });
        }
        Check(Prepared(out var first) && first != null && first.StructuralError() == null &&
            first.Inputs.Single().Amount == 20 && first.Inputs.Single().Available == 45 &&
            first.Targets.Single().OwnerId == fixture.Destination.parent.ID, "host inputs/targets");
        var coordinator = new HostTransactionCoordinator();
        using (var lease = coordinator.Acquire(first!.Resources.ToArray()))
        {
            Check(lease != null, "real host lease");
            Check(Prepared(out var second) && first.SameContract(second!) && second!.ValidateNow() == null,
                "second host preparation mismatch: " + (second == null ? "no second plan" :
                $"resources=[{string.Join(";", first.Resources.Select((r, i) => $"{r} vs {second.Resources[i]}"))}], " +
                $"inputs=[{string.Join(";", first.Inputs.Select((r, i) => $"{r} vs {second.Inputs[i]}"))}], " +
                $"targets=[{string.Join(";", first.Targets.Select((r, i) => $"{r} vs {second.Targets[i]}"))}], " +
                $"reason={second.ValidateNow()}"));
            permitted = false;
            Check(second!.ValidateNow() != null && NativeTransferWindow.CommitCount == before,
                "denied request reached native validation/commit");
            permitted = true;
            fixture.Member.stackCount--;
            Check(second.ValidateNow() != null && second.Commit() == HostMutationCommitResult.NotCommitted &&
                NativeTransferWindow.CommitCount == before, "stale source count committed");
            fixture.Member.stackCount++;
            Check(Prepared(out var current) && first.SameContract(current!) && current!.ValidateNow() == null,
                "restored host source invalid");
            Check(current!.Commit() == HostMutationCommitResult.Committed && current.VerifyResult!() &&
                current.Invalidated!() == false && NativeTransferWindow.CommitCount == before + 1,
                "native production commit was not exactly once or could not verify moved ownership");
        }
        Check(fixture.Member.stackCount == 25 &&
            fixture.Destination.Inner.InnerListForReading.Single().stackCount == 20, "native quantity conservation");
        Check(!ContainerTransferPlan.TryPrepareHostMutation([], () => true, () => HostMutationCommitResult.Committed,
            out _), "empty plan acquired a fabricated root");
    }

    private static void ManifestScanner()
    {
        using var fixture = new NativeHolderFixture();
        fixture.Cargo.Inner.InnerListForReading.Add(fixture.Member);
        var transferables = new List<TransferableOneWay>();
        var pawns = new List<Pawn>();
        UniversalTransferableRelay.ReconstructWorldObjectTransferables(new[] { fixture.Root },
            $"{fixture.Member.thingIDNumber}:1", out transferables, out pawns);
        Check(transferables.Count == 0 && pawns.Count == 0, "duplicate Thing id selected first");
        fixture.Cargo.Inner.InnerListForReading.Remove(fixture.Member);
        UniversalTransferableRelay.ReconstructWorldObjectTransferables(new[] { fixture.Root },
            $"{fixture.Member.thingIDNumber}:1;99999:2;{fixture.EquipmentThing.thingIDNumber}:3",
            out transferables, out pawns);
        Check(transferables.Count == 0, "otherwise valid members reconstructed a truncated manifest");
        Check(!UniversalTransferableRelay.TryExecuteWorldCargoWindowAccept(null!, "None",
            null, null, fixture.Member.thingIDNumber + ":1"), "missing provider identity/fabricated root accepted");
    }

    private static void SourceAudit()
    {
        string directory = Path.Combine(FindWorkspace(), ".verify", "t5-integration", "candidate", "Source");
        string plan = File.ReadAllText(Path.Combine(directory, "Commands", "ContainerTransferPlan.cs"));
        string relay = File.ReadAllText(Path.Combine(directory, "Commands", "UniversalTransferableRelay.cs"));
        string names = plan + File.ReadAllText(Path.Combine(directory, "Sync", "ComponentReferences.cs"));
        foreach (string forbidden in new[] { "Ratkin", "SimpleSidearms", "class HostMutationPlan", "namespace Ratkin" })
            Check(!names.Contains(forbidden, StringComparison.OrdinalIgnoreCase), "new mod-specific dependency: " + forbidden);
        Check(relay.Contains("componentMustMoveOnceRequest") == false, "arbitrary injected commit token");
        Check(relay.Contains("method.Invoke(stub, Array.Empty<object>())", StringComparison.Ordinal) &&
            relay.Contains("ReconstructWorldObjectTransferables", StringComparison.Ordinal), "no native production path");
    }

    private static string FindWorkspace()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent!)
            if (File.Exists(Path.Combine(d.FullName, "AGENTS.md"))) return d.FullName;
        return Environment.CurrentDirectory;
    }

    private static bool CanShare(TransactionResource[] left, TransactionResource[] right, string domain)
    {
        var first = left.Where(x => x.Domain == domain).ToArray();
        var second = right.Where(x => x.Domain == domain).ToArray();
        return left.Any(first => first.Domain == domain &&
            right.Any(second => second.Domain == domain && second.Id == first.Id));
    }

    private static string Keys(IEnumerable<TransactionResource> values) => string.Join(",",
        values.Select(x => x.Domain + ":" + x.Id + ":" + (x.Shared ? "read" : "write")));

    private sealed class ReservationProbe : IDisposable
    {
        private readonly HostTransactionCoordinator coordinator = new();
        private readonly HostTransactionCoordinator.Lease? lease;
        internal ReservationProbe(IEnumerable<TransactionResource> resources) : this(resources.ToArray()) { }
        private ReservationProbe(TransactionResource[] list)
        {
            lease = coordinator.Acquire(list);
            Check(lease != null, "empty, malformed or duplicate reservation");
        }
        internal bool TryAcquire(IEnumerable<TransactionResource> candidates)
        {
            using var candidate = coordinator.Acquire(candidates.ToArray());
            return candidate != null;
        }
        public void Dispose() => lease?.Dispose();
    }

    // Synthetic types only construct a real Verse/RimWorld holder graph. They are not remote identities.
    private sealed class NativeWorldObject : WorldObject { }
    private sealed class NativeCargoComp : WorldObjectComp, IThingHolder, ILoadReferenceable
    {
        internal ThingOwner<Thing> Inner = null!;
        internal string Identity = "cargo";
        public new IThingHolder? ParentHolder => parent as IThingHolder;
        public ThingOwner GetDirectlyHeldThings() => Inner;
        public void GetChildHolders(List<IThingHolder> holders)
        {
            ThingOwnerUtility.AppendThingHoldersFromThings(holders, Inner);
            AdditionalChildren?.Invoke(holders);
        }
        internal Action<List<IThingHolder>>? AdditionalChildren;
        public string GetUniqueLoadID() => "T504_" + Identity;

    }
    private sealed class NativeMapComp : ThingComp, IThingHolder, ILoadReferenceable
    {
        internal ThingOwner<Thing> Inner = null!;
        internal string Identity = "map-cargo";
        internal bool Destination;
        public new IThingHolder? ParentHolder => parent as IThingHolder;
        public ThingOwner GetDirectlyHeldThings() => Inner;
        public void GetChildHolders(List<IThingHolder> holders) =>
            ThingOwnerUtility.AppendThingHoldersFromThings(holders, Inner);
        public string GetUniqueLoadID() => "T504_" + Identity;
    }
    private sealed class NestedStableHolder : IThingHolder, ILoadReferenceable
    {
        internal readonly IThingHolder Parent;
        internal readonly ThingOwner<Thing> Inner;
        internal NestedStableHolder(IThingHolder parent) { Parent = parent; Inner = new ThingOwner<Thing>(this); }
        public IThingHolder ParentHolder => Parent;
        public ThingOwner GetDirectlyHeldThings() => Inner;
        public void GetChildHolders(List<IThingHolder> holders) =>
            ThingOwnerUtility.AppendThingHoldersFromThings(holders, Inner);
        public string GetUniqueLoadID() => "T504_nested_equipment";
    }
    private sealed class NativeEquipmentThing : ThingWithComps, IThingHolder
    {
        internal readonly ThingOwner<Thing> Inner;
        internal NativeEquipmentThing() => Inner = new ThingOwner<Thing>(this);
        public new IThingHolder ParentHolder => holdingOwner!.Owner!;
        public ThingOwner GetDirectlyHeldThings() => Inner;
        public void GetChildHolders(List<IThingHolder> holders) =>
            ThingOwnerUtility.AppendThingHoldersFromThings(holders, Inner);
    }
    private sealed class NativeEquipmentComp : ThingComp, IThingHolder
    {
        internal ThingOwner<Thing> Inner = null!;
        public new IThingHolder? ParentHolder => parent as IThingHolder;
        public ThingOwner GetDirectlyHeldThings() => Inner;
        public void GetChildHolders(List<IThingHolder> holders) =>
            ThingOwnerUtility.AppendThingHoldersFromThings(holders, Inner);
    }
    private sealed class NativeMapWindow : Window
    {
        internal static int CommitCount;
        internal NativeMapComp Cargo = null!;
        internal NativeMapWindow(NativeMapComp cargo) => Cargo = cargo;
        internal List<TransferableOneWay> Transferables = new();
        public override void DoWindowContents(Rect rect) { }
        public void DoTransfer()
        {
            if (Cargo == null || Transferables.Count == 0) return;
            var destination = Cargo.parent.AllComps.OfType<NativeMapComp>().Single(c => c.Destination).Inner;
            foreach (var selected in Transferables)
            {
                Thing moved = selected.things.Single().SplitOff(selected.CountToTransfer);
                if (moved is ThingWithComps composed && composed.AllComps == null) Set(moved, "comps", new List<ThingComp>());
                Check(destination.TryAdd(moved, false), "map native owner rejected selected stack");
                CommitCount++;
            }
        }
    }

    private sealed class NativeTransferWindow : Window
    {
        internal static int CommitCount;
        internal NativeCargoComp Comp = null!;
        internal NativeTransferWindow(NativeCargoComp comp) => Comp = comp;
        internal List<TransferableOneWay> Transferables = new();
        public override void DoWindowContents(Rect rect) { }
        public void DoTransfer()
        {
            if (Comp == null || Transferables.Count == 0) return;
            var destination = Comp.parent.AllComps.OfType<NativeCargoComp>()
                .Single(x => x.Identity == "destination").Inner;
            foreach (var selected in Transferables)
            {
                int count = selected.CountToTransfer;
                Check(selected.things.Single().stackCount >= count && count > 0, "invalid native count");
            Thing moved = selected.things.Single().SplitOff(count);
            if (moved is ThingWithComps composed && composed.AllComps == null) Set(moved, "comps", new List<ThingComp>());
                        Check(destination.TryAdd(moved, true), "native owner rejected selected stack");
                CommitCount++;
            }
        }
    }

    private sealed class NativeHolderFixture : IDisposable
    {
        private readonly Game? previousGame;
        internal readonly Game Game;
        internal readonly Map Map;
        internal readonly NativeWorldObject Root;
        internal readonly NativeCargoComp Cargo;
        internal readonly NativeCargoComp Destination;
        internal readonly NativeCargoComp AlternateCargo;
        internal readonly Thing AlternateMember;
        internal readonly NestedStableHolder Nested;
        internal readonly NativeEquipmentThing Equipment;
        internal readonly NativeEquipmentComp EquipmentPocket;
        internal readonly Thing Member;
        internal readonly Thing NestedMember;
        internal readonly Thing MapMember;
        internal readonly ThingWithComps MapRoot;
        internal readonly NativeMapComp MapCargo;
        internal readonly NativeMapComp MapDestination;
        internal Thing EquipmentThing => Equipment;

        internal NativeHolderFixture()
        {
            previousGame = Current.Game;
            RimWorld.StatDefOf.MaxHitPoints ??= new StatDef { defName = "MaxHitPoints", workerClass = typeof(StatWorker), defaultBaseValue = 100f };
            RimWorld.ThingDefOf.Fire ??= new ThingDef { defName = "Fire", thingClass = typeof(ThingWithComps), comps = [] };
            Game = Bare<Game>();
            if (DefDatabase<DesignationDef>.DefCount == 0)
                DefDatabase<DesignationDef>.Add(new DesignationDef { defName = "Designation_T504" });
            Map = Bare<Map>(); Map.uniqueID = 708;
            Map.info = new MapInfo { Size = new IntVec3(25, 1, 25) };
            Map.cellIndices = new CellIndices(Map);
            Map.designationManager = new DesignationManager(Map);
            Map.listerThings = new ListerThings(ListerThingsUse.Global);
            Map.listerBuildings = new ListerBuildings();
            Map.spawnedThings = new ThingOwner<Thing>(Map);
            Map.components = new List<MapComponent>();
            Map.passingShipManager = new PassingShipManager(Map);
            typeof(Game).GetField("maps", All)!.SetValue(Game, new List<Map> { Map });
            Current.Game = Game;
            Game.tickManager = new TickManager();
            Game.uniqueIDsManager = new UniqueIDsManager();
            var world = Bare<World>(); world.worldObjects = Bare<WorldObjectsHolder>();
            typeof(WorldObjectsHolder).GetField("worldObjects", All)!.SetValue(world.worldObjects, new List<WorldObject>());
            Root = Bare<NativeWorldObject>(); Root.ID = 910;
            Root.def = new WorldObjectDef { defName = "NativeRoot_T504" };
            Cargo = new NativeCargoComp { parent = Root, Identity = "source" };
            Destination = new NativeCargoComp { parent = Root, Identity = "destination" };
            Cargo.Inner = new ThingOwner<Thing>(Cargo); Destination.Inner = new ThingOwner<Thing>(Destination);
            Set(Root, "comps", new List<WorldObjectComp>());
            Root.AllComps.Add(Cargo);
            Root.AllComps.Add(Destination);
            world.worldObjects.AllWorldObjects.Add(Root);
            Game.World = world;

            Member = MakeThing(9101, 45, "Steel_T504");
            Add(Cargo.Inner, Member);
            Nested = new NestedStableHolder(Destination);
            Destination.AdditionalChildren = list => list.Add(Nested);
            Equipment = new NativeEquipmentThing { thingIDNumber = 9201, stackCount = 1,
                def = new ThingDef { defName = "Equipment_T504", stackLimit = 1 } };
            Set(Equipment, "comps", new List<ThingComp>());
            EquipmentPocket = new NativeEquipmentComp { parent = Equipment };
            EquipmentPocket.Inner = new ThingOwner<Thing>(EquipmentPocket);
            Equipment.AllComps.Add(EquipmentPocket);
            Add(Nested.Inner, Equipment);
            NestedMember = MakeThing(9301, 3, "Nested_T504");
            Add(EquipmentPocket.Inner, NestedMember);
            MapRoot = new ThingWithComps { thingIDNumber = 707, stackCount = 1, def = new ThingDef { defName = "MapRoot_T504" } };
            var mapRoot = MapRoot;
            Set(mapRoot, "comps", new List<ThingComp>());
            Set(mapRoot, "mapIndexOrState", (sbyte)0);
            Map.listerThings.AllThings.Add(mapRoot);
            MapCargo = new NativeMapComp { parent = mapRoot };
            var mapComp = MapCargo;
            MapDestination = new NativeMapComp { parent = mapRoot, Identity = "map-destination", Destination = true };
            MapDestination.Inner = new ThingOwner<Thing>(MapDestination);
            mapComp.Inner = new ThingOwner<Thing>(mapComp);
            mapRoot.AllComps.Add(mapComp);
            mapRoot.AllComps.Add(MapDestination);
            MapMember = MakeThing(9401, 8, "MapHeld_T504"); Add(mapComp.Inner, MapMember);

            var alternateRoot = Bare<NativeWorldObject>();
            alternateRoot.ID = 911; alternateRoot.def = new WorldObjectDef { defName = "NativeRootOther_T504" };
            AlternateCargo = new NativeCargoComp { parent = alternateRoot, Identity = "other-source" };
            AlternateCargo.Inner = new ThingOwner<Thing>(AlternateCargo);
            Set(alternateRoot, "comps", new List<WorldObjectComp>());
            alternateRoot.AllComps.Add(AlternateCargo);
            world.worldObjects.AllWorldObjects.Add(alternateRoot);
            AlternateMember = MakeThing(9501, 45, "Silver_T504");
            Add(AlternateCargo.Inner, AlternateMember);
        }

        internal (ContainerTransferEndpoint Source, ContainerTransferEndpoint Destination) CargoEndpoints()
        {
            bool hasSource = ContainerTransferPlan.TryDescribeSource(Member, out var source);
            bool hasDestination = ContainerTransferPlan.DescribeHolder(Destination, out ContainerTransferEndpoint destination);
            Check(hasSource && hasDestination, "native cargo endpoints");
            return (source, destination);
        }

        internal ContainerTransferPlan Handover(Thing member, IThingHolder destination)
        {
            Check(ContainerTransferPlan.TryCreate(member, member.stackCount, destination, null, out var plan), "real full handover");
            return plan;
        }
        internal ContainerTransferPlan Split(Thing member, int count, IThingHolder destination)
        {
            Check(ContainerTransferPlan.TryCreate(member, count, destination, null, out var plan), "real partial transfer");
            return plan;
        }
        internal ContainerTransferPlan FullTransfer(Thing member, ContainerTransferEndpoint? destination, ContainerTransferMode mode)
        {
            var registration = ContainerTransferPlan.Observe(member);
            Check(ContainerTransferPlan.TryDescribeSource(member, out var source) && registration.Exists &&
                ContainerTransferPlan.Matches(member, registration), "real member/source");
            bool made = ContainerTransferPlan.TryCreate(mode, source, destination, registration, out var plan);
            Check(made, $"real structural transfer: {mode}/{source.StableIdentity} => {destination?.StableIdentity}; " +
                $"owner={registration.ExpectedOwner}, count={registration.Count}/{registration.AvailableCount}, " +
                $"sourceValid={source.IsValid}/{source.IsReachable}, targetValid={destination?.IsValid}/{destination?.IsReachable}, " +
                $"position={destination?.IsMapPosition}, memberValid={registration.Exists}, slot={source.SlotKey}/{destination?.SlotKey}, " +
                $"ownerMatches={registration.ExpectedOwner == source.StableIdentity}, " +
                $"handoverCount={mode is ContainerTransferMode.Full or ContainerTransferMode.Dismiss && registration.Count == registration.AvailableCount}, " +
                $"slotReject={(destination?.SlotKey.Length > 0 && destination?.StableIdentity != source.StableIdentity) ||
                    (destination?.StableIdentity == source.StableIdentity && destination?.SlotKey != source.SlotKey)}");
            return plan;
        }

        private static Thing MakeThing(int id, int count, string def) => new()
        {
            thingIDNumber = id, stackCount = count,
            def = new ThingDef { defName = def, stackLimit = 75, category = ThingCategory.Item, thingClass = typeof(ThingWithComps), comps = [] }
        };
        private static void Add(ThingOwner<Thing> owner, Thing thing)
        {
            owner.InnerListForReading.Add(thing); thing.holdingOwner = owner;
        }
        public void Dispose() { Current.Game = previousGame; }
    }

    private static string Hash(string value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(value)));
    private static T Bare<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static void Set(object owner, string field, object? value)
    {
        for (var type = owner.GetType(); type != null; type = type.BaseType)
        {
            var info = type.GetField(field, All);
            if (info == null) continue;
            info.SetValue(owner, value);
            return;
        }
        throw new InvalidOperationException("Missing test fixture field " + owner.GetType().Name + "." + field);
    }
    private static ComponentHolderAddress A(ContainerTransferEndpoint endpoint) =>
        new(endpoint.Scope == ContainerTransferScope.World, endpoint.MapId, endpoint.RootId,
            endpoint.ComponentKey ?? "", endpoint.NestedPath ?? "");

    private static ContainerTransferEndpoint E(ComponentHolderAddress endpoint) =>
        new(endpoint.World ? ContainerTransferScope.World : ContainerTransferScope.Map,
            endpoint.MapId, endpoint.RootId, endpoint.ComponentKey ?? "", endpoint.NestedPath ?? "");

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
