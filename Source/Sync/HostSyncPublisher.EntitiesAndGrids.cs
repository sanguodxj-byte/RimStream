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
/// HostSyncPublisher Thing spawn/refresh/despawn queues, mod & core dirty-state scanners, grid/designation/visual-event batching, and incremental Def catalogs.
/// </summary>
public sealed partial class HostSyncPublisher
{
	internal event Action<Thing, Map>? ThingRefreshedQueuedForTest;

	private readonly record struct CachedThingXmlEntry(string Xml, ulong Hash, int HostTick, long CapturedMs, short PosX, short PosZ, byte Rot4, int StackCount);

	public static bool IsSyncableThing(Thing? thing)
	{
		if (thing?.def != null && thing.def.HasThingIDNumber && thing.thingIDNumber >= 0 && !(thing is Projectile) && !(thing is Mote) && thing.def.category != ThingCategory.Projectile)
		{
			return thing.def.category != ThingCategory.Mote;
		}
		return false;
	}

	public static bool IsCoalescibleGridKind(GridDeltaKind kind)
	{
		if (kind - 2 <= GridDeltaKind.Roof || kind - 10 <= GridDeltaKind.Terrain || kind == GridDeltaKind.DeepResource)
		{
			return true;
		}
		return false;
	}

	public void NotifyThingSpawned(Thing thing, Map map)
	{
		if (ShouldPublish && IsSyncableThing(thing) && map != null)
		{
			if (_pendingSpawns.Count < 8192)
			{
			_pendingSpawns.Enqueue((map.uniqueID, thing));
			SpawnsEnqueued++;
			 SectorIntegrityReconciler.Shared.RecordAuthoritativeEntityMutation(
						map.uniqueID,
						thing.thingIDNumber,
						Math.Max(1L, ShortDisconnectReplayService.Shared.CurrentHostStateSeq + 1));
				}
			else
			{
				SpawnsSkipped++;
				RecordReliableQueueOverflow("spawns", 8192);
			}
		}
	}

	public void NotifyThingRefreshed(Thing thing, Map map)
	{
		NotifyThingRefreshedInternal(thing, map, preserveDirtyScanCache: false);
	}

	private void NotifyThingRefreshedInternal(Thing thing, Map map, bool preserveDirtyScanCache)
	{
		if (!ShouldPublish || !IsSyncableThing(thing) || map == null)
		{
			return;
		}
		(int, int) tuple = (map.uniqueID, thing.thingIDNumber);
		if (!preserveDirtyScanCache)
		{
		_cachedDirtyScanXml.Remove(tuple);
		_lastDirtyScanFastDigest.Remove(tuple);
		EndInspectBatch();
		 _inspectSerializeCache.Remove(tuple);
			}
		if (!_pendingRefreshKeys.Contains(tuple))
		{
			if (_pendingRefreshes.Count >= 8192)
			{
				RefreshesDropped++;
				RecordReliableQueueOverflow("refreshes", 8192);
			}
			else if (_pendingRefreshKeys.Add(tuple))
			{
				_pendingRefreshes.Enqueue((map.uniqueID, thing));
				ThingRefreshedQueuedForTest?.Invoke(thing, map);
			}
		}
	}

	public void NotifyThingDespawned(Thing thing, Map map, DestroyMode mode)
	{
		if (!ShouldPublish || !IsSyncableThing(thing) || map == null)
		{
		return;
		}
		SectorIntegrityReconciler.Shared.RecordAuthoritativeEntityMutation(
				map.uniqueID,
				thing.thingIDNumber,
				Math.Max(1L, ShortDisconnectReplayService.Shared.CurrentHostStateSeq + 1));
			_lastPawnPoses.Remove(thing.thingIDNumber);
		_lastPawnMentalStates.Remove(thing.thingIDNumber);
		_lastPawnPathDests.Remove(thing.thingIDNumber);
		_lastPawnAimStances.Remove(thing.thingIDNumber);
		RemovePawnFromMissedPoses(map.uniqueID, thing.thingIDNumber);
		_lastRefreshHash.Remove((map.uniqueID, thing.thingIDNumber));
		_cachedDirtyScanXml.Remove((map.uniqueID, thing.thingIDNumber));
			_lastDirtyScanFastDigest.Remove((map.uniqueID, thing.thingIDNumber));
		EndInspectBatch();
		_inspectSerializeCache.Remove((map.uniqueID, thing.thingIDNumber));
		_lastCoreStructSig.Remove((map.uniqueID, thing.thingIDNumber));
		_lastCoreVisualSig.Remove((map.uniqueID, thing.thingIDNumber));
		_lastCoreVisualScanMs.Remove((map.uniqueID, thing.thingIDNumber));
		_lastPawnTradeInvSig.Remove((map.uniqueID, thing.thingIDNumber));
		_lastColonistCompPushMs.Remove((map.uniqueID, thing.thingIDNumber));
		if (thing is Pawn && _lastColonistVitalsSig.Count > 0)
		{
			_lastColonistVitalsSig.Remove((map.uniqueID, thing.thingIDNumber));
		}
		if (thing is Pawn && _lastColonistCompHash.Count > 0)
		{
			List<(int, int, int)> list = null;
			foreach (var key in _lastColonistCompHash.Keys)
			{
				if (key.MapId == map.uniqueID && key.ThingId == thing.thingIDNumber)
				{
					if (list == null)
					{
						list = new List<(int, int, int)>(8);
					}
					list.Add(key);
				}
			}
			if (list != null)
			{
				for (int i = 0; i < list.Count; i++)
				{
					_lastColonistCompHash.Remove(list[i]);
					_lastColonistCompFastDigest.Remove(list[i]);
				}
			}
		}
		_patients.Remove((map.uniqueID, thing.thingIDNumber));
		_lastDirtyScanMsByThing.Remove((map.uniqueID, thing.thingIDNumber));
		if (_pendingDespawns.Count < 16384)
		{
			_pendingDespawns.Enqueue(new ThingDespawnMessage(RimCoopSession.HostEpoch, map.uniqueID, thing.thingIDNumber, (byte)mode));
			return;
		}
		DespawnsDropped++;
		RecordReliableQueueOverflow("despawns", 16384);
	}

	public void NotifyGridChanged(Map map, IntVec3 cell, GridDeltaKind kind, string defName = "", float floatValue = 0f, bool boolValue = false)
	{
		if (map != null && map.uniqueID >= 0 && ShouldPublish && Current.Game.Maps.Contains(map))
		{
			EnqueueGridDeltaCore(map.uniqueID, (short)cell.x, (short)cell.z, kind, defName, floatValue, boolValue);
		}
	}

	internal void EnqueueGridDeltaCore(int mapId, short x, short z, GridDeltaKind kind, string defName = "", float floatValue = 0f, bool boolValue = false)
	{
		lock (_gridGate)
		{
			_hasPendingGrids = true;
			AppendGridDelta(mapId, x, z, kind, defName, floatValue, boolValue);
		}
	}

	private void AppendGridDelta(int mapId, short x, short z, GridDeltaKind kind, string defName, float floatValue, bool boolValue)
	{
		if (!_pendingGrids.TryGetValue(mapId, out List<GridDeltaEntry> value))
		{
			value = new List<GridDeltaEntry>(64);
			_pendingGrids[mapId] = value;
		}
		GridDeltaEntry gridDeltaEntry = new GridDeltaEntry(x, z, kind, defName, floatValue, boolValue);
		if (IsCoalescibleGridKind(kind))
		{
			if (!_pendingGridCoalesceIndex.TryGetValue(mapId, out Dictionary<(short, short, GridDeltaKind), int> value2))
			{
				value2 = new Dictionary<(short, short, GridDeltaKind), int>(64);
				_pendingGridCoalesceIndex[mapId] = value2;
			}
			(short, short, GridDeltaKind) key = (x, z, kind);
			if (value2.TryGetValue(key, out var value3) && value3 >= 0 && value3 < value.Count)
			{
				value[value3] = gridDeltaEntry;
			}
			else if (value.Count < 131072)
			{
				value2[key] = value.Count;
				value.Add(gridDeltaEntry);
			}
			else
			{
				GridDeltasDropped++;
				RecordReliableQueueOverflow("gridDeltas", 131072);
			}
		}
		else if (value.Count < 131072)
		{
			value.Add(gridDeltaEntry);
		}
		else
		{
			GridDeltasDropped++;
			RecordReliableQueueOverflow("gridDeltas", 131072);
		}
	}

	public void NotifyDesignationChanged(Map map, Designation des, bool isAdd)
	{
		if (ShouldPublish && map != null && des?.def != null)
		{
			IntVec3 intVec = (des.target.HasThing ? des.target.Thing.Position : des.target.Cell);
			int targetThingId = (des.target.HasThing ? des.target.Thing.thingIDNumber : (-1));
			string colorDefName = des.colorDef?.defName ?? string.Empty;
			EnqueueDesignationDeltaCore(map.uniqueID, new DesignationDeltaEntry(isAdd, des.def.defName, (short)intVec.x, (short)intVec.z, targetThingId, colorDefName));
		}
	}

	internal void EnqueueDesignationDeltaCore(int mapId, DesignationDeltaEntry entry)
	{
		if (!_pendingDesignations.TryGetValue(mapId, out List<DesignationDeltaEntry> value))
		{
			value = new List<DesignationDeltaEntry>(32);
			_pendingDesignations[mapId] = value;
		}
		if (value.Count < 16384)
		{
			value.Add(entry);
			return;
		}
		DesignationsDropped++;
		RecordReliableQueueOverflow("designations", 16384);
	}

	internal void NotifyParticle(Map map, VisualEventEntry entry)
	{
		if (ShouldPublish && MapParticles.Valid(entry))
		{
			int valueOrDefault = _particleCounts.GetValueOrDefault(map.uniqueID);
			if (valueOrDefault < 64 && (valueOrDefault < 48 || entry.Kind == VisualEventKind.FloatingText))
			{
				_particleCounts[map.uniqueID] = valueOrDefault + 1;
				NotifyVisualEvent(map, entry);
			}
		}
	}

	public void NotifyVisualEvent(Map map, VisualEventEntry entry)
	{
		if (ShouldPublish && map != null)
		{
			if (!_pendingVisuals.TryGetValue(map.uniqueID, out List<VisualEventEntry> value))
			{
				value = new List<VisualEventEntry>(32);
				_pendingVisuals[map.uniqueID] = value;
			}
			if (value.Count < 256)
			{
				value.Add(entry);
			}
		}
	}

