// Functional reconstruction from the verified RimCoop assembly; no claim of source-text or nullable-flow recovery.
// Only this partial is reconstructed. Existing sibling parts remain owned by their original paths.
// Retain reconstructed annotations; nullable flow requires explicit review and regression evidence.
#nullable disable warnings
#nullable restore annotations
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using HarmonyLib;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.UI;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Verse.Sound;
namespace RimCoop.Sync;


public sealed partial class ClientSyncApplier
{
	private sealed record AppliedModComponentFingerprint(string RemoteHash, string LocalHash, string RemoteXml);

	private const double SlowSubstateThresholdMs = 4.0;

	private const long SlowSubstateLogThrottleMs = 5000L;

	private static readonly Dictionary<MapSubstateKind, long> LastSlowSubstateLogTicks = new Dictionary<MapSubstateKind, long>();

	private static readonly Dictionary<(int MapId, MapSubstateKind Kind), (int Length, ulong Hash, System.WeakReference<Game> GameRef)> LastAppliedHeavySubstateHashes = new Dictionary<(int, MapSubstateKind), (int, ulong, System.WeakReference<Game>)>();

	private static readonly ConditionalWeakTable<IExposable, AppliedModComponentFingerprint> AppliedModComponentFingerprints = new ConditionalWeakTable<IExposable, AppliedModComponentFingerprint>();

	private static readonly ConcurrentDictionary<Type, MethodInfo?> GizmoRefreshMethodCache = new ConcurrentDictionary<Type, MethodInfo>();

	private bool ApplyWorkReservations(Map map, string payload, int attempts)
	{
		_pendingWork.Remove(map.uniqueID);
		if (!WorkReservationSync.TryApply(map, payload, out var unresolved)) return false;
		if (unresolved && attempts > 0)
		{
			_pendingWork[map.uniqueID] = (payload, Environment.TickCount64 + 350, attempts - 1);
		}
		return !unresolved;
	}

	private static ulong ComputeSubstatePayloadHash(string payload) => SyncHash.ComputeString(payload);

	private static bool ShouldSkipDuplicateHeavySubstate(MapSubstateKind kind, int mapId, string? payload, out ulong hash)
	{
		hash = 0uL;
		if (!NetStateCatchupDomainPolicy.DeduplicatesHeavyPayload(kind))
		{
			return false;
		}
		if (payload != null)
		{
			Game game = Current.Game;
			if (game != null)
			{
				hash = ComputeSubstatePayloadHash(payload);
				if (LastAppliedHeavySubstateHashes.TryGetValue((mapId, kind), out (int, ulong, System.WeakReference<Game>) value) && value.Item1 == payload.Length && value.Item2 == hash && value.Item3.TryGetTarget(out var target) && target == game)
				{
					return true;
				}
				return false;
			}
		}
		return false;
	}

	private static void RecordAppliedHeavySubstate(MapSubstateKind kind, int mapId, string payload, ulong hash)
	{
		Game game = Current.Game;
		if (game != null)
		{
			LastAppliedHeavySubstateHashes[(mapId, kind)] = (payload.Length, hash, new System.WeakReference<Game>(game));
		}
	}

