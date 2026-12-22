using RimBridgeServer.Sdk;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using Verse;
using Verse.AI;

namespace RimCoopChecks;

public sealed class LiveChecks
{
    [Tool("rimcoop/check_live", Description = "Read stack, pawn components, world icons or caravan state. Fixture setup is restricted to the isolated test host.")]
    public Task<object> Check(IRimBridgeContext ctx, string action, int thingId = -1, int worldId = -1,
        string wire = "", int x = -1, int z = -1, CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            if (Current.ProgramState != ProgramState.Playing || Find.CurrentMap is not { } map ||
                LongEventHandler.AnyEventNowOrWaiting || Scribe.mode != LoadSaveMode.Inactive)
                return new { ok = false, error = "World not ready" };
            var thing = EntityLookup.FindThingOnMap(map, thingId);
            var world = Find.WorldObjects.AllWorldObjects.SingleOrDefault(o => o.ID == worldId);
            switch (action)
            {
                case "reference_audit":
                    return ReferenceAudit(map);
                case "select_build":
                case "refresh_references":
                case "add_reference_fixture":
                    return ReferenceFixture(action, map);
                case "pawn_references":
                    return PawnReferences(map);
                case "map_audit":
                    return MapAudit(map);
                case "check_faction_isolation":
                    return CheckFactionIsolation();
                // Exercise the native tab lifecycle, including mod overrides of OnOpen.
                // Assigning OpenTabType directly can leave per-tab textures uninitialized.
                case "open_tab":
                {
                    if (thing == null || Find.Selector.SingleSelectedThing != thing ||
                        MainButtonDefOf.Inspect.TabWindow is not MainTabWindow_Inspect inspect ||
                        string.IsNullOrWhiteSpace(wire) || inspect.CurTabs == null)
                        return new { ok = false, error = "Select one thing and specify an exact tab type." };
                    var tab = inspect.CurTabs.FirstOrDefault(t => t.GetType().FullName == wire && t.IsVisible);
                    if (tab == null) return new { ok = false, error = "Visible tab not found." };
                    var opened = InspectPaneUtility.OpenTab(tab.GetType());
                    return new { ok = opened == tab && inspect.OpenTabType == tab.GetType(),
                        tab = inspect.OpenTabType?.FullName, thingId };
                }
                case "stack":
                    return new { ok = thing != null, thingId, def = thing?.def.defName,
                        count = thing?.stackCount, limit = thing?.def.stackLimit, x = thing?.Position.x, z = thing?.Position.z };
                case "icons": return Icons();
                case "setup": return Setup(map, x, z);
                case "quest_setup": return SetupQuest(map);
                case "rescue_check": return RescueCheck(map, thing as Pawn);
                case "work_state": return WorkState(map);
                case "choose_order": return ChooseOrder(map, thing, wire);
                case "quests": return Quests();
                case "stockpile":
                    var zone = map.zoneManager.AllZones.OfType<Zone_Stockpile>().SingleOrDefault(z => z.ID == thingId);
                    if (zone == null) return new { ok = false };
                    Find.Selector.ClearSelection();
                    Find.Selector.Select(zone, playSound: false);
                    return new { ok = Find.Selector.SelectedZone == zone, zone.ID, steel = zone.settings.filter.Allows(ThingDefOf.Steel) };
                case "resolve": return Resolve(wire, map.uniqueID);
                case "members":
                    if (thing == null && thingId > 0)
                    {
                        var held = new List<Pawn>();
                        ThingOwnerUtility.GetAllThingsRecursively(map, ThingRequest.ForGroup(ThingRequestGroup.Pawn),
                            held, alsoGetSpawnedThings: false);
                        thing = held.FirstOrDefault(x => x.thingIDNumber == thingId) ??
                            EntityLookup.FindPawnEverywhere(map.uniqueID, thingId);
                    }
                    var rows = new List<object>();
                    if (thing is Pawn p)
                    {
                        foreach (var g in p.genes?.GenesListForReading ?? [])
                            rows.Add(Describe(g, map.uniqueID));
                        foreach (var h in p.health.hediffSet.hediffs.OfType<HediffWithComps>())
                            foreach (var c in h.comps ?? []) rows.Add(Describe(c, map.uniqueID));
                        foreach (var a in p.abilities?.AllAbilitiesForReading ?? [])
                            foreach (var c in a.comps ?? []) rows.Add(Describe(c, map.uniqueID));
                    }
                    if (world != null)
                        foreach (var part in world.AllComps) rows.Add(Describe(part, map.uniqueID));
                    var caravan = world as Caravan;
                    return new { ok = thing is Pawn || world != null, rows, worldId, spawned = thing?.Spawned,
                        pose = thing is Pawn subject && (subject.Spawned || subject.ParentHolder is Pawn_CarryTracker)
                            ? new { x = subject.PositionHeld.x, z = subject.PositionHeld.z,
                                posture = subject.GetPosture().ToString(), rotation = subject.Rotation.AsInt,
                                angle = subject.Drawer.renderer.BodyAngle(PawnRenderFlags.None),
                                selected = Find.Selector.IsSelected(subject) } : null,
                        holder = thing?.ParentHolder?.GetType().FullName, carrier = (thing?.ParentHolder as Pawn_CarryTracker)?.pawn.thingIDNumber,
                        cost = caravan?.pather.nextTileCostLeft,
                        total = caravan?.pather.nextTileCostTotal,
                        draw = caravan?.tweener == null ? null : new[] { caravan.DrawPos.x, caravan.DrawPos.y, caravan.DrawPos.z },
                        tile = world?.Tile.tileId, destination = caravan?.pather.Destination.tileId,
                        moving = caravan?.pather.Moving, paused = caravan?.pather.Paused,
                        pawns = caravan?.PawnsListForReading.Select(x => x.thingIDNumber).ToArray() };
                default: return new { ok = false, error = "Unknown check" };
            }
        }, cancellationToken);

    private const string Probe = "RimCoop.CheckLive";

    private static object ReferenceAudit(Map map)
    {
        var game = Current.Game;
        var factions = Find.FactionManager.AllFactionsListForReading;
        return new
        {
            ok = true, epoch = RimCoopSession.HostEpoch,
            selected = Find.DesignatorManager.SelectedDesignator?.GetType().Name,
            selection = Find.Selector.NumSelected, dragging = Find.DesignatorManager.Dragger.Dragging,
            repairs = MirrorDesignatorGuard.Repairs, trips = MirrorDesignatorGuard.Trips, resets = MirrorDesignatorGuard.Resets,
            sent = MirrorSyncRuntime.HostPublisher.ReferenceBatchesSent,
            applied = MirrorSyncRuntime.ClientApplier.ReferenceBatchesApplied,
            lordRefreshes = MirrorSyncRuntime.ClientApplier.LordRefreshesApplied,
            factions = factions.Select(f => new { id = f.loadID, def = f.def.defName }).OrderBy(f => f.id).ToArray(),
            battles = game.battleLog.Battles.Select(b => new { id = b.GetUniqueLoadID(), entries = b.Entries.Count }).ToArray(),
            relationships = game.relationshipRecords.Records.Keys.Order().ToArray(),
            worldPawns = Find.WorldPawns.AllPawnsAliveOrDead.Select(p => p.thingIDNumber).Order().ToArray(),
            lords = map.lordManager.lords.Select(l => new
            {
                id = l.loadID, job = l.LordJob.GetType().FullName, faction = l.faction?.loadID,
                registered = l.faction == null || factions.Contains(l.faction),
                pawns = l.ownedPawns.Select(p => p.thingIDNumber).Order().ToArray(),
                triggers = l.Graph.transitions.SelectMany(t => t.triggers)
                    .Select(t => t.GetType().Name + "/" + t.data?.GetType().Name).ToArray()
            }).OrderBy(l => l.id).ToArray()
        };
    }

    private static object ReferenceFixture(string action, Map map)
    {
        var client = action == "select_build";
        var side = client ? "client-runtime" : "host-runtime";
        if (!Find.TickManager.Paused || !GenCommandLine.TryGetCommandLineArg("savedatafolder", out var folder) ||
            !Path.GetFullPath(folder).Equals(Path.GetFullPath(Path.Combine(@"D:\rimmod\RimCoop\.verify", side)), StringComparison.OrdinalIgnoreCase) ||
            (client ? !RimCoop.Mirror.MirrorWorldBootstrap.IsMirrorWorldReady : !RimCoopSession.IsHost))
            return new { ok = false, error = "Requires paused isolated session" };
        if (client)
        {
            var build = new Designator_Build(ThingDefOf.Wall);
            build.SetStuffDef(ThingDefOf.WoodLog);
            Find.DesignatorManager.Select(build);
            return ReferenceAudit(map);
        }
        if (action == "add_reference_fixture")
        {
            var game = Current.Game;
            var pawn = map.mapPawns.FreeColonists.First(p => !game.relationshipRecords.Records.ContainsKey(p.thingIDNumber));
            game.relationshipRecords.CreateRecord(pawn).AddReference(pawn);
            game.battleLog.Battles.Insert(0, Battle.Create());
        }
        var host = MirrorSyncRuntime.HostPublisher;
        host.NotifyMapSubstateDirty(map, MapSubstateKind.Lords);
        host.NotifyMapSubstateDirty(null, MapSubstateKind.WorldPawns);
        return ReferenceAudit(map);
    }

    private static object CheckFactionIsolation()
    {
        if (!Prefs.DevMode || !RimCoopSession.IsClientAuthenticated ||
            !RimCoop.Mirror.MirrorWorldBootstrap.IsMirrorWorldReady || !Find.TickManager.Paused ||
            !GenCommandLine.TryGetCommandLineArg("savedatafolder", out var folder) ||
            !Path.GetFullPath(folder).Equals(Path.GetFullPath(@"D:\rimmod\RimCoop\.verify\client-runtime"), StringComparison.OrdinalIgnoreCase))
            return new { ok = false, error = "Requires paused isolated mirror" };
        var factions = Find.FactionManager.AllFactionsListForReading;
        int[] before = factions.Select(f => f.loadID).ToArray();
        var def = factions.First(f => !f.IsPlayer && f.def.hidden).def;
        FactionGenerator.CreateFactionAndAddToManager(def);
        return new { ok = before.SequenceEqual(factions.Select(f => f.loadID)), requested = def.defName,
            before = before.Length, after = factions.Count };
    }

    private static object MapAudit(Map map)
    {
        static string Digest(IEnumerable<string> values) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(string.Join("\n", values))));
        var details = map.listerThings.AllThings.OfType<Filth>().ToList();
        var cells = map.AllCells.Select(c => map.terrainGrid.TerrainAt(c)?.defName ?? "");
        return new
        {
            ok = true, mapId = map.uniqueID, terrain = Digest(cells),
            filth = Digest(details.Select(f => $"{f.def.defName}|{f.Position.x}|{f.Position.z}|{f.thickness}")
                .OrderBy(s => s, StringComparer.Ordinal)),
            filthCount = details.Count,
            overlaps = details.Count(f => f.Position.GetThingList(map)
                .Any(t => t.def.category == ThingCategory.Item && t.def.passability != Traversability.Standable)),
            weather = map.weatherManager.curWeather?.defName,
            conditions = map.gameConditionManager.ActiveConditions.Select(c => c.def.defName).ToArray()
        };
    }

    // Read only existing caches. AllVerbs lazily creates entries, so avoid its getter.
    private static object PawnReferences(Map map)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var detached = new HashSet<Pawn>();
        foreach (var component in Current.Game.components)
        {
            if (component == null || !ThingScribeSerializer.IsNonCoreModType(component.GetType())) continue;
            foreach (var field in component.GetType().GetFields(flags))
            {
                if (field.FieldType != typeof(HashSet<Pawn>) && field.FieldType != typeof(Dictionary<Pawn, int>))
                    continue;
                var items = field.GetValue(component) switch
                {
                    HashSet<Pawn> set => (IEnumerable<Pawn>)set,
                    Dictionary<Pawn, int> dict => dict.Keys,
                    _ => Array.Empty<Pawn>()
                };
                foreach (var p in items)
                    if (p != null && !p.Spawned && p.ParentHolder == null && !Find.WorldPawns.Contains(p))
                        detached.Add(p);
            }
        }
        var fieldVerbs = typeof(VerbTracker).GetField("verbs", flags);
        return new
        {
            ok = true,
            factions = Find.FactionManager.AllFactionsListForReading.Select(f => new
                { id = f.loadID, def = f.def.defName, leader = f.leader?.thingIDNumber }).ToArray(),
            detachedCount = detached.Count,
            detached = detached.Take(160).Select(p => new
            {
                id = p.thingIDNumber, kind = p.kindDef?.defName, p.Discarded,
                faction = p.Faction?.def?.defName, xeno = p.genes?.Xenotype?.defName,
                child = p.story?.Childhood?.defName, adult = p.story?.Adulthood?.defName,
                disabled = p.story?.DisabledWorkTagsBackstoryTraitsAndGenes.ToString(),
                traits = p.story?.traits?.allTraits.Select(t => t.def.defName).ToArray()
            }).ToArray(),
            pawns = map.mapPawns.AllPawnsSpawned.Take(180).Select(p => new
            {
                id = p.thingIDNumber, kind = p.kindDef?.defName,
                verbs = p.verbTracker != null && fieldVerbs?.GetValue(p.verbTracker) is List<Verb> list
                    ? list.Select(v => v?.loadID).ToArray() : null
            }).ToArray()
        };
    }

    private static object WorkState(Map map)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var capture = typeof(HostSyncPublisher).Assembly.GetType("RimCoop.Sync.WorkReservationSync")?.GetMethod("Capture", flags);
        var payload = capture?.Invoke(null, [map]) as string;
        var publisher = MirrorSyncRuntime.HostPublisher;
        var hashes = typeof(HostSyncPublisher).GetField("_lastSubstateHash", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)?.GetValue(publisher) as Dictionary<(int, MapSubstateKind), ulong>;
        return new { ok = payload != null, map.uniqueID, payload, publisher.SubstatesSent,
            sent = hashes?.GetValueOrDefault((map.uniqueID, MapSubstateKind.WorkReservations)).ToString("X16"),
            actors = map.mapPawns.AllPawnsSpawned.Where(p => p.IsColonistPlayerControlled).Select(p => new {
                id = p.thingIDNumber, job = p.CurJobDef?.defName, jobId = p.CurJob?.loadID,
                driver = p.jobs?.curDriver?.GetType().Name, queued = p.jobs?.jobQueue?.Count,
                giver = p.CurJob?.workGiverDef?.defName, forced = p.CurJob?.playerForced,
                a = p.CurJob?.targetA.ToString(), b = p.CurJob?.targetB.ToString(), c = p.CurJob?.targetC.ToString()
            }).ToArray() };
    }

    private static object RescueCheck(Map map, Pawn? patient)
    {
        if (Find.Selector.SingleSelectedThing is not Pawn actor || actor.Map != map || patient?.Map != map)
            return new { ok = false, error = "Select one rescuer and specify a spawned patient" };
        var worker = (WorkGiver_RescueDowned)DefDatabase<WorkGiverDef>.GetNamed("DoctorRescue").Worker;
        var bed = RestUtility.FindBedFor(patient, actor, false, false, patient.GuestStatus);
        var fallback = RestUtility.FindBedFor(patient, actor, false, true, patient.GuestStatus);
        var workGiverDefs = DefDatabase<WorkTypeDef>.AllDefsListForReading
            .Where(w => w.workGiversByPriority.Contains(worker.def)).Select(w => w.defName).ToArray();
        return new { ok = true, actor = actor.thingIDNumber, actor.Drafted, job = actor.CurJobDef?.defName,
            directOrderable = worker.def.directOrderable, workType = worker.def.workType?.defName,
            workGiverDefs, actorWorkPriority = worker.def.workType == null ? -1 : actor.workSettings.GetPriority(worker.def.workType),
            hasWorkThinker = actor.thinker.TryGetMainTreeThinkNode<JobGiver_Work>() != null,
            target = actor.CurJob?.targetA.Thing?.thingIDNumber, patient = patient.thingIDNumber, patient.Downed,
            inBed = patient.InBed(), factionListed = map.mapPawns.SpawnedPawnsInFaction(actor.Faction).Contains(patient),
            skip = worker.ShouldSkip(actor, true), hasJob = worker.HasJobOnThing(actor, patient, true),
            wants = HealthAIUtility.WantsToBeRescued(patient), rescue = HealthAIUtility.CanRescueNow(actor, patient, true),
            bed = bed?.thingIDNumber, fallback = fallback?.thingIDNumber, canReserve = bed != null && patient.CanReserve(bed),
            reservations = map.reservationManager.ReservationsReadOnly.Where(r => r.Target.Thing == patient ||
                r.Target.Thing is Building_Bed).Select(r => new { id = r.Target.Thing.thingIDNumber,
                    actor = r.Claimant?.thingIDNumber, job = r.Job?.def?.defName }).ToArray() };
    }

    // Exercise the same Chosen entry point as the map menu, including the mirror's intent routing.
    private static object ChooseOrder(Map map, Thing? target, string label)
    {
        if (!Prefs.DevMode || !RimCoopSession.IsClientAuthenticated || !RimCoop.Mirror.MirrorWorldBootstrap.IsMirrorWorldReady || !Find.TickManager.Paused ||
            !GenCommandLine.TryGetCommandLineArg("savedatafolder", out var folder) ||
            !Path.GetFullPath(folder).Equals(Path.GetFullPath(@"D:\rimmod\RimCoop\.verify\client-runtime"), StringComparison.OrdinalIgnoreCase) ||
            Find.Selector.SingleSelectedThing is not Pawn actor || actor.Map != map || target == null || target.Map != map || string.IsNullOrWhiteSpace(label))
            return new { ok = false, error = "Requires paused isolated client, selected pawn and target" };
        // Keep localized labels intact on test transports that frame requests by character count.
        if (label.StartsWith("utf8:", StringComparison.Ordinal))
        {
            if (label.Length > 4096) return new { ok = false, error = "Menu label too long" };
            try { label = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(label[5..])); }
            catch (FormatException) { return new { ok = false, error = "Invalid encoded label" }; }
        }
        var options = FloatMenuMakerMap.GetOptions([actor], target.Position.ToVector3Shifted(), out _);
        var matching = options.Where(o => o.Label == label && !o.Disabled).ToArray();
        if (matching.Length != 1) return new { ok = false, error = "Expected one enabled matching option" };
        matching[0].Chosen(true, null);
        return new { ok = true, label, actor = actor.thingIDNumber, target = target.thingIDNumber };
    }

    private static object Describe(object member, int map)
    {
        if (!UniversalActionRelay.TryEncodeValue(member, out var value, ref map))
            return new { ok = false, type = member.GetType().FullName };
        var envelope = new RelayCallEnvelope(Probe, RelayMode.HostOnly, value, []);
        string wire = UniversalRelayCodec.EncodeEnvelopeToBase64(envelope);
        return new { ok = UniversalActionRelay.TryDecodeValue(value, member.GetType(), map, out var resolved)
                          && ReferenceEquals(member, resolved),
            kind = value.Kind.ToString(), owner = value.StrA, type = value.StrB, id = value.IntC,
            state = State(member), wire };
    }

    private static object? State(object member) => member switch
    {
        Gene g => new { g.Active, xenogene = g.pawn.genes.IsXenogene(g) },
        HediffComp_Disappears h => new { h.parent.Severity, h.ticksToDisappear },
        HediffComp h => new { h.parent.Severity },
        AbilityComp a => new { a.parent.CooldownTicksRemaining, a.parent.RemainingCharges },
        EnterCooldownComp e => new { e.TicksLeft },
        WorldObjectComp w => new { tile = w.parent.Tile.tileId },
        _ => null
    };

    // Only accept the four component reference shapes. Never invoke an encoded method.
    private static object Resolve(string wire, int map)
    {
        if (wire.Length > 4096 || !UniversalRelayCodec.TryDecodeEnvelopeFromBase64(wire, out var env) ||
            env.MethodKey != Probe || env.Args.Length != 0) return new { ok = false };
        var type = env.Target.Kind switch
        {
            RelayArgKind.Gene => typeof(Gene), RelayArgKind.HediffComp => typeof(HediffComp),
            RelayArgKind.AbilityComp => typeof(AbilityComp), RelayArgKind.WorldObjectComp => typeof(WorldObjectComp),
            _ => null
        };
        return type != null && UniversalActionRelay.TryDecodeValue(env.Target, type, map, out var member) && member != null
            ? Describe(member, map) : new { ok = false };
    }

    private static bool IsTestHost() => Prefs.DevMode && RimCoopSession.IsHost && Find.TickManager.Paused &&
        GenCommandLine.TryGetCommandLineArg("savedatafolder", out var folder) &&
        Path.GetFullPath(folder).Equals(Path.GetFullPath(@"D:\rimmod\RimCoop\.verify\host-runtime"), StringComparison.OrdinalIgnoreCase);

    private static object SetupQuest(Map map)
    {
        if (!IsTestHost() || RimCoopSession.AuthenticatedPeerCount != 1 ||
            Find.QuestManager.QuestsListForReading.Any(q => q.name == Probe) || TransportShipDefOf.Ship_Shuttle == null)
            return new { ok = false, error = "Requires isolated paused test host with one peer and no existing probe" };
        var pawn = PawnGenerator.GeneratePawn(PawnKindDefOf.SpaceRefugee);
        if (!Find.WorldPawns.Contains(pawn)) Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
        var ship = TransportShipMaker.MakeTransportShip(TransportShipDefOf.Ship_Shuttle, null);
        var q = new Quest { id = Find.UniqueIDsManager.GetNextQuestID(), root = QuestScriptDefOf.WandererJoins,
            name = Probe, description = Probe, appearanceTick = Find.TickManager.TicksGame };
        q.AddPart(new QuestPart_SetupTransportShip { transportShip = ship });
        q.AddPart(new QuestPart_AddContentsToShuttle { shuttle = ship.shipThing });
        q.AddPart(new QuestPart_PawnsArrive { pawns = [pawn], mapParent = map.Parent, arrivalMode = PawnsArrivalModeDefOf.EdgeWalkIn });
        q.AddPart(new QuestPart_Choice { choices = [new QuestPart_Choice.Choice { rewards = [new Reward_Pawn { pawn = pawn }] }] });
        Find.QuestManager.Add(q);
        Find.LetterStack.ReceiveLetter(Probe, Probe, LetterDefOf.NeutralEvent, new LookTargets(map.Center, map), quest: q);
        return new { ok = true, q.id, pawn = pawn.thingIDNumber, ship = ship.loadID, shuttle = ship.shipThing.thingIDNumber };
    }

    private static object Quests()
    {
        var quests = Find.QuestManager.QuestsListForReading;
        var ships = Find.TransportShipManager.AllTransportShips;
        var latest = quests.OrderByDescending(q => q.id).Take(6).Select(q => new
        {
            q.id, root = q.root?.defName, probe = q.name == Probe,
            receivers = Find.SignalManager.receivers.OfType<Quest>().Count(x => x.id == q.id),
            letters = Find.LetterStack.LettersListForReading.OfType<ChoiceLetter>().Where(l => l.quest == q).Select(l => l.ID).ToArray(),
            rewards = q.PartsListForReading.OfType<QuestPart_Choice>().SelectMany(p => p.choices)
                .SelectMany(c => c.rewards).OfType<Reward_Pawn>().Select(r => new { id = r.pawn?.thingIDNumber,
                    live = r.pawn != null && (r.pawn.Spawned || Find.WorldPawns.Contains(r.pawn)) }).ToArray(),
            arrivals = q.PartsListForReading.OfType<QuestPart_PawnsArrive>().SelectMany(p => p.pawns).Select(p => p?.thingIDNumber).ToArray(),
            transports = q.PartsListForReading.OfType<QuestPart_SetupTransportShip>().Select(p => new
                { id = p.transportShip?.loadID, live = ships.Contains(p.transportShip), shuttle = p.transportShip?.shipThing?.thingIDNumber }).ToArray(),
            shuttles = q.PartsListForReading.OfType<QuestPart_AddContentsToShuttle>().Select(p => new
                { id = p.shuttle?.thingIDNumber, live = p.shuttle != null && ships.Any(s => s.shipThing == p.shuttle) }).ToArray()
        }).ToArray();
        return new { ok = true, count = quests.Count, ships = ships.Count, latest };
    }

    private static object Setup(Map map, int x, int z)
    {
        if (!IsTestHost() || RimCoopSession.HostPeerCount != 0)
            return new { ok = false, error = "Requires isolated paused test host without peers" };
        var home = map.mapPawns.FreeColonistsSpawned.FirstOrDefault();
        var tiles = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(map.Tile, tiles);
        int index = tiles.FindIndex(t => !Find.World.Impassable(t) && !Find.WorldObjects.AnyWorldObjectAt(t));
        if (home == null || index < 0 || Find.WorldObjects.Caravans.Any(c => c.Name == Probe))
            return new { ok = false, error = "No suitable fixture location or fixture already exists" };
        var cell = x == -1 && z == -1 ? CellFinder.RandomSpawnCellForPawnNear(home.Position, map) : new IntVec3(x, 0, z);
        if (!cell.InBounds(map) || !cell.Standable(map) || cell.GetFirstPawn(map) != null || cell.Fogged(map))
            return new { ok = false, error = "Invalid fixture cell" };
        var pawn = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
        GenSpawn.Spawn(pawn, cell, map);
        if (pawn.genes.GetGene(GeneDefOf.XenogermReimplanter) == null)
            pawn.genes.AddGene(GeneDefOf.XenogermReimplanter, true);
        pawn.abilities.GainAbility(AbilityDefOf.ReimplantXenogerm);
        pawn.abilities.GetAbility(AbilityDefOf.ReimplantXenogerm).StartCooldown(3600);
        pawn.health.GetOrAddHediff(HediffDefOf.Anesthetic);
        var traveler = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
        var caravan = CaravanMaker.MakeCaravan([traveler], Faction.OfPlayer, tiles[index], true);
        caravan.Name = Probe;
        var destinations = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(caravan.Tile, destinations);
        var route = destinations.Any(t => t != map.Tile && !Find.World.Impassable(t)
            && !Find.WorldObjects.AnyWorldObjectAt(t) && caravan.pather.StartPath(t, null));
        var site = Find.WorldObjects.AllWorldObjects.FirstOrDefault(o => o.GetComponent<EnterCooldownComp>() != null);
        return new { ok = true, pawn = pawn.thingIDNumber, x = pawn.Position.x, z = pawn.Position.z,
            caravan = caravan.ID, route, site = site?.ID, siteDef = site?.def.defName };
    }

    private static object Icons()
    {
        if (!WorldRendererUtility.WorldSelected) return new { ok = false, error = "Open globe first" };
        var objects = Find.WorldObjects.AllWorldObjects.Where(o => o.def.expandingIcon && o.VisibleToCameraNow())
            .Select(o =>
            {
                var pos = o.ScreenPos();
                var icon = o.ExpandingIcon;
                return new { id = o.ID, def = o.def.defName, tile = o.Tile.tileId, pos.x, pos.y,
                    faction = o.Faction?.def.defName, expanded = ExpandableWorldObjectsUtility.IsExpanded(o),
                    path = o is Settlement ? o.Faction?.def.factionIconPath : o.def.expandingIconTexture,
                    tex = icon?.name, bad = icon == null || icon == BaseContent.BadTex };
            }).ToArray();
        var landmarks = new List<object>();
        foreach (var (tile, landmark) in Find.World.landmarks.landmarks)
        {
            if (tile.Layer != PlanetLayer.Selected || Find.WorldObjects.AnyWorldObjectAt(tile)) continue;
            var center = tile.Layer.Origin + Find.WorldGrid.GetTileCenter(tile);
            if (WorldRendererUtility.HiddenBehindTerrainNow(center)) continue;
            var pos = GenWorldUI.WorldToUIPosition(center);
            if (pos.x >= 0 && pos.x < UI.screenWidth && pos.y >= 0 && pos.y < UI.screenHeight)
                landmarks.Add(new { tile = tile.tileId, pos.x, pos.y, def = landmark.def.defName });
        }
        return new { ok = true, UI.screenWidth, UI.screenHeight, objects, landmarks, Find.PlaySettings.showExpandingLandmarks };
    }
}