	private void FlushThingSpawns(IReadOnlyList<AuthenticatedPeer> peers, long epoch, int budget)
	{
		while (budget-- > 0 && _pendingSpawns.Count > 0)
		{
			var (num, thing) = _pendingSpawns.Dequeue();
			if (thing is Pawn pawn)
			{
				_stagedArrivals.Remove(pawn.thingIDNumber);
			}
			if (thing == null || !thing.Spawned || thing.Map == null || thing.Map.uniqueID != num)
			{
				SpawnsSkipped++;
				string value = thing?.def?.defName ?? "null";
				string value2 = ((thing == null) ? "null" : ((!thing.Spawned) ? "notSpawned" : ((thing.Map == null) ? "nullMap" : $"mapMismatch({thing.Map.uniqueID}!={num})")));
				RecordRecentSpawn($"skip:{value}#{thing?.thingIDNumber ?? (-1)}({value2})");
				continue;
			}
			if (!ThingScribeSerializer.TrySerializeThing(thing, out string xml))
			{
				SpawnsSerializeFailed++;
				RecordRecentSpawn($"serFail:{thing.def?.defName ?? "?"}#{thing.thingIDNumber}@({thing.Position.x},{thing.Position.z})");
				continue;
			}
			short num2 = (short)thing.Position.x;
			short num3 = (short)thing.Position.z;
			ThingScribeMessage msg = new ThingScribeMessage(epoch, num, thing.thingIDNumber, num2, num3, thing.Rotation.AsByte, xml);
			byte[] encodedSpawn;
			try
			{
			 encodedSpawn = SyncWireCodec.EncodeThingScribe(msg);
			}
			catch (Exception ex)
			{
			 SpawnsSerializeFailed++;
			 RecordRecentSpawn($"encFail:{thing.def?.defName ?? "?"}#{thing.thingIDNumber}@({num2},{num3})");
			SyncFaultTracker.RecordCritical(
			 SyncFaultCategory.Serialization,
			"HostSyncPublisher.FlushThingSpawns.Encode",
			ex,
			$"id={thing.thingIDNumber},map={num},chars={xml.Length}");
			continue;
			}
			int delivered = PublishCatalogOrderedThingPacket(peers, thing, num, thing.thingIDNumber, PacketType.ThingSpawnScribe, encodedSpawn, epoch);
				if (delivered <= 0 && peers.Count > 0)
				{
					SyncFaultTracker.RecordCritical(
						SyncFaultCategory.TransportSend,
						"HostSyncPublisher.FlushThingSpawns.Send",
						detail: $"id={thing.thingIDNumber},map={num},peers={peers.Count}");
					continue;
				}
				if (thing is Pawn pawn2)
				{
					_lastPawnPoses.Remove(thing.thingIDNumber);
					_lastPawnMentalStates[thing.thingIDNumber] = pawn2.MentalStateDef;
					_lastPawnPathDests.Remove(thing.thingIDNumber);
					_lastPawnAimStances.Remove(thing.thingIDNumber);
					_forcePoseFlush = true;
				}
				SpawnsSent++;
				string value3 = thing.def?.defName ?? "?";
				RecordRecentSpawn($"sent:{value3}#{thing.thingIDNumber}x{thing.stackCount}@({num2},{num3})");
		}
	}

	private void FlushThingRefreshes(IReadOnlyList<AuthenticatedPeer> peers, long epoch, int budget)
	{
		DrainRefreshes(peers, epoch, budget, 0L);
	}

	private void DrainRefreshes(IReadOnlyList<AuthenticatedPeer> peers, long epoch, int budget, long started)
	{
		bool flag = false;
		int valueOrDefault = (Current.Game?.tickManager?.TicksGame).GetValueOrDefault();
		double refreshBudgetMs = Math.Max(0.5, CurrentBudget.RefreshBudgetMs);
		while (budget-- > 0 && _pendingRefreshes.Count > 0)
		{
			if (flag && started != 0L && Stopwatch.GetElapsedTime(started).TotalMilliseconds >= refreshBudgetMs)
			{
				RefreshYields++;
				break;
			}
			flag = true;
			(int MapId, Thing Thing) tuple = _pendingRefreshes.Dequeue();
			int item = tuple.MapId;
			Thing item2 = tuple.Thing;
			(int, int) tuple2 = (item, item2?.thingIDNumber ?? (-1));
			_pendingRefreshKeys.Remove(tuple2);
			if (item2 == null || !item2.Spawned || item2.Map == null || item2.Map.uniqueID != item)
			{
				_cachedDirtyScanXml.Remove(tuple2);
				continue;
			}
			short num = (short)item2.Position.x;
			short num2 = (short)item2.Position.z;
			byte asByte = item2.Rotation.AsByte;
			int stackCount = item2.stackCount;
			string xml;
			ulong num3;
			if (_cachedDirtyScanXml.Remove(tuple2, out var value) && value.HostTick == valueOrDefault && value.PosX == num && value.PosZ == num2 && value.Rot4 == asByte && value.StackCount == stackCount)
			{
				xml = value.Xml;
				num3 = value.Hash;
				DirtyScanXmlReused++;
			}
			else
			{
			if (!ThingScribeSerializer.TrySerializeThing(item2, out xml, includeEmbeddedInnerPawn: false))
			{
			continue;
			}
			num3 = ComputeFnv1a64(xml);
			}
			if (_lastRefreshHash.TryGetValue(tuple2, out var value2) && value2 == num3)
			{
				RefreshesDeduplicated++;
				continue;
			}
			ThingScribeMessage msg = new ThingScribeMessage(epoch, item, item2.thingIDNumber, num, num2, asByte, xml);
			try
			{
			 byte[] payload = SyncWireCodec.EncodeThingScribe(msg);
			if (PublishCatalogOrderedThingPacket(peers, item2, item, item2.thingIDNumber, PacketType.ThingRefreshScribe, payload, epoch) > 0)
			{
			 _lastRefreshHash[tuple2] = num3;
			}
			}
			catch (Exception ex)
			{
			SyncFaultTracker.RecordCritical(
			  SyncFaultCategory.Serialization,
						"HostSyncPublisher.DrainRefreshes.Encode",
						ex,
						$"id={item2.thingIDNumber},map={item},chars={xml.Length}");
				}
		}
	}

	internal static bool IsDirtyScanCandidate(Thing? thing)
	{
		if (thing == null || thing is Pawn || !thing.Spawned || !IsSyncableThing(thing))
		{
			return false;
		}
		if (thing is IThingHolder && !(thing is Corpse))
		{
			return true;
		}
		if (ThingScribeSerializer.IsNonCoreModType(thing.GetType()))
		{
			return true;
		}
		if (thing is ThingWithComps { AllComps: { } allComps })
		{
			for (int i = 0; i < allComps.Count; i++)
			{
				ThingComp thingComp = allComps[i];
				if (thingComp == null)
				{
					continue;
				}
				if (thingComp is CompHibernatable || thingComp is IThingHolder || thingComp is CompAssignableToPawn)
				{
					return true;
				}
				Type compType = thingComp.GetType();
				if (ThingScribeSerializer.IsNonCoreModType(compType) &&
					SectorIntegrityReconciler.GetPersistedDigestFields(compType).Length > 0)
				{
					return true;
				}
			}
		}
		return false;
	}

	internal static bool HasStatefulNonCoreModTypeOrComp(Thing? thing)
	{
		if (thing == null)
		{
			return false;
		}
		if (ThingScribeSerializer.IsNonCoreModType(thing.GetType()))
		{
			return true;
		}
		if (thing is ThingWithComps { AllComps: { } allComps })
		{
			for (int i = 0; i < allComps.Count; i++)
			{
				ThingComp thingComp = allComps[i];
				if (thingComp == null)
				{
					continue;
				}
				Type compType = thingComp.GetType();
				if (ThingScribeSerializer.IsNonCoreModType(compType) &&
					(thingComp is IThingHolder || SectorIntegrityReconciler.GetPersistedDigestFields(compType).Length > 0))
				{
					return true;
				}
			}
		}
		return false;
	}

	internal static bool HasNonCoreModTypeOrComp(Thing? thing)
	{
		if (thing == null)
		{
			return false;
		}
		if (ThingScribeSerializer.IsNonCoreModType(thing.GetType()))
		{
			return true;
		}
		if (thing is ThingWithComps { AllComps: { } allComps })
		{
			for (int i = 0; i < allComps.Count; i++)
			{
				ThingComp thingComp = allComps[i];
				if (thingComp != null && ThingScribeSerializer.IsNonCoreModType(thingComp.GetType()))
				{
					return true;
				}
			}
		}
		return false;
	}

	internal static ulong ComputeCoreContainerAndHibernatableSignature(Thing thing)
	{
		ulong reference = SyncHash.OffsetBasis;
		if (thing.def != null && thing.def.useHitPoints)
		{
			Mix(ref reference, (uint)thing.HitPoints);
		}
		if (thing is IThingHolder thingHolder)
		{
			MixHolder(ref reference, thingHolder);
		}
		if (thing is Building_Bed building_Bed)
		{
			Mix(ref reference, (uint)building_Bed.ForOwnerType);
			Mix(ref reference, (ulong)(building_Bed.Medical ? 1 : 0));
		}
		if (thing is ThingWithComps { AllComps: { } allComps })
		{
			for (int i = 0; i < allComps.Count; i++)
			{
				ThingComp thingComp = allComps[i];
				if (thingComp is CompHibernatable compHibernatable)
				{
					Mix(ref reference, compHibernatable.State?.shortHash ?? 0);
					int endStartup = CompHibernatableEndStartupTickField?.GetValue(compHibernatable) is int est ? est : 0;
					Mix(ref reference, (uint)endStartup);
				}
				if (thingComp is IThingHolder thingHolder2)
				{
					MixHolder(ref reference, thingHolder2);
				}
				if (thingComp is CompAssignableToPawn { AssignedPawnsForReading: var assignedPawnsForReading } compAssignableToPawn)
				{
					int num = assignedPawnsForReading?.Count ?? 0;
					Mix(ref reference, (uint)num);
					for (int j = 0; j < num; j++)
					{
						Mix(ref reference, (uint)(assignedPawnsForReading?[j]?.thingIDNumber).GetValueOrDefault());
					}
					List<Pawn> list = CompAssignableUninstalledPawnsField?.GetValue(compAssignableToPawn) as List<Pawn>;
					int num2 = list?.Count ?? 0;
					Mix(ref reference, (uint)num2);
					for (int k = 0; k < num2; k++)
					{
						Mix(ref reference, (uint)(list?[k]?.thingIDNumber).GetValueOrDefault());
					}
				}
			}
		}
		MixCoreStatefulBuildingAndCompSignature(ref reference, thing);
		return reference;
		static void Mix(ref ulong reference2, ulong v) => SyncHash.Mix(ref reference2, v);
		static void MixHolder(ref ulong hash2, IThingHolder thingHolder3)
		{
			ThingOwner thingOwner = null;
			try
			{
				thingOwner = thingHolder3.GetDirectlyHeldThings();
			}
			catch
			{
			}
			if (thingOwner == null)
			{
				Mix(ref hash2, 0uL);
			}
			else
			{
				Mix(ref hash2, (uint)thingOwner.Count);
				for (int l = 0; l < thingOwner.Count; l++)
				{
					Thing thing2 = thingOwner[l];
					if (thing2 != null)
					{
						Mix(ref hash2, (uint)thing2.thingIDNumber);
						Mix(ref hash2, (uint)thing2.stackCount);
					}
				}
			}
		}
	}