	private ClientApplyResult ApplyMapSubstateScribe(MapSubstateScribeMessage msg)
	{
		long timestamp = Stopwatch.GetTimestamp();
		try
		{
			Map map = FindMapById(msg.MapId);
			bool applied = false;
			bool unavailable = false;
			MirrorSyncRuntime.RunAsRemoteApply(delegate
			{
				switch (msg.Kind)
				{
				case MapSubstateKind.WorldReferences:
				{
					applied = true; // Identical state already applied in this Game.
					if (!ShouldSkipDuplicateHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, out var hash))
					{
						if (new WorldReferenceBatch().Apply(msg.XmlPayload, _stagedArrivals))
						{
							if (msg.XmlPayload != null)
							{
								RecordAppliedHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, hash);
							}
							int referenceBatchesApplied = ReferenceBatchesApplied;
							ReferenceBatchesApplied = referenceBatchesApplied + 1;
							List<Map> list = Current.Game?.Maps;
							if (list != null)
							{
								for (int i = 0; i < list.Count; i++)
								{
									ReconcileMapTooltipGiverList(list[i]);
								}
							}
						}
						else
						{
							applied = false;
							if (!ShortDisconnectReplayService.Shared.IsClientCatchingUp)
								RimCoopSession.ClientConnection?.Reconnect();
						}
					}
					break;
				}
				case MapSubstateKind.WorkReservations:
					if (map != null)
					{
						applied = ApplyWorkReservations(map, msg.XmlPayload, 3);
					}
					break;
				case MapSubstateKind.Zones:
					if (map?.zoneManager != null && ThingScribeSerializer.TryRefreshZoneManagerInPlace(map.zoneManager, msg.XmlPayload, map))
					{
						applied = true;
						ReconcileOpenRenameZoneDialogs(map.zoneManager);
						_dirtyResourceMapIds.Add(map.uniqueID);
					}
					break;
				case MapSubstateKind.Areas:
					if (map?.areaManager != null && ThingScribeSerializer.TryRefreshExposableInPlace(map.areaManager, msg.XmlPayload, map))
					{
						applied = true;
						List<Area> allAreas = map.areaManager.AllAreas;
						for (int l = 0; l < allAreas.Count; l++)
						{
							(AreaDrawerField?.GetValue(allAreas[l]) as CellBoolDrawer)?.SetDirty();
						}
						ReconcilePawnAreaReferences(map);
					}
					break;
				case MapSubstateKind.StorageGroups:
					if (map?.storageGroups != null && ThingScribeSerializer.TryRefreshExposableInPlace(map.storageGroups, msg.XmlPayload, map))
					{
						applied = true;
						ReconcileStorageGroupMembers(map);
						ReconcileOpenRenameStorageGroupDialogs(map);
					}
					break;
				case MapSubstateKind.Plans:
					if (map?.planManager != null)
					{
						HashSet<IntVec3> hashSet = new HashSet<IntVec3>();
						List<Plan> allPlans = map.planManager.AllPlans;
						if (allPlans != null)
						{
							for (int j = 0; j < allPlans.Count; j++)
							{
								Plan plan = allPlans[j];
								if (plan != null)
								{
									foreach (IntVec3 item in plan)
									{
										hashSet.Add(item);
									}
								}
							}
						}
						Plan plan2 = Find.Selector?.SelectedPlan;
						string text = ((plan2 != null && plan2.planManager == map.planManager) ? plan2.GetUniqueLoadID() : null);
						if (ThingScribeSerializer.TryRefreshExposableInPlace(map.planManager, msg.XmlPayload, map))
						{
							applied = true;
							ReconcileOpenRenamePlanDialogs(map.planManager);
							List<Plan> allPlans2 = map.planManager.AllPlans;
							Plan plan3 = null;
							if (allPlans2 != null)
							{
								for (int k = 0; k < allPlans2.Count; k++)
								{
									Plan plan4 = allPlans2[k];
									if (plan4 != null)
									{
										if (text != null && plan4.GetUniqueLoadID() == text)
										{
											plan3 = plan4;
										}
										foreach (IntVec3 item2 in plan4)
										{
											hashSet.Add(item2);
										}
									}
								}
							}
							if (map.mapDrawer != null)
							{
								foreach (IntVec3 item3 in hashSet)
								{
									if (item3.InBounds(map))
									{
										map.mapDrawer.MapMeshDirty(item3, MapMeshFlagDefOf.Plan);
									}
								}
							}
							if (text != null && Find.Selector != null)
							{
								Find.Selector.ClearSelection();
								if (plan3 != null)
								{
									Find.Selector.Select(plan3, playSound: false, forceDesignatorDeselect: false);
								}
							}
						}
					}
					break;
				case MapSubstateKind.Research:
					if (Find.ResearchManager != null)
					{
						if (msg.XmlPayload.StartsWith("RESDELTA:", StringComparison.Ordinal))
						{
							if (TryApplyResearchDeltaPayload(Find.ResearchManager, msg.XmlPayload))
							{
								applied = true;
								int referenceBatchesApplied = ResearchDeltasApplied;
								ResearchDeltasApplied = referenceBatchesApplied + 1;
							}
						}
						else if (ThingScribeSerializer.TryRefreshExposableInPlace(Find.ResearchManager, msg.XmlPayload, map))
						{
							applied = true;
							try
							{
								Find.ResearchManager.ReapplyAllMods();
								break;
							}
							catch (Exception ex2)
							{
								SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch1", ex2, null, 10000L);
								break;
							}
						}
					}
					break;
				case MapSubstateKind.Weather:
					if (map?.weatherManager != null)
					{
						try
						{
							map.weatherManager.EndAllSustainers();
						}
						catch (Exception ex)
						{
							SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch2", ex, null, 10000L);
						}
						applied = ThingScribeSerializer.TryRefreshExposableInPlace(map.weatherManager, msg.XmlPayload, map);
					}
					break;
				case MapSubstateKind.GameConditions:
					if (map?.gameConditionManager != null)
					{
						float mapBrightness = map.gameConditionManager.MapBrightness;
						applied = ThingScribeSerializer.TryRefreshExposableInPlace(map.gameConditionManager, msg.XmlPayload, map);
						if (Math.Abs(map.gameConditionManager.MapBrightness - mapBrightness) > 0.001f)
						{
							map.mapDrawer?.WholeMapChanged(MapMeshFlagDefOf.GroundGlow);
						}
						int valueOrDefault2 = (Current.Game?.tickManager?.TicksGame).GetValueOrDefault();
						RefreshMirrorTileTemperatures(valueOrDefault2, valueOrDefault2, forceClear: true);
					}
					break;
				case MapSubstateKind.WorldConditions:
					if (Find.World?.gameConditionManager != null)
					{
						applied = ThingScribeSerializer.TryRefreshExposableInPlace(Find.World.gameConditionManager, msg.XmlPayload, map);
						int valueOrDefault = (Current.Game?.tickManager?.TicksGame).GetValueOrDefault();
						RefreshMirrorTileTemperatures(valueOrDefault, valueOrDefault, forceClear: true);
						RecalculateGoodwillSituationsSafe();
					}
					break;
				case MapSubstateKind.Quests:
				{
					applied = true;
					if (!ShouldSkipDuplicateHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, out var questHash))
					{
						applied = WorldEventSync.ApplyQuestManagerOnClient(msg.XmlPayload, bundled: true);
						if (applied && msg.XmlPayload != null)
						{
							RecordAppliedHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, questHash);
						}
					}
					break;
				}
				case MapSubstateKind.WorldPawns:
				{
					if (Find.WorldPawns != null)
					{
						applied = true;
						if (!ShouldSkipDuplicateHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, out var wpHash))
						{
							applied = ThingScribeSerializer.TryRefreshExposableInPlace(Find.WorldPawns, msg.XmlPayload, map);
							if (applied && msg.XmlPayload != null)
							{
								RecordAppliedHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, wpHash);
							}
						}
					}
					break;
				}
				case MapSubstateKind.WorldObjects:
					if (Find.WorldObjects != null)
					{
						if (msg.XmlPayload.StartsWith("WORLDMOVE:", StringComparison.Ordinal))
						{
							if (TryApplyWorldObjectMovePayload(Find.WorldObjects, msg.XmlPayload))
							{
								applied = true;
								int referenceBatchesApplied = WorldObjectMoveDeltasApplied;
								WorldObjectMoveDeltasApplied = referenceBatchesApplied + 1;
							}
						}
						else
						{
							if (UniversalConfigDialogRelay.HasActiveWindowSnapshots)
							{
								applied = UniversalConfigDialogRelay.RefreshRemoteWorldObjectsWithWindowRebase(Find.WorldObjects, msg.XmlPayload, map);
							}
							else
							{
								applied = ThingScribeSerializer.TryRefreshWorldObjectsInPlace(Find.WorldObjects, msg.XmlPayload, map);
								if (applied)
								{
									var refreshedWorldPawns = new List<Pawn>();
									ThingScribeSerializer.CollectWorldObjectHeldPawns(Find.WorldObjects, refreshedWorldPawns);
									for (int wpIdx = 0; wpIdx < refreshedWorldPawns.Count; wpIdx++)
									{
										RebindReplacedPawnReferences(refreshedWorldPawns[wpIdx]);
									}
								}
							}
							RecalculateGoodwillSituationsSafe();
						}
					}
					break;
				case MapSubstateKind.ModComponents:
					applied = ApplyModComponentsBundle(msg.XmlPayload, map, out unavailable);
					break;
				case MapSubstateKind.Lords:
				{
					if (map?.lordManager == null) break;
					applied = true; // Identical state already applied in this Game.
					if (!ShouldSkipDuplicateHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, out var hash2))
					{
						if (!ThingScribeSerializer.TryRefreshLordManagerInPlace(map.lordManager, msg.XmlPayload, map))
						{
							applied = false;
							if (!ShortDisconnectReplayService.Shared.IsClientCatchingUp)
								RimCoopSession.ClientConnection?.Reconnect();
						}
						else
						{
							if (msg.XmlPayload != null)
							{
								RecordAppliedHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, hash2);
							}
							int referenceBatchesApplied = LordRefreshesApplied;
							LordRefreshesApplied = referenceBatchesApplied + 1;
						}
					}
					break;
				}
				case MapSubstateKind.PassingShips:
					if (map?.passingShipManager != null)
					{
						applied = ThingScribeSerializer.TryRefreshExposableInPlace(map.passingShipManager, msg.XmlPayload, map);
					}
					break;
				case MapSubstateKind.Ideos:
				{
					applied = true; // Identical state already applied in this Game.
					if (!ShouldSkipDuplicateHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, out var hash3))
					{
						applied = false;
						if (TryRefreshIdeoManagerInPlace(msg.XmlPayload, map, isHost: false) && msg.XmlPayload != null)
						{
							applied = true;
							RecordAppliedHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, hash3);
							UniversalConfigDialogRelay.RecordAppliedConfigHash(ColonyStateActionKind.IdeoManagerScribe, -1, string.Empty, msg.XmlPayload);
						}
						RecalculateGoodwillSituationsSafe();
					}
					break;
				}
				case MapSubstateKind.EntityCodex:
					if (Find.EntityCodex != null)
					{
						applied = ThingScribeSerializer.TryRefreshExposableInPlace(Find.EntityCodex, msg.XmlPayload, map);
					}
					break;
				case MapSubstateKind.Analysis:
					if (Find.AnalysisManager != null)
					{
						applied = ThingScribeSerializer.TryRefreshExposableInPlace(Find.AnalysisManager, msg.XmlPayload, map);
					}
					break;
				case MapSubstateKind.HiddenItems:
					if (Find.HiddenItemsManager != null)
					{
						applied = ThingScribeSerializer.TryRefreshExposableInPlace(Find.HiddenItemsManager, msg.XmlPayload, map);
					}
					break;
				case MapSubstateKind.HistoryStats:
					if (Find.History != null || Find.StoryWatcher != null)
					{
						applied = ThingScribeSerializer.TryRefreshExposableInPlace(new ThingScribeSerializer.HistoryStatsSyncProxy(Find.History, Find.StoryWatcher), msg.XmlPayload, map);
					}
					break;
				case MapSubstateKind.GasGrid:
					applied = ApplyGasGrid(map, msg.XmlPayload);
					break;
				case MapSubstateKind.RoomTemperatures:
					if (map != null)
					{
						applied = ApplyRoomTemperaturesPayload(map, msg.XmlPayload);
					}
					break;
				case MapSubstateKind.WaterBodies:
					if (map != null && ModsConfig.OdysseyActive)
					{
						applied = ApplyWaterBodiesPayload(map, msg.XmlPayload);
					}
					break;
				case MapSubstateKind.Letters:
					break;
				}
			});
			if (!applied && msg.Kind == MapSubstateKind.WorkReservations && _pendingWork.ContainsKey(msg.MapId))
				return new ClientApplyResult(ClientApplyOutcome.Deferred, msg.MapId, Reason: "reservationQueued");
			if (unavailable && applied)
				return new ClientApplyResult(MirrorCompatibilityRegistry.IsClientCompatibilityActive
					? ClientApplyOutcome.DegradedPlaceholder : ClientApplyOutcome.MissingDependency,
					msg.MapId, Reason: "componentUnavailable");
			return applied ? new ClientApplyResult(ClientApplyOutcome.Applied, msg.MapId)
				: new ClientApplyResult(ClientApplyOutcome.Failed, msg.MapId, Reason: $"substate:{msg.Kind}");
		}
		finally
		{
		double num = (double)(Stopwatch.GetTimestamp() - timestamp) * 1000.0 / (double)Stopwatch.Frequency;
		if (num > PeakSubstateApplyMs)
		{
		PeakSubstateApplyMs = num;
		PeakSubstateApplyKind = msg.Kind.ToString();
		}
		if (msg.Kind == MapSubstateKind.WorldReferences)
		{
		LastWorldRefsApplyMs = num;
		 if (num > MaxWorldRefsApplyMs) MaxWorldRefsApplyMs = num;
		 }
				else if (msg.Kind == MapSubstateKind.Lords)
				{
				LastLordsApplyMs = num;
				if (num > MaxLordsApplyMs) MaxLordsApplyMs = num;
				}
				if (num >= 50.0)
				{
				long tickCount = Environment.TickCount64;
					if (!LastSlowSubstateLogTicks.TryGetValue(msg.Kind, out var value) || tickCount - value >= 5000)
					{
						LastSlowSubstateLogTicks[msg.Kind] = tickCount;
						if (msg.Kind == MapSubstateKind.Lords)
						{
							var lt = ThingScribeSerializer.LastLordRefreshTiming;
							Log.Message($"[RimCoop.Perf] Slow ApplyMapSubstateScribe kind=Lords map={msg.MapId} elapsed={num:F2}ms payloadLen={msg.XmlPayload?.Length ?? 0} mode={(lt.UsedIncrementalPath ? "incremental" : "full")} unbindMs={lt.UnbindMs:F2} deserMs={lt.DeserializeMs:F2} graphMs={lt.GraphRebuildMs:F2} rebindMs={lt.RebindMs:F2} gc=({lt.GcGen0Delta},{lt.GcGen1Delta},{lt.GcGen2Delta}) allocB={lt.AllocBytes} lords=(total={lt.TotalLords},kept={lt.KeptUnchangedCount},changed={lt.ChangedOrAddedCount},removed={lt.RemovedCount})");
						}
						else
						{
							Log.Message($"[RimCoop.Perf] Slow ApplyMapSubstateScribe kind={msg.Kind} map={msg.MapId} elapsed={num:F2}ms payloadLen={msg.XmlPayload?.Length ?? 0}");
						}
					}
				}
			}
	}

	// Match vanilla GasGrid.SetDirect/MapMeshDirty semantics for sparse changes.
	// A dense update takes the original full redraw path, with bounded scratch space.
	internal static int ChangedGasCells(GasGrid grid, ReadOnlySpan<uint> before, Span<int> changes)
	{
		int count = 0;
		for (int i = 0; i < before.Length; i++)
		{
			if (before[i] == grid.GetDirect(i)) continue;
			if (count == changes.Length) return -1;
			changes[count++] = i;
		}
		return count;
	}

	private static bool ApplyGasGrid(Map? map, string xml)
	{
		if (map?.gasGrid is not { } grid) return false;
		int cells = map.cellIndices.NumGridCells;
		bool partial = map.mapDrawer != null && Current.ProgramState == ProgramState.Playing;
		uint[] before = partial ? System.Buffers.ArrayPool<uint>.Shared.Rent(cells) : null;
		try
		{
			if (partial)
				for (int i = 0; i < cells; i++) before[i] = grid.GetDirect(i);
			long start = Stopwatch.GetTimestamp();
			if (!ThingScribeSerializer.TryRefreshExposableInPlace(grid, xml, map)) return false;
			long refreshed = Stopwatch.GetTimestamp();
			grid.RecalculateEverHadGas();
			Span<int> changes = stackalloc int[256];
			int count = partial ? ChangedGasCells(grid, before.AsSpan(0, cells), changes) : -1;
			if (count >= 0)
			{
				for (int i = 0; i < count; i++)
					map.mapDrawer.MapMeshDirty(map.cellIndices.IndexToCell(changes[i]), MapMeshFlagDefOf.Gas);
			}
			else if (partial)
			{
				// R628: For >256 changed gas cells (e.g. a 19x19 = 361-cell smoke cloud), dirty only the changed cells
				// unless >=25% of the entire map changed, avoiding WholeMapChanged rebuilding all ~289 SectionLayer_Gas meshes.
				int denseChanged = 0;
				for (int i = 0; i < cells; i++)
				{
					if (before[i] != grid.GetDirect(i))
						denseChanged++;
				}
				if (denseChanged * 4 >= cells)
				{
					map.mapDrawer?.WholeMapChanged(MapMeshFlagDefOf.Gas);
				}
				else
				{
					for (int i = 0; i < cells; i++)
					{
						if (before[i] != grid.GetDirect(i))
							map.mapDrawer.MapMeshDirty(map.cellIndices.IndexToCell(i), MapMeshFlagDefOf.Gas);
					}
				}
				count = denseChanged;
			}
			else
			{
				map.mapDrawer?.WholeMapChanged(MapMeshFlagDefOf.Gas);
			}
			double scribeMs = Stopwatch.GetElapsedTime(start, refreshed).TotalMilliseconds;
			double meshMs = Stopwatch.GetElapsedTime(refreshed).TotalMilliseconds;
			GasGridApplies++;
				LastGasGridScribeMs = scribeMs;
				if (scribeMs > MaxGasGridScribeMs) MaxGasGridScribeMs = scribeMs;
				LastGasGridMeshMs = meshMs;
				if (meshMs > MaxGasGridMeshMs) MaxGasGridMeshMs = meshMs;
				LastGasGridDirtyCells = count;
				if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 100)
					Log.Message($"[RimCoop.Perf] GasGrid map={map.uniqueID} scribeMs={scribeMs:F2} gridAndMeshMs={meshMs:F2} dirtyCells={count}");
				return true;
		}
		finally
		{
			if (before != null) System.Buffers.ArrayPool<uint>.Shared.Return(before);
		}
	}

	internal static void RecalculateGoodwillSituationsSafe()
	{
		if (Current.Game?.World?.factionManager == null)
		{
			return;
		}
		try
		{
			Find.GoodwillSituationManager?.RecalculateAll(canSendHostilityChangedLetter: false);
		}
		catch (Exception ex)
		{
			SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch3", ex, null, 10000L);
		}
	}

	private sealed class LastThoughtRoomSample
	{
	 public float Temperature;

	 public float Vacuum;

	 public bool Initialized;
	}

	private sealed class PawnRoomThoughtState
		{
			public System.WeakReference<Room>? LastRoom;

			public bool Dirty;

			public bool RoomInitialized;
		}

		private static readonly ConditionalWeakTable<Room, LastThoughtRoomSample> RoomThoughtSamples = new ConditionalWeakTable<Room, LastThoughtRoomSample>();

		private static readonly ConditionalWeakTable<Pawn, PawnRoomThoughtState> PawnRoomThoughts = new ConditionalWeakTable<Pawn, PawnRoomThoughtState>();

		[ThreadStatic]
		private static bool _isFlushingRoomTempThoughts;

		internal static void ResetRoomTemperatureThoughtDiagnostics()
		{
			RoomTempPawnsScanned = 0;
			RoomTempPawnsInvalidated = 0;
			RoomTempThoughtsRecomputed = 0;
		}

		internal static bool IsPawnRoomTempThoughtDirty(Pawn? pawn)
		{
			if (pawn == null)
			{
				return false;
			}
			return PawnRoomThoughts.TryGetValue(pawn, out PawnRoomThoughtState? state) && state.Dirty;
		}

		internal static void MarkPawnRoomTempThoughtsDirty(Pawn pawn, Room? currentRoom)
		{
			PawnRoomThoughtState state = PawnRoomThoughts.GetOrCreateValue(pawn);
			state.LastRoom = (currentRoom != null) ? new System.WeakReference<Room>(currentRoom) : null;
			state.RoomInitialized = true;
			if (!state.Dirty)
			{
				state.Dirty = true;
				RoomTempPawnsInvalidated++;
			}
			pawn.needs?.mood?.thoughts?.situational?.Notify_SituationalThoughtsDirty();
		}

		internal static bool FlushPendingRoomTempThoughtsForRead(Pawn? pawn)
		{
			if (_isFlushingRoomTempThoughts || pawn == null || pawn.Destroyed || !pawn.Spawned)
			{
				return false;
			}
			Map? map = pawn.Map;
			if (map == null || !pawn.Position.InBounds(map))
			{
				return false;
			}
			Room? currentRoom = pawn.Position.GetRoom(map);
			PawnRoomThoughtState state = PawnRoomThoughts.GetOrCreateValue(pawn);
			if (!state.RoomInitialized)
			{
				state.LastRoom = (currentRoom != null) ? new System.WeakReference<Room>(currentRoom) : null;
				state.RoomInitialized = true;
			}
			else
			{
				Room? prevRoom = null;
				if (state.LastRoom != null)
				{
					state.LastRoom.TryGetTarget(out prevRoom);
				}
				if (!ReferenceEquals(prevRoom, currentRoom))
				{
				state.LastRoom = (currentRoom != null) ? new System.WeakReference<Room>(currentRoom) : null;
				if (!state.Dirty)
				{
				  state.Dirty = true;
							RoomTempPawnsInvalidated++;
						}
					}
			}
			if (!state.Dirty)
			{
				return false;
			}
			state.Dirty = false;
			_isFlushingRoomTempThoughts = true;
			try
			{
				ThingScribeSerializer.RefreshSituationalThoughts(pawn);
				RoomTempThoughtsRecomputed++;
				return true;
			}
			finally
			{
				_isFlushingRoomTempThoughts = false;
			}
		}

	private static readonly float[] RoomTemperatureThoughtThresholds = new float[9] { -20f, -10f, 0f, 11f, 16f, 26f, 32f, 42f, 52f };

	private static readonly float[] RoomVacuumThoughtThresholds = new float[4] { 0.05f, 0.25f, 0.5f, 0.75f };

	internal static bool ShouldRefreshRoomTemperatureThoughts(float prevTemp, float newTemp, float prevVacuum, float newVacuum)
	{
	if (MathF.Abs(newTemp - prevTemp) >= 0.95f || MathF.Abs(newVacuum - prevVacuum) >= 0.03f)
	{
	return true;
	}
	for (int i = 0; i < RoomTemperatureThoughtThresholds.Length; i++)
	{
	float threshold = RoomTemperatureThoughtThresholds[i];
	if ((prevTemp < threshold - 0.35f && newTemp >= threshold + 0.35f) ||
	    (prevTemp >= threshold + 0.35f && newTemp < threshold - 0.35f))
	 {
	  return true;
	 }
	}
	for (int j = 0; j < RoomVacuumThoughtThresholds.Length; j++)
	{
	 float vThreshold = RoomVacuumThoughtThresholds[j];
	 if ((prevVacuum < vThreshold - 0.01f && newVacuum >= vThreshold + 0.01f) ||
	    (prevVacuum >= vThreshold + 0.01f && newVacuum < vThreshold - 0.01f))
	 {
	  return true;
	 }
	}
	return false;
	}

	internal static bool ApplyRoomTemperaturesPayload(Map map, string payload)
	{
	if (map == null || string.IsNullOrEmpty(payload))
	{
	return false;
	}
	bool flag = false;
	HashSet<Room> affectedThoughtRooms = null;
	string[] array = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
	for (int i = 0; i < array.Length; i++)
	{
	 string[] array2 = array[i].Split(',');
	 if (array2.Length < 4 || !int.TryParse(array2[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) || !int.TryParse(array2[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result2) || !float.TryParse(array2[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var result3) || !float.TryParse(array2[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var result4) || !float.IsFinite(result3) || !float.IsFinite(result4))
	 {
	 continue;
	}
	IntVec3 intVec = new IntVec3(result, 0, result2);
	if (intVec.InBounds(map))
	 {
	   Room room = intVec.GetRoom(map);
					if (room != null && !room.UsesOutdoorTemperature)
					{
						float prevTemp = room.Temperature;
						float clampedVac = Mathf.Clamp(result4, -0.1f, 1f);
						float prevVac = ((HostSyncPublisher.RoomVacuumField?.GetValue(room) is float v) ? v : 0f);
						room.Temperature = result3;
						HostSyncPublisher.RoomVacuumField?.SetValue(room, clampedVac);
						flag = true;
						LastThoughtRoomSample sample = RoomThoughtSamples.GetOrCreateValue(room);
						if (!sample.Initialized)
						{
							sample.Temperature = prevTemp;
							sample.Vacuum = prevVac;
							sample.Initialized = true;
						}
						if (ShouldRefreshRoomTemperatureThoughts(sample.Temperature, result3, sample.Vacuum, clampedVac))
						{
							sample.Temperature = result3;
							sample.Vacuum = clampedVac;
							affectedThoughtRooms ??= new HashSet<Room>(ReferenceEqualityComparer.Instance);
							affectedThoughtRooms.Add(room);
						}
					}
				}
			}
			if (!flag)
			{
				return false;
			}
			PlaySettings playSettings = Find.PlaySettings;
			if (playSettings != null && playSettings.showTemperatureOverlay)
			{
				map.mapTemperature?.Drawer?.SetDirty();
			}
			BiomeDef? biome = (Current.Game?.World?.grid != null) ? map.Biome : null;
			if (biome != null && biome.inVacuum)
			{
				VacuumComponent component = map.GetComponent<VacuumComponent>();
				if (component != null)
				{
					try
					{
						component.RebuildData();
						component.SetDrawerDirty();
					}
					catch (Exception ex)
					{
						SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch4", ex, null, 10000L);
					}
				}
			}
			if (affectedThoughtRooms == null || affectedThoughtRooms.Count == 0)
			{
			return true;
			}
			MarkOutdoorRoomTempThoughtsForRooms(affectedThoughtRooms, map);
			return true;
			}

			internal static int MarkOutdoorRoomTempThoughtsIfNeeded(Map? map, float outdoorTemp)
			{
			if (map?.regionGrid?.AllRooms is not { } rooms || !float.IsFinite(outdoorTemp))
			{
			return 0;
			}
			HashSet<Room>? affectedOutdoorRooms = null;
			for (int i = 0; i < rooms.Count; i++)
			{
			Room room = rooms[i];
			if (room == null || !room.UsesOutdoorTemperature)
			{
			continue;
			}
			float prevVac = ((HostSyncPublisher.RoomVacuumField?.GetValue(room) is float v) ? v : 0f);
				LastThoughtRoomSample sample = RoomThoughtSamples.GetOrCreateValue(room);
				if (!sample.Initialized)
				{
					sample.Temperature = outdoorTemp;
					sample.Vacuum = prevVac;
					sample.Initialized = true;
					affectedOutdoorRooms ??= new HashSet<Room>(ReferenceEqualityComparer.Instance);
					affectedOutdoorRooms.Add(room);
					continue;
				}
				if (ShouldRefreshRoomTemperatureThoughts(sample.Temperature, outdoorTemp, sample.Vacuum, prevVac))
				{
					sample.Temperature = outdoorTemp;
					sample.Vacuum = prevVac;
					affectedOutdoorRooms ??= new HashSet<Room>(ReferenceEqualityComparer.Instance);
					affectedOutdoorRooms.Add(room);
				}
			}
			if (affectedOutdoorRooms == null || affectedOutdoorRooms.Count == 0)
			{
				return 0;
			}
			return MarkOutdoorRoomTempThoughtsForRooms(affectedOutdoorRooms, map);
		}

		private static int MarkOutdoorRoomTempThoughtsForRooms(HashSet<Room> affectedRooms, Map map)
		{
			int invalidated = 0;
			List<Pawn>? list = map.mapPawns?.AllHumanlikeSpawned;
			if (list == null)
			{
				return 0;
			}
			for (int j = 0; j < list.Count; j++)
			{
				Pawn pawn = list[j];
				if (pawn != null && pawn.Spawned && pawn.Position.InBounds(map))
				{
					RoomTempPawnsScanned++;
					Room pawnRoom = pawn.Position.GetRoom(map);
					if (pawnRoom != null && affectedRooms.Contains(pawnRoom))
					{
						if (!IsPawnRoomTempThoughtDirty(pawn))
						{
							invalidated++;
						}
						MarkPawnRoomTempThoughtsDirty(pawn, pawnRoom);
					}
				}
			}
			return invalidated;
		}

	internal static bool ApplyWaterBodiesPayload(Map map, string payload)
	{
		WaterBodyTracker waterBodyTracker = map?.waterBodyTracker;
		if (waterBodyTracker == null || string.IsNullOrEmpty(payload))
		{
			return false;
		}
		bool applied = false;
		string[] array = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
		for (int i = 0; i < array.Length; i++)
		{
			string[] array2 = array[i].Split(',');
			if (array2.Length >= 3 && int.TryParse(array2[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && int.TryParse(array2[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result2) && float.TryParse(array2[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var result3) && float.IsFinite(result3))
			{
				IntVec3 c = new IntVec3(result, 0, result2);
				if (c.InBounds(map) && waterBodyTracker.TryGetWaterBodyAt(c, out var body) && body != null)
				{
					applied = true;
					body.Population = result3;
				}
			}
		}
		return applied;
	}

	internal static bool TryApplyResearchDeltaPayload(ResearchManager? rm, string payload)
	{
		if (rm == null || string.IsNullOrEmpty(payload) || !payload.StartsWith("RESDELTA:", StringComparison.Ordinal))
		{
			return false;
		}
		string[] array = payload.Substring("RESDELTA:".Length).Split('\n');
		string text = ((array.Length != 0) ? array[0].Trim() : string.Empty);
		if (ResearchCurrentProjField != null)
		{
			ResearchProjectDef value = (string.IsNullOrEmpty(text) ? null : DefDatabase<ResearchProjectDef>.GetNamedSilentFail(text));
			ResearchCurrentProjField.SetValue(rm, value);
		}
		if (array.Length > 1 && ResearchProgressField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> dictionary)
		{
			for (int i = 1; i < array.Length; i++)
			{
				string text2 = array[i];
				if (string.IsNullOrEmpty(text2))
				{
					continue;
				}
				int num = text2.IndexOf('=');
				if (num <= 0 || num >= text2.Length - 1)
				{
					continue;
				}
				string defName = text2.Substring(0, num);
				if (int.TryParse(text2.Substring(num + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
				{
					ResearchProjectDef namedSilentFail = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(defName);
					if (namedSilentFail != null)
					{
						dictionary[namedSilentFail] = BitConverter.Int32BitsToSingle(result);
					}
				}
			}
		}
		return true;
	}

	private static PlanetTile BuildPlanetTile(int tileId, int layerId)
	{
		if (tileId >= 0)
		{
			return new PlanetTile(tileId, layerId);
		}
		return PlanetTile.Invalid;
	}

	internal static bool TryApplyWorldObjectMovePayload(WorldObjectsHolder? holder, string payload)
	{
		List<WorldObject> list = holder?.AllWorldObjects;
		if (list == null || string.IsNullOrEmpty(payload) || !payload.StartsWith("WORLDMOVE:", StringComparison.Ordinal))
		{
			return false;
		}
		string[] array = payload.Substring("WORLDMOVE:".Length).Split('\n', StringSplitOptions.RemoveEmptyEntries);
		if (array.Length == 0)
		{
			return false;
		}
		int num = 0;
		for (int i = 0; i < array.Length; i++)
		{
			string[] array2 = array[i].Split('|');
			int num2 = array2.Length;
			bool flag = (((uint)(num2 - 11) <= 1u || num2 == 15) ? true : false);
			if (!flag || !int.TryParse(array2[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) || !int.TryParse(array2[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result2) || !int.TryParse(array2[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result3))
			{
				continue;
			}
			bool flag2 = array2[3] == "1";
			string text = array2[3];
			flag = ((text == "0" || text == "1") ? true : false);
			bool flag3 = !flag;
			if (!flag3)
			{
				bool flag4 = array2.Length > 11;
				if (flag4)
				{
					string text2 = array2[11];
					bool flag5 = ((text2 == "0" || text2 == "1") ? true : false);
					flag4 = !flag5;
				}
				flag3 = flag4;
			}
			if (flag3 || !int.TryParse(array2[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result4) || !int.TryParse(array2[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result5) || !int.TryParse(array2[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result6) || !int.TryParse(array2[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result7) || !int.TryParse(array2[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result8) || !int.TryParse(array2[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result9) || !int.TryParse(array2[10], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result10))
			{
				continue;
			}
			bool flag6 = array2.Length == 15;
			int result11 = 0;
			int result12 = 0;
			int result13 = 0;
			if (flag6)
			{
				if (!int.TryParse(array2[12], NumberStyles.Integer, CultureInfo.InvariantCulture, out result11) || !int.TryParse(array2[13], NumberStyles.Integer, CultureInfo.InvariantCulture, out result12) || !int.TryParse(array2[14], NumberStyles.Integer, CultureInfo.InvariantCulture, out result13))
				{
					continue;
				}
				float f = BitConverter.Int32BitsToSingle(result11);
				float f2 = BitConverter.Int32BitsToSingle(result12);
				float f3 = BitConverter.Int32BitsToSingle(result13);
				if (!float.IsFinite(f) || !float.IsFinite(f2) || !float.IsFinite(f3))
				{
					continue;
				}
			}
			WorldObject worldObject = null;
			for (int j = 0; j < list.Count; j++)
			{
				if (list[j] != null && list[j].ID == result)
				{
					worldObject = list[j];
					break;
				}
			}
			if (worldObject == null)
			{
				continue;
			}
			PlanetTile planetTile = BuildPlanetTile(result2, result3);
			bool flag7 = worldObject.Tile != planetTile;
			if (flag7)
			{
				if (Find.World?.worldObjects != null)
				{
					worldObject.Tile = planetTile;
				}
				else
				{
					WorldObjectTileField?.SetValue(worldObject, planetTile);
				}
			}
			object patherObj;
			HostSyncPublisher.CustomWorldPatherMeta meta;
			if (worldObject is Caravan { pather: not null } caravan)
			{
				CaravanPatherMovingField?.SetValue(caravan.pather, flag2);
				if (!flag2 || array2.Length > 11)
				{
					bool flag8 = flag2 && array2[11] == "1";
					if (HostSyncPublisher.CaravanPatherPausedField?.GetValue(caravan.pather) is bool flag9 && flag9 != flag8)
					{
						HostSyncPublisher.CaravanPatherPausedField.SetValue(caravan.pather, flag8);
						caravan.Notify_DestinationOrPauseStatusChanged();
					}
				}
				PlanetTile planetTile2 = BuildPlanetTile(result4, result5);
				CaravanPatherDestTileField?.SetValue(caravan.pather, planetTile2);
				CaravanPatherNextTileField?.SetValue(caravan.pather, BuildPlanetTile(result6, result7));
				CaravanPatherCostLeftField?.SetValue(caravan.pather, BitConverter.Int32BitsToSingle(result8));
				CaravanPatherCostTotalField?.SetValue(caravan.pather, BitConverter.Int32BitsToSingle(result9));
				ReconcileCaravanMirrorPath(caravan, planetTile, planetTile2, flag2, flag7);
				if (flag6 && caravan.tweener != null)
				{
					Vector3 vector = new Vector3(BitConverter.Int32BitsToSingle(result11), BitConverter.Int32BitsToSingle(result12), BitConverter.Int32BitsToSingle(result13));
					CaravanTweenerPosField?.SetValue(caravan.tweener, vector);
					CaravanTweenerLastTickSpringPosField?.SetValue(caravan.tweener, vector);
				}
			}
			else if (HostSyncPublisher.TryGetCustomWorldPather(worldObject, out patherObj, out meta) && patherObj != null && meta != null)
			{
				try
				{
					meta.MovingField?.SetValue(patherObj, flag2);
					if (meta.PausedField != null && (!flag2 || array2.Length > 11))
					{
						meta.PausedField.SetValue(patherObj, flag2 && array2[11] == "1");
					}
					WriteCustomPatherTileField(patherObj, meta.DestTileField, result4, result5);
					WriteCustomPatherTileField(patherObj, meta.NextTileField, result6, result7);
					WriteCustomPatherFloatField(patherObj, meta.CostLeftField, BitConverter.Int32BitsToSingle(result8));
					WriteCustomPatherFloatField(patherObj, meta.CostTotalField, BitConverter.Int32BitsToSingle(result9));
				}
				catch (Exception ex)
				{
					SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch5", ex, null, 10000L);
				}
			}
			else
			{
				float num3 = BitConverter.Int32BitsToSingle(result10);
				if (!float.IsNaN(num3))
				{
					if (worldObject is TravellingTransporters)
					{
						TransporterTraveledPctField?.SetValue(worldObject, num3);
					}
					else
					{
						Type type = worldObject.GetType();
						if (!CustomWorldTraveledPctCache.TryGetValue(type, out FieldInfo value))
						{
							Type type2 = type;
							while (type2 != null && type2 != typeof(WorldObject) && type2 != typeof(object))
							{
								FieldInfo field = type2.GetField("traveledPct", BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
								if (field != null && field.FieldType == typeof(float))
								{
									value = field;
									break;
								}
								type2 = type2.BaseType;
							}
							CustomWorldTraveledPctCache[type] = value;
						}
						value?.SetValue(worldObject, num3);
					}
				}
			}
			num++;
		}
		return num > 0;
	}

	internal static void ReconcileCaravanMirrorPath(Caravan caravan, PlanetTile curTile, PlanetTile destTile, bool moving, bool tileChanged)
	{
		if (caravan?.pather == null)
		{
			return;
		}
		if (!moving || !destTile.Valid)
		{
			if (caravan.pather.curPath != null)
			{
				caravan.pather.curPath.ReleaseToPool();
				caravan.pather.curPath = null;
			}
		}
		else if (caravan.pather.curPath == null || !caravan.pather.curPath.Found || !(caravan.pather.lastPathedTargetTile == destTile) || tileChanged)
		{
			if (caravan.pather.curPath != null)
			{
				caravan.pather.curPath.ReleaseToPool();
				caravan.pather.curPath = null;
			}
			caravan.pather.lastPathedTargetTile = destTile;
			if (curTile.Valid && Current.Game?.World?.grid != null && curTile.Layer?.Pather != null)
			{
				caravan.pather.curPath = curTile.Layer.Pather.FindPath(curTile, destTile, caravan);
			}
		}
	}

	private static void WriteCustomPatherTileField(object target, FieldInfo? field, int tileId, int layerId)
	{
		if (!(field == null))
		{
			if (field.FieldType == typeof(PlanetTile))
			{
				field.SetValue(target, BuildPlanetTile(tileId, layerId));
			}
			else if (field.FieldType == typeof(int))
			{
				field.SetValue(target, tileId);
			}
		}
	}

	private static void WriteCustomPatherFloatField(object target, FieldInfo? field, float value)
	{
		if (!(field == null))
		{
			if (field.FieldType == typeof(float))
			{
				field.SetValue(target, value);
			}
			else if (field.FieldType == typeof(int))
			{
				field.SetValue(target, (int)Math.Round(value));
			}
		}
	}

	internal static bool TryResolveIncomingModComponentXml(IExposable comp, string incomingXml, out string resolvedXml) =>
	TryResolveComponentChange(comp, incomingXml, out resolvedXml, out _, preSerializedLocalXml: null);

	private static bool TryResolveComponentChange(
	 IExposable comp,
	string incomingXml,
	out string resolvedXml,
	out bool unchanged,
	string? preSerializedLocalXml = null)
	{
	unchanged = false;
	if (string.IsNullOrEmpty(incomingXml))
	{
	resolvedXml = string.Empty;
	return false;
	}
	if (incomingXml.StartsWith("DIFF:", StringComparison.Ordinal))
	{
	string filteredDiffXml = incomingXml.Substring("DIFF:".Length);
	if (!LocalUiScribeFilter.StripLocalUiFieldsFromDiff(filteredDiffXml, out filteredDiffXml))
	{
	resolvedXml = string.Empty;
	return false;
	}
	string? xml = preSerializedLocalXml;
	if (xml == null && !ThingScribeSerializer.TrySerializeExposable(comp, out xml))
	{
	 resolvedXml = string.Empty;
	 return false;
	}
	 if (!ThingScribeSerializer.TryMergeExposableTopLevelDiff(xml, filteredDiffXml, out resolvedXml))
	 {
	  return false;
	}
	unchanged = string.Equals(xml, resolvedXml, StringComparison.Ordinal);
	return !unchanged;
	}
	if (preSerializedLocalXml == null &&
	    incomingXml.Length > 65536 &&
	     !LocalUiScribeFilter.MayContainLocalUiField(incomingXml) &&
			    !LocalUiScribeFilter.ComponentTypeMayEmitLocalUiXmlTag(comp.GetType()))
			{
				resolvedXml = incomingXml;
				return true;
			}
			string? xml2 = preSerializedLocalXml;
			if (xml2 != null || ThingScribeSerializer.TrySerializeExposable(comp, out xml2))
			{
				resolvedXml = LocalUiScribeFilter.PreserveRecipientLocalUiFields(incomingXml, xml2);
				unchanged = string.Equals(xml2, resolvedXml, StringComparison.Ordinal);
				return !unchanged;
			}
			resolvedXml = incomingXml;
			return true;
		}

	private static string ComputeModComponentXmlHash(string xml)
	{
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(xml)));
	}

	private static bool OverridesComponentFinalizeInit(IExposable component)
	{
		if ((!(component is MapComponent) && !(component is GameComponent) && !(component is WorldComponent)) || 1 == 0)
		{
			return false;
		}
		return ComponentOverridesFinalizeInitCache.GetOrAdd(component.GetType(), delegate(Type t)
		{
			if (typeof(MapComponent).IsAssignableFrom(t))
			{
				MethodInfo method = t.GetMethod("FinalizeInit", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
				if (method != null)
				{
					return method.DeclaringType != typeof(MapComponent);
				}
				return false;
			}
			if (typeof(GameComponent).IsAssignableFrom(t))
			{
				MethodInfo method2 = t.GetMethod("FinalizeInit", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
				if (method2 != null)
				{
					return method2.DeclaringType != typeof(GameComponent);
				}
				return false;
			}
			if (typeof(WorldComponent).IsAssignableFrom(t))
			{
				MethodInfo method3 = t.GetMethod("FinalizeInit", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new Type[1] { typeof(bool) }, null);
				if (method3 != null)
				{
					return method3.DeclaringType != typeof(WorldComponent);
				}
				return false;
			}
			return false;
		});
	}

	private static FieldInfo[] GetGizmoScanFields(Type type)
	{
		return GizmoScanFieldsCache.GetOrAdd(type, delegate(Type t)
		{
			List<FieldInfo> list = new List<FieldInfo>(8);
			Type type2 = t;
			while (type2 != null && type2 != typeof(object) && type2 != typeof(MapComponent) && type2 != typeof(GameComponent) && type2 != typeof(WorldComponent))
			{
				FieldInfo[] fields = type2.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				for (int i = 0; i < fields.Length; i++)
				{
					Type fieldType = fields[i].FieldType;
					if (!fieldType.IsPrimitive && !fieldType.IsEnum && !(fieldType == typeof(string)) && !(fieldType == typeof(decimal)) && !(fieldType == typeof(DateTime)) && !typeof(Delegate).IsAssignableFrom(fieldType) && !typeof(MemberInfo).IsAssignableFrom(fieldType) && !typeof(UnityEngine.Object).IsAssignableFrom(fieldType) && !typeof(Map).IsAssignableFrom(fieldType) && !typeof(World).IsAssignableFrom(fieldType) && !typeof(Game).IsAssignableFrom(fieldType) && !typeof(Thing).IsAssignableFrom(fieldType) && !typeof(Def).IsAssignableFrom(fieldType) && !typeof(Faction).IsAssignableFrom(fieldType) && !typeof(Ideo).IsAssignableFrom(fieldType) && !typeof(Zone).IsAssignableFrom(fieldType) && (typeof(Gizmo).IsAssignableFrom(fieldType) || typeof(IDictionary).IsAssignableFrom(fieldType) || typeof(IEnumerable).IsAssignableFrom(fieldType) || typeof(IExposable).IsAssignableFrom(fieldType) || ThingScribeSerializer.IsNonCoreModType(fieldType)))
					{
						list.Add(fields[i]);
					}
				}
				type2 = type2.BaseType;
			}
			return (list.Count != 0) ? list.ToArray() : Array.Empty<FieldInfo>();
		});
	}

	internal static bool HasNonNullGizmoReference(object? root)
	{
		if (root == null)
		{
			return false;
		}
		InspectGizmoReferences(root, out var hasNonNullGizmo, out var _);
		return hasNonNullGizmo;
	}

	private static void InspectGizmoReferences(object root, out bool hasNonNullGizmo, out bool hasNullGizmoField)
	{
		hasNonNullGizmo = false;
		hasNullGizmoField = false;
		HashSet<object> hashSet = new HashSet<object>(ReferenceEqualityComparer.Instance);
		Queue<(object, int)> queue = new Queue<(object, int)>(16);
		hashSet.Add(root);
		queue.Enqueue((root, 0));
		int num = 256;
		while (queue.Count > 0 && num-- > 0)
		{
			var (obj, num2) = queue.Dequeue();
			if (obj is Gizmo)
			{
				hasNonNullGizmo = true;
				break;
			}
			if (num2 >= 3)
			{
				continue;
			}
			if (obj is IDictionary dictionary)
			{
				int num3 = 0;
				foreach (object value2 in dictionary.Values)
				{
					if (value2 != null)
					{
						if (value2 is Gizmo)
						{
							hasNonNullGizmo = true;
							return;
						}
						if (hashSet.Add(value2))
						{
							queue.Enqueue((value2, num2 + 1));
						}
						if (++num3 >= 64)
						{
							break;
						}
					}
				}
				continue;
			}
			if (obj is IEnumerable enumerable && !(obj is string))
			{
				int num4 = 0;
				foreach (object item in enumerable)
				{
					if (item != null)
					{
						if (item is Gizmo)
						{
							hasNonNullGizmo = true;
							return;
						}
						if (hashSet.Add(item))
						{
							queue.Enqueue((item, num2 + 1));
						}
						if (++num4 >= 64)
						{
							break;
						}
					}
				}
				continue;
			}
			FieldInfo[] gizmoScanFields = GetGizmoScanFields(obj.GetType());
			foreach (FieldInfo fieldInfo in gizmoScanFields)
			{
				object value;
				try
				{
					value = fieldInfo.GetValue(obj);
				}
				catch (Exception ex)
				{
					SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch6", ex, null, 10000L);
					continue;
				}
				if (value == null)
				{
					if (typeof(Gizmo).IsAssignableFrom(fieldInfo.FieldType))
					{
						hasNullGizmoField = true;
					}
					continue;
				}
				if (value is Gizmo)
				{
					hasNonNullGizmo = true;
					return;
				}
				if (!value.GetType().IsValueType && hashSet.Add(value))
				{
					queue.Enqueue((value, num2 + 1));
				}
			}
		}
	}

	private static MethodInfo? GetGizmoRefreshMethod(Type type)
	{
		return GizmoRefreshMethodCache.GetOrAdd(type, delegate(Type t)
		{
			Type type2 = t;
			while (type2 != null && type2 != typeof(object))
			{
				MethodInfo methodInfo = type2.GetMethod("UpdateGizmos", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) ?? type2.GetMethod("RefreshGizmos", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) ?? type2.GetMethod("RebuildGizmos", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
				if (methodInfo != null && methodInfo.ReturnType == typeof(void))
				{
					return methodInfo;
				}
				type2 = type2.BaseType;
			}
			return (MethodInfo?)null;
		});
	}

	private static List<(FieldInfo Field, Dictionary<object, IExposable> Entries)>? SnapshotGizmoDictionaryEntries(object component)
	{
		List<(FieldInfo, Dictionary<object, IExposable>)> list = null;
		FieldInfo[] gizmoScanFields = GetGizmoScanFields(component.GetType());
		foreach (FieldInfo fieldInfo in gizmoScanFields)
		{
			if (!typeof(IDictionary).IsAssignableFrom(fieldInfo.FieldType))
			{
				continue;
			}
			IDictionary dictionary;
			try
			{
				dictionary = fieldInfo.GetValue(component) as IDictionary;
			}
			catch (Exception ex)
			{
				SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch7", ex, null, 10000L);
				continue;
			}
			if (dictionary == null || dictionary.Count == 0)
			{
				continue;
			}
			Dictionary<object, IExposable> dictionary2 = null;
			int num = 0;
			foreach (DictionaryEntry item in dictionary)
			{
				if (item.Key != null && item.Value is IExposable exposable && HasNonNullGizmoReference(exposable))
				{
					if (dictionary2 == null)
					{
						dictionary2 = new Dictionary<object, IExposable>();
					}
					dictionary2[item.Key] = exposable;
				}
				if (++num >= 256)
				{
					break;
				}
			}
			if (dictionary2 != null)
			{
				if (list == null)
				{
					list = new List<(FieldInfo, Dictionary<object, IExposable>)>(2);
				}
				list.Add((fieldInfo, dictionary2));
			}
		}
		return list;
	}

	private static bool ReconcilePreservedGizmoDictionaryEntries(object component, List<(FieldInfo Field, Dictionary<object, IExposable> Entries)> snapshots, Map? map)
	{
		bool result = false;
		for (int i = 0; i < snapshots.Count; i++)
		{
			var (fieldInfo, dictionary) = snapshots[i];
			IDictionary dictionary2;
			try
			{
				dictionary2 = fieldInfo.GetValue(component) as IDictionary;
			}
			catch (Exception ex)
			{
				SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch8", ex, null, 10000L);
				continue;
			}
			if (dictionary2 == null || dictionary2.Count == 0)
			{
				continue;
			}
			List<object> list = new List<object>(dictionary2.Count);
			foreach (object key2 in dictionary2.Keys)
			{
				if (key2 != null)
				{
					list.Add(key2);
				}
			}
			for (int j = 0; j < list.Count; j++)
			{
				object key = list[j];
				if (!(dictionary2[key] is IExposable exposable))
				{
					continue;
				}
				if (dictionary.TryGetValue(key, out var value))
				{
					if (exposable == value || exposable.GetType() != value.GetType() || HasNonNullGizmoReference(exposable))
					{
						continue;
					}
					if (ThingScribeSerializer.TrySerializeExposable(exposable, out string xml) && ThingScribeSerializer.TryRefreshExposableInPlace(value, xml, map))
					{
						dictionary2[key] = value;
						MethodInfo gizmoRefreshMethod = GetGizmoRefreshMethod(value.GetType());
						if (gizmoRefreshMethod != null)
						{
							try
							{
								gizmoRefreshMethod.Invoke(value, null);
							}
							catch (Exception ex2)
							{
								SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch9", ex2, null, 10000L);
							}
						}
					}
					else
					{
						result = true;
					}
				}
				else if (!HasNonNullGizmoReference(exposable))
				{
					InspectGizmoReferences(exposable, out var _, out var hasNullGizmoField);
					if (hasNullGizmoField)
					{
						result = true;
					}
				}
			}
		}
		return result;
	}

	internal static bool FinalizeInitMutatesDynamicDefs(Type? componentType)
	{
		if (componentType == null || !ThingScribeSerializer.IsNonCoreModType(componentType))
		{
			return false;
		}
		return ComponentFinalizeInitMutatesDynamicDefsCache.GetOrAdd(componentType, delegate(Type t)
		{
			MethodInfo methodInfo = null;
			if (typeof(WorldComponent).IsAssignableFrom(t))
			{
				methodInfo = t.GetMethod("FinalizeInit", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new Type[1] { typeof(bool) }, null);
			}
			else if (typeof(MapComponent).IsAssignableFrom(t))
			{
				methodInfo = t.GetMethod("FinalizeInit", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
			}
			else if (typeof(GameComponent).IsAssignableFrom(t))
			{
				methodInfo = t.GetMethod("FinalizeInit", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
			}
			if (methodInfo == null || methodInfo.IsAbstract || methodInfo.DeclaringType == typeof(WorldComponent) || methodInfo.DeclaringType == typeof(MapComponent) || methodInfo.DeclaringType == typeof(GameComponent))
			{
				return false;
			}
			HashSet<MethodBase> hashSet = new HashSet<MethodBase> { methodInfo };
			Queue<(MethodBase, int)> queue = new Queue<(MethodBase, int)>();
			queue.Enqueue((methodInfo, 0));
			int num = 0;
			while (queue.Count > 0 && num < 128)
			{
				(MethodBase, int) tuple = queue.Dequeue();
				MethodBase item = tuple.Item1;
				int item2 = tuple.Item2;
				num++;
				List<CodeInstruction> currentInstructions;
				try
				{
					currentInstructions = PatchProcessor.GetCurrentInstructions(item);
				}
				catch (Exception ex)
				{
					SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch10", ex, null, 10000L);
					continue;
				}
				for (int i = 0; i < currentInstructions.Count; i++)
				{
					CodeInstruction codeInstruction = currentInstructions[i];
					if ((codeInstruction.opcode == OpCodes.Call || codeInstruction.opcode == OpCodes.Callvirt || codeInstruction.opcode == OpCodes.Ldftn) && codeInstruction.operand is MethodBase methodBase)
					{
						Type declaringType = methodBase.DeclaringType;
						if (declaringType != null && declaringType.IsGenericType && declaringType.GetGenericTypeDefinition() == typeof(DefDatabase<>) && (methodBase.Name == "Add" || methodBase.Name == "Remove" || methodBase.Name == "Clear"))
						{
							Type type = declaringType.GetGenericArguments()[0];
							if (type == typeof(TimeAssignmentDef) || (ThingScribeSerializer.IsNonCoreModType(type) && type.Assembly == t.Assembly))
							{
								return true;
							}
						}
						if (item2 < 3 && methodBase is MethodInfo methodInfo2 && methodInfo2.DeclaringType != null && methodInfo2.DeclaringType.Assembly == t.Assembly && !methodInfo2.IsAbstract)
						{
							bool flag;
							try
							{
								flag = methodInfo2.GetMethodBody() != null;
							}
							catch (Exception ex2)
							{
								SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch11", ex2, null, 10000L);
								flag = false;
							}
							if (flag && hashSet.Add(methodInfo2))
							{
								queue.Enqueue((methodInfo2, item2 + 1));
							}
						}
					}
				}
			}
			return false;
		});
	}

	internal static bool TryRefreshModComponentPreservingGizmos(IExposable component, string xml, Map? map)
	{
		bool flag = OverridesComponentFinalizeInit(component);
		List<(FieldInfo, Dictionary<object, IExposable>)> list = (flag ? SnapshotGizmoDictionaryEntries(component) : null);
		bool flag2 = flag && (list != null || HasNonNullGizmoReference(component));
		var compRefSnap = PrepareModComponentNestedReferenceRefresh(component);
		if (!DynamicDefinitionLifecycle.TryBefore(component, out Func<bool> finish))
		{
			return false;
		}
		if (!ThingScribeSerializer.TryRefreshExposableInPlace(component, xml, map))
		{
			return false;
		}
		if (finish != null && !finish())
		{
			return false;
		}
		if (!ThingScribeSerializer.TryRefreshLiveCrossRefDomainInPlace(component) &&
		    ThingScribeSerializer.ShouldInvalidateLiveCrossRefCacheAfterRefresh(component))
		{
			ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
		}
		ThingScribeSerializer.ClearNegativeCrossReferenceCache();
		ReconcileModComponentNestedReferencesAfterRefresh(component, compRefSnap, map);
		if (flag)
		{
			bool flag3 = list != null && ReconcilePreservedGizmoDictionaryEntries(component, list, map);
			InspectGizmoReferences(component, out var hasNonNullGizmo, out var hasNullGizmoField);
			if ((!hasNonNullGizmo && (flag2 || hasNullGizmoField)) || flag3 || FinalizeInitMutatesDynamicDefs(component.GetType()))
			{
				try
				{
					if (!(component is MapComponent mapComponent))
					{
						if (!(component is GameComponent gameComponent))
						{
							if (component is WorldComponent worldComponent)
							{
								worldComponent.FinalizeInit(fromLoad: true);
							}
						}
						else
						{
							gameComponent.FinalizeInit();
						}
					}
					else
					{
						mapComponent.FinalizeInit();
					}
				}
				catch (Exception ex)
				{
					Log.Warning($"[RimCoop.Sync.Client] Post-refresh FinalizeInit failed for '{component.GetType().FullName}': {ex.GetType().Name}: {ex.Message}");
				}
			}
		}
		return true;
	}

	private sealed class ModComponentRefRefreshSnapshot
	{
		public HashSet<Type> OwnedRefBaseTypes { get; } = new();
		public List<(FieldInfo Field, string LoadId)> PriorSingleRefs { get; } = new();
		public List<(FieldInfo Field, object SetInstance, MethodInfo ClearMethod, MethodInfo AddMethod, List<string> LoadIds)> PriorSelectionSets { get; } = new();
	}

	private static readonly Dictionary<Type, FieldInfo[]> ModCompInstanceFieldsCache = new();
	private static readonly Dictionary<Type, (MethodInfo? ClearMethod, MethodInfo? AddMethod, MethodInfo? RemoveMethod)> GenericCollectionMethodsCache = new();
	private static readonly Dictionary<Type, FieldInfo?> RefOwnerThingFieldCache = new();
	private static readonly object ModCompRebindCacheLock = new();

	private static FieldInfo[] GetCachedNonCoreFields(Type type)
	{
		lock (ModCompRebindCacheLock)
		{
			if (ModCompInstanceFieldsCache.TryGetValue(type, out var cached))
				return cached;
		}
		const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
		var list = new List<FieldInfo>(8);
		for (Type? cur = type;
		     cur != null && cur != typeof(object) && cur != typeof(GameComponent) && cur != typeof(WorldComponent) &&
		     cur != typeof(MapComponent) && cur != typeof(ThingComp) && cur != typeof(HediffComp);
		     cur = cur.BaseType)
		{
			if (!ThingScribeSerializer.IsNonCoreModType(cur))
				break;
			var fields = cur.GetFields(Flags);
			for (int i = 0; i < fields.Length; i++)
			{
				var ft = fields[i].FieldType;
				if (ft.IsPrimitive || ft.IsEnum || ft == typeof(string) || typeof(Delegate).IsAssignableFrom(ft))
					continue;
				list.Add(fields[i]);
			}
		}
		var arr = list.Count == 0 ? Array.Empty<FieldInfo>() : list.ToArray();
		lock (ModCompRebindCacheLock)
		{
			ModCompInstanceFieldsCache[type] = arr;
		}
		return arr;
	}

	private static (MethodInfo? ClearMethod, MethodInfo? AddMethod, MethodInfo? RemoveMethod) GetGenericCollectionMethods(Type collType, Type elemType)
	{
		lock (ModCompRebindCacheLock)
		{
			if (GenericCollectionMethodsCache.TryGetValue(collType, out var cached))
				return cached;
		}
		var clear = collType.GetMethod("Clear", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
		var add = collType.GetMethod("Add", BindingFlags.Instance | BindingFlags.Public, null, new[] { elemType }, null);
		var remove = collType.GetMethod("Remove", BindingFlags.Instance | BindingFlags.Public, null, new[] { elemType }, null);
		var methods = (clear, add, remove);
		lock (ModCompRebindCacheLock)
		{
			GenericCollectionMethodsCache[collType] = methods;
		}
		return methods;
	}

	private static Type? TryGetNonCoreReferenceableElementType(Type type)
	{
		if (typeof(ILoadReferenceable).IsAssignableFrom(type) &&
		    !typeof(Thing).IsAssignableFrom(type) &&
		    !typeof(Map).IsAssignableFrom(type) &&
		    !typeof(WorldObject).IsAssignableFrom(type) &&
		    ThingScribeSerializer.IsNonCoreModType(type))
		{
			return type;
		}
		if (!type.IsGenericType)
			return null;
		var args = type.GetGenericArguments();
		for (int i = 0; i < args.Length; i++)
		{
			if (TryGetNonCoreReferenceableElementType(args[i]) is { } found)
				return found;
		}
		return null;
	}

	private static FieldInfo? GetRefOwnerThingField(Type refType)
	{
		lock (ModCompRebindCacheLock)
		{
			if (RefOwnerThingFieldCache.TryGetValue(refType, out var cached))
				return cached;
		}
		FieldInfo? found = null;
		for (Type? cur = refType; cur != null && cur != typeof(object); cur = cur.BaseType)
		{
			var fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
			for (int i = 0; i < fields.Length; i++)
			{
				if (typeof(Thing).IsAssignableFrom(fields[i].FieldType))
				{
					if (found == null || string.Equals(fields[i].Name, "hive", StringComparison.OrdinalIgnoreCase) || string.Equals(fields[i].Name, "parent", StringComparison.OrdinalIgnoreCase))
						found = fields[i];
				}
			}
		}
		lock (ModCompRebindCacheLock)
		{
			RefOwnerThingFieldCache[refType] = found;
		}
		return found;
	}

	/// <summary>
	/// Prepares a non-core mod component (such as <c>HiveCreatureFramework.GameComponent_UnitGroup</c>)
	/// for in-place <c>LookMode.Deep</c> refresh: clears derived dictionary lookup caches (e.g. <c>groupsByTag</c>,
	/// <c>unitWithGroup</c>) that <c>PostLoadInit</c> populates without clearing first, and snapshots single/set
	/// selection references by <see cref="ILoadReferenceable.GetUniqueLoadID"/> so they rebind cleanly to the
	/// refreshed instances instead of duplicating or leaking stale references.
	/// </summary>
	private static ModComponentRefRefreshSnapshot? PrepareModComponentNestedReferenceRefresh(IExposable? component)
	{
		if (component == null) return null;
		var compType = component.GetType();
		if (!ThingScribeSerializer.IsNonCoreModType(compType))
			return null;

		var fields = GetCachedNonCoreFields(compType);
		if (fields.Length == 0)
			return null;

		ModComponentRefRefreshSnapshot? snap = null;
		for (int i = 0; i < fields.Length; i++)
		{
			var f = fields[i];
			var refElemType = TryGetNonCoreReferenceableElementType(f.FieldType);
			if (refElemType == null)
				continue;

			snap ??= new ModComponentRefRefreshSnapshot();
			snap.OwnedRefBaseTypes.Add(refElemType);

			object? val;
			try { val = f.GetValue(component); }
			catch { continue; }
			if (val == null) continue;

			if (typeof(ILoadReferenceable).IsAssignableFrom(f.FieldType) && val is ILoadReferenceable singleLr)
			{
				string? uid = null;
				try { uid = singleLr.GetUniqueLoadID(); } catch { }
				if (!string.IsNullOrEmpty(uid))
					snap.PriorSingleRefs.Add((f, uid));
				continue;
			}

			// Derived lookup dictionaries (e.g. Dictionary<Pawn, UnitGroup> unitWithGroup,
			// Dictionary<string, List<UnitGroup>> groupsByTag, targetBaseDrawPositions, targetDrawPositions)
			// that PostLoadInit appends into without clearing.
			if (val is System.Collections.IDictionary dict)
			{
				// Only clear dictionaries that are non-Gizmo lookup tables (Gizmo dictionaries are handled separately).
				bool hasGizmo = false;
				var ftArgs = f.FieldType.IsGenericType ? f.FieldType.GetGenericArguments() : Type.EmptyTypes;
				for (int a = 0; a < ftArgs.Length; a++)
				{
					if (typeof(Gizmo).IsAssignableFrom(ftArgs[a]))
					{
						hasGizmo = true;
						break;
					}
				}
				if (!hasGizmo)
				{
					try { dict.Clear(); } catch { }
				}
				continue;
			}

			// Secondary selection / draw sets (e.g. selectedGroups, targetDrawGroups) vs primary deep-scribed collection (e.g. groups).
			if (val is System.Collections.IEnumerable seq and not string &&
			    f.FieldType.IsGenericType &&
			    f.FieldType.GetGenericArguments().Length == 1 &&
			    f.FieldType.GetGenericArguments()[0] == refElemType)
			{
				var (clearMethod, addMethod, _) = GetGenericCollectionMethods(val.GetType(), refElemType);
				if (clearMethod != null && addMethod != null &&
				    (f.Name.Contains("select", StringComparison.OrdinalIgnoreCase) ||
				     f.Name.Contains("draw", StringComparison.OrdinalIgnoreCase) ||
				     f.Name.Contains("cache", StringComparison.OrdinalIgnoreCase)))
				{
					var savedIds = new List<string>();
					if (f.Name.Contains("select", StringComparison.OrdinalIgnoreCase))
					{
						foreach (var item in seq)
						{
							if (item is ILoadReferenceable itemLr)
							{
								try
								{
									string id = itemLr.GetUniqueLoadID();
									if (!string.IsNullOrEmpty(id))
										savedIds.Add(id);
								}
								catch { }
							}
						}
					}
					try { clearMethod.Invoke(val, null); } catch { }
					if (savedIds.Count > 0)
						snap.PriorSelectionSets.Add((f, val, clearMethod, addMethod, savedIds));
				}
			}
		}

		return snap;
	}

	private static void ReconcileModComponentNestedReferencesAfterRefresh(
		IExposable? component,
		ModComponentRefRefreshSnapshot? snap,
		Map? targetMap)
	{
		if (component == null || snap == null || snap.OwnedRefBaseTypes.Count == 0)
			return;

		var fields = GetCachedNonCoreFields(component.GetType());
		var liveByLoadId = new Dictionary<string, ILoadReferenceable>(StringComparer.Ordinal);
		Dictionary<Thing, List<ILoadReferenceable>>? liveByOwnerThing = null;

		for (int i = 0; i < fields.Length; i++)
		{
			object? val;
			try { val = fields[i].GetValue(component); }
			catch { continue; }
			if (val == null || val is System.Collections.IDictionary)
				continue;

			if (val is System.Collections.IEnumerable seq and not string)
			{
				foreach (var elem in seq)
				{
					if (elem is not ILoadReferenceable lr) continue;
					bool matchesOwned = false;
					foreach (var t in snap.OwnedRefBaseTypes)
					{
						if (t.IsInstanceOfType(lr)) { matchesOwned = true; break; }
					}
					if (!matchesOwned) continue;

					string? uid = null;
					try { uid = lr.GetUniqueLoadID(); } catch { }
					if (!string.IsNullOrEmpty(uid))
						liveByLoadId[uid] = lr;

					var ownerField = GetRefOwnerThingField(lr.GetType());
					if (ownerField != null)
					{
						try
						{
							if (ownerField.GetValue(lr) is Thing ownerThing)
							{
								liveByOwnerThing ??= new Dictionary<Thing, List<ILoadReferenceable>>(ReferenceEqualityComparer.Instance);
								if (!liveByOwnerThing.TryGetValue(ownerThing, out var ownerList))
									liveByOwnerThing[ownerThing] = ownerList = new List<ILoadReferenceable>(2);
								if (!ownerList.Contains(lr))
									ownerList.Add(lr);
							}
						}
						catch { }
					}
				}
			}
		}

		for (int i = 0; i < snap.PriorSingleRefs.Count; i++)
		{
			var (field, uid) = snap.PriorSingleRefs[i];
			try
			{
				if (liveByLoadId.TryGetValue(uid, out var rebound) && field.FieldType.IsInstanceOfType(rebound))
					field.SetValue(component, rebound);
				else if (field.GetValue(component) is ILoadReferenceable cur &&
				         (!TryGetLoadIdSafe(cur, out string curId) || !liveByLoadId.TryGetValue(curId, out var curLive) || !ReferenceEquals(cur, curLive)))
					field.SetValue(component, null);
			}
			catch { }
		}

		for (int i = 0; i < snap.PriorSelectionSets.Count; i++)
		{
			var (_, setObj, clearMethod, addMethod, uids) = snap.PriorSelectionSets[i];
			try
			{
				clearMethod.Invoke(setObj, null);
				for (int u = 0; u < uids.Count; u++)
				{
					if (liveByLoadId.TryGetValue(uids[u], out var rebound))
						addMethod.Invoke(setObj, new object[] { rebound });
				}
			}
			catch { }
		}

		if (liveByLoadId.Count == 0)
			return;

		var maps = Current.Game?.Maps;
		if (maps != null)
		{
			for (int m = 0; m < maps.Count; m++)
			{
				var liveMap = maps[m];
				if (liveMap == null || (targetMap != null && component is MapComponent && !ReferenceEquals(liveMap, targetMap)))
					continue;
				RebindOwnedRefsOnMapThings(liveMap, snap.OwnedRefBaseTypes, liveByLoadId, liveByOwnerThing);
			}
		}
	}

	private static bool TryGetLoadIdSafe(ILoadReferenceable lr, out string id)
	{
		try
		{
			id = lr.GetUniqueLoadID();
			return !string.IsNullOrEmpty(id);
		}
		catch
		{
			id = string.Empty;
			return false;
		}
	}

	private static void RebindOwnedRefsOnMapThings(
		Map map,
		HashSet<Type> ownedRefBaseTypes,
		Dictionary<string, ILoadReferenceable> liveByLoadId,
		Dictionary<Thing, List<ILoadReferenceable>>? liveByOwnerThing)
	{
		HashSet<ThingWithComps>? visited = null;

		void ProcessThingWithComps(ThingWithComps? twc)
		{
			if (twc == null) return;
			visited ??= new HashSet<ThingWithComps>(ReferenceEqualityComparer.Instance);
			if (!visited.Add(twc)) return;

			var comps = twc.AllComps;
			if (comps != null)
			{
				for (int c = 0; c < comps.Count; c++)
				{
					var comp = comps[c];
					if (comp != null && ThingScribeSerializer.IsNonCoreModType(comp.GetType()))
						RebindOwnedRefsOnHolderObject(comp, twc, ownedRefBaseTypes, liveByLoadId, liveByOwnerThing);
				}
			}

			if (twc is Pawn pawn && pawn.health?.hediffSet?.hediffs is { Count: > 0 } hediffs)
			{
				for (int h = 0; h < hediffs.Count; h++)
				{
					if (hediffs[h] is not HediffWithComps hwc || hwc.comps == null)
						continue;
					for (int hc = 0; hc < hwc.comps.Count; hc++)
					{
						var hComp = hwc.comps[hc];
						if (hComp != null && ThingScribeSerializer.IsNonCoreModType(hComp.GetType()))
							RebindOwnedRefsOnHolderObject(hComp, pawn, ownedRefBaseTypes, liveByLoadId, liveByOwnerThing);
					}
				}
			}
		}

		var allThings = map.listerThings?.AllThings;
		if (allThings != null)
		{
			for (int i = 0; i < allThings.Count; i++)
				ProcessThingWithComps(allThings[i] as ThingWithComps);
		}

		var spawnedPawns = map.mapPawns?.AllPawnsSpawned;
		if (spawnedPawns != null)
		{
			for (int i = 0; i < spawnedPawns.Count; i++)
				ProcessThingWithComps(spawnedPawns[i]);
		}
	}

	private static void RebindOwnedRefsOnHolderObject(
		object holder,
		Thing ownerThing,
		HashSet<Type> ownedRefBaseTypes,
		Dictionary<string, ILoadReferenceable> liveByLoadId,
		Dictionary<Thing, List<ILoadReferenceable>>? liveByOwnerThing)
	{
		var fields = GetCachedNonCoreFields(holder.GetType());
		for (int i = 0; i < fields.Length; i++)
		{
			var f = fields[i];
			var refElemType = TryGetNonCoreReferenceableElementType(f.FieldType);
			if (refElemType == null)
				continue;

			bool isOwnedType = false;
			foreach (var t in ownedRefBaseTypes)
			{
				if (t.IsAssignableFrom(refElemType) || refElemType.IsAssignableFrom(t))
				{
					isOwnedType = true;
					break;
				}
			}
			if (!isOwnedType) continue;

			object? val;
			try { val = f.GetValue(holder); }
			catch { continue; }
			if (val == null) continue;

			if (typeof(ILoadReferenceable).IsAssignableFrom(f.FieldType) && val is ILoadReferenceable singleLr)
			{
				if (TryGetLoadIdSafe(singleLr, out string uid) &&
				    liveByLoadId.TryGetValue(uid, out var rebound) &&
				    !ReferenceEquals(singleLr, rebound) &&
				    f.FieldType.IsInstanceOfType(rebound))
				{
					try { f.SetValue(holder, rebound); } catch { }
				}
				continue;
			}

			if (val is System.Collections.IEnumerable seq and not string &&
			    f.FieldType.IsGenericType &&
			    f.FieldType.GetGenericArguments().Length == 1)
			{
				var elemType = f.FieldType.GetGenericArguments()[0];
				var (clearMethod, addMethod, _) = GetGenericCollectionMethods(val.GetType(), elemType);
				if (clearMethod == null || addMethod == null)
					continue;

				bool needsRewrite = false;
				var replacementItems = new List<ILoadReferenceable>(4);
				foreach (var item in seq)
				{
					if (item is not ILoadReferenceable itemLr)
					{
						needsRewrite = true;
						continue;
					}
					if (TryGetLoadIdSafe(itemLr, out string uid) && liveByLoadId.TryGetValue(uid, out var rebound) && elemType.IsInstanceOfType(rebound))
					{
						if (!ReferenceEquals(itemLr, rebound))
							needsRewrite = true;
						if (!replacementItems.Contains(rebound))
							replacementItems.Add(rebound);
					}
					else
					{
						// Evict transient client-created orphan instance not present in Host's component state.
						needsRewrite = true;
					}
				}

				if (replacementItems.Count == 0 &&
				    liveByOwnerThing != null &&
				    liveByOwnerThing.TryGetValue(ownerThing, out var authOwned))
				{
					for (int a = 0; a < authOwned.Count; a++)
					{
						if (elemType.IsInstanceOfType(authOwned[a]) && !replacementItems.Contains(authOwned[a]))
						{
							replacementItems.Add(authOwned[a]);
							needsRewrite = true;
						}
					}
				}

				if (needsRewrite)
				{
					try
					{
						clearMethod.Invoke(val, null);
						for (int r = 0; r < replacementItems.Count; r++)
							addMethod.Invoke(val, new object[] { replacementItems[r] });
					}
					catch { }
				}
			}
		}
	}

	private static bool ApplyComponentRecord(ModComponentStateEntry entry, IExposable component, Map? map)
	{
		int mapId = ((entry.Scope != 2) ? (-1) : (map?.uniqueID ?? (-1)));
		bool flag = !entry.Xml.StartsWith("DIFF:", StringComparison.Ordinal);
		bool flag2 = flag && entry.Xml.Length <= 65536;
		int? prevLevel = null;
		MonolithLevelDef prevLevelDef = null;
		if (component is GameComponent_Anomaly gameComponent_Anomaly)
		{
			prevLevel = gameComponent_Anomaly.Level;
			prevLevelDef = gameComponent_Anomaly.LevelDef;
		}
		List<ExposableDiffSession.GlobalCompSnap> list = UniversalConfigDialogRelay.OpenComponentSnapshots(entry.Scope, mapId, entry.TypeFullName, component);
		if (list != null)
		{
			string mergedXml = entry.Xml;
			string xml;
			if (!flag)
			{
				string filteredDiffXml = entry.Xml.Substring("DIFF:".Length);
				if (!LocalUiScribeFilter.StripLocalUiFieldsFromDiff(filteredDiffXml, out filteredDiffXml))
				{
					return false;
				}
				if (!ThingScribeSerializer.TryMergeExposableTopLevelDiff(list[list.Count - 1].BeforeXml, filteredDiffXml, out mergedXml))
				{
					return false;
				}
			}
			else if (ThingScribeSerializer.TrySerializeExposable(component, out xml))
			{
				mergedXml = LocalUiScribeFilter.PreserveRecipientLocalUiFields(mergedXml, xml);
			}
			if (UniversalConfigDialogRelay.RebaseComponentWindows(list, mergedXml, map))
			{
				AppliedModComponentFingerprints.Remove(component);
				NotifyAnomalyMonolithMeshIfChanged(component, prevLevel, prevLevelDef);
				return true;
			}
			return false;
		}
		if (!flag && !FinalizeInitMutatesDynamicDefs(component.GetType()))
		{
		 string rawFastDiff = entry.Xml.Substring("DIFF:".Length);
		 if (LocalUiScribeFilter.StripLocalUiFieldsFromDiff(rawFastDiff, out string cleanFastDiff) &&
		 SectorIntegrityReconciler.TryApplyScalarOnlyExposableDiff(component, cleanFastDiff))
		 {
		  if (AppliedModComponentFingerprints.TryGetValue(component, out AppliedModComponentFingerprint? prevFp) &&
		     !string.IsNullOrEmpty(prevFp.RemoteXml) &&
		     prevFp.RemoteXml.Length <= 65536 &&
		      ThingScribeSerializer.TryMergeExposableTopLevelDiff(prevFp.RemoteXml, cleanFastDiff, out string mergedRemoteXml) &&
		      ThingScribeSerializer.TrySerializeExposable(component, out string postFastDiffLocalXml))
		  {
		   string cleanRemote = LocalUiScribeFilter.StripLocalUiFields(mergedRemoteXml);
		   string cleanLocal = LocalUiScribeFilter.StripLocalUiFields(postFastDiffLocalXml);
		  AppliedModComponentFingerprints.Remove(component);
		 AppliedModComponentFingerprints.Add(component, new AppliedModComponentFingerprint(
		  ComputeModComponentXmlHash(cleanRemote),
		 ComputeModComponentXmlHash(cleanLocal),
		  cleanRemote));
		}
		else
		{
		 AppliedModComponentFingerprints.Remove(component);
		}
		NotifyAnomalyMonolithMeshIfChanged(component, prevLevel, prevLevelDef);
		return true;
		}
		}
		string? preSerializedLocalXml = null;
		if (flag2 && ThingScribeSerializer.TrySerializeExposable(component, out string xml2))
			{
			preSerializedLocalXml = xml2;
		string text = LocalUiScribeFilter.StripLocalUiFields(xml2);
		string text2 = LocalUiScribeFilter.StripLocalUiFields(entry.Xml);
		if (string.Equals(text, text2, StringComparison.Ordinal))
		{
		  return true;
		}
		 string b = ComputeModComponentXmlHash(text2);
		 string b2 = ComputeModComponentXmlHash(text);
		bool hasPrevFp = AppliedModComponentFingerprints.TryGetValue(component, out AppliedModComponentFingerprint? value);
		if (hasPrevFp && value != null && string.Equals(value.RemoteHash, b, StringComparison.Ordinal) && string.Equals(value.LocalHash, b2, StringComparison.Ordinal))
		{
		return true;
		}
		if (!FinalizeInitMutatesDynamicDefs(component.GetType()))
		{
		  // Prefer diffing previous Host baseline XML -> new Host baseline XML when Client's local hash still matches
					// the last applied state, so steady-state PostLoadInit normalizations (e.g. Host null cache vs Client initialized cache)
					// cancel out and never force a 60s full Scribe reload + PostLoadInit warning when only scalar fields ticked.
					string diffBaseXml = hasPrevFp && value != null &&
					                     !string.IsNullOrEmpty(value.RemoteXml) &&
					                     string.Equals(value.LocalHash, b2, StringComparison.Ordinal)
						? value.RemoteXml
						: text;
					if (ThingScribeSerializer.TryBuildSnapshotDiff(diffBaseXml, text2, out string fullDeltaXml) &&
					    SectorIntegrityReconciler.TryApplyScalarOnlyExposableDiff(component, fullDeltaXml))
					{
						if (ThingScribeSerializer.TrySerializeExposable(component, out string postScalarXml))
						{
							string cleanLocalAfter = LocalUiScribeFilter.StripLocalUiFields(postScalarXml);
							AppliedModComponentFingerprints.Remove(component);
							AppliedModComponentFingerprints.Add(component, new AppliedModComponentFingerprint(
								b,
								ComputeModComponentXmlHash(cleanLocalAfter),
								text2));
						}
						else
						{
							AppliedModComponentFingerprints.Remove(component);
						}
						NotifyAnomalyMonolithMeshIfChanged(component, prevLevel, prevLevelDef);
						return true;
					}
				}
			}
			if (!TryResolveComponentChange(component, entry.Xml, out string resolvedXml, out bool unchanged, preSerializedLocalXml))
			return unchanged;
			if (TryRefreshModComponentPreservingGizmos(component, resolvedXml, map))
			{
				NotifyAnomalyMonolithMeshIfChanged(component, prevLevel, prevLevelDef);
				if (flag2 && ThingScribeSerializer.TrySerializeExposable(component, out string xml3))
				{
					string cleanRemoteFull = LocalUiScribeFilter.StripLocalUiFields(entry.Xml);
					AppliedModComponentFingerprints.Remove(component);
					AppliedModComponentFingerprints.Add(component, new AppliedModComponentFingerprint(
						ComputeModComponentXmlHash(cleanRemoteFull),
						ComputeModComponentXmlHash(LocalUiScribeFilter.StripLocalUiFields(xml3)),
						cleanRemoteFull));
				}
				return true;
			}
		return false;
	}

	private static void NotifyAnomalyMonolithMeshIfChanged(IExposable component, int? prevLevel, MonolithLevelDef? prevLevelDef)
	{
		if (component is GameComponent_Anomaly { Level: var level } gameComponent_Anomaly && (level != prevLevel || gameComponent_Anomaly.LevelDef != prevLevelDef))
		{
			Building_VoidMonolith monolith = gameComponent_Anomaly.monolith;
			if (monolith != null && monolith.Spawned && monolith.Map != null)
			{
				monolith.Map.mapDrawer?.MapMeshDirty(monolith.Position, MapMeshFlagDefOf.Things);
			}
		}
	}

	private static bool ApplyModComponentsBundle(string payload, Map? targetMap, out bool unavailable)
	{
		unavailable = false;
		if (!SyncWireCodec.TryUnpackModComponentsXml(payload, out List<ModComponentStateEntry> entries))
		{
			return false;
		}
		bool ok = true;
		for (int i = 0; i < entries.Count; i++)
		{
			ModComponentStateEntry entry = entries[i];
			switch (entry.Scope)
			{
			case 0:
			case 1:
			case 2:
			{
				IExposable exposable = ComponentIdentity.ResolveModComponent(entry.Scope, targetMap, entry.TypeFullName);
				if (exposable != null)
				{
					ok &= ApplyComponentRecord(entry, exposable, targetMap);
				}
				else unavailable = true;
				break;
			}
			case 3:
				if (string.Equals(entry.TypeFullName, "__RimCoop.PassiveModHudWindows__", StringComparison.Ordinal))
				{
					ReconcilePassiveModHudWindows(entry.Xml);
				}
				else ok = false;
				break;
			default:
				ok = false;
				break;
			}
		}
		return ok;
	}

	internal static void ReconcilePassiveModHudWindows(string? payload)
	{
		WindowStack windowStack = Find.WindowStack;
		if (windowStack == null)
		{
			return;
		}
		HashSet<string> desired = new HashSet<string>(StringComparer.Ordinal);
		if (!string.IsNullOrWhiteSpace(payload))
		{
			string[] array = payload.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
			for (int i = 0; i < array.Length; i++)
			{
				if (!string.Equals(array[i], "<none/>", StringComparison.Ordinal))
				{
					desired.Add(array[i]);
				}
			}
		}
		if (ClientDismissedPassiveHudTypes.Count > 0)
		{
			ClientDismissedPassiveHudTypes.RemoveWhere((string key) => !desired.Contains(key));
		}
		if (SyncedPassiveModHudWindows.Count > 0)
		{
			List<string> list = null;
			List<string> list2 = null;
			foreach (KeyValuePair<string, Window> syncedPassiveModHudWindow in SyncedPassiveModHudWindows)
			{
				if (!desired.Contains(syncedPassiveModHudWindow.Key))
				{
					if (list == null)
					{
						list = new List<string>(2);
					}
					list.Add(syncedPassiveModHudWindow.Key);
				}
				else if (syncedPassiveModHudWindow.Value == null || !windowStack.IsOpen(syncedPassiveModHudWindow.Value))
				{
					if (list2 == null)
					{
						list2 = new List<string>(2);
					}
					list2.Add(syncedPassiveModHudWindow.Key);
				}
			}
			if (list2 != null)
			{
				for (int num = 0; num < list2.Count; num++)
				{
					string text = list2[num];
					SyncedPassiveModHudWindows.Remove(text);
					ClientDismissedPassiveHudTypes.Add(text);
				}
			}
			if (list != null)
			{
				for (int num2 = 0; num2 < list.Count; num2++)
				{
					string text2 = list[num2];
					ClientDismissedPassiveHudTypes.Remove(text2);
					if (!SyncedPassiveModHudWindows.TryGetValue(text2, out Window oldWin))
					{
						continue;
					}
					SyncedPassiveModHudWindows.Remove(text2);
					if (oldWin != null && windowStack.IsOpen(oldWin))
					{
						MirrorSyncRuntime.RunAsRemoteApply(delegate
						{
							windowStack.TryRemove(oldWin, doCloseSound: false);
						});
					}
				}
			}
		}
		foreach (string typeFullName in desired)
		{
			if (FaultedPassiveModHudTypes.Contains(typeFullName) || ClientDismissedPassiveHudTypes.Contains(typeFullName) || SyncedPassiveModHudWindows.ContainsKey(typeFullName))
			{
				continue;
			}
			Type hudType = ThingScribeSerializer.ResolveTypeInLoadedAssemblies(typeFullName);
			if (hudType == null || hudType.IsAbstract || !typeof(Window).IsAssignableFrom(hudType) || !ThingScribeSerializer.IsNonCoreModType(hudType))
			{
				continue;
			}
			bool flag = false;
			IList<Window> windows = windowStack.Windows;
			if (windows != null)
			{
				for (int num3 = 0; num3 < windows.Count; num3++)
				{
					if (windows[num3]?.GetType() == hudType)
					{
						flag = true;
						break;
					}
				}
			}
			if (flag)
			{
				continue;
			}
			try
			{
				MirrorClientPatches.RunWithinMirrorModComponentScope(delegate
				{
					object obj = Activator.CreateInstance(hudType, nonPublic: true);
					Window created = obj as Window;
					if (created != null && HostSyncPublisher.IsPassiveModHudWindow(created))
					{
						MirrorSyncRuntime.RunAsRemoteApply(delegate
						{
							windowStack.Add(created);
						});
						SyncedPassiveModHudWindows[typeFullName] = created;
					}
				});
			}
			catch (Exception ex)
			{
				FaultedPassiveModHudTypes.Add(typeFullName);
				Log.Warning($"[RimCoop.Sync.Client] Disabled passive Mod HUD mirror for '{typeFullName}' after instantiation fault: {ex.GetType().Name}: {ex.Message}");
			}
		}
	}

	private static void ClearSyncedPassiveModHudWindows()
	{
		if (SyncedPassiveModHudWindows.Count == 0)
		{
			return;
		}
		WindowStack windowStack = Find.WindowStack;
		if (windowStack != null)
		{
			foreach (KeyValuePair<string, Window> syncedPassiveModHudWindow in SyncedPassiveModHudWindows)
			{
				if (syncedPassiveModHudWindow.Value != null && windowStack.IsOpen(syncedPassiveModHudWindow.Value))
				{
					try
					{
						windowStack.TryRemove(syncedPassiveModHudWindow.Value, doCloseSound: false);
					}
					catch (Exception ex)
					{
						SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch12", ex, null, 10000L);
					}
				}
			}
		}
		SyncedPassiveModHudWindows.Clear();
	}

	internal static void ReconcileStorageGroupMembers(Map? map)
	{
		if (map?.storageGroups?.StorageGroupsForReading == null)
		{
			return;
		}
		List<StorageGroup> storageGroupsForReading = map.storageGroups.StorageGroupsForReading;
		Dictionary<IStorageGroupMember, StorageGroup> dictionary = new Dictionary<IStorageGroupMember, StorageGroup>();
		for (int i = 0; i < storageGroupsForReading.Count; i++)
		{
			StorageGroup storageGroup = storageGroupsForReading[i];
			if (storageGroup?.members == null)
			{
				continue;
			}
			for (int num = storageGroup.members.Count - 1; num >= 0; num--)
			{
				IStorageGroupMember storageGroupMember = storageGroup.members[num];
				if (storageGroupMember == null)
				{
					storageGroup.members.RemoveAt(num);
				}
				else
				{
					dictionary[storageGroupMember] = storageGroup;
				}
			}
		}
		ReconcileCandidateList(map.listerBuildings?.allBuildingsColonist, dictionary);
		ReconcileCandidateList(map.listerThings?.ThingsInGroup(ThingRequestGroup.Blueprint), dictionary);
		ReconcileCandidateList(map.listerThings?.ThingsInGroup(ThingRequestGroup.BuildingFrame), dictionary);
		foreach (KeyValuePair<IStorageGroupMember, StorageGroup> item in dictionary)
		{
			if (item.Key.Group != item.Value)
			{
				item.Key.Group = item.Value;
				if (item.Key is IStoreSettingsParent storeSettingsParent)
				{
					storeSettingsParent.Notify_SettingsChanged();
				}
			}
		}
		static void ReconcileCandidateList(IList? list, Dictionary<IStorageGroupMember, StorageGroup> expectedMap)
		{
			if (list != null)
			{
				for (int j = 0; j < list.Count; j++)
				{
					if (list[j] is IStorageGroupMember storageGroupMember2)
					{
						expectedMap.TryGetValue(storageGroupMember2, out StorageGroup value);
						if (storageGroupMember2.Group != value)
						{
							storageGroupMember2.Group = value;
							if (storageGroupMember2 is IStoreSettingsParent storeSettingsParent2)
							{
								storeSettingsParent2.Notify_SettingsChanged();
							}
						}
					}
				}
			}
		}
	}

	private static string GetBillMatchKey(Bill bill)
	{
		if (bill.recipe != null)
		{
			return bill.GetUniqueLoadID();
		}
		int value = ((BillLoadIdField?.GetValue(bill) is int num) ? num : (-1));
		return $"Bill_null_{value}";
	}

	internal static int ReconcileOpenBillDialogs(IBillGiver? giver, IList<Window>? windowsOverride = null)
	{
		List<Bill> list = giver?.BillStack?.Bills;
		if (giver == null || list == null)
		{
			return 0;
		}
		IList<Window> list2 = windowsOverride ?? Find.WindowStack?.Windows;
		if (list2 == null || list2.Count == 0)
		{
			return 0;
		}
		Dictionary<string, Bill> dictionary = new Dictionary<string, Bill>(list.Count, StringComparer.Ordinal);
		for (int i = 0; i < list.Count; i++)
		{
			Bill bill = list[i];
			if (bill != null)
			{
				dictionary[GetBillMatchKey(bill)] = bill;
			}
		}
		int num = 0;
		List<Window> list3 = new List<Window>(list2);
		for (int j = 0; j < list3.Count; j++)
		{
			Window window = list3[j];
			if (window is Dialog_BillConfig dialog_BillConfig && DialogBillConfigBillField?.GetValue(dialog_BillConfig) is Bill_Production bill_Production && bill_Production.billStack == giver.BillStack)
			{
				string billMatchKey = GetBillMatchKey(bill_Production);
				if (dictionary.TryGetValue(billMatchKey, out var value) && value is Bill_Production bill_Production2)
				{
					if (bill_Production != bill_Production2)
					{
						DialogBillConfigBillField.SetValue(dialog_BillConfig, bill_Production2);
						num++;
					}
				}
				else
				{
					if (windowsOverride != null)
					{
						windowsOverride.Remove(dialog_BillConfig);
					}
					else
					{
						dialog_BillConfig.Close(doCloseSound: false);
					}
					num++;
				}
			}
			else
			{
				if (!(window is Dialog_RenameBill dialog_RenameBill) || !(DialogRenameBillField?.GetValue(dialog_RenameBill) is Bill_Production bill_Production3) || bill_Production3.billStack != giver.BillStack)
				{
					continue;
				}
				string billMatchKey2 = GetBillMatchKey(bill_Production3);
				if (dictionary.TryGetValue(billMatchKey2, out var value2) && value2 is Bill_Production bill_Production4)
				{
					if (bill_Production3 != bill_Production4)
					{
						DialogRenameBillField.SetValue(dialog_RenameBill, bill_Production4);
						num++;
					}
				}
				else
				{
					if (windowsOverride != null)
					{
						windowsOverride.Remove(dialog_RenameBill);
					}
					else
					{
						dialog_RenameBill.Close(doCloseSound: false);
					}
					num++;
				}
			}
		}
		return num;
	}

	internal static int ReconcileOpenAreaUi(Map? map, Dictionary<int, Area> byId, IList<Window>? windowsOverride = null)
	{
		if (map == null)
		{
			return 0;
		}
		int num = 0;
		Area selectedArea = Designator_AreaAllowed.selectedArea;
		if (selectedArea != null && selectedArea.Map == map)
		{
			if (byId.TryGetValue(selectedArea.ID, out Area value))
			{
				if (selectedArea != value)
				{
					Designator_AreaAllowed.selectedArea = value;
					num++;
				}
			}
			else
			{
				Designator_AreaAllowed.selectedArea = null;
				num++;
			}
		}
		IList<Window> list = windowsOverride ?? Find.WindowStack?.Windows;
		if (list == null || list.Count == 0)
		{
			return num;
		}
		List<Window> list2 = new List<Window>(list);
		for (int i = 0; i < list2.Count; i++)
		{
			Window window = list2[i];
			if (window is Dialog_AllowedAreaColorPicker dialog_AllowedAreaColorPicker && DialogAreaColorPickerField?.GetValue(dialog_AllowedAreaColorPicker) is Area area && area.Map == map)
			{
				if (byId.TryGetValue(area.ID, out Area value2))
				{
					if (area != value2)
					{
						DialogAreaColorPickerField.SetValue(dialog_AllowedAreaColorPicker, value2);
						num++;
					}
				}
				else
				{
					if (windowsOverride != null)
					{
						windowsOverride.Remove(dialog_AllowedAreaColorPicker);
					}
					else
					{
						dialog_AllowedAreaColorPicker.Close(doCloseSound: false);
					}
					num++;
				}
			}
			else
			{
				if (!(window is Dialog_RenameArea dialog_RenameArea) || !(DialogRenameAreaField?.GetValue(dialog_RenameArea) is Area area2) || area2.Map != map)
				{
					continue;
				}
				if (byId.TryGetValue(area2.ID, out Area value3))
				{
					if (area2 != value3)
					{
						DialogRenameAreaField.SetValue(dialog_RenameArea, value3);
						num++;
					}
				}
				else
				{
					if (windowsOverride != null)
					{
						windowsOverride.Remove(dialog_RenameArea);
					}
					else
					{
						dialog_RenameArea.Close(doCloseSound: false);
					}
					num++;
				}
			}
		}
		return num;
	}

	internal static int ReconcileOpenPolicyDialogs<T>(Dictionary<int, T> byId, FieldInfo? policyIntField, IList<Window>? windowsOverride = null) where T : Policy
	{
		IList<Window> list = windowsOverride ?? Find.WindowStack?.Windows;
		if (list == null || list.Count == 0)
		{
			return 0;
		}
		int num = 0;
		List<Window> list2 = new List<Window>(list);
		for (int i = 0; i < list2.Count; i++)
		{
			Window window = list2[i];
			if (window is Dialog_ManagePolicies<T> obj && policyIntField != null)
			{
				if (!(policyIntField.GetValue(obj) is T val))
				{
					continue;
				}
				if (byId.TryGetValue(val.id, out T value))
				{
					if (val != value)
					{
						policyIntField.SetValue(obj, value);
						num++;
					}
				}
				else
				{
					policyIntField.SetValue(obj, null);
					num++;
				}
			}
			else
			{
				if (!(window is Dialog_RenamePolicy dialog_RenamePolicy) || !(DialogRenamePolicyField?.GetValue(dialog_RenamePolicy) is T val2))
				{
					continue;
				}
				if (byId.TryGetValue(val2.id, out T value2))
				{
					if (val2 != value2)
					{
						DialogRenamePolicyField.SetValue(dialog_RenamePolicy, value2);
						num++;
					}
				}
				else
				{
					if (windowsOverride != null)
					{
						windowsOverride.Remove(dialog_RenamePolicy);
					}
					else
					{
						dialog_RenamePolicy.Close(doCloseSound: false);
					}
					num++;
				}
			}
		}
		return num;
	}

	internal static int ReconcilePawnAreaReferences(Map? map)
	{
		List<Area> list = map?.areaManager?.AllAreas;
		if (map == null || list == null)
		{
			return 0;
		}
		int num = 0;
		num += ReconcilePawnAreaReferences(map, map.mapPawns?.AllPawns);
		num += ReconcilePawnAreaReferences(map, Find.WorldPawns?.AllPawnsAlive);
		Dictionary<int, Area> dictionary = new Dictionary<int, Area>(list.Count);
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i] != null)
			{
				dictionary[list[i].ID] = list[i];
			}
		}
		return num + ReconcileOpenAreaUi(map, dictionary);
	}

	internal static int ReconcilePawnAreaReferences(Map? map, IList<Pawn>? pawns)
	{
		List<Area> list = map?.areaManager?.AllAreas;
		if (map == null || list == null || pawns == null || pawns.Count == 0)
		{
			return 0;
		}
		Dictionary<int, Area> byId = new Dictionary<int, Area>(list.Count);
		for (int i = 0; i < list.Count; i++)
		{
			Area area = list[i];
			if (area != null)
			{
				byId[area.ID] = area;
			}
		}
		int rebound = 0;
		MirrorSyncRuntime.RunAsRemoteApply(delegate
		{
			for (int j = 0; j < pawns.Count; j++)
			{
				Pawn_PlayerSettings pawn_PlayerSettings = pawns[j]?.playerSettings;
				if (pawn_PlayerSettings != null && PlayerSettingsAllowedAreasField?.GetValue(pawn_PlayerSettings) is Dictionary<Map, Area> dictionary && dictionary.TryGetValue(map, out var value) && value != null)
				{
					if (byId.TryGetValue(value.ID, out Area value2))
					{
						if (value != value2)
						{
							dictionary[map] = value2;
							rebound++;
						}
					}
					else
					{
						dictionary.Remove(map);
						rebound++;
					}
				}
			}
		});
		return rebound;
	}

	internal static int ReconcilePawnPolicyReferences(string policyKind)
	{
		Game game = Current.Game;
		if (game == null || string.IsNullOrEmpty(policyKind))
		{
			return 0;
		}
		int rebound = 0;
		HashSet<Pawn> seen = new HashSet<Pawn>(ReferenceEqualityComparer.Instance);
		MirrorSyncRuntime.RunAsRemoteApply(delegate
		{
			switch (policyKind)
			{
			case "apparel":
			{
				List<ApparelPolicy> list2 = game.outfitDatabase?.AllOutfits;
				if (list2 != null)
				{
					Dictionary<int, ApparelPolicy> byId2 = new Dictionary<int, ApparelPolicy>(list2.Count);
					for (int num = 0; num < list2.Count; num++)
					{
						if (list2[num] != null)
						{
							byId2[list2[num].id] = list2[num];
						}
					}
					ApparelPolicy fallback2 = game.outfitDatabase.DefaultOutfit();
					VisitPawns(delegate(Pawn p)
					{
						ApparelPolicy apparelPolicy = p.outfits?.CurrentApparelPolicy;
						if (apparelPolicy != null)
						{
							if (byId2.TryGetValue(apparelPolicy.id, out ApparelPolicy value))
							{
								if (apparelPolicy != value)
								{
									p.outfits.CurrentApparelPolicy = value;
									int num4 = rebound;
									rebound = num4 + 1;
								}
							}
							else if (fallback2 != null && apparelPolicy != fallback2)
							{
								p.outfits.CurrentApparelPolicy = fallback2;
								int num4 = rebound;
								rebound = num4 + 1;
							}
						}
					});
					rebound += ReconcileOpenPolicyDialogs(byId2, DialogManageApparelPolicyField);
				}
				break;
			}
			case "food":
			{
				List<FoodPolicy> list3 = game.foodRestrictionDatabase?.AllFoodRestrictions;
				if (list3 != null)
				{
					Dictionary<int, FoodPolicy> byId3 = new Dictionary<int, FoodPolicy>(list3.Count);
					for (int num2 = 0; num2 < list3.Count; num2++)
					{
						if (list3[num2] != null)
						{
							byId3[list3[num2].id] = list3[num2];
						}
					}
					FoodPolicy fallback3 = game.foodRestrictionDatabase.DefaultFoodRestriction();
					VisitPawns(delegate(Pawn p)
					{
						FoodPolicy foodPolicy = p.foodRestriction?.CurrentFoodPolicy;
						if (foodPolicy != null)
						{
							if (byId3.TryGetValue(foodPolicy.id, out FoodPolicy value))
							{
								if (foodPolicy != value)
								{
									p.foodRestriction.CurrentFoodPolicy = value;
									int num4 = rebound;
									rebound = num4 + 1;
								}
							}
							else if (fallback3 != null && foodPolicy != fallback3)
							{
								p.foodRestriction.CurrentFoodPolicy = fallback3;
								int num4 = rebound;
								rebound = num4 + 1;
							}
						}
					});
					rebound += ReconcileOpenPolicyDialogs(byId3, DialogManageFoodPolicyField);
				}
				break;
			}
			case "drug":
			{
				List<DrugPolicy> list4 = game.drugPolicyDatabase?.AllPolicies;
				if (list4 != null)
				{
					Dictionary<int, DrugPolicy> byId4 = new Dictionary<int, DrugPolicy>(list4.Count);
					for (int num3 = 0; num3 < list4.Count; num3++)
					{
						if (list4[num3] != null)
						{
							byId4[list4[num3].id] = list4[num3];
						}
					}
					DrugPolicy fallback4 = game.drugPolicyDatabase.DefaultDrugPolicy();
					VisitPawns(delegate(Pawn p)
					{
						DrugPolicy drugPolicy = p.drugs?.CurrentPolicy;
						if (drugPolicy != null)
						{
							if (byId4.TryGetValue(drugPolicy.id, out DrugPolicy value))
							{
								if (drugPolicy != value)
								{
									p.drugs.CurrentPolicy = value;
									int num4 = rebound;
									rebound = num4 + 1;
								}
							}
							else if (fallback4 != null && drugPolicy != fallback4)
							{
								p.drugs.CurrentPolicy = fallback4;
								int num4 = rebound;
								rebound = num4 + 1;
							}
						}
					});
					rebound += ReconcileOpenPolicyDialogs(byId4, DialogManageDrugPolicyField);
				}
				break;
			}
			case "reading":
			{
				List<ReadingPolicy> list = game.readingPolicyDatabase?.AllReadingPolicies;
				if (list != null)
				{
					Dictionary<int, ReadingPolicy> byId = new Dictionary<int, ReadingPolicy>(list.Count);
					for (int i = 0; i < list.Count; i++)
					{
						if (list[i] != null)
						{
							byId[list[i].id] = list[i];
						}
					}
					ReadingPolicy fallback = game.readingPolicyDatabase.DefaultReadingPolicy();
					VisitPawns(delegate(Pawn p)
					{
						ReadingPolicy readingPolicy = p.reading?.CurrentPolicy;
						if (readingPolicy != null)
						{
							if (byId.TryGetValue(readingPolicy.id, out ReadingPolicy value))
							{
								if (readingPolicy != value)
								{
									p.reading.CurrentPolicy = value;
									int num4 = rebound;
									rebound = num4 + 1;
								}
							}
							else if (fallback != null && readingPolicy != fallback)
							{
								p.reading.CurrentPolicy = fallback;
								int num4 = rebound;
								rebound = num4 + 1;
							}
						}
					});
					rebound += ReconcileOpenPolicyDialogs(byId, DialogManageReadingPolicyField);
				}
				break;
			}
			}
		});
		return rebound;
		void VisitPawns(Action<Pawn> visitor)
		{
			List<Map> maps = game.Maps;
			if (maps != null)
			{
				for (int i = 0; i < maps.Count; i++)
				{
					List<Pawn> list = maps[i]?.mapPawns?.AllPawns;
					if (list != null)
					{
						for (int j = 0; j < list.Count; j++)
						{
							Pawn pawn = list[j];
							if (pawn != null && seen.Add(pawn))
							{
								visitor(pawn);
							}
						}
					}
				}
			}
			List<Pawn> list2 = Find.WorldPawns?.AllPawnsAlive;
			if (list2 != null)
			{
				for (int k = 0; k < list2.Count; k++)
				{
					Pawn pawn2 = list2[k];
					if (pawn2 != null && seen.Add(pawn2))
					{
						visitor(pawn2);
					}
				}
			}
		}
	}

	internal static bool TryRefreshIdeoManagerInPlace(string xml, Map? targetMap, bool isHost)
	{
		IdeoManager ideoManager = Find.IdeoManager;
		if (ideoManager == null || string.IsNullOrEmpty(xml))
		{
			return false;
		}
		Dictionary<int, List<Pawn>> dictionary = new Dictionary<int, List<Pawn>>();
		Dictionary<int, Precept_Relic> dictionary2 = new Dictionary<int, Precept_Relic>();
		List<Ideo> ideosListForReading = ideoManager.IdeosListForReading;
		if (ideosListForReading != null)
		{
			for (int i = 0; i < ideosListForReading.Count; i++)
			{
				List<Precept> list = ideosListForReading[i]?.PreceptsListForReading;
				if (list == null)
				{
					continue;
				}
				for (int j = 0; j < list.Count; j++)
				{
					if (list[j] is Precept_Role precept_Role)
					{
						List<Pawn> list2 = new List<Pawn>();
						foreach (Pawn item in precept_Role.ChosenPawns())
						{
							if (item != null)
							{
								list2.Add(item);
							}
						}
						if (list2.Count > 0)
						{
							dictionary[precept_Role.Id] = list2;
						}
					}
					else if (list[j] is Precept_Relic precept_Relic)
					{
						dictionary2[precept_Relic.Id] = precept_Relic;
					}
				}
			}
		}
		if (!ThingScribeSerializer.TryRefreshExposableInPlace(ideoManager, xml, targetMap))
		{
			return false;
		}
		ReconcileIdeoReferences(ideoManager, isHost);
		HashSet<int> hashSet = new HashSet<int>();
		List<Ideo> ideosListForReading2 = ideoManager.IdeosListForReading;
		if (ideosListForReading2 != null)
		{
			for (int k = 0; k < ideosListForReading2.Count; k++)
			{
				Ideo ideo = ideosListForReading2[k];
				if (ideo == null)
				{
					continue;
				}
				List<Precept> preceptsListForReading = ideo.PreceptsListForReading;
				if (preceptsListForReading != null)
				{
					for (int l = 0; l < preceptsListForReading.Count; l++)
					{
						if (preceptsListForReading[l] != null)
						{
							hashSet.Add(preceptsListForReading[l].Id);
						}
					}
				}
				ideo.style?.ResetStylesForThingDef();
				ideo.RecachePossibleBuildables();
				ThingScribeSerializer.TryRecacheIdeoBelieverCount(ideo, isHost);
			}
		}
		foreach (KeyValuePair<int, List<Pawn>> item2 in dictionary)
		{
			if (hashSet.Contains(item2.Key))
			{
				continue;
			}
			for (int m = 0; m < item2.Value.Count; m++)
			{
				try
				{
					item2.Value[m].Notify_DisabledWorkTypesChanged();
				}
				catch (Exception ex)
				{
					SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch13", ex, null, 10000L);
				}
			}
		}
		if (isHost)
		{
			bool flag = false;
			foreach (KeyValuePair<int, Precept_Relic> item3 in dictionary2)
			{
				if (!hashSet.Contains(item3.Key))
				{
					try
					{
						item3.Value.Notify_RemovedByReforming();
					}
					catch (Exception ex2)
					{
						SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch14", ex2, null, 10000L);
					}
					flag = true;
				}
			}
			if (flag)
			{
				try
				{
					MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.Quests);
				}
				catch (Exception ex3)
				{
					SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch15", ex3, null, 10000L);
				}
			}
		}
		List<Map> list3 = Current.Game?.Maps;
		if (list3 != null)
		{
			for (int n = 0; n < list3.Count; n++)
			{
				Map map = list3[n];
				IReadOnlyList<Pawn> readOnlyList = map?.mapPawns?.AllPawnsSpawned;
				if (readOnlyList != null)
				{
					for (int num = 0; num < readOnlyList.Count; num++)
					{
						Pawn pawn = readOnlyList[num];
						if (pawn != null)
						{
							RaceProperties raceProps = pawn.RaceProps;
							if (raceProps != null && raceProps.Humanlike)
							{
								ThingScribeSerializer.RefreshSituationalThoughts(pawn);
							}
						}
					}
				}
				List<Thing> list4 = map?.listerThings?.AllThings;
				if (list4 == null || map == null)
				{
					continue;
				}
				for (int num2 = 0; num2 < list4.Count; num2++)
				{
					if (list4[num2] is ThingWithComps { Spawned: not false } thingWithComps && thingWithComps.GetComp<CompStyleable>() != null)
					{
						try
						{
							thingWithComps.DirtyMapMesh(map);
						}
						catch (Exception ex4)
						{
							SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch16", ex4, null, 10000L);
						}
					}
				}
			}
		}
		foreach (DesignationCategoryDef item4 in DefDatabase<DesignationCategoryDef>.AllDefsListForReading)
		{
			item4?.DirtyCache();
		}
		return true;
	}

	internal static void CollectWorldObjectHeldPawns(
		WorldObjectsHolder? holder,
		List<Pawn> destination,
		HashSet<Pawn>? seen = null) =>
		ThingScribeSerializer.CollectWorldObjectHeldPawns(holder, destination, seen);

	internal static int RebindSinglePawnIdeoReferences(Pawn? pawn, IdeoManager? im) =>
		ThingScribeSerializer.RebindSinglePawnIdeoReferences(pawn, im);

	internal static HashSet<int>? CollectReferencedRoleAndLeaderPawnIds(IdeoManager? im, FactionManager? fm)
	{
		HashSet<int>? ids = null;
		List<Ideo>? ideos = im?.IdeosListForReading;
		if (ideos != null)
		{
			for (int i = 0; i < ideos.Count; i++)
			{
				List<Precept>? precepts = ideos[i]?.PreceptsListForReading;
				if (precepts == null) continue;
				for (int j = 0; j < precepts.Count; j++)
				{
					if (precepts[j] is Precept_RoleSingle rs && rs.chosenPawn?.pawn != null)
					{
						(ids ??= new HashSet<int>()).Add(rs.chosenPawn.pawn.thingIDNumber);
					}
					else if (precepts[j] is Precept_RoleMulti rm)
					{
						if (rm.chosenPawns != null)
						{
							for (int k = 0; k < rm.chosenPawns.Count; k++)
							{
								if (rm.chosenPawns[k]?.pawn != null)
									(ids ??= new HashSet<int>()).Add(rm.chosenPawns[k].pawn.thingIDNumber);
							}
						}
						if (PreceptRoleMultiChosenPawnsCacheField?.GetValue(rm) is List<IdeoRoleInstance> cached)
						{
							for (int k = 0; k < cached.Count; k++)
							{
								if (cached[k]?.pawn != null)
									(ids ??= new HashSet<int>()).Add(cached[k].pawn.thingIDNumber);
							}
						}
					}
				}
			}
		}
		List<Faction>? factions = fm?.AllFactionsListForReading;
		if (factions != null)
		{
			for (int i = 0; i < factions.Count; i++)
			{
				if (factions[i]?.leader != null)
					(ids ??= new HashSet<int>()).Add(factions[i].leader.thingIDNumber);
			}
		}
		return ids;
	}

	internal static int ReconcileIdeoReferences(IdeoManager im, bool isHost)
	{
		List<Pawn> list = new List<Pawn>();
		HashSet<Pawn> hashSet = new HashSet<Pawn>(ReferenceEqualityComparer.Instance);
		List<Map> maps = Current.Game?.Maps;
		if (maps != null)
		{
			for (int i = 0; i < maps.Count; i++)
			{
				List<Pawn> list2 = maps[i]?.mapPawns?.AllPawns;
				if (list2 == null)
				{
					continue;
				}
				for (int j = 0; j < list2.Count; j++)
				{
					if (list2[j] != null && hashSet.Add(list2[j]))
					{
						list.Add(list2[j]);
					}
				}
			}
		}
		List<Pawn> list3 = Find.WorldPawns?.AllPawnsAliveOrDead;
		if (list3 != null)
		{
			for (int k = 0; k < list3.Count; k++)
			{
				if (list3[k] != null && hashSet.Add(list3[k]))
				{
					list.Add(list3[k]);
				}
			}
		}
		if (Current.Game?.World != null)
		{
			CollectWorldObjectHeldPawns(Find.WorldObjects, list, hashSet);
		}
		int rebound = ReconcileIdeoReferences(im, Find.FactionManager?.AllFactionsListForReading, list);
		List<Ideo> ideosListForReading = im.IdeosListForReading;
		if (ideosListForReading != null && maps != null)
		{
			Dictionary<int, Precept> preceptById = new Dictionary<int, Precept>();
			for (int l = 0; l < ideosListForReading.Count; l++)
			{
				List<Precept> list4 = ideosListForReading[l]?.PreceptsListForReading;
				if (list4 == null)
				{
					continue;
				}
				for (int m = 0; m < list4.Count; m++)
				{
					if (list4[m] != null)
					{
						preceptById[list4[m].Id] = list4[m];
					}
				}
			}
			MirrorSyncRuntime.RunAsRemoteApply(delegate
			{
				for (int n = 0; n < maps.Count; n++)
				{
					Map map = maps[n];
					List<Thing> list5 = map?.listerThings?.AllThings;
					if (list5 != null && CompStyleableSourcePreceptField != null)
					{
						for (int num = 0; num < list5.Count; num++)
						{
							if (list5[num] is ThingWithComps thingWithComps)
							{
								CompStyleable comp = thingWithComps.GetComp<CompStyleable>();
								if (comp != null && CompStyleableSourcePreceptField.GetValue(comp) is Precept_ThingStyle precept_ThingStyle)
								{
									if (preceptById.TryGetValue(precept_ThingStyle.Id, out Precept value) && value is Precept_ThingStyle precept_ThingStyle2)
									{
										if (precept_ThingStyle != precept_ThingStyle2)
										{
											CompStyleableSourcePreceptField.SetValue(comp, precept_ThingStyle2);
											rebound++;
										}
									}
									else
									{
										CompStyleableSourcePreceptField.SetValue(comp, null);
										rebound++;
									}
								}
							}
						}
					}
					if (isHost && map?.lordManager?.lords != null)
					{
						List<Lord> lords = map.lordManager.lords;
						for (int num2 = lords.Count - 1; num2 >= 0; num2--)
						{
							if (lords[num2]?.LordJob is LordJob_Ritual { Ritual: not null } lordJob_Ritual && !preceptById.ContainsKey(lordJob_Ritual.Ritual.Id))
							{
								lordJob_Ritual.Cancel();
							}
						}
					}
				}
			});
		}
		return rebound;
	}

	internal static int ReconcileIdeoReferences(IdeoManager? im, IList<Faction>? factions, IList<Pawn>? pawns, IList<Window>? windowsOverride = null)
	{
		List<Ideo> list = im?.IdeosListForReading;
		if (list == null || list.Count == 0)
		{
			return 0;
		}
		Dictionary<int, Ideo> ideoById = new Dictionary<int, Ideo>(list.Count);
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i] != null)
			{
				ideoById[list[i].id] = list[i];
			}
		}
		int rebound = 0;
		MirrorSyncRuntime.RunAsRemoteApply(delegate
		{
			if (factions != null)
			{
				for (int j = 0; j < factions.Count; j++)
				{
					FactionIdeosTracker factionIdeosTracker = factions[j]?.ideos;
					if (factionIdeosTracker != null)
					{
						if (FactionIdeosPrimaryField?.GetValue(factionIdeosTracker) is Ideo ideo && ideoById.TryGetValue(ideo.id, out Ideo value) && ideo != value)
						{
							FactionIdeosPrimaryField.SetValue(factionIdeosTracker, value);
							rebound++;
						}
						if (FactionIdeosMinorField?.GetValue(factionIdeosTracker) is List<Ideo> list2)
						{
							for (int num = list2.Count - 1; num >= 0; num--)
							{
								Ideo ideo2 = list2[num];
								if (ideo2 != null)
								{
									if (ideoById.TryGetValue(ideo2.id, out Ideo value2))
									{
										if (ideo2 != value2)
										{
											list2[num] = value2;
											rebound++;
										}
									}
									else
									{
										list2.RemoveAt(num);
										rebound++;
									}
								}
							}
						}
					}
				}
			}
			if (pawns != null)
			{
				for (int k = 0; k < pawns.Count; k++)
				{
					Pawn_IdeoTracker pawn_IdeoTracker = pawns[k]?.ideo;
					if (pawn_IdeoTracker != null)
					{
						if (PawnIdeoField?.GetValue(pawn_IdeoTracker) is Ideo ideo3 && ideoById.TryGetValue(ideo3.id, out Ideo value3) && ideo3 != value3)
						{
							PawnIdeoField.SetValue(pawn_IdeoTracker, value3);
							rebound++;
						}
						if (PawnPreviousIdeosField?.GetValue(pawn_IdeoTracker) is List<Ideo> list3)
						{
							for (int num2 = list3.Count - 1; num2 >= 0; num2--)
							{
								Ideo ideo4 = list3[num2];
								if (ideo4 != null)
								{
									if (ideoById.TryGetValue(ideo4.id, out Ideo value4))
									{
										if (ideo4 != value4)
										{
											list3[num2] = value4;
											rebound++;
										}
									}
									else
									{
										list3.RemoveAt(num2);
										rebound++;
									}
								}
							}
						}
						if (PawnBabyIdeoExposureField?.GetValue(pawn_IdeoTracker) is List<Pawn_IdeoTracker.IdeoExposureWeight> list4)
						{
							for (int num3 = list4.Count - 1; num3 >= 0; num3--)
							{
								Pawn_IdeoTracker.IdeoExposureWeight ideoExposureWeight = list4[num3];
								if (ideoExposureWeight?.ideo != null)
								{
									if (ideoById.TryGetValue(ideoExposureWeight.ideo.id, out Ideo value5))
									{
										if (ideoExposureWeight.ideo != value5)
										{
											ideoExposureWeight.ideo = value5;
											rebound++;
										}
									}
									else
									{
										list4.RemoveAt(num3);
										rebound++;
									}
								}
							}
						}
					}
				}
			}
			if (IdeoUIUtility.selected != null)
			{
				if (ideoById.TryGetValue(IdeoUIUtility.selected.id, out Ideo value6))
				{
					if (IdeoUIUtility.selected != value6)
					{
						IdeoUIUtility.selected = value6;
						rebound++;
					}
				}
				else
				{
					IdeoUIUtility.selected = null;
					rebound++;
				}
			}
			IList<Window> list5 = windowsOverride ?? Find.WindowStack?.Windows;
			if (list5 != null && list5.Count > 0)
			{
				List<Window> list6 = new List<Window>(list5);
				List<Ideo> list7 = null;
				for (int l = 0; l < list6.Count; l++)
				{
					if (list6[l] is Dialog_ReformIdeo obj && DialogReformIdeoNewIdeoField?.GetValue(obj) is Ideo item)
					{
						if (list7 == null)
						{
							list7 = new List<Ideo>(2);
						}
						list7.Add(item);
					}
				}
				for (int m = 0; m < list6.Count; m++)
				{
					Window window = list6[m];
					if (window is Dialog_ReformIdeo dialog_ReformIdeo && DialogReformIdeoField?.GetValue(dialog_ReformIdeo) is Ideo ideo5)
					{
						if (ideoById.TryGetValue(ideo5.id, out Ideo value7))
						{
							if (ideo5 != value7)
							{
								DialogReformIdeoField.SetValue(dialog_ReformIdeo, value7);
								rebound++;
							}
						}
						else
						{
							if (windowsOverride != null)
							{
								windowsOverride.Remove(dialog_ReformIdeo);
							}
							else
							{
								dialog_ReformIdeo.Close(doCloseSound: false);
							}
							rebound++;
						}
					}
					else if (window is Dialog_EditIdeoStyleItems dialog_EditIdeoStyleItems && DialogEditIdeoStyleItemsField?.GetValue(dialog_EditIdeoStyleItems) is Ideo ideo6)
					{
						bool flag = false;
						if (list7 != null)
						{
							for (int n = 0; n < list7.Count; n++)
							{
								if (list7[n] == ideo6)
								{
									flag = true;
									break;
								}
							}
						}
						if (!flag)
						{
							if (ideoById.TryGetValue(ideo6.id, out Ideo value8))
							{
								if (ideo6 != value8)
								{
									DialogEditIdeoStyleItemsField.SetValue(dialog_EditIdeoStyleItems, value8);
									rebound++;
								}
							}
							else if (!(DialogEditIdeoStyleItemsEditModeField?.GetValue(dialog_EditIdeoStyleItems) is IdeoEditMode ideoEditMode) || ideoEditMode == IdeoEditMode.None)
							{
								if (windowsOverride != null)
								{
									windowsOverride.Remove(dialog_EditIdeoStyleItems);
								}
								else
								{
									dialog_EditIdeoStyleItems.Close(doCloseSound: false);
								}
								rebound++;
							}
						}
					}
				}
			}
		});
		return rebound;
	}

	internal static bool RemoveDuplicatePawnOutsideTargetMap(Pawn incomingPawn, Map targetMap)
	{
		if (incomingPawn == null)
		{
			return false;
		}
		int thingIDNumber = incomingPawn.thingIDNumber;
		bool result = false;
		WorldPawns worldPawns = Find.WorldPawns;
		if (worldPawns != null)
		{
			List<Pawn> allPawnsAliveOrDead = worldPawns.AllPawnsAliveOrDead;
			if (allPawnsAliveOrDead != null && allPawnsAliveOrDead.Count > 0)
			{
				List<Pawn> list = null;
				for (int i = 0; i < allPawnsAliveOrDead.Count; i++)
				{
					Pawn pawn = allPawnsAliveOrDead[i];
					if (pawn != null && pawn.thingIDNumber == thingIDNumber)
					{
						if (pawn != incomingPawn)
						{
							result = true;
						}
						(list ?? (list = new List<Pawn>(2))).Add(pawn);
					}
				}
				if (list != null)
				{
					for (int j = 0; j < list.Count; j++)
					{
						worldPawns.RemovePawn(list[j]);
					}
				}
			}
		}
		List<Map> list2 = Current.Game?.Maps;
		if (list2 != null)
		{
			for (int k = 0; k < list2.Count; k++)
			{
				Map map = list2[k];
				if (map != null && map != targetMap && EntityLookup.FindThingOnMap(map, thingIDNumber) is Pawn pawn2 && pawn2 != incomingPawn && pawn2.Spawned)
				{
					result = true;
					pawn2.DeSpawn();
					ReconcileMapTooltipGiverList(map);
				}
			}
		}
		return result;
	}

	internal static int RebindReplacedPawnReferences(Pawn? replacementPawn)
	{
		if (replacementPawn == null)
		{
			return 0;
		}
		int targetId = replacementPawn.thingIDNumber;
		int rebound = 0;
		if (Current.Game?.World != null)
		{
			rebound += RebindSinglePawnIdeoReferences(replacementPawn, Find.IdeoManager);
		}
		List<Map> list = Current.Game?.Maps;
		if (list != null)
		{
			for (int i = 0; i < list.Count; i++)
			{
				Map map = list[i];
				if (map == null)
				{
					continue;
				}
				IReadOnlyList<Pawn> readOnlyList = map.mapPawns?.AllPawnsSpawned;
				if (readOnlyList != null)
				{
					for (int j = 0; j < readOnlyList.Count; j++)
					{
						RebindOnPawn(readOnlyList[j]);
					}
				}
				if (UnityData.IsInMainThread && map.mapPawns != null)
				{
					List<Pawn> allPawnsUnspawned = map.mapPawns.AllPawnsUnspawned;
					if (allPawnsUnspawned != null)
					{
						for (int k = 0; k < allPawnsUnspawned.Count; k++)
						{
							RebindOnPawn(allPawnsUnspawned[k]);
						}
					}
				}
				if (map.listerBuildings != null)
				{
					RebindBuildingAssignables(map.listerBuildings.allBuildingsColonist);
					RebindBuildingAssignables(map.listerBuildings.allBuildingsNonColonist);
				}
			}
		}
		List<Pawn>? list2 = Current.Game?.World != null ? Find.WorldPawns?.AllPawnsAliveOrDead : null;
		if (list2 != null)
		{
			for (int l = 0; l < list2.Count; l++)
			{
				RebindOnPawn(list2[l]);
			}
		}
		if (Current.Game?.World != null && Find.WorldObjects != null)
		{
			List<Pawn> worldObjPawns = new List<Pawn>();
			CollectWorldObjectHeldPawns(Find.WorldObjects, worldObjPawns);
			for (int w = 0; w < worldObjPawns.Count; w++)
			{
				RebindOnPawn(worldObjPawns[w]);
			}
		}
		rebound += ThingScribeSerializer.RebindPawnRoleAndLeaderReferences(replacementPawn);
		return rebound;
		void RebindBuildingAssignables(IReadOnlyList<Building>? buildings)
		{
			if (buildings != null)
			{
				for (int num2 = 0; num2 < buildings.Count; num2++)
				{
					Building building = buildings[num2];
					if (building?.AllComps != null)
					{
						CompAssignableToPawn comp = building.GetComp<CompAssignableToPawn>();
						if (comp != null)
						{
							RebindPawnList(CompAssignableAssignedPawnsField?.GetValue(comp) as List<Pawn>);
							RebindPawnList(CompAssignableUninstalledAssignedPawnsField?.GetValue(comp) as List<Pawn>);
						}
					}
				}
			}
		}
		void RebindOnPawn(Pawn? other)
		{
			if (other != null)
			{
				List<DirectPawnRelation> list5 = other.relations?.DirectRelations;
				if (list5 != null)
				{
					for (int num2 = 0; num2 < list5.Count; num2++)
					{
						DirectPawnRelation directPawnRelation = list5[num2];
						if (directPawnRelation?.otherPawn != null && directPawnRelation.otherPawn.thingIDNumber == targetId && directPawnRelation.otherPawn != replacementPawn)
						{
							directPawnRelation.otherPawn = replacementPawn;
							rebound++;
						}
					}
				}
				List<Thought_Memory> list6 = other.needs?.mood?.thoughts?.memories?.Memories;
				if (list6 != null)
				{
					for (int num3 = 0; num3 < list6.Count; num3++)
					{
						Thought_Memory thought_Memory = list6[num3];
						if (thought_Memory?.otherPawn != null && thought_Memory.otherPawn.thingIDNumber == targetId && thought_Memory.otherPawn != replacementPawn)
						{
							thought_Memory.otherPawn = replacementPawn;
							rebound++;
						}
					}
				}
				if (other.playerSettings != null && PawnPlayerSettingsMasterField?.GetValue(other.playerSettings) is Pawn pawn && pawn.thingIDNumber == targetId && pawn != replacementPawn)
				{
					PawnPlayerSettingsMasterField.SetValue(other.playerSettings, replacementPawn);
					rebound++;
				}
			}
		}
		void RebindPawnList(List<Pawn>? list5)
		{
			if (list5 != null)
			{
				for (int num2 = 0; num2 < list5.Count; num2++)
				{
					Pawn pawn = list5[num2];
					if (pawn != null && pawn.thingIDNumber == targetId && pawn != replacementPawn)
					{
						list5[num2] = replacementPawn;
						rebound++;
					}
				}
			}
		}
	}

	internal static int ReconcileOpenRenameZoneDialogs(ZoneManager? zm, IList<Window>? windowsOverride = null)
	{
		List<Zone> list = zm?.AllZones;
		if (zm == null || list == null)
		{
			return 0;
		}
		IList<Window> list2 = windowsOverride ?? Find.WindowStack?.Windows;
		if (list2 == null || list2.Count == 0)
		{
			return 0;
		}
		Dictionary<int, Zone> dictionary = new Dictionary<int, Zone>(list.Count);
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i] != null)
			{
				dictionary[list[i].ID] = list[i];
			}
		}
		int num = 0;
		List<Window> list3 = new List<Window>(list2);
		for (int j = 0; j < list3.Count; j++)
		{
			if (!(list3[j] is Dialog_RenameZone dialog_RenameZone) || !(DialogRenameZoneField?.GetValue(dialog_RenameZone) is Zone zone) || zone.zoneManager != zm)
			{
				continue;
			}
			if (dictionary.TryGetValue(zone.ID, out var value))
			{
				if (zone != value)
				{
					DialogRenameZoneField.SetValue(dialog_RenameZone, value);
					num++;
				}
			}
			else
			{
				if (windowsOverride != null)
				{
					windowsOverride.Remove(dialog_RenameZone);
				}
				else
				{
					dialog_RenameZone.Close(doCloseSound: false);
				}
				num++;
			}
		}
		return num;
	}

	internal static int ReconcileOpenRenameStorageGroupDialogs(Map? map, IList<Window>? windowsOverride = null)
	{
		List<StorageGroup> list = map?.storageGroups?.StorageGroupsForReading;
		if (map == null || list == null)
		{
			return 0;
		}
		IList<Window> list2 = windowsOverride ?? Find.WindowStack?.Windows;
		if (list2 == null || list2.Count == 0)
		{
			return 0;
		}
		Dictionary<string, StorageGroup> dictionary = new Dictionary<string, StorageGroup>(list.Count, StringComparer.Ordinal);
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i] != null)
			{
				dictionary[list[i].GetUniqueLoadID()] = list[i];
			}
		}
		int num = 0;
		List<Window> list3 = new List<Window>(list2);
		for (int j = 0; j < list3.Count; j++)
		{
			if (!(list3[j] is Dialog_RenameBuildingStorage dialog_RenameBuildingStorage) || !(DialogRenameStorageField?.GetValue(dialog_RenameBuildingStorage) is StorageGroup storageGroup) || storageGroup.Map != map)
			{
				continue;
			}
			if (dictionary.TryGetValue(storageGroup.GetUniqueLoadID(), out var value))
			{
				if (storageGroup != value)
				{
					DialogRenameStorageField.SetValue(dialog_RenameBuildingStorage, value);
					num++;
				}
			}
			else
			{
				if (windowsOverride != null)
				{
					windowsOverride.Remove(dialog_RenameBuildingStorage);
				}
				else
				{
					dialog_RenameBuildingStorage.Close(doCloseSound: false);
				}
				num++;
			}
		}
		return num;
	}

	internal static int ReconcileOpenRenamePlanDialogs(PlanManager? pm, IList<Window>? windowsOverride = null)
	{
		List<Plan> list = pm?.AllPlans;
		if (pm == null || list == null)
		{
			return 0;
		}
		IList<Window> list2 = windowsOverride ?? Find.WindowStack?.Windows;
		if (list2 == null || list2.Count == 0)
		{
			return 0;
		}
		Dictionary<string, Plan> dictionary = new Dictionary<string, Plan>(list.Count, StringComparer.Ordinal);
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i] != null)
			{
				dictionary[list[i].GetUniqueLoadID()] = list[i];
			}
		}
		int num = 0;
		List<Window> list3 = new List<Window>(list2);
		for (int j = 0; j < list3.Count; j++)
		{
			if (!(list3[j] is Dialog_RenameBuildingStorage dialog_RenameBuildingStorage) || !(DialogRenameStorageField?.GetValue(dialog_RenameBuildingStorage) is Plan plan) || plan.planManager != pm)
			{
				continue;
			}
			if (dictionary.TryGetValue(plan.GetUniqueLoadID(), out var value))
			{
				if (plan != value)
				{
					DialogRenameStorageField.SetValue(dialog_RenameBuildingStorage, value);
					num++;
				}
			}
			else
			{
				if (windowsOverride != null)
				{
					windowsOverride.Remove(dialog_RenameBuildingStorage);
				}
				else
				{
					dialog_RenameBuildingStorage.Close(doCloseSound: false);
				}
				num++;
			}
		}
		return num;
	}
}
