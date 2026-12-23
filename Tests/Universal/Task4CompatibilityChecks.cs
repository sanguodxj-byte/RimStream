using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimCoop.UI;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

internal static class Task4CompatibilityChecks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly FieldInfo BillLoadIdField = typeof(Bill).GetField("loadID", All)!;

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Task 4 check failed: " + reason);
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void RemoveDef<TDef>(TDef? def) where TDef : Def
    {
        if (def != null)
            typeof(DefDatabase<TDef>).GetMethod("Remove", All)?.Invoke(null, [def]);
    }

    private static int GetBillLoadId(Bill bill) => (int)BillLoadIdField.GetValue(bill)!;
    private static void SetBillLoadId(Bill bill, int id) => BillLoadIdField.SetValue(bill, id);

    internal static void Run(Action<string, Action> run)
    {
        run("T401_OrderOnlyDiffDoesNotLock_AndSameNameVersionMismatchDefTracked", OrderOnlyAndVersionMismatchScope);
        run("T402_WorkbenchBills_ABC_BlocksPartialOverwrite_PreservesHiddenBill_AndAllowsFullClientClear", WorkbenchBillsProtection);
        run("T402_StorageSettingsFilter_RejectsLossOfHiddenModDef_AllowsSafeVanillaToggle_AndRollsBackClient", StorageSettingsFilterProtection);
        run("T403_GizmoFiltering_MixedSelectionSplit_InputBypasses_AndHostReverification", InteractionAndHostReverification);
        run("T404_TwoPeerCatalogQueue_FailureInjection_Retry_Coalesce_DespawnCancel_AndMapPrune", OfflineMirrorLink.RunTwoPeerCatalogQueueScenario);
        run("T405_T407_SafeSurrogateValidation_SymmetricReconciler_AndCleanSessionTeardown", SafeSurrogateSymmetricReconcilerAndTeardown);
        run("T608a_RestrictedConfigCatalog_ClassifiesAll12ScribeKinds_AndSeparatesModGlobalNonConfigScopes", T608aRestrictedConfigCatalogChecks);
        run("T608b_08c_SharedRestrictedConfigPipeline_ValidatesFields_Ambiguity_InvisibleLoss_AndRevisions", T608bRestrictedConfigPipelineChecks);
    }

    // ==================== Non-Core Mod Test Doubles (Assembly = UniversalChecks) ====================

    private sealed class SideEffectingModGizmo : Gizmo
    {
        public int DrawSideEffectCount;

        public override float GetWidth(float maxWidth) => 75f;

        public override GizmoResult GizmoOnGUI(Vector2 topLeft, float maxWidth, GizmoRenderParms parms)
        {
            DrawSideEffectCount++;
            return new GizmoResult(GizmoState.Clear);
        }
    }

    private sealed class NonSplittableModCommand : Command
    {
        public int ExecuteCount;

        public override void ProcessInput(Event ev)
        {
            ExecuteCount++;
        }
    }

    private sealed class UnsafeNoDefaultCtorBuilding : Building
    {
        public UnsafeNoDefaultCtorBuilding(int requiredArg)
        {
            _ = requiredArg;
        }
    }

    private sealed class FakeMissingModHolderThing : ThingWithComps, IThingHolder
    {
        public ThingOwner<Thing> Inner;

        public FakeMissingModHolderThing()
        {
            Inner = new ThingOwner<Thing>(this);
        }

        public void GetChildHolders(List<IThingHolder> outChildren) { }
        public ThingOwner GetDirectlyHeldThings() => Inner;
    }

    private static ModContentPack MakeFakeModPack(string packageId, string displayName)
    {
        var pack = Bare<ModContentPack>();
        OfflineSession.Set(typeof(ModContentPack), "packageIdPlayerFacingInt", packageId, pack);
        OfflineSession.Set(typeof(ModContentPack), "packageIdInt", packageId.ToLowerInvariant(), pack);
        OfflineSession.Set(typeof(ModContentPack), "nameInt", displayName, pack);
        return pack;
    }

    private static Map CreateSyntheticMap(int mapId, int size = 128)
    {
        var map = Bare<Map>();
        map.uniqueID = mapId;
        map.info = new MapInfo { Size = new IntVec3(size, 1, size) };
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        map.mapPawns = Bare<MapPawns>();
        typeof(MapPawns).GetField("map", All)?.SetValue(map.mapPawns, map);
        typeof(MapPawns).GetField("pawnsSpawned", All)?.SetValue(map.mapPawns, new List<Pawn>());
        return map;
    }

    private static void WithMirrorClientBinding(Game mirrorGame, Action body)
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        var bindingField = typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", All)!;
        var prevBinding = bindingField.GetValue(null);
        try
        {
            Current.Game = mirrorGame;
            Current.ProgramState = ProgramState.Playing;
            bindingField.SetValue(null, new System.WeakReference<Game>(mirrorGame));
            body();
        }
        finally
        {
            bindingField.SetValue(null, prevBinding);
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    // ==================== 1. T4-01: Order-Only Diff vs Same-Name Version Mismatch ====================

    private static void OrderOnlyAndVersionMismatchScope()
    {
        ThingDef? preInstalledVersionDiffDef = null;
        try
        {
            MirrorCompatibilityRegistry.ClearAllHostState();
            MirrorSurrogateDefRegistry.ClearAll();

            // 1a. Host peer with OrderOnlyDiff must NOT lock entities or classify packages as degraded
            MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(
                peerId: 3,
                hostEpoch: 708L,
                isExactMatch: false,
                orderOnlyDiff: true,
                missingPackages: null,
                versionMismatchPackages: [("author.reorderedmod", "Reordered Mod")]);

            Check(!MirrorCompatibilityRegistry.IsHostPeerAsymmetric(3),
                "OrderOnlyDiff peer must not be flagged asymmetric/locked");
            Check(MirrorCompatibilityRegistry.ClassifyHostPackageForPeer(3, "author.reorderedmod") == DefDegradationReason.None,
                "OrderOnlyDiff peer must classify packages as None");

            // 1b. Client already has a non-surrogate local ThingDef installed, but from a VersionMismatch mod
            preInstalledVersionDiffDef = new ThingDef
            {
                defName = "T401_SameNameModBench",
                label = "Same Name Mod Bench",
                thingClass = typeof(Building),
                category = ThingCategory.Building,
                selectable = true
            };
            DefDatabase<ThingDef>.Add(preInstalledVersionDiffDef);
            Check(!MirrorSurrogateDefRegistry.IsSurrogate(preInstalledVersionDiffDef),
                "pre-installed local ThingDef is NOT a synthesized surrogate");

            MirrorCompatibilityRegistry.BeginClientSession(708L, isAsymmetricManifest: true);
            Check(MirrorCompatibilityRegistry.IsClientWaitingForInitialCatalog,
                "BeginClientSession marks asymmetric session as CatalogPending until catalog arrives");

            var catalog = new DefCatalogPayload(
                HostEpoch: 708L,
                IsFullSnapshotCatalog: true,
                MissingModNames: Array.Empty<string>(),
                Entries:
                [
                    new SurrogateDefEntry(
                        SurrogateDefKind.Thing,
                        "T401_SameNameModBench",
                        HostShortHash: 4123,
                        Label: "Same Name Mod Bench",
                        Category: (byte)ThingCategory.Building,
                        SizeX: 2,
                        SizeZ: 1,
                        Passability: (byte)Traversability.PassThroughOnly,
                        AltitudeLayer: (byte)AltitudeLayer.Building,
                        FillPercent: 0.5f,
                        StackLimit: 1,
                        MaxHitPoints: 200,
                        ColorRgba: 0xCCCCCCFFu,
                        Flags: (ushort)(SurrogateThingFlags.Selectable | SurrogateThingFlags.IsBuilding),
                        RelatedDefName: string.Empty,
                        SourcePackageId: "author.versiondiff",
                        SourcePackageName: "VersionDiff Industrial",
                        Reason: DefDegradationReason.VersionMismatch)
                ],
                OmittedDefNames: Array.Empty<string>(),
                GridHashTable: Array.Empty<GridHashMapping>(),
                VersionMismatchModNames: ["VersionDiff Industrial"]);

            MirrorSurrogateDefRegistry.ApplyCatalog(catalog);
            Check(!MirrorCompatibilityRegistry.IsClientWaitingForInitialCatalog,
                "ApplyCatalog clears CatalogPending state");
            Check(!MirrorSurrogateDefRegistry.IsSurrogate(preInstalledVersionDiffDef),
                "ApplyCatalog does not overwrite existing local ThingDef with surrogate");
            Check(MirrorSurrogateDefRegistry.IsDegradedOrSurrogate(preInstalledVersionDiffDef, out var degInfo) &&
                  degInfo.Reason == DefDegradationReason.VersionMismatch &&
                  !degInfo.IsSynthesizedSurrogate &&
                  degInfo.SourcePackageName == "VersionDiff Industrial",
                "IsDegradedOrSurrogate detects same-named non-surrogate local ThingDef from VersionMismatch mod");
        }
        finally
        {
            RemoveDef(preInstalledVersionDiffDef);
            MirrorSurrogateDefRegistry.ClearAll();
            MirrorCompatibilityRegistry.ClearAllHostState();
        }
    }

    // ==================== 2. T4-02 & T4-08 B: Workbench [A, B, C] Bills Protection ====================

    private static void WorkbenchBillsProtection()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        var fullQueue = new Queue<StreamPeer.QueuedFrame>();
        var asymQueue = new Queue<StreamPeer.QueuedFrame>();
        using var fullSendCodec = new StatefulFrameCodec();
        using var asymSendCodec = new StatefulFrameCodec();
        using var fullRecvCodec = new StatefulFrameCodec();
        using var asymRecvCodec = new StatefulFrameCodec();

        RecipeDef? recVanillaA = null;
        RecipeDef? recMissingB = null;
        RecipeDef? recVanillaC = null;
        ThingDef? benchDef = null;

        try
        {
            typeof(UnityData).GetField("mainThreadId", All)?.SetValue(null, Environment.CurrentManagedThreadId);
            MirrorCompatibilityRegistry.ClearAllHostState();
            MirrorCompatibilityRegistry.ClearClientState();
            MirrorPartialStateGuard.ResetClientState();
            MirrorInteractionGuard.ResetClientState();

            var missingPack = MakeFakeModPack("author.missingrecipes", "Missing Recipes Pack");

            recVanillaA = new RecipeDef { defName = "T402_RecipeVanillaA", label = "smelt steel", workAmount = 100f };
            recMissingB = new RecipeDef { defName = "T402_RecipeMissingB", label = "forge mythril", workAmount = 250f, modContentPack = missingPack };
            recVanillaC = new RecipeDef { defName = "T402_RecipeVanillaC", label = "make component", workAmount = 150f };
            DefDatabase<RecipeDef>.Add(recVanillaA);
            DefDatabase<RecipeDef>.Add(recMissingB);
            DefDatabase<RecipeDef>.Add(recVanillaC);

            benchDef = new ThingDef
            {
                defName = "T402_VanillaWorkTable",
                label = "machining table",
                thingClass = typeof(Building_WorkTable),
                category = ThingCategory.Building,
                selectable = true,
                recipes = [recVanillaA, recMissingB, recVanillaC]
            };
            typeof(ThingDef).GetField("hasThingIDNumber", All)?.SetValue(benchDef, true);
            DefDatabase<ThingDef>.Add(benchDef);

            static Bill_Production MakeBill(RecipeDef recipe, int loadId, int repeatCount)
            {
                var bill = Bare<Bill_Production>();
                bill.recipe = recipe;
                SetBillLoadId(bill, loadId);
                bill.repeatMode = BillRepeatModeDefOf.RepeatCount;
                bill.repeatCount = repeatCount;
                bill.ingredientFilter = new ThingFilter();
                return bill;
            }

            static Building_WorkTable MakeWorkTable(Map map, ThingDef def, int thingId, params Bill_Production[] bills)
            {
                var table = Bare<Building_WorkTable>();
                table.def = def;
                table.thingIDNumber = thingId;
                typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(table, (sbyte)0);
                table.billStack = new BillStack(table);
                for (int i = 0; i < bills.Length; i++)
                {
                    bills[i].billStack = table.billStack;
                    table.billStack.Bills.Add(bills[i]);
                }
                map.listerThings.Add(table);
                return table;
            }

            // ---- Part A: Client pre-edit lock, Dialog_BillConfig rejection, and optimistic edit rollback ----
            var mirrorMap = CreateSyntheticMap(55);
            var mirrorGame = Bare<Game>();
            OfflineSession.Set(typeof(Game), "maps", new List<Map> { mirrorMap }, mirrorGame);
            mirrorGame.currentMapIndex = 0;
            typeof(Map).GetField("mapIndexOrState", All)?.SetValue(mirrorMap, (sbyte)0);

            var clientBenchPartial = MakeWorkTable(
                mirrorMap, benchDef, 5001,
                MakeBill(recVanillaA, 101, 3),
                MakeBill(recVanillaC, 103, 5));
            var clientBenchClean = MakeWorkTable(
                mirrorMap, benchDef, 5002,
                MakeBill(recVanillaA, 201, 2));

            WithMirrorClientBinding(mirrorGame, () =>
            {
                MirrorCompatibilityRegistry.BeginClientSession(708L, isAsymmetricManifest: true);
                MirrorCompatibilityRegistry.ApplyClientCatalog(new DefCatalogPayload(
                    708L, true, ["Missing Recipes Pack"],
                    Array.Empty<SurrogateDefEntry>(), ["T402_RecipeMissingB"], Array.Empty<GridHashMapping>(),
                    OmittedRecords:
                    [
                        new OmittedDefRecord("author.missingrecipes", "Missing Recipes Pack", "RecipeDef", "T402_RecipeMissingB", "forge mythril", DefDegradationReason.MissingPackage)
                    ]));

                // Commit incremental sanitize report indicating 1 bill was pruned on workbench 5001, while 5002 had 0 pruned
                var partialReport = new SanitizeReport(
                    default,
                    [
                        new SanitizeDiagnosticRecord(
                            SanitizeHolderKind.Thing, mirrorMap.uniqueID, 5001, benchDef.defName, nameof(Building_WorkTable),
                            "thing/billStack/bills/li[1]", MirrorDataDomain.Bills, "T402_RecipeMissingB",
                            DefDegradationReason.MissingPackage, SanitizeActionKind.ListItemPruned, MirrorDisplayMode.FullNative)
                    ],
                    Array.Empty<RemovedEntityMarkerSeed>());
                MirrorCompatibilityRegistry.CommitIncrementalSanitizeReport(
                    708L, mirrorMap.uniqueID, SanitizeHolderKind.Thing, 5001, partialReport, MirrorDataDomain.Bills, out _);

                MirrorPartialStateGuard.CaptureConfirmedClientBaseline(
                    mirrorMap.uniqueID, SanitizeHolderKind.Thing, 5001, MirrorDataDomain.Bills, clientBenchPartial.billStack);

                Check(MirrorPartialStateGuard.IsClientBillStackReadOnly(clientBenchPartial, clientBenchPartial.billStack, out var partialStatus, out string summary) &&
                      partialStatus.IsReadOnly && partialStatus.PrunedItemCount == 1 && !string.IsNullOrWhiteSpace(summary),
                    "Workbench 5001 with pruned missing-mod bill must mark Bills domain read-only with non-empty summary");
                Check(!MirrorPartialStateGuard.IsClientBillStackReadOnly(clientBenchClean, clientBenchClean.billStack, out _, out _),
                    "Unaffected workbench 5002 on the same map must remain editable");

                // Opening Dialog_BillConfig on partial workbench must be blocked before UI opens
                var billDlg = Bare<Dialog_BillConfig>();
                typeof(Dialog_BillConfig).GetField("bill", All)!.SetValue(billDlg, clientBenchPartial.billStack.Bills[0]);
                Check(!MirrorInteractionGuard.ShouldAllowWindowOpen(billDlg),
                    "ShouldAllowWindowOpen must block Dialog_BillConfig on read-only partial BillStack");

                // Simulate unauthorized client local mutation (deleting Bill C) -> Postfix guard blocks send AND restores [A, C]!
                clientBenchPartial.billStack.Bills.RemoveAt(1);
                Check(clientBenchPartial.billStack.Count == 1, "precondition: local list mutated to 1 bill");
                bool blocked = MirrorPartialStateGuard.TryBlockAndRollbackClientBillStackEdit(clientBenchPartial, clientBenchPartial.billStack);
                Check(blocked && clientBenchPartial.billStack.Count == 2 &&
                      clientBenchPartial.billStack.Bills[0].recipe == recVanillaA &&
                      clientBenchPartial.billStack.Bills[1].recipe == recVanillaC,
                    "TryBlockAndRollbackClientBillStackEdit must block partial writeback and restore confirmed [A, C] baseline");
            });

            // ---- Part B: Host authoritative rejection of direct wire [A, C] & empty XML, unicast-only correction, and FullPeer edit/clear ----
            const long epoch = 708L;
            var hostMap = CreateSyntheticMap(55);
            var hostGame = Bare<Game>();
            OfflineSession.Set(typeof(Game), "maps", new List<Map> { hostMap }, hostGame);
            hostGame.currentMapIndex = 0;
            typeof(Map).GetField("mapIndexOrState", All)?.SetValue(hostMap, (sbyte)0);
            Current.Game = hostGame;
            Current.ProgramState = ProgramState.Playing;

            var hostBillA = MakeBill(recVanillaA, 501, 3);
            var hostBillB = MakeBill(recMissingB, 502, 7);
            var hostBillC = MakeBill(recVanillaC, 503, 5);
            var hostBench = MakeWorkTable(hostMap, benchDef, 5001, hostBillA, hostBillB, hostBillC);

            // Build partial [A, C] XML representing a client bypassing UI guards
            var forgedStack = new BillStack(hostBench);
            var fA = MakeBill(recVanillaA, 501, 99);
            var fC = MakeBill(recVanillaC, 503, 1);
            fA.billStack = forgedStack;
            fC.billStack = forgedStack;
            forgedStack.Bills.Add(fA);
            forgedStack.Bills.Add(fC);
            Check(ThingScribeSerializer.TrySerializeExposable(forgedStack, out string partialAcXml), "serialize forged [A, C] BillStack");

            var emptyStack = new BillStack(hostBench);
            Check(ThingScribeSerializer.TrySerializeExposable(emptyStack, out string clearXml), "serialize intentional empty BillStack");

            var server = Bare<StreamHostServer>();
            var peersMap = new ConcurrentDictionary<int, StreamPeer>();
            OfflineSession.Set(typeof(StreamHostServer), "_peers", peersMap, server);
            var hostCoord = new HostHandshakeCoordinator(Guid.NewGuid(), epoch, OfflineSession.Mods);
            var fullPeer = new AuthenticatedPeer(1, Guid.NewGuid(), "FullClient", 0, Guid.NewGuid());
            var asymPeer = new AuthenticatedPeer(2, Guid.NewGuid(), "MissingModClient", 0, Guid.NewGuid());
            var auth = OfflineSession.Read<Dictionary<int, AuthenticatedPeer>>(typeof(HostHandshakeCoordinator), "_authenticated", hostCoord);
            auth[1] = fullPeer;
            auth[2] = asymPeer;
            peersMap[1] = OfflineSession.FakePeer(fullQueue, fullSendCodec);
            peersMap[2] = OfflineSession.FakePeer(asymQueue, asymSendCodec);

            OfflineSession.Set(OfflineSession.Session, "Role", RimCoopRole.Host);
            OfflineSession.Set(OfflineSession.Session, "HostServer", server);
            OfflineSession.Set(OfflineSession.Session, "_hostHandshake", hostCoord);
            OfflineSession.Set(OfflineSession.Bootstrap, "_hostWorld", hostGame);
            OfflineSession.Read<HashSet<int>>(OfflineSession.Bootstrap, "SnapshotStartedPeers").Add(1);
            OfflineSession.Read<HashSet<int>>(OfflineSession.Bootstrap, "SnapshotStartedPeers").Add(2);

            MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(1, epoch, isExactMatch: true, orderOnlyDiff: false, null, null);
            MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(
                2, epoch, isExactMatch: false, orderOnlyDiff: false,
                [("author.missingrecipes", "Missing Recipes Pack")], null);

            // 1) Asymmetric peer 2 sends forged [A, C] BillStackScribe -> Host MUST reject before mutating!
            var partialAct = new ColonyStateActionPayload(
                epoch, hostMap.uniqueID, 11, ColonyStateActionKind.BillStackScribe, 5001, 0, string.Empty, partialAcXml);
            ColonyStateSync.HandleColonyStateOnHost(2, ColonyStateProtocol.EncodeColonyStateAction(partialAct));

            Check(hostBench.billStack.Count == 3 &&
                  hostBench.billStack.Bills[0].recipe == recVanillaA && ((Bill_Production)hostBench.billStack.Bills[0]).repeatCount == 3 && GetBillLoadId(hostBench.billStack.Bills[0]) == 501 &&
                  hostBench.billStack.Bills[1].recipe == recMissingB && ((Bill_Production)hostBench.billStack.Bills[1]).repeatCount == 7 && GetBillLoadId(hostBench.billStack.Bills[1]) == 502 &&
                  hostBench.billStack.Bills[2].recipe == recVanillaC && ((Bill_Production)hostBench.billStack.Bills[2]).repeatCount == 5 && GetBillLoadId(hostBench.billStack.Bills[2]) == 503,
                "Host workbench [A, B, C] identities, order, counts, and parameters must remain 100% intact after rejecting partial client write");

            // FullPeer (peer 1) received ZERO echo packets; AsymmetricPeer (peer 2) received authoritative unicast correction!
            Check(fullQueue.Count == 0, "Rejected partial BillStack write must NEVER echo to unaffected FullPeer");
            Check(asymQueue.TryDequeue(out var corrFrame) && corrFrame.Type == PacketType.ColonyStateAction,
                "Rejected partial BillStack write must unicast authoritative correction to originating asymmetric peer");
            byte[] corrBody = corrFrame.Payload;
            Check(ColonyStateProtocol.TryDecodeColonyStateAction(corrBody, out var corrAct) &&
                  corrAct.Kind == ColonyStateActionKind.BillStackScribe &&
                  corrAct.XmlPayload.Contains("T402_RecipeMissingB", StringComparison.Ordinal),
                "Unicast correction payload carries authoritative Host [A, B, C] XML");
            while (asymQueue.TryDequeue(out _)) { }

            // 2) Asymmetric peer 2 sends empty XML ("") -> Host MUST also reject and unicast authoritative correction!
            var emptyRawAct = new ColonyStateActionPayload(
                epoch, hostMap.uniqueID, 12, ColonyStateActionKind.BillStackScribe, 5001, 0, string.Empty, string.Empty);
            ColonyStateSync.HandleColonyStateOnHost(2, ColonyStateProtocol.EncodeColonyStateAction(emptyRawAct));
            Check(hostBench.billStack.Count == 3 && fullQueue.Count == 0 && asymQueue.Count == 1,
                "Empty BillStack XML from asymmetric peer is rejected with unicast correction and zero bystander echo");
            while (asymQueue.TryDequeue(out _)) { }

            // 3) FullPeer (peer 1) intentionally clears all bills on workbench 5001 -> Host MUST allow!
            var fullClearAct = new ColonyStateActionPayload(
                epoch, hostMap.uniqueID, 13, ColonyStateActionKind.BillStackScribe, 5001, 0, string.Empty, clearXml);
            ColonyStateSync.HandleColonyStateOnHost(1, ColonyStateProtocol.EncodeColonyStateAction(fullClearAct));
            Check(hostBench.billStack.Count == 0,
                "Full client with matching mods can intentionally clear workbench BillStack");
        }
        finally
        {
            RemoveDef(benchDef);
            RemoveDef(recVanillaA);
            RemoveDef(recMissingB);
            RemoveDef(recVanillaC);
            MirrorSurrogateDefRegistry.ClearAll();
            MirrorCompatibilityRegistry.ClearAllHostState();
            MirrorPartialStateGuard.ResetClientState();
            OfflineSession.Set(OfflineSession.Session, "HostServer", null);
            RimCoopSession.StopAll();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    // ==================== 3. T4-02 & T4-08 B: StorageSettings Filter Protection ====================

    private static void StorageSettingsFilterProtection()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        var fullQueue = new Queue<StreamPeer.QueuedFrame>();
        var asymQueue = new Queue<StreamPeer.QueuedFrame>();
        using var fullSendCodec = new StatefulFrameCodec();
        using var asymSendCodec = new StatefulFrameCodec();

        ThingDef? steelDef = null;
        ThingDef? modOreDef = null;
        ThingDef? shelfDef = null;

        try
        {
            typeof(UnityData).GetField("mainThreadId", All)?.SetValue(null, Environment.CurrentManagedThreadId);
            MirrorCompatibilityRegistry.ClearAllHostState();
            MirrorCompatibilityRegistry.ClearClientState();
            MirrorPartialStateGuard.ResetClientState();

            var missingPack = MakeFakeModPack("author.missingores", "Missing Ores");
            steelDef = new ThingDef { defName = "T402_VanillaSteel", label = "steel", thingClass = typeof(ThingWithComps), category = ThingCategory.Item };
            modOreDef = new ThingDef { defName = "T402_MissingModOre", label = "astral ore", thingClass = typeof(ThingWithComps), category = ThingCategory.Item, modContentPack = missingPack };
            shelfDef = new ThingDef { defName = "T402_VanillaShelf", label = "shelf", thingClass = typeof(Building_Storage), category = ThingCategory.Building, selectable = true };
            DefDatabase<ThingDef>.Add(steelDef);
            DefDatabase<ThingDef>.Add(modOreDef);
            DefDatabase<ThingDef>.Add(shelfDef);

            const long epoch = 708L;
            var hostMap = CreateSyntheticMap(56);
            var hostGame = Bare<Game>();
            OfflineSession.Set(typeof(Game), "maps", new List<Map> { hostMap }, hostGame);
            Current.Game = hostGame;
            Current.ProgramState = ProgramState.Playing;

            static Building_Storage MakeShelf(Map map, ThingDef shelfTd, int id, params ThingDef[] allowed)
            {
                var shelf = Bare<Building_Storage>();
                shelf.def = shelfTd;
                shelf.thingIDNumber = id;
                typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(shelf, (sbyte)0);
                shelf.settings = new StorageSettings { owner = shelf };
                shelf.settings.filter.SetDisallowAll();
                for (int i = 0; i < allowed.Length; i++)
                    shelf.settings.filter.SetAllow(allowed[i], true);
                map.listerThings.Add(shelf);
                return shelf;
            }

            var hostMixedShelf = MakeShelf(hostMap, shelfDef, 6001, steelDef, modOreDef);
            var hostVanillaShelf = MakeShelf(hostMap, shelfDef, 6002, steelDef);

            var strippedSettings = new StorageSettings();
            strippedSettings.filter.SetDisallowAll();
            strippedSettings.filter.SetAllow(steelDef, true); // drops modOreDef!
            Check(ThingScribeSerializer.TrySerializeExposable(strippedSettings, out string strippedXml), "serialize stripped StorageSettings");

            var clearVanillaSettings = new StorageSettings();
            clearVanillaSettings.filter.SetDisallowAll();
            Check(ThingScribeSerializer.TrySerializeExposable(clearVanillaSettings, out string clearVanillaXml), "serialize cleared vanilla StorageSettings");

            var server = Bare<StreamHostServer>();
            var peersMap = new ConcurrentDictionary<int, StreamPeer>();
            OfflineSession.Set(typeof(StreamHostServer), "_peers", peersMap, server);
            var hostCoord = new HostHandshakeCoordinator(Guid.NewGuid(), epoch, OfflineSession.Mods);
            var auth = OfflineSession.Read<Dictionary<int, AuthenticatedPeer>>(typeof(HostHandshakeCoordinator), "_authenticated", hostCoord);
            auth[1] = new AuthenticatedPeer(1, Guid.NewGuid(), "FullClient", 0, Guid.NewGuid());
            auth[2] = new AuthenticatedPeer(2, Guid.NewGuid(), "AsymClient", 0, Guid.NewGuid());
            peersMap[1] = OfflineSession.FakePeer(fullQueue, fullSendCodec);
            peersMap[2] = OfflineSession.FakePeer(asymQueue, asymSendCodec);

            OfflineSession.Set(OfflineSession.Session, "Role", RimCoopRole.Host);
            OfflineSession.Set(OfflineSession.Session, "HostServer", server);
            OfflineSession.Set(OfflineSession.Session, "_hostHandshake", hostCoord);
            OfflineSession.Set(OfflineSession.Bootstrap, "_hostWorld", hostGame);
            OfflineSession.Read<HashSet<int>>(OfflineSession.Bootstrap, "SnapshotStartedPeers").Add(1);
            OfflineSession.Read<HashSet<int>>(OfflineSession.Bootstrap, "SnapshotStartedPeers").Add(2);

            MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(1, epoch, true, false, null, null);
            MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(2, epoch, false, false, [("author.missingores", "Missing Ores")], null);

            // Asymmetric peer 2 submits filter dropping MissingModOre on shelf 6001 -> Rejected + unicast correction, zero echo to peer 1
            var dropModOreAct = new ColonyStateActionPayload(
                epoch, hostMap.uniqueID, 21, ColonyStateActionKind.StorageSettingsScribe, 6001, 0, string.Empty, strippedXml);
            ColonyStateSync.HandleColonyStateOnHost(2, ColonyStateProtocol.EncodeColonyStateAction(dropModOreAct));

            Check(hostMixedShelf.settings.filter.Allows(modOreDef) && hostMixedShelf.settings.filter.Allows(steelDef),
                "Host StorageSettings must preserve hidden MissingModOre allowance when asymmetric peer submits partial filter");
            Check(fullQueue.Count == 0 && asymQueue.Count == 1,
                "Rejected StorageSettings overwrite unicasts correction only to asymmetric peer without echoing to FullPeer");

            // Asymmetric peer 2 edits vanilla-only shelf 6002 (no hidden defs present on Host) -> Allowed!
            var editVanillaShelfAct = new ColonyStateActionPayload(
                epoch, hostMap.uniqueID, 22, ColonyStateActionKind.StorageSettingsScribe, 6002, 0, string.Empty, clearVanillaXml);
            ColonyStateSync.HandleColonyStateOnHost(2, ColonyStateProtocol.EncodeColonyStateAction(editVanillaShelfAct));
            Check(!hostVanillaShelf.settings.filter.Allows(steelDef),
                "Asymmetric peer can still edit vanilla-only StorageSettings that hold zero peer-incompatible defs");
        }
        finally
        {
            RemoveDef(shelfDef);
            RemoveDef(modOreDef);
            RemoveDef(steelDef);
            MirrorCompatibilityRegistry.ClearAllHostState();
            MirrorPartialStateGuard.ResetClientState();
            OfflineSession.Set(OfflineSession.Session, "HostServer", null);
            RimCoopSession.StopAll();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    // ==================== 4. T4-03 & T4-08 B: Unified Interaction Guards & Host Re-Verification ====================

    private static void InteractionAndHostReverification()
    {
        ThingDef? validPawnDef = null;
        ThingDef? degradedPawnDef = null;
        ThingDef? modStuffDef = null;
        ThingDef? modContainerDef = null;
        ThingDef? vanillaItemDef = null;
        var toasts = new List<string>();

        try
        {
            MirrorCompatibilityRegistry.ClearAllHostState();
            MirrorSurrogateDefRegistry.ClearAll();
            MirrorPlaceholderRenderer.ClearAll();
            MirrorInteractionGuard.ResetClientState();
            MirrorInteractionGuard.ToastSinkOverrideForTest = msg => toasts.Add(msg);

            var missingPack = MakeFakeModPack("author.alienrace", "Alien Race Pack");
            validPawnDef = new ThingDef
            {
                defName = "T403_ValidHuman",
                label = "colonist",
                thingClass = typeof(Pawn),
                category = ThingCategory.Pawn,
                selectable = true,
                race = new RaceProperties { intelligence = Intelligence.Humanlike }
            };
            degradedPawnDef = new ThingDef
            {
                defName = "T403_AlienPawn",
                label = "alien pawn",
                thingClass = typeof(Pawn),
                category = ThingCategory.Pawn,
                selectable = true,
                modContentPack = missingPack,
                race = new RaceProperties { intelligence = Intelligence.Humanlike }
            };
            modStuffDef = new ThingDef
            {
                defName = "T403_ModAlloy",
                label = "mod alloy",
                thingClass = typeof(ThingWithComps),
                category = ThingCategory.Item,
                modContentPack = missingPack
            };
            modContainerDef = new ThingDef
            {
                defName = "T403_ModCasket",
                label = "mod casket",
                thingClass = typeof(FakeMissingModHolderThing),
                category = ThingCategory.Building,
                modContentPack = missingPack
            };
            vanillaItemDef = new ThingDef
            {
                defName = "T403_VanillaMedicine",
                label = "medicine",
                thingClass = typeof(ThingWithComps),
                category = ThingCategory.Item
            };

            DefDatabase<ThingDef>.Add(validPawnDef);
            DefDatabase<ThingDef>.Add(degradedPawnDef);
            DefDatabase<ThingDef>.Add(modStuffDef);
            DefDatabase<ThingDef>.Add(modContainerDef);
            DefDatabase<ThingDef>.Add(vanillaItemDef);

            var map = CreateSyntheticMap(57);
            var game = Bare<Game>();
            OfflineSession.Set(typeof(Game), "maps", new List<Map> { map }, game);
            game.currentMapIndex = 0;
            typeof(Map).GetField("mapIndexOrState", All)?.SetValue(map, (sbyte)0);

            static Pawn SpawnTestPawn(Map m, ThingDef def, int id, IntVec3 pos)
            {
                var p = Bare<Pawn>();
                p.def = def;
                p.thingIDNumber = id;
                typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(p, (sbyte)0);
                typeof(Thing).GetField("positionInt", All)!.SetValue(p, pos);
                typeof(ThingWithComps).GetField("comps", All)!.SetValue(p, new List<ThingComp>());
                m.listerThings.Add(p);
                return p;
            }

            var validPawn = SpawnTestPawn(map, validPawnDef, 7101, new IntVec3(10, 0, 10));
            var alienPawn = SpawnTestPawn(map, degradedPawnDef, 7102, new IntVec3(12, 0, 10));

            WithMirrorClientBinding(game, () =>
            {
                // Ensure UIRoot + Selector exist for FilterClientGizmoGridBeforeDraw
                var rootIntField = typeof(Current).GetField("rootInt", All)!;
                var prevRoot = rootIntField.GetValue(null);
                var fakeRoot = Bare<Root_Play>();
                var uiPlay = Bare<UIRoot_Play>();
                uiPlay.mapUI = Bare<MapInterface>();
                var selector = new Selector();
                typeof(MapInterface).GetField("selector", All)!.SetValue(uiPlay.mapUI, selector);
                fakeRoot.uiRoot = uiPlay;
                rootIntField.SetValue(null, fakeRoot);

                try
                {
                    MirrorCompatibilityRegistry.BeginClientSession(708L, isAsymmetricManifest: true);
                    MirrorCompatibilityRegistry.ApplyClientCatalog(new DefCatalogPayload(
                        708L, true, ["Alien Race Pack"],
                        [
                            new SurrogateDefEntry(
                                SurrogateDefKind.Thing, degradedPawnDef.defName, 5111, "alien pawn",
                                (byte)ThingCategory.Pawn, 1, 1, 0, (byte)AltitudeLayer.Pawn, 0f, 1, 100, 0xCCCCCCFFu,
                                (ushort)SurrogateThingFlags.Selectable, string.Empty,
                                "author.alienrace", "Alien Race Pack", DefDegradationReason.MissingPackage)
                        ],
                        Array.Empty<string>(), Array.Empty<GridHashMapping>()));

                    // Place a pure visual placeholder marker at (25, 0, 25)
                    MirrorPlaceholderRenderer.UpsertDirectMarker(
                        map.uniqueID, 7199, 25, 25, 0, 2, 2, (byte)ThingCategory.Building,
                        DefDegradationReason.MissingPackage, "ModObelisk", "Obelisk", "Alien Race Pack");

                    // 4a. Single degraded selection: FilterClientGizmoGridBeforeDraw wraps standard Command WITHOUT mutating original,
                    // and replaces side-effecting custom GizmoOnGUI with ReadOnlyCustomGizmoCard
                    var selectedList = (List<object>)typeof(Selector).GetField("selected", All)!.GetValue(selector)!;
                    selectedList.Clear();
                    selectedList.Add(alienPawn);

                    int sharedCmdClicks = 0;
                    var sharedStandardCmd = new Command_Action
                    {
                        defaultLabel = "Draft",
                        action = () => sharedCmdClicks++
                    };
                    sharedStandardCmd.Disabled = false;
                    var customModGizmo = new SideEffectingModGizmo();
                    IEnumerable<Gizmo>? gizmos = new List<Gizmo> { sharedStandardCmd, customModGizmo };

                    MirrorInteractionGuard.FilterClientGizmoGridBeforeDraw(ref gizmos);
                    var filteredSingle = gizmos!.ToList();
                    Check(filteredSingle.Count == 2, "expected 2 filtered gizmos");
                    Check(!sharedStandardCmd.Disabled,
                        "FilterClientGizmoGridBeforeDraw MUST NOT mutate shared Command.Disabled flag");
                    Check(filteredSingle[0] is MirrorInteractionGuard.ReadOnlyCommandProxy proxy && proxy.Disabled && !string.IsNullOrWhiteSpace(proxy.disabledReason),
                        "Standard Command on degraded entity is wrapped in disabled ReadOnlyCommandProxy with explicit reason");
                    Check(filteredSingle[1] is MirrorInteractionGuard.ReadOnlyCustomGizmoCard && customModGizmo.DrawSideEffectCount == 0,
                        "Side-effecting non-core custom GizmoOnGUI is replaced by ReadOnlyCustomGizmoCard before drawing");

                    // Clicking/hotkeying the proxy never invokes original Command_Action.action
                    filteredSingle[0].ProcessInput(null!);
                    Check(sharedCmdClicks == 0 && toasts.Count >= 1,
                        "ReadOnlyCommandProxy.ProcessInput blocks execution and emits localized reason");

                    // 4b. Mixed selection [validPawn (7101), alienPawn (7102)]:
                    // Standard command splits to [7101] with skip notice; non-splittable mod command blocks batch write!
                    selectedList.Clear();
                    selectedList.Add(validPawn);
                    selectedList.Add(alienPawn);

                    MirrorInteractionGuard.ResetClientState();
                    toasts.Clear();
                    bool splitOk = MirrorInteractionGuard.TryFilterOrBlockClientCommand(
                        sharedStandardCmd, map, [7101, 7102], out int[] effectiveSplitIds);
                    Check(splitOk && effectiveSplitIds.SequenceEqual([7101]) && toasts.Count == 1,
                        "Mixed selection safely splits standard Command to valid pawn [7101] and emits skip notice");

                    MirrorInteractionGuard.ResetClientState();
                    var nonSplittable = new NonSplittableModCommand();
                    bool modBatchOk = MirrorInteractionGuard.TryFilterOrBlockClientCommand(
                        nonSplittable, map, [7101, 7102], out _);
                    Check(!modBatchOk && nonSplittable.ExecuteCount == 0,
                        "Mixed selection blocks non-splittable custom mod Command without partial execution");

                    // 4c. FloatMenu, Designator, OrderedJob, and second-step Targeter confirmation guards
                    Check(!MirrorInteractionGuard.TryFilterOrBlockClientFloatMenu(map.uniqueID, [7101], 7102, 12, 10, out _),
                        "Right-click FloatMenu targeting degraded entity is blocked");
                    Check(!MirrorInteractionGuard.TryFilterOrBlockClientFloatMenu(map.uniqueID, [7101], -1, 25, 25, out _),
                        "Right-click FloatMenu targeting visual placeholder footprint cell (25,25) is blocked");
                    Check(MirrorInteractionGuard.TryFilterOrBlockClientFloatMenu(map.uniqueID, [7101, 7102], -1, 5, 5, out int[] floatPawns) &&
                          floatPawns.SequenceEqual([7101]),
                        "Right-click FloatMenu with mixed selected pawns splits to valid pawn [7101]");

                    var deconstructDes = new Designator_Deconstruct();
                    Check(!MirrorInteractionGuard.ShouldAllowClientDesignator(deconstructDes, map, alienPawn, null),
                        "Designator targeting degraded entity is blocked");
                    Check(!MirrorInteractionGuard.ShouldAllowClientDesignator(deconstructDes, map, null, [new IntVec3(26, 0, 26)]),
                        "Designator overlapping visual placeholder 2x2 footprint cell (26,26) is blocked");

                    var jobOnDegraded = new Job { targetA = new LocalTargetInfo(alienPawn) };
                    var jobOnMarkerCell = new Job { targetA = new LocalTargetInfo(new IntVec3(25, 0, 25)) };
                    var jobClean = new Job { targetA = new LocalTargetInfo(new IntVec3(8, 0, 8)) };
                    Check(!MirrorInteractionGuard.ShouldAllowClientOrderedJob(validPawn, jobOnDegraded),
                        "Ordered job targeting degraded entity is blocked");
                    Check(!MirrorInteractionGuard.ShouldAllowClientOrderedJob(validPawn, jobOnMarkerCell),
                        "Ordered job targeting placeholder cell is blocked");
                    Check(!MirrorInteractionGuard.ShouldAllowClientOrderedJob(alienPawn, jobClean),
                        "Ordered job issued to degraded pawn is blocked");
                    Check(MirrorInteractionGuard.ShouldAllowClientOrderedJob(validPawn, jobClean),
                        "Ordered job issued to valid pawn on clean cell is allowed");

                    Check(!MirrorInteractionGuard.ShouldAllowClientMapTargetConfirmation(map.uniqueID, 25, 25, -1) &&
                          !MirrorInteractionGuard.ShouldAllowClientMapTargetConfirmation(map.uniqueID, 12, 10, 7102) &&
                          MirrorInteractionGuard.ShouldAllowClientMapTargetConfirmation(map.uniqueID, 8, 8, -1),
                        "Second-step Targeter confirmation re-verifies placeholder cells and degraded targets");
                }
                finally
                {
                    rootIntField.SetValue(null, prevRoot);
                }
            });

            // 4d. Host authoritative re-verification: missing-mod entity, missing-mod Stuff, item inside missing-mod container, trade, and relay
            MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(1, 708L, true, false, null, null);
            MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(2, 708L, false, false, [("author.alienrace", "Alien Race Pack")], null);

            var stuffWall = Bare<ThingWithComps>();
            stuffWall.def = new ThingDef { defName = "T403_VanillaWall", thingClass = typeof(ThingWithComps), category = ThingCategory.Building };
            stuffWall.thingIDNumber = 7201;
            typeof(Thing).GetField("stuffInt", All)!.SetValue(stuffWall, modStuffDef);

            var modCasket = new FakeMissingModHolderThing { def = modContainerDef, thingIDNumber = 7202 };
            var heldVanillaMed = Bare<ThingWithComps>();
            heldVanillaMed.def = vanillaItemDef;
            heldVanillaMed.thingIDNumber = 7203;
            heldVanillaMed.stackCount = 5;
            heldVanillaMed.holdingOwner = modCasket.Inner;

            Check(!MirrorInteractionGuard.CanPeerMutateEntityOnHost(2, alienPawn) &&
                  MirrorInteractionGuard.CanPeerMutateEntityOnHost(1, alienPawn),
                "Host blocks asymmetric peer from mutating missing-mod Pawn while allowing FullPeer");
            Check(!MirrorInteractionGuard.CanPeerMutateEntityOnHost(2, stuffWall),
                "Host blocks asymmetric peer from mutating vanilla building made of missing-mod Stuff");
            Check(!MirrorInteractionGuard.CanPeerMutateEntityOnHost(2, heldVanillaMed) &&
                  MirrorInteractionGuard.CanPeerMutateEntityOnHost(1, heldVanillaMed),
                "Host blocks asymmetric peer from mutating vanilla item held inside missing-mod container");

            Check(!MirrorInteractionGuard.CanPeerExecuteTradeOnHost(
                      2, trader: null, negotiator: validPawn,
                      items: [new TradeItemDelta(-1, modStuffDef.defName, 10)]) &&
                  MirrorInteractionGuard.CanPeerExecuteTradeOnHost(
                      1, trader: null, negotiator: validPawn,
                      items: [new TradeItemDelta(-1, modStuffDef.defName, 10)]),
                "Host blocks trade transferring missing-mod ThingDef for asymmetric peer while allowing FullPeer");

            var dummyMethod = typeof(ThingWithComps).GetMethod(nameof(ThingWithComps.InitializeComps))!;
            Check(!MirrorInteractionGuard.CanPeerInvokeRelayMethodOnHost(2, dummyMethod, alienPawn, null) &&
                  MirrorInteractionGuard.CanPeerInvokeRelayMethodOnHost(1, dummyMethod, alienPawn, null),
                "Host blocks universal method relay targeting missing-mod entity for asymmetric peer");
        }
        finally
        {
            MirrorInteractionGuard.ToastSinkOverrideForTest = null;
            RemoveDef(vanillaItemDef);
            RemoveDef(modContainerDef);
            RemoveDef(modStuffDef);
            RemoveDef(degradedPawnDef);
            RemoveDef(validPawnDef);
            MirrorPlaceholderRenderer.ClearAll();
            MirrorSurrogateDefRegistry.ClearAll();
            MirrorCompatibilityRegistry.ClearAllHostState();
            MirrorInteractionGuard.ResetClientState();
        }
    }

    // ==================== 5. T4-05, T4-07 & T4-08 D: Safe Surrogate Preconditions, Symmetric Reconciler & Teardown ====================

    private static void SafeSurrogateSymmetricReconcilerAndTeardown()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        ThingDef? vanillaBeaconDef = null;
        ThingDef? missingBuildingDef = null;
        ThingDef? missingItemDef = null;
        ThingDef? humanDef = null;
        HediffDef? missingHediffDef = null;

        try
        {
            typeof(UnityData).GetField("mainThreadId", All)?.SetValue(null, Environment.CurrentManagedThreadId);
            MirrorCompatibilityRegistry.ClearAllHostState();
            MirrorSurrogateDefRegistry.ClearAll();
            MirrorPlaceholderRenderer.ClearAll();
            SectorIntegrityReconciler.Shared.Reset();

            // 5a. T4-05: IsSafeSurrogateTargetClass rejects unsafe ancestor classes (abstract, missing parameterless ctor, or missing required ThingDef sub-properties)
            var bareBuildingDef = new ThingDef
            {
                defName = "T405_BareSurrogateDef",
                thingClass = typeof(Building),
                category = ThingCategory.Building,
                building = new BuildingProperties() // no turretGunDef!
            };
            Check(MirrorSurrogateDefRegistry.IsSafeSurrogateTargetClass(typeof(Building), bareBuildingDef, "things"),
                "Plain Building with valid ThingDef is safe to instantiate as read-only surrogate");
            Check(!MirrorSurrogateDefRegistry.IsSafeSurrogateTargetClass(typeof(UnsafeNoDefaultCtorBuilding), bareBuildingDef, "things"),
                "Class without parameterless constructor is rejected (downgrades to T4-06 placeholder)");
            Check(!MirrorSurrogateDefRegistry.IsSafeSurrogateTargetClass(typeof(Building_TurretGun), bareBuildingDef, "things"),
                "Building_TurretGun without building.turretGunDef is rejected before instantiation");
            Check(!MirrorSurrogateDefRegistry.IsSafeSurrogateTargetClass(typeof(Blueprint_Build), bareBuildingDef, "things"),
                "Blueprint_Build without entityDefToBuild is rejected before instantiation");

            // Synthesized surrogate ThingDef strips writable claimable/inspectorTabs and unregisters 100% on ClearAll
            MirrorCompatibilityRegistry.BeginClientSession(708L, isAsymmetricManifest: true);
            MirrorSurrogateDefRegistry.ApplyCatalog(new DefCatalogPayload(
                708L, true, ["Missing Turrets"],
                [
                    new SurrogateDefEntry(
                        SurrogateDefKind.Thing, "T405_SynthesizedReadOnlyStructure", 6222, "Ancient Obelisk",
                        (byte)ThingCategory.Building, 3, 2, (byte)Traversability.Impassable, (byte)AltitudeLayer.Building,
                        0.8f, 1, 500, 0x8899AAFFu,
                        (ushort)(SurrogateThingFlags.Selectable | SurrogateThingFlags.IsBuilding),
                        string.Empty, "author.missingturrets", "Missing Turrets", DefDegradationReason.MissingPackage)
                ],
                Array.Empty<string>(), Array.Empty<GridHashMapping>()));

            var synthDef = DefDatabase<ThingDef>.GetNamedSilentFail("T405_SynthesizedReadOnlyStructure");
            Check(synthDef != null && MirrorSurrogateDefRegistry.IsSurrogate(synthDef) &&
                  synthDef.size == new IntVec2(3, 2) &&
                  synthDef.building?.claimable == false &&
                  (synthDef.inspectorTabs == null || synthDef.inspectorTabs.Count == 0),
                "Synthesized surrogate preserves 3x2 footprint while stripping claimable and writable inspectorTabs");

            // 5b. T4-07 & T4-08 D: SectorIntegrityReconciler symmetric-only comparison excludes expected missing-mod pruning
            // so TargetedIntegrityRepairer never loops repairs on missing-mod buildings, items, or hediffs — while still catching real vanilla drift!
            var missingPack = MakeFakeModPack("author.missinggear", "Missing Gear");
            vanillaBeaconDef = new ThingDef
            {
                defName = "T407_VanillaBeacon",
                thingClass = typeof(Building),
                category = ThingCategory.Building,
                selectable = true,
                useHitPoints = true
            };
            typeof(ThingDef).GetField("hasThingIDNumber", All)?.SetValue(vanillaBeaconDef, true);
            missingBuildingDef = new ThingDef
            {
                defName = "T407_MissingShrine",
                thingClass = typeof(Building),
                category = ThingCategory.Building,
                selectable = true,
                modContentPack = missingPack
            };
            typeof(ThingDef).GetField("hasThingIDNumber", All)?.SetValue(missingBuildingDef, true);
            missingItemDef = new ThingDef
            {
                defName = "T407_MissingArtifact",
                thingClass = typeof(ThingWithComps),
                category = ThingCategory.Item,
                stackLimit = 10,
                modContentPack = missingPack
            };
            typeof(ThingDef).GetField("hasThingIDNumber", All)?.SetValue(missingItemDef, true);
            humanDef = new ThingDef
            {
                defName = "T407_SyntheticColonist",
                thingClass = typeof(Pawn),
                category = ThingCategory.Pawn,
                selectable = true,
                race = new RaceProperties { intelligence = Intelligence.Humanlike }
            };
            typeof(ThingDef).GetField("hasThingIDNumber", All)?.SetValue(humanDef, true);
            missingHediffDef = new HediffDef
            {
                defName = "T407_MissingImplant",
                label = "missing implant",
                hediffClass = typeof(Hediff),
                modContentPack = missingPack
            };

            DefDatabase<ThingDef>.Add(vanillaBeaconDef);
            DefDatabase<ThingDef>.Add(missingBuildingDef);
            DefDatabase<ThingDef>.Add(missingItemDef);
            DefDatabase<ThingDef>.Add(humanDef);
            DefDatabase<HediffDef>.Add(missingHediffDef);

            MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(1, 708L, true, false, null, null);
            MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(2, 708L, false, false, [("author.missinggear", "Missing Gear")], null);

            var hostMap = CreateSyntheticMap(78, 200);
            var clientMap = CreateSyntheticMap(78, 200);
            var symGame = Bare<Game>();
            OfflineSession.Set(typeof(Game), "maps", new List<Map> { hostMap, clientMap }, symGame);
            symGame.currentMapIndex = 0;
            Current.Game = symGame;
            Current.ProgramState = ProgramState.Playing;

            static Building SpawnSimpleBuilding(Map m, ThingDef def, int id, IntVec3 pos)
            {
                var b = Bare<Building>();
                b.def = def;
                b.thingIDNumber = id;
                typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(b, (sbyte)0);
                typeof(Thing).GetField("positionInt", All)!.SetValue(b, pos);
                typeof(ThingWithComps).GetField("comps", All)!.SetValue(b, new List<ThingComp>());
                m.listerThings.Add(b);
                return b;
            }

            static Pawn SpawnEquippedPawn(Map m, ThingDef def, int id, IntVec3 pos)
            {
                var p = Bare<Pawn>();
                p.def = def;
                p.thingIDNumber = id;
                typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(p, (sbyte)0);
                typeof(Thing).GetField("positionInt", All)!.SetValue(p, pos);
                typeof(ThingWithComps).GetField("comps", All)!.SetValue(p, new List<ThingComp>());
                p.inventory = new Pawn_InventoryTracker(p);
                p.equipment = new Pawn_EquipmentTracker(p);
                p.apparel = new Pawn_ApparelTracker(p);
                p.carryTracker = new Pawn_CarryTracker(p);
                p.health = new Pawn_HealthTracker(p);
                m.listerThings.Add(p);
                ((List<Pawn>)typeof(MapPawns).GetField("pawnsSpawned", All)!.GetValue(m.mapPawns)!).Add(p);
                return p;
            }

            var cell = new IntVec3(16, 0, 16); // sector 0
            SpawnSimpleBuilding(hostMap, vanillaBeaconDef, 9301, cell);
            SpawnSimpleBuilding(clientMap, vanillaBeaconDef, 9301, cell);

            // Host ALSO has a missing-mod building 9302, plus colonist 9303 carrying missing-mod item 9304 and missing-mod hediff!
            SpawnSimpleBuilding(hostMap, missingBuildingDef, 9302, new IntVec3(18, 0, 16));
            var hostPawn = SpawnEquippedPawn(hostMap, humanDef, 9303, new IntVec3(20, 0, 16));
            var modArtifact = Bare<ThingWithComps>();
            modArtifact.def = missingItemDef;
            modArtifact.thingIDNumber = 9304;
            modArtifact.stackCount = 1;
            modArtifact.holdingOwner = hostPawn.inventory.innerContainer;
            ((List<Thing>)typeof(ThingOwner<Thing>).GetField("innerList", All)!.GetValue(hostPawn.inventory.innerContainer)!).Add(modArtifact);
            var modHediff = Bare<Hediff>();
            modHediff.def = missingHediffDef;
            modHediff.loadID = 41;
            typeof(Hediff).GetField("severityInt", All)?.SetValue(modHediff, 0.5f);
            hostPawn.health.hediffSet.hediffs.Add(modHediff);

            // Asymmetric client lacks 9302, lacks inventory item 9304, and lacks modHediff on pawn 9303
            SpawnEquippedPawn(clientMap, humanDef, 9303, new IntVec3(20, 0, 16));

            var clientDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, sectorIndex: 0);
            var report = new SectorDigestReport(708L, 1L, 78, 0, 0L, false, clientDigests);

            // For AsymmetricPeer (peerId = 2): expected missing-mod building, item, and hediff produce ZERO false diffs!
            var asymDiffs = SectorIntegrityReconciler.Shared.EvaluateReport(hostMap, report, 708L, 1L, peerId: 2);
            Check(asymDiffs.Count == 0,
                $"Expected 0 false integrity diffs for asymmetric peer on pruned missing-mod content, got {asymDiffs.Count}");

            // For FullPeer (peerId = 1): missing 9302 and missing item/hediff on 9303 ARE flagged as genuine drift!
            var fullDiffs = SectorIntegrityReconciler.Shared.EvaluateReport(hostMap, report, 708L, 1L, peerId: 1);
            Check(fullDiffs.Count >= 2,
                "FullPeer missing mod building/items/hediffs must still be detected by reconciler");

            // Now inject real vanilla drift on client (remove vanilla beacon 9301) -> AsymmetricPeer STILL detects real corruption!
            clientMap.listerThings.Remove(clientMap.listerThings.AllThings.First(t => t.thingIDNumber == 9301));
            var corruptedReport = new SectorDigestReport(
                708L, 1L, 78, 0, 0L, false,
                SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, sectorIndex: 0));
            var asymRealDrift = SectorIntegrityReconciler.Shared.EvaluateReport(hostMap, corruptedReport, 708L, 1L, peerId: 2);
            Check(asymRealDrift.Count == 1 && asymRealDrift[0].ThingId == 9301 &&
                  asymRealDrift[0].Flags == IntegrityMismatchFlags.MissingOnClient,
                "Asymmetric peer reconciler still detects real vanilla entity loss accurately");

            // 5c. Full teardown leaves zero surrogate Defs, zero markers, and zero compatibility pollution
            MirrorPlaceholderRenderer.UpsertDirectMarker(78, 9302, 18, 16, 0, 1, 1, (byte)ThingCategory.Building,
                DefDegradationReason.MissingPackage, missingBuildingDef.defName, "Shrine", "Missing Gear");
            MirrorWorldBootstrap.ClearMirrorGameBinding();
            MirrorCompatibilityRegistry.ClearAllHostState();

            Check(DefDatabase<ThingDef>.GetNamedSilentFail("T405_SynthesizedReadOnlyStructure") == null &&
                  MirrorSurrogateDefRegistry.ActiveSurrogateCount == 0,
                "ClearMirrorGameBinding removes all synthesized surrogate Defs from DefDatabase");
            Check(MirrorPlaceholderRenderer.ActiveCount == 0 &&
                  !MirrorCompatibilityRegistry.IsClientCompatibilityActive,
                "ClearMirrorGameBinding clears all visual placeholder markers and client compatibility locks");
        }
        finally
        {
            RemoveDef(missingHediffDef);
            RemoveDef(humanDef);
            RemoveDef(missingItemDef);
            RemoveDef(missingBuildingDef);
            RemoveDef(vanillaBeaconDef);
            SectorIntegrityReconciler.Shared.Reset();
            MirrorPlaceholderRenderer.ClearAll();
            MirrorSurrogateDefRegistry.ClearAll();
            MirrorCompatibilityRegistry.ClearAllHostState();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    // ==================== 6. T6-08a..08c: Restricted Config Catalog & Shared Pipeline ====================

    private static void T608aRestrictedConfigCatalogChecks()
    {
        var allEnumScribeKinds = Enum.GetValues<ColonyStateActionKind>()
            .Where(k => k.ToString().EndsWith("Scribe", StringComparison.Ordinal))
            .OrderBy(k => (byte)k)
            .ToArray();

        Check(allEnumScribeKinds.Length == RestrictedConfigCatalog.ExpectedScribeActionCount,
            $"Expected exactly {RestrictedConfigCatalog.ExpectedScribeActionCount} *Scribe actions, got {allEnumScribeKinds.Length}");
        Check(RestrictedConfigCatalog.Entries.Count == allEnumScribeKinds.Length,
            "RestrictedConfigCatalog must contain every *Scribe action exactly once");

        foreach (var kind in allEnumScribeKinds)
        {
            Check(RestrictedConfigCatalog.TryGet(kind, out var desc),
                $"Missing catalog descriptor for {kind}");
            Check(!string.IsNullOrWhiteSpace(desc.TargetIdentity) &&
                  !string.IsNullOrWhiteSpace(desc.EditableFields) &&
                  !string.IsNullOrWhiteSpace(desc.Preconditions) &&
                  !string.IsNullOrWhiteSpace(desc.SideEffects),
                $"Descriptor for {kind} is missing required metadata");
            if (!desc.MigratedToSharedPipeline)
                Check(!string.IsNullOrWhiteSpace(desc.RetainedReason),
                    $"Retained action {kind} must declare RetainedReason");
        }

        // Legacy wire IDs preserved
        Check((byte)ColonyStateActionKind.AutoSlaughterScribe == 30 &&
              (byte)ColonyStateActionKind.PolicyDatabaseScribe == 31 &&
              (byte)ColonyStateActionKind.ModGlobalComponentScribe == 60,
            "Legacy *Scribe wire IDs must remain unchanged");

        // Two migrated pure-config domains
        Check(RestrictedConfigCatalog.IsMigratedToSharedPipeline(ColonyStateActionKind.AutoSlaughterScribe) &&
              RestrictedConfigCatalog.IsMigratedToSharedPipeline(ColonyStateActionKind.PolicyDatabaseScribe) &&
              RestrictedConfigCatalog.Entries.Count(e => e.MigratedToSharedPipeline) == 2,
            "T6-08b migrates exactly the two pure-config domains first");

        // ModGlobalComponentScribe non-config scope separation (6..8 vs 0..5)
        for (int s = 0; s <= 5; s++)
            Check(RestrictedConfigCatalog.IsConfigModGlobalScope(s) && !RestrictedConfigCatalog.IsNonConfigModGlobalScope(s),
                $"Scope {s} must be classified as config/state");
        for (int s = 6; s <= 8; s++)
            Check(RestrictedConfigCatalog.IsNonConfigModGlobalScope(s) && !RestrictedConfigCatalog.IsConfigModGlobalScope(s),
                $"Scope {s} must be classified as non-config side effect");
    }

    private static void T608bRestrictedConfigPipelineChecks()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        var fullQueue = new Queue<StreamPeer.QueuedFrame>();
        var asymQueue = new Queue<StreamPeer.QueuedFrame>();
        using var fullSendCodec = new StatefulFrameCodec();
        using var asymSendCodec = new StatefulFrameCodec();
        ThingDef? modAnimalDef = null;

        try
        {
            typeof(UnityData).GetField("mainThreadId", All)?.SetValue(null, Environment.CurrentManagedThreadId);
            MirrorCompatibilityRegistry.ClearAllHostState();
            MirrorPartialStateGuard.ResetClientState();
            UniversalConfigDialogRelay.ResetSessionTracking();

            const long epoch = 709L;
            var hostMap = CreateSyntheticMap(68);
            var hostGame = Bare<Game>();
            OfflineSession.Set(typeof(Game), "maps", new List<Map> { hostMap }, hostGame);
            hostGame.currentMapIndex = 0;
            typeof(Map).GetField("mapIndexOrState", All)?.SetValue(hostMap, (sbyte)0);
            hostMap.autoSlaughterManager = new AutoSlaughterManager(hostMap);
            hostGame.outfitDatabase = Bare<OutfitDatabase>();
            OfflineSession.Set(typeof(OutfitDatabase), "outfits", new List<ApparelPolicy>(), hostGame.outfitDatabase);
            Current.Game = hostGame;
            Current.ProgramState = ProgramState.Playing;

            var missingPack = MakeFakeModPack("author.missingbeasts", "Missing Beasts");
            modAnimalDef = new ThingDef
            {
                defName = "T608_HiddenModBeast",
                label = "hidden beast",
                thingClass = typeof(Pawn),
                category = ThingCategory.Pawn,
                modContentPack = missingPack,
                race = new RaceProperties { intelligence = Intelligence.Animal }
            };
            DefDatabase<ThingDef>.Add(modAnimalDef);
            hostMap.autoSlaughterManager.configs.Add(new AutoSlaughterConfig
            {
                animal = modAnimalDef,
                maxTotal = 4
            });

            var server = Bare<StreamHostServer>();
            var peersMap = new ConcurrentDictionary<int, StreamPeer>();
            OfflineSession.Set(typeof(StreamHostServer), "_peers", peersMap, server);
            var hostCoord = new HostHandshakeCoordinator(Guid.NewGuid(), epoch, OfflineSession.Mods);
            var auth = OfflineSession.Read<Dictionary<int, AuthenticatedPeer>>(typeof(HostHandshakeCoordinator), "_authenticated", hostCoord);
            auth[1] = new AuthenticatedPeer(1, Guid.NewGuid(), "FullClient", 0, Guid.NewGuid());
            auth[2] = new AuthenticatedPeer(2, Guid.NewGuid(), "AsymClient", 0, Guid.NewGuid());
            peersMap[1] = OfflineSession.FakePeer(fullQueue, fullSendCodec);
            peersMap[2] = OfflineSession.FakePeer(asymQueue, asymSendCodec);

            OfflineSession.Set(OfflineSession.Session, "Role", RimCoopRole.Host);
            OfflineSession.Set(OfflineSession.Session, "HostServer", server);
            OfflineSession.Set(OfflineSession.Session, "_hostHandshake", hostCoord);
            OfflineSession.Set(OfflineSession.Bootstrap, "_hostWorld", hostGame);
            OfflineSession.Read<HashSet<int>>(OfflineSession.Bootstrap, "SnapshotStartedPeers").Add(1);
            OfflineSession.Read<HashSet<int>>(OfflineSession.Bootstrap, "SnapshotStartedPeers").Add(2);

            MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(1, epoch, true, false, null, null);
            MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(2, epoch, false, false, [("author.missingbeasts", "Missing Beasts")], null);

            // 1. Unknown field rejected before mutation; unicast correction sent only to sender
            var unknownFieldAct = new ColonyStateActionPayload(
                epoch, hostMap.uniqueID, 1, ColonyStateActionKind.AutoSlaughterScribe, 0, 0, string.Empty,
                "<autoSlaughterManager><configs /><rogueInjectedField>123</rogueInjectedField></autoSlaughterManager>");
            Check(!UniversalConfigDialogRelay.TryExecuteRestrictedConfig(unknownFieldAct, isHost: true, sourcePeerId: 2, out bool h1, out string r1) &&
                  h1 && r1.StartsWith("UnknownField:", StringComparison.Ordinal),
                $"Expected UnknownField rejection, got handled={h1}, reason={r1}");
            Check(fullQueue.Count == 0 && asymQueue.Count == 1,
                "Rejected unknown field must unicast correction only to sender");
            while (asymQueue.TryDequeue(out _)) { }

            // 2. Root Class mismatch (arbitrary object XML overwrite) rejected
            var badClassAct = new ColonyStateActionPayload(
                epoch, hostMap.uniqueID, 2, ColonyStateActionKind.AutoSlaughterScribe, 0, 0, string.Empty,
                "<autoSlaughterManager Class=\"RimWorld.Storyteller\"><configs /></autoSlaughterManager>");
            Check(!UniversalConfigDialogRelay.TryExecuteRestrictedConfig(badClassAct, isHost: true, sourcePeerId: 2, out _, out string r2) &&
                  r2 == "RootClassMismatch",
                $"Expected RootClassMismatch rejection, got {r2}");
            while (asymQueue.TryDequeue(out _)) { }

            // 3. Ambiguous targetId / mapId / scope rejected
            var ambigAct = new ColonyStateActionPayload(
                epoch, hostMap.uniqueID, 3, ColonyStateActionKind.AutoSlaughterScribe, 99, 0, string.Empty,
                "<autoSlaughterManager><configs /></autoSlaughterManager>");
            Check(!UniversalConfigDialogRelay.TryExecuteRestrictedConfig(ambigAct, isHost: true, sourcePeerId: 1, out _, out string r3) &&
                  r3 == "AmbiguousTargetOrScope",
                $"Expected AmbiguousTargetOrScope rejection, got {r3}");

            var ambigPolicy = new ColonyStateActionPayload(
                epoch, 68, 4, ColonyStateActionKind.PolicyDatabaseScribe, 0, 0, "apparel",
                "<outfitDatabase><outfits /></outfitDatabase>");
            Check(!UniversalConfigDialogRelay.TryExecuteRestrictedConfig(ambigPolicy, isHost: true, sourcePeerId: 1, out _, out string r4) &&
                  r4 == "AmbiguousMapId",
                $"Expected AmbiguousMapId rejection, got {r4}");

            // 4. Invisible entry loss rejected for asymmetric peer, host preserves hidden beast config
            var dropHiddenAct = new ColonyStateActionPayload(
                epoch, hostMap.uniqueID, 5, ColonyStateActionKind.AutoSlaughterScribe, 0, 0, string.Empty,
                "<autoSlaughterManager><configs /></autoSlaughterManager>");
            Check(!UniversalConfigDialogRelay.TryExecuteRestrictedConfig(dropHiddenAct, isHost: true, sourcePeerId: 2, out _, out string r5) &&
                  r5.StartsWith("InvisibleEntryDropped:", StringComparison.Ordinal) &&
                  hostMap.autoSlaughterManager.configs.Count == 1 &&
                  hostMap.autoSlaughterManager.configs[0].animal == modAnimalDef,
                $"Asymmetric peer dropping invisible animal config must be rejected without mutating host (reason={r5})");
            Check(fullQueue.Count == 0 && asymQueue.Count == 1,
                "Invisible-entry rejection must unicast correction only to asymmetric sender");
            while (asymQueue.TryDequeue(out _)) { }

            // 5. FullPeer valid edit executes via HandleColonyStateOnHost: executes once, advances revision once, broadcasts once
            Check(ThingScribeSerializer.TrySerializeExposable(hostMap.autoSlaughterManager, out string authSlaughterXml),
                "serialize valid AutoSlaughterManager");
            var validAct = new ColonyStateActionPayload(
                epoch, hostMap.uniqueID, 6, ColonyStateActionKind.AutoSlaughterScribe, 0, 0, string.Empty, authSlaughterXml);
            ColonyStateSync.HandleColonyStateOnHost(1, ColonyStateProtocol.EncodeColonyStateAction(validAct));
            Check(UniversalConfigDialogRelay.GetConfigRevision(ColonyStateActionKind.AutoSlaughterScribe, hostMap.uniqueID, string.Empty) == 1L,
                "Valid restricted config commit must advance revision to 1");
            int fullEchoCount = fullQueue.Count(f => f.Type == PacketType.ColonyStateAction);
            int asymEchoCount = asymQueue.Count(f => f.Type == PacketType.ColonyStateAction);
            Check(fullEchoCount == 1 && asymEchoCount == 1,
                $"Host apply must broadcast AutoSlaughterScribe once per peer (full={fullEchoCount}, asym={asymEchoCount})");
        }
        finally
        {
            RemoveDef(modAnimalDef);
            MirrorCompatibilityRegistry.ClearAllHostState();
            MirrorPartialStateGuard.ResetClientState();
            UniversalConfigDialogRelay.ResetSessionTracking();
            OfflineSession.Set(OfflineSession.Session, "HostServer", null);
            RimCoopSession.StopAll();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }
}