	private void ScanModThingsForDirtyState(long nowMs)
	{
		List<Map> list = Current.Game?.Maps;
		if (list == null || list.Count == 0)
		{
			return;
		}
		if (_dirtyScanFrameWindowMs == 0L || nowMs - _dirtyScanFrameWindowMs >= 16)
		{
			_dirtyScanFrameWindowMs = nowMs;
			_dirtyScanFrameEvaluated = 0;
			_coreVisualScanFrameEvaluated = 0;
			_coreVisualScanFrameTriggered = 0;
			_dirtyScanFrameElapsedMs = 0.0;
			_coreVisualScanFrameElapsedMs = 0.0;
		}
		int maxDirtyEntities = Math.Max(4, CurrentBudget.DirtyScanMaxEntitiesPerFrame);
		double maxDirtyBudgetMs = Math.Max(0.5, CurrentBudget.DirtyScanBudgetMs);
		if (_dirtyScanFrameEvaluated >= maxDirtyEntities || _dirtyScanFrameElapsedMs >= maxDirtyBudgetMs)
		{
			return;
		}
		int valueOrDefault = (Current.Game?.tickManager?.TicksGame).GetValueOrDefault();
		Stopwatch stopwatch = Stopwatch.StartNew();
		int num = 0;
		try
		{
			while (_dirtyScanFrameEvaluated < maxDirtyEntities && num < 256 && _dirtyScanFrameElapsedMs + stopwatch.Elapsed.TotalMilliseconds < maxDirtyBudgetMs)
			{
				if (_dirtyScanMapIndex >= list.Count)
				{
					_dirtyScanMapIndex = 0;
				}
				Map map = list[_dirtyScanMapIndex];
				List<Thing> list2 = map?.listerThings?.AllThings;
				if (map == null || list2 == null || list2.Count == 0)
				{
					_dirtyScanMapIndex = (_dirtyScanMapIndex + 1) % list.Count;
					_dirtyScanThingIndex = 0;
					num++;
					continue;
				}
				if (_dirtyScanThingIndex >= list2.Count)
				{
					_dirtyScanThingIndex = 0;
					_dirtyScanMapIndex = (_dirtyScanMapIndex + 1) % list.Count;
					num++;
					continue;
				}
				Thing thing = list2[_dirtyScanThingIndex++];
				num++;
				if (!IsDirtyScanCandidate(thing))
				{
					continue;
				}
				(int, int) tuple = (map.uniqueID, thing.thingIDNumber);
				if (_pendingRefreshKeys.Contains(tuple))
				{
					continue;
				}
				long num2 = ((thing is Building_Casket && HasStatefulNonCoreModTypeOrComp(thing)) ? 6000 : 750);
				if (_lastDirtyScanMsByThing.TryGetValue(tuple, out var value) && nowMs - value < num2)
				{
					continue;
				}
				_lastDirtyScanMsByThing[tuple] = nowMs;
				_dirtyScanFrameEvaluated++;
				DirtyScanEvaluated++;
				if (!HasStatefulNonCoreModTypeOrComp(thing))
				{
					ulong num3 = ComputeCoreContainerAndHibernatableSignature(thing);
					if (_lastCoreStructSig.TryGetValue(tuple, out var value2))
					{
						if (value2 != num3)
						{
							_lastCoreStructSig[tuple] = num3;
							NotifyThingRefreshed(thing, map);
							DirtyScanTriggered++;
						}
					}
					else
					{
						_lastCoreStructSig[tuple] = num3;
					}
				}
				else
				{
				bool hasFastDigest = SectorIntegrityReconciler.TryComputeFastDirtyScanDigest(thing, out ulong fastDigest);
				if (hasFastDigest &&
				   _lastRefreshHash.ContainsKey(tuple) &&
				    _lastDirtyScanFastDigest.TryGetValue(tuple, out ulong prevFastDigest) &&
				    prevFastDigest == fastDigest)
				{
				 DirtyScanFastDigestSkips++;
				continue;
				}

				DirtyScanXmlSerializations++;
				if (!ThingScribeSerializer.TrySerializeThing(thing, out string xml, includeEmbeddedInnerPawn: false))
				{
				 continue;
				}
				if (hasFastDigest)
				{
				 _lastDirtyScanFastDigest[tuple] = fastDigest;
				 }
						else
						{
							_lastDirtyScanFastDigest.Remove(tuple);
						}
						ulong num4 = ComputeFnv1a64(xml);
						if (_lastRefreshHash.TryGetValue(tuple, out var value3))
						{
							if (value3 != num4)
							{
								_cachedDirtyScanXml[tuple] = new CachedThingXmlEntry(xml, num4, valueOrDefault, nowMs, (short)thing.Position.x, (short)thing.Position.z, thing.Rotation.AsByte, thing.stackCount);
								NotifyThingRefreshedInternal(thing, map, preserveDirtyScanCache: true);
								DirtyScanTriggered++;
							}
						}
						else
						{
							_lastRefreshHash[tuple] = num4;
						}
					}
			}
		}
		finally
		{
			_dirtyScanFrameElapsedMs += stopwatch.Elapsed.TotalMilliseconds;
		}
	}

	internal static bool IsCoreVisualScanCandidate(Thing? thing)
	{
		if (thing == null || thing is Pawn || !thing.Spawned || !IsSyncableThing(thing))
		{
			return false;
		}
		if (thing is Plant || thing is Corpse || thing is Filth || thing is Building || thing is Fire || thing is IBillGiver)
		{
			return true;
		}
		if (thing.def != null && thing.def.useHitPoints)
		{
			return true;
		}
		if (thing is ThingWithComps thingWithComps)
		{
			if (thingWithComps.GetComp<CompRottable>() == null && thingWithComps.GetComp<CompHatcher>() == null && thingWithComps.GetComp<CompActivity>() == null && thingWithComps.GetComp<CompStudiable>() == null && thingWithComps.GetComp<CompProjectileInterceptor>() == null && thingWithComps.GetComp<CompTreeConnection>() == null && thingWithComps.GetComp<CompAtomizer>() == null && thingWithComps.GetComp<CompRechargeable>() == null && thingWithComps.GetComp<CompBiosculpterPod>() == null && thingWithComps.GetComp<CompExplosive>() == null && thingWithComps.GetComp<CompPowerPlant>() == null && thingWithComps.GetComp<CompPowerTrader>() == null && thingWithComps.GetComp<CompFlickable>() == null && thingWithComps.GetComp<CompGlower>() == null && thingWithComps.GetComp<CompScanner>() == null && thingWithComps.GetComp<CompHackable>() == null && thingWithComps.GetComp<CompInteractable>() == null && thingWithComps.GetComp<CompCanBeDormant>() == null && thingWithComps.GetComp<CompSendSignalOnCountdown>() == null && thingWithComps.GetComp<CompSendSignalOnMotion>() == null && thingWithComps.GetComp<CompSpawner>() == null && thingWithComps.GetComp<CompSpawnerPawn>() == null && thingWithComps.GetComp<CompSpawnerHives>() == null && thingWithComps.GetComp<CompToxifier>() == null && thingWithComps.GetComp<CompPlantHarmRadius>() == null && thingWithComps.GetComp<CompDeepDrill>() == null && thingWithComps.GetComp<CompTransporter>() == null && thingWithComps.GetComp<CompLaunchable>() == null && thingWithComps.GetComp<CompShuttle>() == null && thingWithComps.GetComp<CompDeathrestBindable>() == null && thingWithComps.GetComp<CompTerrainPump>() == null && thingWithComps.GetComp<CompFireOverlayBase>() == null && thingWithComps.GetComp<CompBreakdownable>() == null && thingWithComps.GetComp<CompMaintainable>() == null && thingWithComps.GetComp<CompPollutionPump>() == null && thingWithComps.GetComp<CompDissolution>() == null && thingWithComps.GetComp<CompStudyUnlocks>() == null && thingWithComps.GetComp<CompDryadHolder>() == null && thingWithComps.GetComp<CompVoidStructure>() == null && thingWithComps.GetComp<CompFleshmassHeart>() == null)
			{
				return thingWithComps.GetComp<CompTemperatureRuinable>() != null;
			}
			return true;
		}
		return false;
	}

	private static readonly FieldInfo? CompPollutionTicksUntilPumpField = typeof(CompPollutionPump).GetField("ticksUntilPump", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompPollutionCurrentIntervalPumpsField = typeof(CompPollutionPump).GetField("currentIntervalPumps", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompPollutionDisabledByArtificialBuildingsField = typeof(CompPollutionPump).GetField("disabledByArtificialBuildings", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompDissolutionTicksField = typeof(CompDissolution).GetField("dissolveTicks", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompStudyUnlocksNextIndexField = typeof(CompStudyUnlocks).GetField("nextIndex", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompStudyUnlocksProgressField = typeof(CompStudyUnlocks).GetField("studyProgress", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompDryadHolderTickCompleteField = typeof(CompDryadHolder).GetField("tickComplete", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompDryadHolderTreeField = typeof(CompDryadHolder).GetField("tree", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompVoidStructureActivatedField = typeof(CompVoidStructure).GetField("activated", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompFleshmassHeartPointsField = typeof(CompFleshmassHeart).GetField("fleshbeastPoints", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompFleshmassHeartNextFleshbeastField = typeof(CompFleshmassHeart).GetField("nextFleshbeast", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompFleshmassHeartLastGrowthCycleField = typeof(CompFleshmassHeart).GetField("lastGrowthCycle", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompFleshmassHeartNerveBundlesField = typeof(CompFleshmassHeart).GetField("nerveBundlesThisGrowthCycle", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompFleshmassHeartSpittersField = typeof(CompFleshmassHeart).GetField("spittersThisGrowthCycle", BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly FieldInfo? CompFlickableWantSwitchOnField = typeof(CompFlickable).GetField("wantSwitchOn", BindingFlags.Instance | BindingFlags.NonPublic);

	private static void MixCoreStatefulBuildingAndCompSignature(ref ulong hash, Thing thing)
	{
		if (thing is IBillGiver { BillStack: { } billStack })
		{
			Mix(ref hash, (ulong)billStack.Count);
			List<Bill> bills = billStack.Bills;
			if (bills != null)
			{
				for (int bi = 0; bi < bills.Count; bi++)
				{
					Bill bill = bills[bi];
					if (bill == null)
					{
						continue;
					}
					int billLoadId = ((BillLoadIdField?.GetValue(bill) is int blid) ? blid : bi);
					Mix(ref hash, (uint)billLoadId);
					Mix(ref hash, bill.recipe?.shortHash ?? 0);
					Mix(ref hash, (ulong)(bill.suspended ? 1 : 0));
					if (bill is Bill_Production bp)
					{
						Mix(ref hash, bp.repeatMode?.shortHash ?? 0);
						Mix(ref hash, (uint)bp.repeatCount);
						Mix(ref hash, (uint)bp.targetCount);
						Mix(ref hash, (ulong)(bp.paused ? 1 : 0));
					}
				}
			}
		}
		if (thing is Building_PlantGrower plantGrower)
		{
			Mix(ref hash, plantGrower.GetPlantDefToGrow()?.shortHash ?? 0);
		}
		if (thing is Building_FermentingBarrel building_FermentingBarrel)
		{
			Mix(ref hash, (uint)building_FermentingBarrel.SpaceLeftForWort);
			Mix(ref hash, (uint)(int)(building_FermentingBarrel.Progress * 20f));
			Mix(ref hash, (ulong)(building_FermentingBarrel.Fermented ? 1 : 0));
		}
		if (thing is Frame frame)
		{
			Mix(ref hash, (uint)(int)(Mathf.Max(0f, frame.workDone) / 10f));
			Mix(ref hash, (uint)(frame.storageGroup?.loadID ?? (-1)));
		}
		if (thing is Building_MusicalInstrument musicalInstrument)
		{
			Pawn? player = MusicalInstrumentCurrentPlayerField?.GetValue(musicalInstrument) as Pawn;
			Mix(ref hash, (uint)(player?.thingIDNumber ?? 0));
		}
		if (thing is UnfinishedThing unfinishedThing)
		{
			Mix(ref hash, (uint)(int)(Mathf.Max(0f, unfinishedThing.workLeft) / 30f));
			Mix(ref hash, (uint)(unfinishedThing.Creator?.thingIDNumber ?? 0));
			int num = ((unfinishedThing.BoundBill != null && BillLoadIdField?.GetValue(unfinishedThing.BoundBill) is int num2) ? num2 : (-1));
			Mix(ref hash, (uint)num);
		}
		if (thing is Building_WorkTableAutonomous { ActiveBill: var activeBill })
		{
			Mix(ref hash, (ulong)((activeBill != null) ? 1 : 0));
			if (activeBill != null)
			{
				Mix(ref hash, (uint)activeBill.State);
				Mix(ref hash, (uint)(int)(activeBill.formingTicks / 120f));
				if (activeBill is Bill_Mech bill_Mech)
				{
					Mix(ref hash, (uint)bill_Mech.GestationCyclesCompleted);
					Mix(ref hash, (uint)(bill_Mech.BoundPawn?.thingIDNumber ?? 0));
				}
			}
		}
		if (thing is Building_MechCharger obj)
		{
			Mix(ref hash, (uint)((MechChargerCurrentlyChargingMechField?.GetValue(obj) as Pawn)?.thingIDNumber ?? 0));
			float num3 = ((MechChargerWasteProducedField?.GetValue(obj) is float num4) ? num4 : 0f);
			Mix(ref hash, (uint)(int)(num3 * 20f));
			int num5 = ((MechChargerWireExtensionTicksField?.GetValue(obj) is int num6) ? num6 : 0);
			Mix(ref hash, (uint)(num5 / 10));
		}
		if (thing is Building_BioferriteHarvester building_BioferriteHarvester)
		{
			Mix(ref hash, (uint)(int)(building_BioferriteHarvester.containedBioferrite * 10f));
			Mix(ref hash, (ulong)(building_BioferriteHarvester.unloadingEnabled ? 1 : 0));
		}
		if (thing is Building_GravEngine building_GravEngine)
		{
			Mix(ref hash, (uint)building_GravEngine.cooldownCompleteTick);
			Mix(ref hash, (ulong)(building_GravEngine.nameHidden ? 1 : 0));
			string text = GravEngineNameField?.GetValue(building_GravEngine) as string;
			Mix(ref hash, ComputeFnv1a64(text ?? string.Empty));
		}
		if (thing is Building_TurretGun building_TurretGun)
		{
			object obj2 = TurretHoldFireField?.GetValue(building_TurretGun);
			bool flag = obj2 is bool && (bool)obj2;
			obj2 = TurretBurstActivatedField?.GetValue(building_TurretGun);
			bool flag2 = obj2 is bool && (bool)obj2;
			Mix(ref hash, (ulong)(int)((flag ? 1u : 0u) | (uint)(flag2 ? 2 : 0)));
			LocalTargetInfo forcedTarget = building_TurretGun.ForcedTarget;
			Mix(ref hash, (ulong)(forcedTarget.IsValid ? 1 : 0));
			if (forcedTarget.IsValid)
			{
				Mix(ref hash, (uint)forcedTarget.Cell.x);
				Mix(ref hash, (uint)forcedTarget.Cell.z);
				Mix(ref hash, (uint)(forcedTarget.Thing?.thingIDNumber ?? 0));
			}
			LocalTargetInfo currentTarget = building_TurretGun.CurrentTarget;
			Mix(ref hash, (ulong)(currentTarget.IsValid ? 1 : 0));
			if (currentTarget.IsValid)
			{
				Mix(ref hash, (uint)currentTarget.Cell.x);
				Mix(ref hash, (uint)currentTarget.Cell.z);
				Mix(ref hash, (uint)(currentTarget.Thing?.thingIDNumber ?? 0));
			}
			int num7 = ((TurretBurstCooldownField?.GetValue(building_TurretGun) is int num8) ? num8 : 0);
			int num9 = ((TurretBurstWarmupField?.GetValue(building_TurretGun) is int num10) ? num10 : 0);
			Mix(ref hash, (uint)(num7 / 30));
			Mix(ref hash, (uint)(num9 / 15));
			CompChangeableProjectile compChangeableProjectile = building_TurretGun.gun?.TryGetComp<CompChangeableProjectile>();
			if (compChangeableProjectile != null)
			{
				Mix(ref hash, (uint)compChangeableProjectile.loadedCount);
				Mix(ref hash, compChangeableProjectile.LoadedShell?.shortHash ?? 0);
			}
		}
		if (thing is Building_Trap obj3)
		{
			object obj2 = BuildingTrapAutoRearmField?.GetValue(obj3);
			bool flag3 = obj2 is bool && (bool)obj2;
			Mix(ref hash, (ulong)(flag3 ? 1 : 0));
		}
		if (thing is Building_Enterable building_Enterable)
		{
			Mix(ref hash, (ulong)(building_Enterable.Working ? 1 : 0));
			Mix(ref hash, (uint)(building_Enterable.SelectedPawn?.thingIDNumber ?? 0));
			if (building_Enterable is Building_GrowthVat building_GrowthVat)
			{
				Mix(ref hash, (uint)(int)(building_GrowthVat.NutritionStored * 10f));
				Mix(ref hash, (uint)(building_GrowthVat.selectedEmbryo?.thingIDNumber ?? 0));
				float num11 = ((GrowthVatEmbryoStarvationField?.GetValue(building_GrowthVat) is float num12) ? num12 : 0f);
				Mix(ref hash, (uint)(int)(num11 * 100f));
				if (Current.Game?.tickManager != null)
				{
					Mix(ref hash, (uint)(int)(building_GrowthVat.EmbryoGestationPct * 20f));
				}
			}
			else if (building_Enterable is Building_SubcoreScanner building_SubcoreScanner)
			{
				Mix(ref hash, (uint)building_SubcoreScanner.State);
				int num13 = ((SubcoreScannerFabTicksLeftField?.GetValue(building_SubcoreScanner) is int num14) ? num14 : 0);
				Mix(ref hash, (uint)(num13 / 250));
				object obj2 = SubcoreScannerInitScannerField?.GetValue(building_SubcoreScanner);
				bool flag4 = obj2 is bool && (bool)obj2;
				Mix(ref hash, (ulong)(flag4 ? 1 : 0));
			}
			else if (building_Enterable is Building_GeneExtractor obj4)
			{
				int num15 = ((GeneExtractorTicksRemainingField?.GetValue(obj4) is int num16) ? num16 : 0);
				int num17 = ((GeneExtractorPowerCutTicksField?.GetValue(obj4) is int num18) ? num18 : 0);
				Mix(ref hash, (uint)(num15 / 250));
				Mix(ref hash, (uint)(num17 / 250));
			}
		}
		if (thing is Building_HoldingPlatform { HeldPawn: { } heldPawn })
		{
			Mix(ref hash, (uint)heldPawn.thingIDNumber);
			CompActivity compActivity = heldPawn.TryGetComp<CompActivity>();
			if (compActivity != null)
			{
				Mix(ref hash, (uint)compActivity.State);
				Mix(ref hash, (ulong)(compActivity.suppressionEnabled ? 1 : 0));
				Mix(ref hash, (ulong)(compActivity.Deactivated ? 1 : 0));
				Mix(ref hash, (uint)(int)(compActivity.ActivityLevel * 100f));
			}
			CompStudiable compStudiable = heldPawn.TryGetComp<CompStudiable>();
			if (compStudiable != null)
			{
				Mix(ref hash, (ulong)(compStudiable.studyEnabled ? 1 : 0));
				Mix(ref hash, (uint)(int)(compStudiable.studyPoints * 10f));
			}
		}
		if (!(thing is ThingWithComps { AllComps: { } allComps }))
		{
			return;
		}
		for (int i = 0; i < allComps.Count; i++)
		{
			ThingComp thingComp = allComps[i];
			if (thingComp is CompBreakdownable compBreakdownable)
			{
				Mix(ref hash, (ulong)(compBreakdownable.BrokenDown ? 1 : 0));
			}
			else if (thingComp is CompMaintainable compMaintainable)
			{
				Mix(ref hash, (uint)(compMaintainable.ticksSinceMaintain / 250));
			}
			else if (thingComp is CompPollutionPump compPollutionPump)
			{
				int untilPump = CompPollutionTicksUntilPumpField?.GetValue(compPollutionPump) is int up ? up : 0;
				int intervalPumps = CompPollutionCurrentIntervalPumpsField?.GetValue(compPollutionPump) is int ip ? ip : 0;
				bool disabled = CompPollutionDisabledByArtificialBuildingsField?.GetValue(compPollutionPump) is true;
				Mix(ref hash, (uint)(untilPump / 60));
				Mix(ref hash, (uint)intervalPumps);
				Mix(ref hash, (ulong)(disabled ? 1 : 0));
			}
			else if (thingComp is CompDissolution compDissolution)
			{
				int dissolveTicks = CompDissolutionTicksField?.GetValue(compDissolution) is int dt ? dt : 0;
				Mix(ref hash, (uint)(dissolveTicks / 60));
			}
			else if (thingComp is CompStudyUnlocks compStudyUnlocks)
			{
				int nextIndex = CompStudyUnlocksNextIndexField?.GetValue(compStudyUnlocks) is int ni ? ni : 0;
				int progress = CompStudyUnlocksProgressField?.GetValue(compStudyUnlocks) is int sp ? sp : 0;
				Mix(ref hash, (uint)nextIndex);
				Mix(ref hash, (uint)progress);
			}
			else if (thingComp is CompDryadHolder compDryadHolder)
			{
				int tickComplete = CompDryadHolderTickCompleteField?.GetValue(compDryadHolder) is int tc ? tc : -1;
				var tree = CompDryadHolderTreeField?.GetValue(compDryadHolder) as Thing;
				Mix(ref hash, (uint)(tickComplete / 250));
				Mix(ref hash, (uint)(tree?.thingIDNumber ?? 0));
			}
			else if (thingComp is CompVoidStructure compVoidStructure)
			{
				bool activated = CompVoidStructureActivatedField?.GetValue(compVoidStructure) is true;
				Mix(ref hash, (ulong)(activated ? 1 : 0));
			}
			else if (thingComp is CompFleshmassHeart compFleshmassHeart)
			{
				float fleshbeastPoints = CompFleshmassHeartPointsField?.GetValue(compFleshmassHeart) is float fp ? fp : 0f;
				int nextFleshbeast = CompFleshmassHeartNextFleshbeastField?.GetValue(compFleshmassHeart) is int nf ? nf : -99999;
				int lastGrowth = CompFleshmassHeartLastGrowthCycleField?.GetValue(compFleshmassHeart) is int lg ? lg : -99999;
				int nerveBundles = CompFleshmassHeartNerveBundlesField?.GetValue(compFleshmassHeart) is int nb ? nb : 0;
				int spitters = CompFleshmassHeartSpittersField?.GetValue(compFleshmassHeart) is int sp ? sp : 0;
				Mix(ref hash, (uint)(int)(compFleshmassHeart.threatPoints * 20f));
				Mix(ref hash, (uint)(int)(fleshbeastPoints * 20f));
				Mix(ref hash, (uint)(nextFleshbeast / 250));
				Mix(ref hash, (uint)(lastGrowth / 250));
				Mix(ref hash, (uint)nerveBundles);
				Mix(ref hash, (uint)spitters);
			}
			else if (thingComp is CompPowerBattery compPowerBattery)
			{
				Mix(ref hash, (uint)(int)(compPowerBattery.StoredEnergy / 10f));
			}
			else if (thingComp is CompTempControl compTempControl)
			{
				Mix(ref hash, (uint)(int)Mathf.Round(compTempControl.targetTemperature));
			}
			else if (thingComp is CompRefuelable compRefuelable)
			{
				Mix(ref hash, (ulong)(compRefuelable.allowAutoRefuel ? 1 : 0));
				Mix(ref hash, (uint)(int)(compRefuelable.Fuel * 4f));
				if (compRefuelable.props != null)
				{
					Mix(ref hash, (uint)(int)(compRefuelable.TargetFuelLevel * 4f));
				}
			}
			else if (thingComp is CompHatcher compHatcher)
			{
				Mix(ref hash, (ulong)(int)((compHatcher.parent != null && compHatcher.TemperatureDamaged) ? 1u : 0u));
				float num19 = ((CompHatcherGestateProgressField?.GetValue(compHatcher) is float num20) ? num20 : 0f);
				Mix(ref hash, (uint)(int)(num19 * 20f));
			}
			else if (thingComp is CompActivity compActivity2)
			{
				Mix(ref hash, (uint)compActivity2.State);
				Mix(ref hash, (ulong)(compActivity2.suppressionEnabled ? 1 : 0));
				Mix(ref hash, (ulong)(compActivity2.Deactivated ? 1 : 0));
				Mix(ref hash, (uint)(int)(compActivity2.ActivityLevel * 100f));
			}
			else if (thingComp is CompStudiable compStudiable2)
			{
				Mix(ref hash, (ulong)(compStudiable2.studyEnabled ? 1 : 0));
				Mix(ref hash, (uint)(int)(compStudiable2.studyPoints * 10f));
			}
			else if (thingComp is CompBiosculpterPod compBiosculpterPod)
			{
				Mix(ref hash, (uint)compBiosculpterPod.State);
				Mix(ref hash, (uint)(compBiosculpterPod.Occupant?.thingIDNumber ?? 0));
				string text2 = CompBiosculpterCurrentCycleKeyField?.GetValue(compBiosculpterPod) as string;
				Mix(ref hash, ComputeFnv1a64(text2 ?? string.Empty));
				float num21 = ((CompBiosculpterCurrentCycleTicksField?.GetValue(compBiosculpterPod) is float num22) ? num22 : 0f);
				Mix(ref hash, (uint)(int)(num21 / 2500f));
				Mix(ref hash, (uint)((CompBiosculpterBiotunedToField?.GetValue(compBiosculpterPod) as Pawn)?.thingIDNumber ?? 0));
				float num23 = ((CompBiosculpterLiquifiedNutritionField?.GetValue(compBiosculpterPod) is float num24) ? num24 : 0f);
				Mix(ref hash, (uint)(int)(num23 * 10f));
				object obj2 = CompBiosculpterAutoAgeReversalField?.GetValue(compBiosculpterPod);
				bool flag5 = obj2 is bool && (bool)obj2;
				Mix(ref hash, (ulong)(flag5 ? 1 : 0));
			}
			else if (thingComp is CompAtomizer compAtomizer)
			{
				Mix(ref hash, (ulong)(compAtomizer.AutoLoad ? 1 : 0));
				int num25 = ((CompAtomizerTicksAtomizedField?.GetValue(compAtomizer) is int num26) ? num26 : 0);
				Mix(ref hash, (uint)(num25 / 250));
			}
			else if (thingComp is CompRechargeable compRechargeable)
			{
				Mix(ref hash, (ulong)(compRechargeable.Charged ? 1 : 0));
				int num27 = ((CompRechargeableTicksUntilChargedField?.GetValue(compRechargeable) is int num28) ? num28 : 0);
				Mix(ref hash, (uint)(num27 / 250));
				if (compRechargeable is CompNeuralSupercharger compNeuralSupercharger)
				{
					Mix(ref hash, (uint)compNeuralSupercharger.autoUseMode);
					Mix(ref hash, (ulong)(compNeuralSupercharger.allowGuests ? 1 : 0));
				}
			}
			else if (thingComp is CompFlickable compFlickable)
			{
				bool wantSwitchOn = ((CompFlickableWantSwitchOnField?.GetValue(compFlickable) is bool ws) ? ws : compFlickable.SwitchIsOn);
				Mix(ref hash, (uint)((compFlickable.SwitchIsOn ? 1 : 0) | (wantSwitchOn ? 2 : 0)));
			}
			else if (thingComp is CompGlower compGlower)
			{
				Mix(ref hash, (ulong)(compGlower.Glows ? 1 : 0));
				ColorInt gc = compGlower.GlowColor;
				uint gcPacked = (uint)(gc.r & 0xFF) | ((uint)(gc.g & 0xFF) << 8) | ((uint)(gc.b & 0xFF) << 16) | ((uint)(gc.a & 0xFF) << 24);
				Mix(ref hash, gcPacked);
				Mix(ref hash, (uint)(int)Mathf.Round(compGlower.GlowRadius * 20f));
			}
			else if (thingComp is CompPowerTrader compPowerTrader)
			{
				Mix(ref hash, (ulong)(compPowerTrader.PowerOn ? 1 : 0));
				Mix(ref hash, (uint)(int)Mathf.Round(compPowerTrader.PowerOutput / 10f));
				if (compPowerTrader is CompPowerPlantWind compPowerPlantWind)
				{
					Mix(ref hash, (uint)((CompPowerPlantWindBlockedCellsField?.GetValue(compPowerPlantWind) as List<IntVec3>)?.Count ?? 0));
				}
			}
			else if (thingComp is CompExplosive compExplosive)
			{
				Mix(ref hash, (ulong)(compExplosive.wickStarted ? 1 : 0));
				Mix(ref hash, compExplosive.wickStarted ? ((uint)(compExplosive.wickTicksLeft / 30)) : 0u);
			}
			else if (thingComp is CompTemperatureRuinable compTemperatureRuinable)
			{
				float value = ((CompTempRuinablePercentField?.GetValue(compTemperatureRuinable) is float num29) ? num29 : 0f);
				Mix(ref hash, (uint)(int)(Mathf.Clamp01(value) * 20f));
				Mix(ref hash, (ulong)(compTemperatureRuinable.Ruined ? 1 : 0));
			}
			else if (thingComp is CompScanner compScanner)
			{
				float daysWorking = ((CompScannerDaysWorkingField?.GetValue(compScanner) is float dw) ? dw : 0f);
				Mix(ref hash, (uint)(int)(Mathf.Max(0f, daysWorking) * 100f));
				if (compScanner is CompLongRangeMineralScanner compLongRangeScanner)
				{
					ThingDef? targetMineable = CompLongRangeTargetMineableField?.GetValue(compLongRangeScanner) as ThingDef;
					Mix(ref hash, targetMineable?.shortHash ?? 0);
				}
			}
			else if (thingComp is CompHackable compHackable)
			{
				bool lockPerm = CompHackableLockedOutPermField?.GetValue(compHackable) is true;
				int lockUntil = CompHackableLockedOutUntilField?.GetValue(compHackable) is int lu ? lu : -1;
				uint hackFlags = (compHackable.IsHacked ? 1u : 0u) |
				                 (compHackable.Autohack ? 2u : 0u) |
				                 (lockPerm ? 4u : 0u);
				Mix(ref hash, hackFlags);
				Mix(ref hash, (uint)lockUntil);
				float hackPct = compHackable.defence > 0.0001f ? Mathf.Clamp01(compHackable.ProgressPercent) : 0f;
				Mix(ref hash, (uint)(int)(hackPct * 100f));
			}
			else if (thingComp is CompInteractable compInteractable)
			{
				int cdTicks = CompInteractableCooldownTicksField?.GetValue(compInteractable) is int cd ? cd : 0;
				int actTicks = CompInteractableActiveTicksField?.GetValue(compInteractable) is int at ? at : 0;
				uint interFlags = (compInteractable.Active ? 1u : 0u) | (compInteractable.OnCooldown ? 2u : 0u);
				Mix(ref hash, interFlags);
				Mix(ref hash, (uint)(Math.Max(0, cdTicks) / 120));
				Mix(ref hash, (uint)(Math.Max(0, actTicks) / 60));
				Mix(ref hash, (uint)(int)(Mathf.Max(0f, compInteractable.progress) * 20f));
			}
			else if (thingComp is CompCanBeDormant compDormant)
			{
				Mix(ref hash, (uint)compDormant.wokeUpTick);
				Mix(ref hash, (uint)compDormant.wakeUpOnTick);
			}
			else if (thingComp is CompSendSignalOnCountdown compCountdown)
			{
				Mix(ref hash, (ulong)(compCountdown.ticksLeft > 0 ? 1 : 0));
				Mix(ref hash, (uint)(Math.Max(0, compCountdown.ticksLeft) / 250));
			}
			else if (thingComp is CompSendSignalOnMotion compMotion)
			{
				uint motFlags = (compMotion.Sent ? 1u : 0u) | (compMotion.Enabled ? 2u : 0u);
				Mix(ref hash, motFlags);
				int enableTicks = CompSendSignalOnMotionTicksUntilEnabledField?.GetValue(compMotion) is int et ? et : 0;
				Mix(ref hash, (uint)(Math.Max(0, enableTicks) / 250));
			}
			else if (thingComp is CompSpawner compSpawner)
			{
				int untilSpawn = CompSpawnerTicksUntilSpawnField?.GetValue(compSpawner) is int us ? us : 0;
				Mix(ref hash, (uint)(Math.Max(0, untilSpawn) / 250));
			}
			else if (thingComp is CompSpawnerPawn compSpawnerPawn)
			{
				Mix(ref hash, (uint)compSpawnerPawn.nextPawnSpawnTick);
				Mix(ref hash, (uint)compSpawnerPawn.pawnsLeftToSpawn);
				Mix(ref hash, (ulong)(compSpawnerPawn.canSpawnPawns ? 1 : 0));
				PawnKindDef? chosenKind = CompSpawnerPawnChosenKindField?.GetValue(compSpawnerPawn) as PawnKindDef;
				Mix(ref hash, chosenKind?.shortHash ?? 0);
			}
			else if (thingComp is CompSpawnerHives compSpawnerHives)
			{
				int nextHive = CompSpawnerHivesNextSpawnTickField?.GetValue(compSpawnerHives) is int nh ? nh : -1;
				Mix(ref hash, (uint)nextHive);
				Mix(ref hash, (ulong)(compSpawnerHives.canSpawnHives ? 1 : 0));
			}
			else if (thingComp is CompToxifier compToxifier)
			{
				int pollProg = CompToxifierPollutingProgressField?.GetValue(compToxifier) is int pp ? pp : 0;
				Mix(ref hash, (uint)(Math.Max(0, pollProg) / 250));
			}
			else if (thingComp is CompPlantHarmRadius compPlantHarm)
			{
				int harmAge = CompPlantHarmRadiusAgeField?.GetValue(compPlantHarm) is int ha ? ha : 0;
				Mix(ref hash, (uint)(Math.Max(0, harmAge) / 600));
			}
			else if (thingComp is CompFireOverlayBase compFireOverlay)
			{
				int startedTick = CompFireOverlayStartedGrowingField?.GetValue(compFireOverlay) is int st ? st : -1;
				Mix(ref hash, (uint)startedTick);
			}
			else if (thingComp is CompDeepDrill compDeepDrill)
			{
				Mix(ref hash, (uint)(int)(Mathf.Clamp01(compDeepDrill.ProgressToNextPortionPercent) * 100f));
				int lastUsed = CompDeepDrillLastUsedTickField?.GetValue(compDeepDrill) is int lu ? lu : -99999;
				int curTick = Current.Game?.tickManager?.TicksGame ?? int.MinValue;
				bool usedRecently = curTick > int.MinValue && lastUsed >= curTick - 1;
				Mix(ref hash, (ulong)(usedRecently ? 1 : 0));
			}
			else if (thingComp is CompTransporter compTransporter)
			{
				Mix(ref hash, (uint)compTransporter.groupID);
				bool notifiedCant = CompTransporterNotifiedCantLoadMoreField?.GetValue(compTransporter) is true;
				Mix(ref hash, (ulong)(notifiedCant ? 1 : 0));
				Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(compTransporter.massCapacityOverride));
				var left = compTransporter.leftToLoad;
				int leftCount = left?.Count ?? 0;
				Mix(ref hash, (uint)leftCount);
				int transferSum = 0;
				for (int li = 0; li < leftCount; li++)
				{
					var tr = left![li];
					if (tr != null)
						transferSum += tr.CountToTransfer;
				}
				Mix(ref hash, (uint)transferSum);
			}
			else if (thingComp is CompLaunchable compLaunchable)
			{
				Mix(ref hash, (uint)compLaunchable.lastLaunchTick);
			}
			else if (thingComp is CompShuttle compShuttle)
			{
				Mix(ref hash, (ulong)(compShuttle.Autoload ? 1 : 0));
				Mix(ref hash, (uint)compShuttle.requiredColonistCount);
				Mix(ref hash, (uint)(compShuttle.requiredItems?.Count ?? 0));
				Mix(ref hash, (uint)(compShuttle.requiredPawns?.Count ?? 0));
			}
			else if (thingComp is CompDeathrestBindable compDeathrest)
			{
				Mix(ref hash, (uint)(compDeathrest.BoundPawn?.thingIDNumber ?? 0));
				Mix(ref hash, (uint)(Math.Max(0, compDeathrest.presenceTicks) / 250));
			}
			else if (thingComp is CompTerrainPump compTerrainPump)
			{
				int tpTicks = CompTerrainPumpProgressTicksField?.GetValue(compTerrainPump) is int tp ? tp : 0;
				Mix(ref hash, (uint)(Math.Max(0, tpTicks) / 250));
			}
			else if (thingComp is CompProjectileInterceptor compProjectileInterceptor)
			{
				Mix(ref hash, (uint)compProjectileInterceptor.currentHitPoints);
				object obj2 = CompProjectileInterceptorShutDownField?.GetValue(compProjectileInterceptor);
				bool num30 = obj2 is bool && (bool)obj2;
				bool flag6 = (CompProjectileInterceptorStunnerField?.GetValue(compProjectileInterceptor) as StunHandler)?.Stunned ?? false;
				uint num31 = (num30 ? 1u : 0u) | (uint)(flag6 ? 2 : 0);
				if (compProjectileInterceptor.props != null && compProjectileInterceptor.parent != null && Current.Game?.tickManager != null)
				{
					if (compProjectileInterceptor.Active)
					{
						num31 |= 4;
					}
					if (compProjectileInterceptor.OnCooldown)
					{
						num31 |= 8;
					}
					if (compProjectileInterceptor.Charging)
					{
						num31 |= 0x10;
					}
				}
				Mix(ref hash, num31);
			}
			else
			{
				if (!(thingComp is CompTreeConnection compTreeConnection))
				{
					continue;
				}
				Mix(ref hash, (uint)(compTreeConnection.ConnectedPawn?.thingIDNumber ?? 0));
				Mix(ref hash, (uint)(int)(compTreeConnection.ConnectionStrength * 100f));
				Mix(ref hash, (uint)(int)(compTreeConnection.DesiredConnectionStrength * 100f));
				Mix(ref hash, compTreeConnection.Mode?.shortHash ?? 0);
				Mix(ref hash, compTreeConnection.desiredMode?.shortHash ?? 0);
				if (CompTreeConnectionDryadsField?.GetValue(compTreeConnection) is List<Pawn> list)
				{
					Mix(ref hash, (ulong)list.Count);
					for (int j = 0; j < list.Count; j++)
					{
						Mix(ref hash, (uint)(list[j]?.thingIDNumber ?? 0));
					}
				}
			}
		}
		static void Mix(ref ulong reference, ulong v) => SyncHash.Mix(ref reference, v);
	}

	internal static ulong ComputeCoreVisualSignature(Thing thing)
	{
		ulong reference = SyncHash.OffsetBasis;
		if (thing.def != null && thing.def.useHitPoints)
		{
			Mix(ref reference, (uint)thing.HitPoints);
		}
		if (thing is Plant plant)
		{
			Mix(ref reference, (uint)(int)(plant.Growth * 10f));
			Mix(ref reference, (ulong)plant.LifeStage);
			bool num = plant.def?.plant != null && plant.HarvestableNow;
			bool flag = Current.Game?.tickManager != null && plant.LeaflessNow;
			Map map = plant.Map;
			bool flag2 = map != null && map.glowGrid != null && map.terrainGrid != null && map.mapTemperature != null && plant.Dying;
			uint num2 = (num ? 1u : 0u) | (uint)(flag ? 2 : 0) | (uint)(flag2 ? 4 : 0);
			Mix(ref reference, num2);
		}
		if (thing is Filth filth)
		{
			Mix(ref reference, (uint)filth.thickness);
		}
		if (thing is Fire fire)
		{
			Mix(ref reference, (uint)Mathf.RoundToInt(fire.fireSize * 10f));
		}
		if (thing is ThingWithComps thingWithComps)
		{
			CompRottable comp = thingWithComps.GetComp<CompRottable>();
			if (comp != null)
			{
				Mix(ref reference, (ulong)comp.Stage);
				Mix(ref reference, (ulong)(comp.disabled ? 1 : 0));
				Mix(ref reference, (uint)(int)(comp.RotProgress / 15000f));
			}
		}
		MixCoreStatefulBuildingAndCompSignature(ref reference, thing);
		return reference;
		static void Mix(ref ulong reference2, ulong v) => SyncHash.Mix(ref reference2, v);
	}

	private void ScanCoreVisualThingsForDirtyState(long nowMs)
	{
		List<Map> list = Current.Game?.Maps;
		if (list == null || list.Count == 0)
		{
			return;
		}
		if (_dirtyScanFrameWindowMs == 0L || nowMs - _dirtyScanFrameWindowMs >= 16)
		{
			_dirtyScanFrameWindowMs = nowMs;
			_dirtyScanFrameEvaluated = 0;
			_coreVisualScanFrameEvaluated = 0;
			_coreVisualScanFrameTriggered = 0;
			_dirtyScanFrameElapsedMs = 0.0;
			_coreVisualScanFrameElapsedMs = 0.0;
		}
		if (_coreVisualScanFrameEvaluated >= 256 || _coreVisualScanFrameTriggered >= 16 || _coreVisualScanFrameElapsedMs >= 0.45)
		{
			return;
		}
		Stopwatch stopwatch = Stopwatch.StartNew();
		int num = 0;
		try
		{
			while (_coreVisualScanFrameEvaluated < 256 && _coreVisualScanFrameTriggered < 16 && num < 512 && _coreVisualScanFrameElapsedMs + stopwatch.Elapsed.TotalMilliseconds < 0.45)
			{
				if (_coreVisualScanMapIndex >= list.Count)
				{
					_coreVisualScanMapIndex = 0;
				}
				Map map = list[_coreVisualScanMapIndex];
				List<Thing> list2 = map?.listerThings?.AllThings;
				if (map == null || list2 == null || list2.Count == 0)
				{
					_coreVisualScanMapIndex = (_coreVisualScanMapIndex + 1) % list.Count;
					_coreVisualScanThingIndex = 0;
					num++;
					continue;
				}
				if (_coreVisualScanThingIndex >= list2.Count)
				{
					_coreVisualScanThingIndex = 0;
					_coreVisualScanMapIndex = (_coreVisualScanMapIndex + 1) % list.Count;
					num++;
					continue;
				}
				Thing thing = list2[_coreVisualScanThingIndex++];
				num++;
				if (!IsCoreVisualScanCandidate(thing))
				{
					continue;
				}
				(int, int) tuple = (map.uniqueID, thing.thingIDNumber);
				if (_pendingRefreshKeys.Contains(tuple))
				{
					continue;
				}
				long num2 = ((thing is Building || thing is Corpse) ? 750 : 1500);
				if (_lastCoreVisualScanMs.TryGetValue(tuple, out var value) && nowMs - value < num2)
				{
					continue;
				}
				_lastCoreVisualScanMs[tuple] = nowMs;
				_coreVisualScanFrameEvaluated++;
				ulong num3 = ComputeCoreVisualSignature(thing);
				if (_lastCoreVisualSig.TryGetValue(tuple, out var value2))
				{
					if (value2 != num3)
					{
						_lastCoreVisualSig[tuple] = num3;
						NotifyThingRefreshed(thing, map);
						_coreVisualScanFrameTriggered++;
						DirtyScanTriggered++;
					}
				}
				else
				{
					_lastCoreVisualSig[tuple] = num3;
				}
			}
		}
		finally
		{
			_coreVisualScanFrameElapsedMs += stopwatch.Elapsed.TotalMilliseconds;
		}
	}

	private void RecordRecentSpawn(string entry)
	{
		if (_recentSpawns.Count >= 16)
		{
			_recentSpawns.Dequeue();
		}
		_recentSpawns.Enqueue(entry);
	}

	private void FlushThingDespawns(IReadOnlyList<AuthenticatedPeer> peers, int budget)
	{
	while (budget-- > 0 && _pendingDespawns.Count > 0)
	{
	ThingDespawnMessage msg = _pendingDespawns.Dequeue();
	CancelHeldPeerUpdatesOnDespawn(msg.MapId, msg.ThingId);
	Broadcast(peers, PacketType.ThingDespawn, SyncWireCodec.EncodeThingDespawn(msg), dropIfFull: false);
	 DespawnsSent++;
	 }
		}

	internal static IEnumerable<IReadOnlyList<GridDeltaEntry>> SliceGridDeltaBatches(IReadOnlyList<GridDeltaEntry> all)
	{
		if (all == null || all.Count == 0)
		{
			yield break;
		}
		if (all.Count <= 4096)
		{
			yield return all;
			yield break;
		}
		for (int offset = 0; offset < all.Count; offset += 4096)
		{
			int num = Math.Min(4096, all.Count - offset);
			GridDeltaEntry[] array = new GridDeltaEntry[num];
			for (int i = 0; i < num; i++)
			{
				array[i] = all[offset + i];
			}
			yield return array;
		}
	}

	internal static IEnumerable<IReadOnlyList<DesignationDeltaEntry>> SliceDesignationDeltaBatches(IReadOnlyList<DesignationDeltaEntry> all)
	{
		if (all == null || all.Count == 0)
		{
			yield break;
		}
		if (all.Count <= 1024)
		{
			yield return all;
			yield break;
		}
		for (int offset = 0; offset < all.Count; offset += 1024)
		{
			int num = Math.Min(1024, all.Count - offset);
			DesignationDeltaEntry[] array = new DesignationDeltaEntry[num];
			for (int i = 0; i < num; i++)
			{
				array[i] = all[offset + i];
			}
			yield return array;
		}
	}

	internal Dictionary<int, List<GridDeltaEntry>>? TakeGridDeltas()
	{
		lock (_gridGate)
		{
			if (!_hasPendingGrids)
			{
				return null;
			}
			_hasPendingGrids = false;
			Dictionary<int, List<GridDeltaEntry>> spareGrids = _spareGrids;
			Dictionary<int, List<GridDeltaEntry>> pendingGrids = _pendingGrids;
			_pendingGrids = spareGrids;
			_spareGrids = pendingGrids;
			foreach (List<GridDeltaEntry> value in _pendingGrids.Values)
			{
				value.Clear();
			}
			foreach (Dictionary<(short, short, GridDeltaKind), int> value2 in _pendingGridCoalesceIndex.Values)
			{
				value2.Clear();
			}
			return _spareGrids;
		}
	}

	private void FlushGridDeltas(IReadOnlyList<AuthenticatedPeer> peers, long epoch)
	{
		Dictionary<int, List<GridDeltaEntry>> dictionary = TakeGridDeltas();
		if (dictionary == null)
		{
			return;
		}
		foreach (KeyValuePair<int, List<GridDeltaEntry>> item in dictionary)
		{
			if (item.Value.Count == 0)
			{
				continue;
			}
			foreach (IReadOnlyList<GridDeltaEntry> item2 in SliceGridDeltaBatches(item.Value))
			{
			byte[] payload = SyncWireCodec.EncodeGridDeltaBatch(new GridDeltaBatchMessage(epoch, item.Key, item2));
			PublishCatalogOrderedGridPacket(peers, item.Key, item2, payload, epoch);
			}
		}
	}

	private void FlushDesignationDeltas(IReadOnlyList<AuthenticatedPeer> peers, long epoch)
	{
		if (_pendingDesignations.Count == 0)
		{
			return;
		}
		foreach (KeyValuePair<int, List<DesignationDeltaEntry>> pendingDesignation in _pendingDesignations)
		{
			if (pendingDesignation.Value.Count == 0)
			{
				continue;
			}
			foreach (IReadOnlyList<DesignationDeltaEntry> item in SliceDesignationDeltaBatches(pendingDesignation.Value))
			{
				byte[] payload = SyncWireCodec.EncodeDesignationDeltaBatch(new DesignationDeltaBatchMessage(epoch, pendingDesignation.Key, item));
				Broadcast(peers, PacketType.DesignationDelta, payload, dropIfFull: false);
			}
			pendingDesignation.Value.Clear();
		}
	}

	private void FlushVisualEvents(IReadOnlyList<AuthenticatedPeer> peers, long epoch)
	{
		_particleCounts.Clear();
		if (_pendingVisuals.Count == 0)
		{
			return;
		}
		_nonReadyPeersScratch.Clear();
		bool hasReady = false;
		for (int i = 0; i < peers.Count; i++)
		{
			if (MirrorWorldBootstrap.IsPeerReady(peers[i].PeerId))
			{
				hasReady = true;
			}
			else
			{
				_nonReadyPeersScratch.Add(peers[i]);
			}
		}
		foreach (KeyValuePair<int, List<VisualEventEntry>> pendingVisual in _pendingVisuals)
		{
			List<VisualEventEntry> events = pendingVisual.Value;
			if (events.Count == 0)
			{
				continue;
			}
			if (_nonReadyPeersScratch.Count == 0)
			{
				byte[] payload = SyncWireCodec.EncodeVisualEventBatch(new VisualEventBatchMessage(epoch, pendingVisual.Key, events));
				Broadcast(peers, PacketType.VisualEventBatch, payload, dropIfFull: true);
			}
			else
			{
				if (hasReady)
				{
					byte[] fullPayload = SyncWireCodec.EncodeVisualEventBatch(new VisualEventBatchMessage(epoch, pendingVisual.Key, events));
					Broadcast(_readyVisualPeersScratch, PacketType.VisualEventBatch, fullPayload, dropIfFull: true);
				}
				_nonTransientVisualsScratch.Clear();
				for (int i = 0; i < events.Count; i++)
				{
					VisualEventEntry ev = events[i];
					if (!ClientSyncApplier.ShouldSkipTransientVisualEventDuringCatchup(ev.Kind, isReplayingDeferred: true))
					{
						_nonTransientVisualsScratch.Add(ev);
					}
				}
				if (_nonTransientVisualsScratch.Count > 0)
				{
					byte[] filteredPayload = SyncWireCodec.EncodeVisualEventBatch(new VisualEventBatchMessage(epoch, pendingVisual.Key, _nonTransientVisualsScratch));
					Broadcast(_nonReadyPeersScratch, PacketType.VisualEventBatch, filteredPayload, dropIfFull: true);
				}
			}
			events.Clear();
		}
	}

	public const int MaxPeerCatalogHoldItems = 512;
	public const int MaxPeerCatalogHoldBytes = 4 * 1024 * 1024;
	public const long MaxPeerCatalogHoldAgeMs = 15_000;

	private sealed class PeerCatalogHoldQueue
	{
	public readonly Queue<(PreparedCatalogBatch Batch, byte[] Wire)> PendingCatalogPayloads = new();
	public readonly List<(PacketType Type, int MapId, int ThingId, byte[] Payload)> PendingUpdates = new();
	public int TotalBytes;
	public long FirstHeldAtMs;
	}

	private readonly Dictionary<int, PeerCatalogHoldQueue> _peerCatalogHoldQueues = new();

	public void ClearPeerCompatibilityQueue(int peerId)
	{
	_peerCatalogHoldQueues.Remove(peerId);
	}

		public void ClearAllPeerCompatibilityQueues()
		{
			_peerCatalogHoldQueues.Clear();
		}

		public void PrunePeerCompatibilityQueuesForMap(int mapId)
		{
			foreach (var q in _peerCatalogHoldQueues.Values)
			{
				for (int i = q.PendingUpdates.Count - 1; i >= 0; i--)
				{
					if (q.PendingUpdates[i].MapId == mapId)
					{
						q.TotalBytes = Math.Max(0, q.TotalBytes - q.PendingUpdates[i].Payload.Length);
						q.PendingUpdates.RemoveAt(i);
					}
				}
			}
		}

		public void CancelHeldPeerUpdatesOnDespawn(int mapId, int thingId)
		{
			if (thingId <= 0 || _peerCatalogHoldQueues.Count == 0) return;
			foreach (var q in _peerCatalogHoldQueues.Values)
			{
				for (int i = q.PendingUpdates.Count - 1; i >= 0; i--)
				{
					var item = q.PendingUpdates[i];
					if (item.MapId == mapId && item.ThingId == thingId)
					{
						q.TotalBytes = Math.Max(0, q.TotalBytes - item.Payload.Length);
						q.PendingUpdates.RemoveAt(i);
					}
				}
			}
		}

		private bool TryDrainPeerCatalogHoldQueue(int peerId, long nowMs)
		{
			if (!_peerCatalogHoldQueues.TryGetValue(peerId, out var q))
				return true;

			if (q.FirstHeldAtMs > 0 && nowMs - q.FirstHeldAtMs > MaxPeerCatalogHoldAgeMs)
			{
				_peerCatalogHoldQueues.Remove(peerId);
				HostDefCatalogBuilder.ClearPeer(peerId);
				MirrorWorldBootstrap.TryRequestSinglePeerSnapshotResync(peerId, "catalog-hold-timeout");
				return false;
			}

			while (q.PendingCatalogPayloads.Count > 0)
			{
			var (batch, nextCat) = q.PendingCatalogPayloads.Peek();
			if (!RimCoopSession.TrySendToPeer(peerId, PacketType.DefCatalogSync, nextCat, dropIfFull: false))
			{
			MirrorCompatibilityRegistry.RecordHostCatalogRetry(peerId);
			return false;
			}
			HostDefCatalogBuilder.CommitPreparedCatalog(batch);
			q.PendingCatalogPayloads.Dequeue();
			 q.TotalBytes = Math.Max(0, q.TotalBytes - nextCat.Length);
				}

			for (int i = 0; i < q.PendingUpdates.Count; i++)
			{
				var u = q.PendingUpdates[i];
				if (!RimCoopSession.TrySendToPeer(peerId, u.Type, u.Payload, dropIfFull: false))
				{
					int remainingBytes = 0;
					for (int r = i; r < q.PendingUpdates.Count; r++)
						remainingBytes += q.PendingUpdates[r].Payload.Length;
					if (i > 0)
						q.PendingUpdates.RemoveRange(0, i);
					q.TotalBytes = remainingBytes;
					return false;
				}
			}

			_peerCatalogHoldQueues.Remove(peerId);
			return true;
		}

		private bool EnqueueHeldPeerUpdate(
		 int peerId,
		(PreparedCatalogBatch Batch, byte[] Wire)? unsentCatalog,
		PacketType type,
		int mapId,
		int thingId,
		byte[] payload,
		long nowMs)
		{
		if (!_peerCatalogHoldQueues.TryGetValue(peerId, out var q))
		{
					q = new PeerCatalogHoldQueue { FirstHeldAtMs = nowMs };
		 _peerCatalogHoldQueues[peerId] = q;
		}
		else if (q.FirstHeldAtMs <= 0)
		{
		q.FirstHeldAtMs = nowMs;
		}

		int addBytes = (unsentCatalog?.Wire.Length ?? 0) + payload.Length;
				if (q.PendingUpdates.Count + 1 > MaxPeerCatalogHoldItems || q.TotalBytes + addBytes > MaxPeerCatalogHoldBytes)
		{
		 _peerCatalogHoldQueues.Remove(peerId);
		HostDefCatalogBuilder.ClearPeer(peerId);
		MirrorWorldBootstrap.TryRequestSinglePeerSnapshotResync(peerId, "catalog-hold-overflow");
		 return false;
				}

				if (unsentCatalog is { } cat)
				{
					q.PendingCatalogPayloads.Enqueue(cat);
					q.TotalBytes += cat.Wire.Length;
				}

			if (thingId > 0)
			{
				for (int i = 0; i < q.PendingUpdates.Count; i++)
				{
					var cur = q.PendingUpdates[i];
					if (cur.MapId == mapId && cur.ThingId == thingId &&
					    (cur.Type == type || (cur.Type == PacketType.ThingSpawnScribe && type == PacketType.ThingRefreshScribe)))
					{
						PacketType coalescedType = cur.Type == PacketType.ThingSpawnScribe ? PacketType.ThingSpawnScribe : type;
						q.TotalBytes = Math.Max(0, q.TotalBytes - cur.Payload.Length) + payload.Length;
						q.PendingUpdates[i] = (coalescedType, mapId, thingId, payload);
						return true;
					}
				}
			}

			q.PendingUpdates.Add((type, mapId, thingId, payload));
			q.TotalBytes += payload.Length;
			return true;
		}

		internal int PublishCatalogOrderedThingPacket(
		IReadOnlyList<AuthenticatedPeer> peers,
		Thing thing,
		int mapId,
		int thingId,
		PacketType packetType,
		byte[] encodedPayload,
		long epoch)
		{
		long nowMs = Environment.TickCount64;
		byte[]? watermark = RecordStatePacketInReplayJournal(packetType, encodedPayload, peers.Count, nowMs, out bool recordedInJournal);
		int deliveredOrQueued = 0;

		for (int i = 0; i < peers.Count; i++)
		{
		var peer = peers[i];
					if (!MirrorWorldBootstrap.CanPublish(peer.PeerId) && peers.Count > 0 && RimCoopSession.IsHost && !IsSyntheticTestSession())
		 continue;

		bool queueDrained = TryDrainPeerCatalogHoldQueue(peer.PeerId, nowMs);
		(PreparedCatalogBatch Batch, byte[] Wire)? unsentCat = null;
		if (!peer.Compatibility.IsExactMatch &&
		    HostDefCatalogBuilder.TryPrepareIncrementalForThing(peer, thing, epoch, out PreparedCatalogBatch? catBatch) &&
		   catBatch != null)
		{
		byte[] catBytes = DefCatalogCodec.Encode(catBatch.Payload);
		if (queueDrained && RimCoopSession.TrySendToPeer(peer.PeerId, PacketType.DefCatalogSync, catBytes, dropIfFull: false))
		{
		HostDefCatalogBuilder.CommitPreparedCatalog(catBatch);
		}
		 else
						{
		  MirrorCompatibilityRegistry.RecordHostCatalogRetry(peer.PeerId);
		  unsentCat = (catBatch, catBytes);
		 queueDrained = false;
		}
		}

					if (!queueDrained)
		{
		 if (EnqueueHeldPeerUpdate(peer.PeerId, unsentCat, packetType, mapId, thingId, encodedPayload, nowMs))
		 deliveredOrQueued++;
		 continue;
		 }

		  if (RimCoopSession.TrySendToPeer(peer.PeerId, packetType, encodedPayload, dropIfFull: false))
		  {
		  if (watermark != null && MirrorWorldBootstrap.IsPeerReady(peer.PeerId))
		  RimCoopSession.TrySendToPeer(peer.PeerId, PacketType.ReplayResumeSync, watermark, dropIfFull: true);
		  deliveredOrQueued++;
		  }
					else
					{
						RimCoopSession.HostServer?.DisconnectPeer(peer.PeerId);
					}
				}

				return deliveredOrQueued == 0 && peers.Count == 0 && recordedInJournal ? 1 : deliveredOrQueued;
			}

			internal int PublishCatalogOrderedGridPacket(
				IReadOnlyList<AuthenticatedPeer> peers,
				int mapId,
				IReadOnlyList<GridDeltaEntry> changes,
				byte[] encodedPayload,
				long epoch)
			{
				long nowMs = Environment.TickCount64;
				byte[]? watermark = RecordStatePacketInReplayJournal(PacketType.GridDelta, encodedPayload, peers.Count, nowMs, out bool recordedInJournal);
				int deliveredOrQueued = 0;

				for (int i = 0; i < peers.Count; i++)
				{
					var peer = peers[i];
					if (!MirrorWorldBootstrap.CanPublish(peer.PeerId) && peers.Count > 0 && RimCoopSession.IsHost && !IsSyntheticTestSession())
						continue;

					bool queueDrained = TryDrainPeerCatalogHoldQueue(peer.PeerId, nowMs);
					(PreparedCatalogBatch Batch, byte[] Wire)? unsentCat = null;
					if (!peer.Compatibility.IsExactMatch &&
					    HostDefCatalogBuilder.TryPrepareIncrementalForGridChanges(peer, changes, epoch, out PreparedCatalogBatch? catBatch) &&
					    catBatch != null)
					{
						byte[] catBytes = DefCatalogCodec.Encode(catBatch.Payload);
						if (queueDrained && RimCoopSession.TrySendToPeer(peer.PeerId, PacketType.DefCatalogSync, catBytes, dropIfFull: false))
						{
							HostDefCatalogBuilder.CommitPreparedCatalog(catBatch);
						}
						else
						{
							MirrorCompatibilityRegistry.RecordHostCatalogRetry(peer.PeerId);
							unsentCat = (catBatch, catBytes);
							queueDrained = false;
						}
					}

					if (!queueDrained)
					{
						if (EnqueueHeldPeerUpdate(peer.PeerId, unsentCat, PacketType.GridDelta, mapId, -1, encodedPayload, nowMs))
							deliveredOrQueued++;
						continue;
					}

					if (RimCoopSession.TrySendToPeer(peer.PeerId, PacketType.GridDelta, encodedPayload, dropIfFull: false))
					{
					if (watermark != null && MirrorWorldBootstrap.IsPeerReady(peer.PeerId))
					RimCoopSession.TrySendToPeer(peer.PeerId, PacketType.ReplayResumeSync, watermark, dropIfFull: true);
					deliveredOrQueued++;
					}
					else
					{
						RimCoopSession.HostServer?.DisconnectPeer(peer.PeerId);
					}
				}

				return deliveredOrQueued == 0 && peers.Count == 0 && recordedInJournal ? 1 : deliveredOrQueued;
			}

			private static bool IsSyntheticTestSession() =>
			!MirrorWorldBootstrap.IsHostTrackingCurrentGame;

			private static void SendIncrementalCatalogForThing(AuthenticatedPeer peer, Thing thing, long epoch)
			{
				if (HostDefCatalogBuilder.TryBuildIncrementalForThing(peer, thing, epoch, out DefCatalogPayload payload) && payload != null)
				{
					if (!RimCoopSession.TrySendToPeer(peer.PeerId, PacketType.DefCatalogSync, DefCatalogCodec.Encode(payload)))
					{
						MirrorCompatibilityRegistry.RecordHostCatalogRetry(peer.PeerId);
					}
				}
			}

			private static void SendIncrementalCatalogForThing(IReadOnlyList<AuthenticatedPeer> peers, Thing thing, long epoch)
			{
				for (int i = 0; i < peers.Count; i++)
				{
					if (!peers[i].Compatibility.IsExactMatch)
					{
						SendIncrementalCatalogForThing(peers[i], thing, epoch);
					}
				}
			}
	}
