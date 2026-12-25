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
/// HostSyncPublisher pawn poses, missed-pose catchup, path/aim/work-progress indicators, colonist vitals polling, and PawnInspectSync.
/// </summary>
public sealed partial class HostSyncPublisher
{
	private readonly record struct PawnPathDestSnapshot(bool Moving, short DestX, short DestZ, byte PeMode);

	private readonly record struct WorkProgressSnapshot(int MapId, float X, float Z, int QuantizedPct, float OffsetZ, bool AlwaysShow);

	private readonly record struct PatientSample(int CarrierId, int Tick, int LastActiveTick, ulong Hash);

	private readonly Dictionary<(long HostEpoch, int MapId, int PawnId), ulong> _lastColonistImmunitySig = new();
	private readonly HashSet<int> _congestedPeersAcrossMapsScratch = new();
	private int _lastFlushCongestedPeerCount;

	private static readonly FieldInfo? PawnGuestNonExclusiveInteractionsField =
		typeof(Pawn_GuestTracker).GetField("enabledNonExclusiveInteractions", BindingFlags.Instance | BindingFlags.NonPublic);

	public static long ComputeAdaptivePoseIntervalMs(int pawnCount)
	{
		return SyncPerfTuning.ComputeAdaptivePoseIntervalMs(pawnCount);
	}

	public static ulong ComputeFnv1a64(string text)
	{
		return SyncPerfTuning.ComputeFnv1a64(text);
	}

	public static int QuantizeWorkProgress(float progress)
	{
		return Math.Clamp((int)MathF.Round(Math.Clamp(progress, 0f, 1f) * 50f), 0, 50);
	}

	private void RemovePawnFromMissedPoses(int mapId, int pawnId)
	{
		_viewportScheduler.RemovePawn(mapId, pawnId);
		if (_peerMissedPosePawns.Count == 0)
		{
			return;
		}
		foreach (KeyValuePair<int, Dictionary<int, HashSet<int>>> peerMissedPosePawn in _peerMissedPosePawns)
		{
			if (peerMissedPosePawn.Value.TryGetValue(mapId, out var value))
			{
				value.Remove(pawnId);
			}
		}
	}

	public void HandleInspectRefreshRequest(AuthenticatedPeer peer, ReadOnlySpan<byte> payload)
	{
		if (!ShouldPublish || Current.Game == null || !SyncWireCodec.TryDecodeInspectRefreshRequest(payload, out var msg) || msg.HostEpoch != RimCoopSession.HostEpoch)
		{
			return;
		}
		Map map = FindMapById(msg.MapId);
		if (map == null)
		{
			return;
		}
		Thing thing = FindThingById(map, msg.ThingId);
		if (thing == null || !thing.Spawned)
		{
			return;
		}
		if (thing is Pawn pawn)
		{
			SendPawnInspectSync(peer, map, pawn);
			return;
		}
		int num = Current.Game.tickManager?.TicksGame ?? 0;
		long tickCount = Environment.TickCount64;
		(int, int) key = (map.uniqueID, thing.thingIDNumber);
		short num2 = (short)thing.Position.x;
		short num3 = (short)thing.Position.z;
		byte asByte = thing.Rotation.AsByte;
		int stackCount = thing.stackCount;
		string xml;
		if (_inspectSerializeCache.TryGetValue(key, out var value) && value.HostTick == num && tickCount - value.CapturedMs < 50 && value.PosX == num2 && value.PosZ == num3 && value.Rot4 == asByte && value.StackCount == stackCount)
		{
			xml = value.Xml;
			InspectSerializeCacheHits++;
		}
		else
		{
			if (!ThingScribeSerializer.TrySerializeThing(thing, out xml))
			{
				return;
			}
			if (_inspectSerializeCache.Count >= 64)
			{
				_inspectSerializeCache.Clear();
			}
			_inspectSerializeCache[key] = new CachedThingXmlEntry(xml, 0uL, num, tickCount, num2, num3, asByte, stackCount);
		}
		SendIncrementalCatalogForThing(peer, thing, RimCoopSession.HostEpoch);
		ThingScribeMessage msg2 = new ThingScribeMessage(RimCoopSession.HostEpoch, map.uniqueID, thing.thingIDNumber, num2, num3, asByte, xml);
		RimCoopSession.TrySendToPeer(peer.PeerId, PacketType.ThingRefreshScribe, SyncWireCodec.EncodeThingScribe(msg2), dropIfFull: true);
	}

	private bool _immediatePoseReliable;

	private void FlushPawnPoses(IReadOnlyList<AuthenticatedPeer> peers, long epoch)
	{
		int hostTick = Current.Game.tickManager?.TicksGame ?? 0;
		List<Map> maps = Current.Game.Maps;
		if (maps == null)
		{
			return;
		}
		PruneDisconnectedPeerMissedPoses(peers);
		_congestedPeersAcrossMapsScratch.Clear();
		long flushNowMs = NetClock.NowMs;
		var flushPresences = CoopPresenceManager.Presences;
		List<PawnPoseEntry> list = new List<PawnPoseEntry>(64);
		foreach (Map item in maps)
		{
			if (item?.mapPawns == null)
			{
				continue;
			}
			list.Clear();
			IReadOnlyList<Pawn> allPawnsSpawned = item.mapPawns.AllPawnsSpawned;
			int num = _poseCursor.GetValueOrDefault(item.uniqueID);
			if (num >= allPawnsSpawned.Count || allPawnsSpawned.Count <= 1024)
			{
				num = 0;
			}
			int num2 = 0;
			while (num2 < allPawnsSpawned.Count && list.Count < 1024)
			{
				int index = (num + num2++) % allPawnsSpawned.Count;
				Pawn pawn = allPawnsSpawned[index];
				if (pawn != null && pawn.Spawned)
				{
					if (ShouldRefreshPawnMentalState(_lastPawnMentalStates, pawn.thingIDNumber, pawn.MentalStateDef))
					{
						NotifyThingRefreshed(pawn, item);
					}
					PawnPoseEntry pawnPoseEntry = CapturePawnPose(pawn);
					TrackAndEmitPawnPathDest(item, pawn, (pawnPoseEntry.Flags & PawnPoseFlags.Moving) != 0);
					TrackAndEmitPawnAimStance(item, pawn);
					if (!_lastPawnPoses.TryGetValue(pawn.thingIDNumber, out var value) || !(value == pawnPoseEntry))
					{
						_lastPawnPoses[pawn.thingIDNumber] = pawnPoseEntry;
						list.Add(pawnPoseEntry);
					}
				}
			}
			_poseCursor[item.uniqueID] = ((num2 < allPawnsSpawned.Count) ? ((num + num2) % allPawnsSpawned.Count) : 0);
			_congestedPosePeersScratch.Clear();
			if (list.Count > 0)
			{
			long nowMs = flushNowMs;
			_combatPawnIdsScratch.Clear();
			for (int c = 0; c < allPawnsSpawned.Count; c++)
			{
			Pawn cp = allPawnsSpawned[c];
			if (cp != null && cp.Spawned &&
			(cp.InMentalState || cp.mindState?.anyCloseHostilesRecently == true || cp.stances?.curStance is Stance_Busy))
			{
			_combatPawnIdsScratch.Add(cp.thingIDNumber);
			}
			}

			var presences = flushPresences;
			byte[]? sharedFullArray = null;
			bool flag = false;
			for (int i = 0; i < peers.Count; i++)
			{
			int peerId = peers[i].PeerId;
			PeerViewportSample? vpSample = null;
			if (presences.TryGetValue(peerId, out var pres))
			{
			vpSample = new PeerViewportSample(
			peerId,
			pres.MapId,
			pres.CameraX,
			pres.CameraZ,
			pres.SelectedThingId,
			pres.LastSeenMs);
			}

			long effectiveDistantPoseIntervalMs = _immediatePoseReliable ? 0L : CurrentBudget.DistantPoseIntervalMs;
			_viewportScheduler.FilterPosesForPeer(
			peerId,
			item.uniqueID,
			list,
			vpSample,
			_combatPawnIdsScratch,
			nowMs,
			effectiveDistantPoseIntervalMs,
			_peerPoseFilterScratch,
			out _,
			CoopPresenceManager.PresenceTtlMs);
						_viewportScheduler.CollectDueDeferredPoses(
			 peerId,
			 item.uniqueID,
			vpSample,
			_combatPawnIdsScratch,
			nowMs,
			effectiveDistantPoseIntervalMs,
			_peerPoseFilterScratch,
			CoopPresenceManager.PresenceTtlMs);

			if (_peerPoseFilterScratch.Count == 0)
			{
			continue;
			}

			byte[] payloadToSend;
			if (_peerPoseFilterScratch.Count == list.Count)
			{
							payloadToSend = (sharedFullArray ??= SyncWireCodec.EncodePawnPoseBatch(new PawnPoseBatchMessage(epoch, item.uniqueID, hostTick, list)));
			}
			else
			{
			 payloadToSend = SyncWireCodec.EncodePawnPoseBatch(new PawnPoseBatchMessage(epoch, item.uniqueID, hostTick, _peerPoseFilterScratch));
						}

			if (RimCoopSession.TrySendToPeer(peerId, PacketType.PawnPoseBatch, payloadToSend, dropIfFull: !_immediatePoseReliable))
			{
			PoseSendSucceeded++;
			 flag = true;
			 _viewportScheduler.RecordCongestionState(peerId, isCongested: false);
			 ClearMissedPosesForPeer(peerId, item.uniqueID, _peerPoseFilterScratch);
			}
			else
						{
			 PoseSendDropped++;
			 _congestedPosePeersScratch.Add(peerId);
			_congestedPeersAcrossMapsScratch.Add(peerId);
			_viewportScheduler.RecordCongestionState(peerId, isCongested: true);
			RecordMissedPosesForPeer(peerId, item.uniqueID, _peerPoseFilterScratch);
			}
			}
			if (flag)
			{
			PosesBatchesSent++;
			}
			}
			else
			{
			// Even when no pawn moved this tick, flush any deferred distant poses whose cadence elapsed.
			for (int i = 0; i < peers.Count; i++)
			{
			int peerId = peers[i].PeerId;
			PeerViewportSample? vpSample = null;
			 if (flushPresences.TryGetValue(peerId, out var pres))
			  {
			   vpSample = new PeerViewportSample(
			   peerId,
			    pres.MapId,
			    pres.CameraX,
			    pres.CameraZ,
			    pres.SelectedThingId,
			   pres.LastSeenMs);
			 }
			 _peerPoseFilterScratch.Clear();
			_viewportScheduler.CollectDueDeferredPoses(
			  peerId,
			   item.uniqueID,
			   vpSample,
			    null,
			     flushNowMs,
						_immediatePoseReliable ? 0L : CurrentBudget.DistantPoseIntervalMs,
						_peerPoseFilterScratch,
						CoopPresenceManager.PresenceTtlMs);
					if (_peerPoseFilterScratch.Count == 0)
					{
						continue;
					}
					byte[] payloadToSend = SyncWireCodec.EncodePawnPoseBatch(new PawnPoseBatchMessage(epoch, item.uniqueID, hostTick, _peerPoseFilterScratch));
					if (RimCoopSession.TrySendToPeer(peerId, PacketType.PawnPoseBatch, payloadToSend, dropIfFull: !_immediatePoseReliable))
					{
						PoseSendSucceeded++;
						PosesBatchesSent++;
						_viewportScheduler.RecordCongestionState(peerId, isCongested: false);
						ClearMissedPosesForPeer(peerId, item.uniqueID, _peerPoseFilterScratch);
					}
					else
					{
						PoseSendDropped++;
						_congestedPosePeersScratch.Add(peerId);
						_congestedPeersAcrossMapsScratch.Add(peerId);
						_viewportScheduler.RecordCongestionState(peerId, isCongested: true);
						RecordMissedPosesForPeer(peerId, item.uniqueID, _peerPoseFilterScratch);
					}
				}
			}
			if (_peerMissedPosePawns.Count <= 0)
			{
				continue;
			}
			_spawnedPawnIdsScratch.Clear();
			for (int j = 0; j < allPawnsSpawned.Count; j++)
			{
				Pawn pawn2 = allPawnsSpawned[j];
				if (pawn2 != null && pawn2.Spawned)
				{
					_spawnedPawnIdsScratch.Add(pawn2.thingIDNumber);
				}
			}
			FlushMissedPawnPosesForMap(peers, item.uniqueID, _spawnedPawnIdsScratch, epoch, hostTick);
		}
		_lastFlushCongestedPeerCount = _congestedPeersAcrossMapsScratch.Count;
	}

	internal static bool ShouldRefreshPawnMentalState(Dictionary<int, MentalStateDef?> lastStates, int pawnId, MentalStateDef? currentState)
	{
		if (lastStates.TryGetValue(pawnId, out MentalStateDef value))
		{
			if (value == currentState)
			{
				return false;
			}
			lastStates[pawnId] = currentState;
			return true;
		}
		lastStates[pawnId] = currentState;
		return currentState != null;
	}

	private void PruneDisconnectedPeerMissedPoses(IReadOnlyList<AuthenticatedPeer> peers)
	{
		_activePeerIdsScratch.Clear();
		for (int i = 0; i < peers.Count; i++)
		{
			_activePeerIdsScratch.Add(peers[i].PeerId);
		}
		_viewportScheduler.PruneDisconnectedPeers(_activePeerIdsScratch);
		if (_peerMissedPosePawns.Count == 0)
		{
			return;
		}
		_stalePeerIdsScratch.Clear();
		foreach (int key in _peerMissedPosePawns.Keys)
		{
			if (!_activePeerIdsScratch.Contains(key))
			{
				_stalePeerIdsScratch.Add(key);
			}
		}
		for (int j = 0; j < _stalePeerIdsScratch.Count; j++)
		{
			_peerMissedPosePawns.Remove(_stalePeerIdsScratch[j]);
		}
	}

	internal void RecordMissedPosesForPeer(int peerId, int mapId, IReadOnlyList<PawnPoseEntry> missed)
	{
		if (!_peerMissedPosePawns.TryGetValue(peerId, out Dictionary<int, HashSet<int>> value))
		{
			value = new Dictionary<int, HashSet<int>>();
			_peerMissedPosePawns[peerId] = value;
		}
		if (!value.TryGetValue(mapId, out var value2))
		{
			HashSet<int> hashSet = (value[mapId] = new HashSet<int>());
			value2 = hashSet;
		}
		for (int i = 0; i < missed.Count; i++)
		{
			value2.Add(missed[i].ThingId);
		}
	}

	internal void ClearMissedPosesForPeer(int peerId, int mapId, IReadOnlyList<PawnPoseEntry> delivered)
	{
		if (!_peerMissedPosePawns.TryGetValue(peerId, out Dictionary<int, HashSet<int>> value) || !value.TryGetValue(mapId, out var value2))
		{
			return;
		}
		for (int i = 0; i < delivered.Count; i++)
		{
			value2.Remove(delivered[i].ThingId);
		}
		if (value2.Count == 0)
		{
			value.Remove(mapId);
			if (value.Count == 0)
			{
				_peerMissedPosePawns.Remove(peerId);
			}
		}
	}

	private void FlushMissedPawnPosesForMap(IReadOnlyList<AuthenticatedPeer> peers, int mapId, HashSet<int> spawnedPawnIds, long epoch, int hostTick)
	{
		for (int i = 0; i < peers.Count; i++)
		{
			int peerId = peers[i].PeerId;
			if (_congestedPosePeersScratch.Contains(peerId) || !_peerMissedPosePawns.TryGetValue(peerId, out Dictionary<int, HashSet<int>> value) || !value.TryGetValue(mapId, out var value2) || value2.Count == 0)
			{
				continue;
			}
			_peerCatchupPosesScratch.Clear();
			_staleMissedPawnIdsScratch.Clear();
			foreach (int item in value2)
			{
				if (_lastPawnPoses.TryGetValue(item, out var value3) && spawnedPawnIds.Contains(item))
				{
					if (_peerCatchupPosesScratch.Count < 1024)
					{
						_peerCatchupPosesScratch.Add(value3);
					}
				}
				else
				{
					_staleMissedPawnIdsScratch.Add(item);
				}
			}
			for (int j = 0; j < _staleMissedPawnIdsScratch.Count; j++)
			{
				value2.Remove(_staleMissedPawnIdsScratch[j]);
			}
			if (_peerCatchupPosesScratch.Count > 0)
			{
				byte[] array = SyncWireCodec.EncodePawnPoseBatch(new PawnPoseBatchMessage(epoch, mapId, hostTick, _peerCatchupPosesScratch));
				if (RimCoopSession.TrySendToPeer(peerId, PacketType.PawnPoseBatch, array, dropIfFull: true))
				{
					PoseSendSucceeded++;
					PosesBatchesSent++;
					for (int k = 0; k < _peerCatchupPosesScratch.Count; k++)
					{
						value2.Remove(_peerCatchupPosesScratch[k].ThingId);
					}
				}
				else
				{
					PoseSendDropped++;
				}
			}
			if (value2.Count == 0)
			{
				value.Remove(mapId);
				if (value.Count == 0)
				{
					_peerMissedPosePawns.Remove(peerId);
				}
			}
		}
	}

	private void TrackAndEmitPawnPathDest(Map map, Pawn pawn, bool moving)
	{
		PawnPathDestSnapshot pawnPathDestSnapshot;
		if (moving && pawn.pather != null && PatherDestinationField?.GetValue(pawn.pather) is LocalTargetInfo { IsValid: not false } localTargetInfo)
		{
			byte peMode = (byte)((!(PatherPeModeField?.GetValue(pawn.pather) is PathEndMode pathEndMode)) ? PathEndMode.OnCell : pathEndMode);
			pawnPathDestSnapshot = new PawnPathDestSnapshot(Moving: true, (short)localTargetInfo.Cell.x, (short)localTargetInfo.Cell.z, peMode);
		}
		else
		{
			pawnPathDestSnapshot = new PawnPathDestSnapshot(Moving: false, (short)pawn.Position.x, (short)pawn.Position.z, 0);
		}
		if (!_lastPawnPathDests.TryGetValue(pawn.thingIDNumber, out var value) || !(value == pawnPathDestSnapshot))
		{
			_lastPawnPathDests[pawn.thingIDNumber] = pawnPathDestSnapshot;
			NotifyVisualEvent(map, new VisualEventEntry(VisualEventKind.PawnPathDest, pawn.thingIDNumber.ToString(CultureInfo.InvariantCulture), pawnPathDestSnapshot.DestX, pawnPathDestSnapshot.DestZ, pawnPathDestSnapshot.Moving ? 1f : 0f, pawnPathDestSnapshot.PeMode));
		}
	}

	private void TrackAndEmitPawnAimStance(Map map, Pawn pawn)
	{
		Stance stance = pawn.stances?.curStance;
		byte b = 0;
		byte b2 = 0;
		int num = -1;
		short num2 = 0;
		short num3 = 0;
		int num4 = 0;
		float scale = 1f;
		if (stance is Stance_Busy { ticksLeft: >0 } stance_Busy)
		{
			if (stance_Busy is Stance_Warmup obj)
			{
				b = 1;
				if (StanceWarmupDrawAimPieField?.GetValue(obj) is true)
				{
					b2 |= 4;
				}
				scale = ((StanceBusyPieSizeFactorField?.GetValue(obj) is float num6 && float.IsFinite(num6) && num6 > 0f) ? num6 : 1f);
			}
			else if (stance_Busy is Stance_Cooldown)
			{
				b = 2;
			}
			if (b != 0)
			{
				b2 |= b;
				if (stance_Busy.neverAimWeapon)
				{
					b2 |= 8;
				}
				num4 = stance_Busy.ticksLeft;
				if (stance_Busy.focusTarg.IsValid)
				{
					if (stance_Busy.focusTarg.HasThing && stance_Busy.focusTarg.Thing != null)
					{
						num = stance_Busy.focusTarg.Thing.thingIDNumber;
					}
					IntVec3 cell = stance_Busy.focusTarg.Cell;
					num2 = (short)Math.Clamp(cell.x, -32768, 32767);
					num3 = (short)Math.Clamp(cell.z, -32768, 32767);
				}
			}
		}
		Stance item = ((b != 0) ? stance : null);
		(Stance, byte, int, short, short) value = (item, b2, num, num2, num3);
		if ((!_lastPawnAimStances.TryGetValue(pawn.thingIDNumber, out (Stance, byte, int, short, short) value2) || value2.Item1 != value.Item1 || value2.Item2 != value.Item2 || value2.Item3 != value.Item3 || value2.Item4 != value.Item4 || value2.Item5 != value.Item5) && (b != 0 || _lastPawnAimStances.ContainsKey(pawn.thingIDNumber)))
		{
			if (b == 0)
			{
				_lastPawnAimStances.Remove(pawn.thingIDNumber);
			}
			else
			{
				_lastPawnAimStances[pawn.thingIDNumber] = value;
			}
			string defOrText = string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}", pawn.thingIDNumber, num4, num);
			NotifyVisualEvent(map, new VisualEventEntry(VisualEventKind.PawnAimStance, defOrText, num2, num3, scale, b2));
		}
	}

	private void PollWorkProgressBars(long nowMs)
	{
		if (nowMs - _lastWorkProgressPollMs < 200)
		{
			return;
		}
		_lastWorkProgressPollMs = nowMs;
		List<Map> list = Current.Game?.Maps;
		if (list == null)
		{
			return;
		}
		ThingDef namedSilentFail = DefDatabase<ThingDef>.GetNamedSilentFail("Mote_ProgressBar");
		if (namedSilentFail == null)
		{
			return;
		}
		_seenWorkProgressBarKeys.Clear();
		for (int i = 0; i < list.Count; i++)
		{
			Map map = list[i];
			List<Thing> list2 = map?.listerThings?.ThingsOfDef(namedSilentFail);
			if (map == null || list2 == null)
			{
				continue;
			}
			for (int j = 0; j < list2.Count; j++)
			{
				Thing thing = list2[j];
				if (thing is MoteProgressBar moteProgressBar && thing.Spawned)
				{
					int hashCode = RuntimeHelpers.GetHashCode(moteProgressBar);
					_seenWorkProgressBarKeys.Add(hashCode);
					float num = Math.Clamp(moteProgressBar.progress, 0f, 1f);
					int quantizedPct = QuantizeWorkProgress(num);
					float x = moteProgressBar.exactPosition.x;
					float z = moteProgressBar.exactPosition.z;
					WorkProgressSnapshot value = new WorkProgressSnapshot(map.uniqueID, x, z, quantizedPct, moteProgressBar.offsetZ, moteProgressBar.alwaysShow);
					if (!_lastWorkProgressBars.TryGetValue(hashCode, out var value2) || value2.MapId != value.MapId || value2.QuantizedPct != value.QuantizedPct || value2.AlwaysShow != value.AlwaysShow || !(MathF.Abs(value2.X - value.X) <= 0.15f) || !(MathF.Abs(value2.Z - value.Z) <= 0.15f) || !(MathF.Abs(value2.OffsetZ - value.OffsetZ) <= 0.05f))
					{
						_lastWorkProgressBars[hashCode] = value;
						NotifyVisualEvent(map, new VisualEventEntry(VisualEventKind.WorkProgress, SyncWireCodec.PackWorkProgress(hashCode, moteProgressBar.offsetZ), x, z, num, moteProgressBar.alwaysShow ? ((byte)1) : ((byte)0)));
					}
				}
			}
		}
		if (_lastWorkProgressBars.Count <= _seenWorkProgressBarKeys.Count)
		{
			return;
		}
		_staleWorkProgressBarKeys.Clear();
		foreach (KeyValuePair<int, WorkProgressSnapshot> lastWorkProgressBar in _lastWorkProgressBars)
		{
			if (!_seenWorkProgressBarKeys.Contains(lastWorkProgressBar.Key))
			{
				_staleWorkProgressBarKeys.Add(lastWorkProgressBar.Key);
			}
		}
		for (int k = 0; k < _staleWorkProgressBarKeys.Count; k++)
		{
			int num2 = _staleWorkProgressBarKeys[k];
			WorkProgressSnapshot workProgressSnapshot = _lastWorkProgressBars[num2];
			_lastWorkProgressBars.Remove(num2);
			Map map2 = FindMapById(workProgressSnapshot.MapId);
			if (map2 != null)
			{
				NotifyVisualEvent(map2, new VisualEventEntry(VisualEventKind.WorkProgress, SyncWireCodec.PackWorkProgress(num2, workProgressSnapshot.OffsetZ), workProgressSnapshot.X, workProgressSnapshot.Z, -1f, 0));
			}
		}
		_staleWorkProgressBarKeys.Clear();
	}

	private static PawnPoseEntry CapturePawnPose(Pawn pawn)
	{
		bool flag = false;
		IntVec3 intVec = pawn.Position;
		float moveProgress = 0f;
		if (pawn.pather != null)
		{
			object obj = PatherMovingField?.GetValue(pawn.pather);
			flag = obj is bool && (bool)obj;
			if (flag)
			{
				intVec = pawn.pather.nextCell;
				float movePercentage = pawn.pather.MovePercentage;
				if (movePercentage > 0f)
				{
					moveProgress = Math.Clamp(movePercentage, 0f, 1f);
				}
				else
				{
					float nextCellCostTotal = pawn.pather.nextCellCostTotal;
					moveProgress = ((nextCellCostTotal > 0.0001f) ? Math.Clamp(1f - pawn.pather.nextCellCostLeft / nextCellCostTotal, 0f, 1f) : 0f);
				}
			}
		}
		PawnPoseFlags pawnPoseFlags = PawnPoseFlags.None;
		if (flag)
		{
			pawnPoseFlags |= PawnPoseFlags.Moving;
		}
		if (pawn.Drafted)
		{
			pawnPoseFlags |= PawnPoseFlags.Drafted;
		}
		if (pawn.Downed)
		{
			pawnPoseFlags |= PawnPoseFlags.Downed;
		}
		if (pawn.Dead)
		{
			pawnPoseFlags |= PawnPoseFlags.Dead;
		}
		PawnPosture pawnPosture = PawnPosture.Standing;
		try
		{
			pawnPosture = pawn.GetPosture();
		}
		catch (Exception ex)
		{
		    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "HostSyncPublisher.Poses.Catch1", ex);
			pawnPosture = ((pawn.Downed || pawn.Dead) ? PawnPosture.LayingOnGroundNormal : (pawn.jobs?.posture ?? PawnPosture.Standing));
		}
		if (pawnPosture != PawnPosture.Standing)
		{
			pawnPoseFlags |= PawnPoseFlags.LayingPosture;
			if ((pawnPosture & PawnPosture.InBedMask) != PawnPosture.Standing)
			{
				pawnPoseFlags |= PawnPoseFlags.LayingInBed;
			}
			if ((pawnPosture & PawnPosture.FaceUpMask) != PawnPosture.Standing)
			{
				pawnPoseFlags |= PawnPoseFlags.LayingFaceUp;
			}
		}
		Vector3 vector;
		if (pawn.GetType() == typeof(Pawn) && pawn.Drawer?.tweener != null)
		{
			pawn.Drawer.tweener.PreDrawPosCalculation();
			vector = pawn.Drawer.tweener.TweenedPos;
		}
		else
		{
			vector = pawn.DrawPos;
		}
		float num = pawn.pather?.lastMoveDirection ?? pawn.Rotation.AsAngle;
		if (!float.IsFinite(num))
		{
			num = pawn.Rotation.AsAngle;
		}
		return new PawnPoseEntry(pawn.thingIDNumber, (short)pawn.Position.x, (short)pawn.Position.z, (short)intVec.x, (short)intVec.z, pawn.Rotation.AsByte, vector.x, vector.z, num, moveProgress, pawnPoseFlags)
		{
			Visual = ClientAnimationDriver.CaptureRenderInputs(pawn, flag)
		};
	}

	private void PollColonistCustomComps(Map map, IReadOnlyList<AuthenticatedPeer> peers, long nowMs)
	{
		if (peers.Count == 0 || !ShouldPublish)
		{
			return;
		}
		Faction faction = Current.Game?.World?.factionManager?.OfPlayer;
		IReadOnlyList<Pawn> readOnlyList = map.mapPawns?.AllPawnsSpawned;
		if (faction == null || readOnlyList == null || readOnlyList.Count == 0)
		{
			return;
		}
		List<Pawn> list = null;
		for (int i = 0; i < readOnlyList.Count; i++)
		{
			Pawn pawn = readOnlyList[i];
			if (IsPeriodicVitalsPollCandidate(pawn, faction))
			{
				if (list == null)
				{
					list = new List<Pawn>(8);
				}
				list.Add(pawn);
			}
		}
		if (list == null || list.Count == 0)
		{
			return;
		}
		int uniqueID = map.uniqueID;
		int num = _colonistCompCursor.GetValueOrDefault(uniqueID) % list.Count;
		int num2 = 0;
		long timestamp = Stopwatch.GetTimestamp();
		int num3 = Math.Min(list.Count, 2);
		while (num2 < num3 && (num2 <= 0 || !(Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds >= 1.0)))
		{
			int index = (num + num2) % list.Count;
			num2++;
			Pawn pawn2 = list[index];
			if (pawn2 == null || !pawn2.Spawned || pawn2.Map != map)
			{
				continue;
			}
			(int, int) key = (uniqueID, pawn2.thingIDNumber);
			if (_lastColonistCompPushMs.TryGetValue(key, out var value) && nowMs - value < 1000)
			{
				continue;
			}
			List<PawnCustomCompEntry> list2 = CollectChangedColonistCustomComps(uniqueID, pawn2, _lastColonistCompHash, _lastColonistCompFastDigest);
			ulong num4 = ComputeColonistNeedsSignature(pawn2);
			ulong num5 = ComputeColonistHediffSignature(pawn2);
			ulong num6 = ComputeColonistSkillsSignature(pawn2);
			ulong num7 = ComputeColonistMemoriesSignature(pawn2);
			ulong num8 = ComputeColonistAbilitiesSignature(pawn2);
			ulong num9 = ComputeColonistEntropySignature(pawn2);
			ulong immSig = ComputeColonistImmunitySignature(pawn2);
			string text = CapturePawnJobReport(pawn2);
			(ulong, ulong, ulong, ulong, ulong, ulong, string) value2;
			bool num10 = _lastColonistVitalsSig.TryGetValue(key, out value2);
			var immKey = (RimCoopSession.HostEpoch, uniqueID, pawn2.thingIDNumber);
			bool hasPrevImm = _lastColonistImmunitySig.TryGetValue(immKey, out ulong prevImmSig);
			bool flag = !num10 || value2.Item1 != num4;
			bool flag2 = !num10 || value2.Item2 != num5;
			bool flag3 = !num10 || value2.Item3 != num6;
			bool flag4 = !num10 || value2.Item4 != num7;
			bool flag5 = !num10 || value2.Item5 != num8;
			bool flag6 = !num10 || value2.Item6 != num9;
			bool flag7 = !num10 || !string.Equals(value2.Item7, text, StringComparison.Ordinal);
			bool flag8 = list2 != null && list2.Count > 0;
			bool flagImm = !hasPrevImm || prevImmSig != immSig;
			if (!(flag || flag2 || flag3 || flag4 || flag5 || flag6 || flag7 || flag8 || flagImm))
			{
					continue;
				}
				_lastColonistCompPushMs[key] = nowMs;
				_lastColonistVitalsSig[key] = (num4, num5, num6, num7, num8, num9, text);
				if (_lastColonistImmunitySig.Count > 4096)
					_lastColonistImmunitySig.Clear();
				_lastColonistImmunitySig[immKey] = immSig;
			List<PawnNeedEntry> list3 = null;
			if (flag)
			{
				List<Need> list4 = pawn2.needs?.AllNeeds;
				if (list4 != null && list4.Count > 0)
				{
					list3 = new List<PawnNeedEntry>(list4.Count);
					for (int j = 0; j < list4.Count; j++)
					{
						Need need = list4[j];
						if (need?.def != null)
						{
							list3.Add(new PawnNeedEntry(need.def.defName, need.CurLevel));
						}
					}
				}
			}
			string text2 = string.Empty;
			if (flag2)
			{
				HediffSet hediffSet = pawn2.health?.hediffSet;
				if (hediffSet != null && ThingScribeSerializer.TrySerializeExposable(hediffSet, out string xml) && Encoding.UTF8.GetByteCount(xml) <= 16777216)
				{
					text2 = xml;
				}
			}
			string text3 = string.Empty;
			if (flag5 && pawn2.abilities != null && ThingScribeSerializer.TrySerializeExposable(pawn2.abilities, out string xml2) && Encoding.UTF8.GetByteCount(xml2) <= 16777216)
			{
				text3 = xml2;
			}
			string text4 = string.Empty;
			if (flag6 && pawn2.psychicEntropy != null && ThingScribeSerializer.TrySerializeExposable(pawn2.psychicEntropy, out string xml3) && Encoding.UTF8.GetByteCount(xml3) <= 16777216)
			{
				text4 = xml3;
			}
			string text5 = string.Empty;
			if (flag3 && pawn2.skills != null && ThingScribeSerializer.TrySerializeExposable(pawn2.skills, out string xml4) && Encoding.UTF8.GetByteCount(xml4) <= 16777216)
			{
				text5 = xml4;
			}
			string text6 = string.Empty;
			if (flag4)
			{
			MemoryThoughtHandler memoryThoughtHandler = pawn2.needs?.mood?.thoughts?.memories;
			if (memoryThoughtHandler != null && ThingScribeSerializer.TrySerializeExposable(memoryThoughtHandler, out string xml5) && Encoding.UTF8.GetByteCount(xml5) <= 16777216)
			{
			text6 = xml5;
			}
			}
			string immunityXml = string.Empty;
			if (flagImm && pawn2.health?.immunity != null && ThingScribeSerializer.TrySerializeExposable(pawn2.health.immunity, out string xmlImm) && Encoding.UTF8.GetByteCount(xmlImm) <= 16777216)
			{
			 immunityXml = xmlImm;
			}
			if (flag8)
			{
			 SendIncrementalCatalogForThing(peers, pawn2, RimCoopSession.HostEpoch);
			}
			long hostEpoch = RimCoopSession.HostEpoch;
			int thingIDNumber = pawn2.thingIDNumber;
			IReadOnlyList<PawnNeedEntry> readOnlyList2 = list3;
			IReadOnlyList<PawnNeedEntry> needs = readOnlyList2 ?? Array.Empty<PawnNeedEntry>();
			string hediffSetXml = text2;
			string empty = string.Empty;
			string empty2 = string.Empty;
				string abilitiesXml = text3;
				string psychicEntropyXml = text4;
				string skillsXml = text5;
				string memoriesXml = text6;
				PawnInspectSyncMessage msg = new PawnInspectSyncMessage(hostEpoch, uniqueID, thingIDNumber, text, needs, hediffSetXml, empty, empty2, abilitiesXml, psychicEntropyXml, list2, null, skillsXml, memoriesXml, immunityXml);
			Broadcast(peers, PacketType.PawnInspectSync, SyncWireCodec.EncodePawnInspectSync(msg), !flag8);
		}
		_colonistCompCursor[uniqueID] = (num + num2) % list.Count;
	}

	private static string CapturePawnJobReport(Pawn pawn)
	{
		try
		{
			return pawn.GetJobReport() ?? string.Empty;
		}
		catch (Exception ex)
		{
		    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "HostSyncPublisher.Poses.Catch2", ex);
			return pawn.jobs?.curDriver?.GetReport() ?? string.Empty;
		}
	}

	internal static bool IsPeriodicVitalsPollCandidate(Pawn? pawn, Faction? playerFaction)
	{
		if (pawn == null || !pawn.Spawned || playerFaction == null)
		{
			return false;
		}
		if ((pawn.Faction == playerFaction && (pawn.IsColonist || pawn.IsSlaveOfColony)) || pawn.IsPrisonerOfColony || pawn.IsColonyMechPlayerControlled)
		{
			return true;
		}
		if (pawn.GetComp<CompActivity>() == null && pawn.GetComp<CompProjectileInterceptor>() == null && pawn.GetComp<CompCanBeDormant>() == null && pawn.GetComp<CompInteractable>() == null)
		{
			return pawn.GetComp<CompShield>() != null;
		}
		return true;
	}

	internal static ulong ComputeColonistAbilitiesSignature(Pawn pawn)
	{
		List<Ability> list = pawn.abilities?.abilities;
		if (list == null || list.Count == 0)
		{
			return 0uL;
		}
		bool flag = Current.Game?.tickManager != null;
		ulong num = SyncHash.OffsetBasis;
		SyncHash.Mix(ref num, (uint)list.Count);
		for (int i = 0; i < list.Count; i++)
		{
			Ability ability = list[i];
			if (ability?.def != null)
			{
				SyncHash.Mix(ref num, ability.def.shortHash);
				int num2 = (flag ? (ability.CooldownTicksRemaining / 60) : 0);
				SyncHash.Mix(ref num, (uint)num2);
				SyncHash.Mix(ref num, (uint)ability.RemainingCharges);
				SyncHash.Mix(ref num, (uint)ability.maxCharges);
			}
		}
		return num;
		}

		internal static ulong ComputeColonistImmunitySignature(Pawn? pawn)
		{
			var list = pawn?.health?.immunity?.ImmunityListForReading;
			if (list == null || list.Count == 0)
			{
				return 0uL;
			}
			ulong num = SyncHash.OffsetBasis;
			SyncHash.Mix(ref num, (ulong)list.Count);
			for (int i = 0; i < list.Count; i++)
			{
				var rec = list[i];
				if (rec == null) continue;
				SyncHash.Mix(ref num, rec.hediffDef?.shortHash ?? 0u);
				SyncHash.Mix(ref num, rec.source?.shortHash ?? 0u);
				SyncHash.Mix(ref num, (uint)(int)Math.Round(rec.immunity * 100f));
			}
			return num;
		}

	internal static ulong ComputeColonistEntropySignature(Pawn pawn)
	{
		Pawn_PsychicEntropyTracker psychicEntropy = pawn.psychicEntropy;
		if (psychicEntropy == null)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		SyncHash.Mix(ref num, (uint)(int)Math.Round(psychicEntropy.EntropyValue));
		SyncHash.Mix(ref num, (uint)(int)Math.Round(psychicEntropy.CurrentPsyfocus * 100f));
		SyncHash.Mix(ref num, (uint)(int)Math.Round(psychicEntropy.TargetPsyfocus * 100f));
		SyncHash.Mix(ref num, psychicEntropy.limitEntropyAmount);
		return num;
	}

	internal static ulong ComputeColonistSkillsSignature(Pawn pawn)
	{
		List<SkillRecord> list = pawn.skills?.skills;
		if (list == null || list.Count == 0)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		for (int i = 0; i < list.Count; i++)
		{
			SkillRecord skillRecord = list[i];
			if (skillRecord?.def != null)
			{
				SyncHash.Mix(ref num, ComputeFnv1a64(skillRecord.def.defName));
				SyncHash.Mix(ref num, (uint)skillRecord.levelInt);
				SyncHash.Mix(ref num, (ulong)skillRecord.passion);
				int num2 = (int)(skillRecord.xpSinceLastLevel / 100f);
				SyncHash.Mix(ref num, (uint)num2);
				SyncHash.Mix(ref num, skillRecord.TotallyDisabled);
			}
		}
		return num;
	}

	internal static ulong ComputeColonistMemoriesSignature(Pawn pawn)
	{
		List<Thought_Memory> list = pawn.needs?.mood?.thoughts?.memories?.Memories;
		if (list == null || list.Count == 0)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		SyncHash.Mix(ref num, (uint)list.Count);
		for (int i = 0; i < list.Count; i++)
		{
			Thought_Memory thought_Memory = list[i];
			if (thought_Memory?.def != null)
			{
				SyncHash.Mix(ref num, ComputeFnv1a64(thought_Memory.def.defName));
				SyncHash.Mix(ref num, (uint)thought_Memory.CurStageIndex);
				int num2 = (int)Math.Round(thought_Memory.MoodOffset());
				SyncHash.Mix(ref num, (uint)num2);
				int num3 = thought_Memory.age / 2500;
				SyncHash.Mix(ref num, (uint)num3);
				SyncHash.Mix(ref num, (uint)(thought_Memory.otherPawn?.thingIDNumber ?? 0));
			}
		}
		return num;
	}

	internal static ulong ComputeColonistNeedsSignature(Pawn pawn)
	{
		List<Need> list = pawn.needs?.AllNeeds;
		if (list == null || list.Count == 0)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		for (int i = 0; i < list.Count; i++)
		{
			Need need = list[i];
			if (need?.def != null)
			{
				SyncHash.Mix(ref num, ComputeFnv1a64(need.def.defName));
				int num2 = (int)Math.Floor(need.CurLevelPercentage * 100f);
				SyncHash.Mix(ref num, (uint)num2);
				int needCategoryCode = GetNeedCategoryCode(need);
				if (needCategoryCode >= 0)
				{
					SyncHash.Mix(ref num, (uint)(needCategoryCode + 1));
				}
			}
		}
		return num;
	}

	private static int GetNeedCategoryCode(Need need)
	{
		if (!(need is Need_Beauty need_Beauty))
		{
			if (!(need is Need_Comfort need_Comfort))
			{
				if (!(need is Need_RoomSize need_RoomSize))
				{
					if (!(need is Need_Food need_Food))
					{
						if (!(need is Need_Rest need_Rest))
						{
							if (!(need is Need_Joy need_Joy))
							{
								if (!(need is Need_Outdoors need_Outdoors))
								{
									if (!(need is Need_Indoors need_Indoors))
									{
										if (!(need is Need_Chemical need_Chemical))
										{
											if (!(need is Need_Learning need_Learning))
											{
												if (!(need is Need_Play need_Play))
												{
													if (need is Need_Authority need_Authority)
													{
														return (int)need_Authority.CurCategory;
													}
													return -1;
												}
												return (int)need_Play.CurCategory;
											}
											return (int)need_Learning.CurCategory;
										}
										return (int)need_Chemical.CurCategory;
									}
									return (int)need_Indoors.CurCategory;
								}
								return (int)need_Outdoors.CurCategory;
							}
							return (int)need_Joy.CurCategory;
						}
						return (int)need_Rest.CurCategory;
					}
					return (int)need_Food.CurCategory;
				}
				return (int)need_RoomSize.CurCategory;
			}
			return (int)need_Comfort.CurCategory;
		}
		return (int)need_Beauty.CurCategory;
	}

	internal static ulong ComputeColonistHediffSignature(Pawn pawn)
	{
		List<Hediff> list = pawn.health?.hediffSet?.hediffs;
		if (list == null)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		SyncHash.Mix(ref num, (ulong)list.Count);
		for (int i = 0; i < list.Count; i++)
		{
			Hediff hediff = list[i];
			if (hediff?.def != null)
			{
				SyncHash.Mix(ref num, ComputeFnv1a64(hediff.def.defName));
				SyncHash.Mix(ref num, (uint)(hediff.Part?.Index ?? (-1)));
				SyncHash.Mix(ref num, (uint)(int)Math.Round(hediff.Severity * 50f));
				SyncHash.Mix(ref num, (uint)(hediff.CurStageIndex + 1));
				SyncHash.Mix(ref num, (ulong)(hediff.IsTended() ? 1 : 0));
				if (hediff is Hediff_Injury hediff_Injury)
				{
					uint num2 = (hediff_Injury.IsPermanent() ? 1u : 0u) | (uint)(hediff_Injury.Bleeding ? 2 : 0);
					SyncHash.Mix(ref num, num2);
				}
				HediffComp_TendDuration hediffComp_TendDuration = hediff.TryGetComp<HediffComp_TendDuration>();
				if (hediffComp_TendDuration != null)
				{
					SyncHash.Mix(ref num, (uint)(int)Math.Round(hediffComp_TendDuration.tendQuality * 20f));
					SyncHash.Mix(ref num, (uint)(Math.Max(-1, hediffComp_TendDuration.tendTicksLeft) / 2500));
				}
				HediffComp_Disappears hediffComp_Disappears = hediff.TryGetComp<HediffComp_Disappears>();
				if (hediffComp_Disappears != null)
				{
					SyncHash.Mix(ref num, (uint)(Math.Max(0, hediffComp_Disappears.ticksToDisappear) / 2500));
				}
			}
		}
		return num;
	}

	internal static List<PawnCustomCompEntry>? CollectChangedColonistCustomComps(
		int mapId,
		Pawn? pawn,
		Dictionary<(int MapId, int ThingId, int CompIndex), ulong> hashCache,
		Dictionary<(int MapId, int ThingId, int CompIndex), ulong>? fastDigestCache = null)
	{
		List<ThingComp> list = pawn?.AllComps;
		if (pawn == null || list == null || list.Count == 0)
		{
			return null;
		}
		List<PawnCustomCompEntry> list2 = null;
		int num = 0;
		for (int i = 0; i < list.Count; i++)
		{
			if (num >= 256)
			{
				break;
			}
			ThingComp comp = list[i];
			if (!ThingScribeSerializer.IsSyncablePawnInspectComp(comp))
			{
				continue;
			}
			num++;
			string text = ComponentIdentity.Key(comp);
			if (string.IsNullOrEmpty(text))
			{
				continue;
			}
			(int, int, int) key = (mapId, pawn.thingIDNumber, i);
			ulong fastDigest = 0uL;
			bool hasFastDigest = fastDigestCache != null &&
			                     SectorIntegrityReconciler.TryComputeFastSingleCompDigest(comp, out fastDigest);
			if (hasFastDigest &&
			    hashCache.ContainsKey(key) &&
			    fastDigestCache!.TryGetValue(key, out ulong prevFast) &&
			    prevFast == fastDigest)
			{
				continue;
			}
			if (!ThingScribeSerializer.TrySerializeThingComp(comp, out string xml) || string.IsNullOrEmpty(xml) || Encoding.UTF8.GetByteCount(xml) > 16777216)
			{
				continue;
			}
			if (hasFastDigest)
			{
				fastDigestCache![key] = fastDigest;
			}
			else
			{
				fastDigestCache?.Remove(key);
			}
			ulong num2 = ComputeFnv1a64(xml);
			ulong value;
			bool num3 = hashCache.TryGetValue(key, out value);
			hashCache[key] = num2;
			if (num3 && value != num2)
			{
				if (list2 == null)
				{
					list2 = new List<PawnCustomCompEntry>(2);
				}
				list2.Add(new PawnCustomCompEntry(i, text, xml));
			}
		}
		return list2;
	}

	private void PollSpawnedPawnTradeAndInventory(Map map, IReadOnlyList<AuthenticatedPeer> peers)
	{
		IReadOnlyList<Pawn> readOnlyList = map.mapPawns?.AllPawnsSpawned;
		if (readOnlyList == null)
		{
			return;
		}
		int uniqueID = map.uniqueID;
		for (int i = 0; i < readOnlyList.Count; i++)
		{
			Pawn pawn = readOnlyList[i];
			if (pawn == null || !pawn.Spawned)
			{
				continue;
			}
			(int, int) key = (uniqueID, pawn.thingIDNumber);
			ulong num = ComputePawnTradeInventorySignature(pawn);
			ulong value;
			bool num2 = _lastPawnTradeInvSig.TryGetValue(key, out value);
			_lastPawnTradeInvSig[key] = num;
			bool flag;
			if (!num2)
			{
				if (pawn.carryTracker?.CarriedThing == null)
				{
					if (pawn.trader != null)
					{
						Pawn_MindState mindState = pawn.mindState;
						if (mindState != null)
						{
							flag = mindState.wantsToTradeWithColony;
							goto IL_015c;
						}
					}
					goto IL_00bd;
				}
				goto IL_0163;
			}
			flag = value != num;
			goto IL_015c;
			IL_00bd:
			if (pawn.carryTracker?.CarriedThing is Pawn patient)
			{
				PollPatientHealth(map, patient, pawn.thingIDNumber, peers, active: true);
			}
			else
			{
				Thing thing = pawn.CurJob?.targetA.Thing;
				if (thing is Pawn pawn2 && thing.Spawned && pawn2.Downed && pawn2 != pawn && pawn2.Map == map)
				{
					PollPatientHealth(map, pawn2, -1, peers, active: true);
				}
			}
			if (_patients.ContainsKey(key))
			{
				PollPatientHealth(map, pawn, -1, peers, active: false);
			}
			continue;
			IL_015c:
			if (!flag)
			{
				goto IL_00bd;
			}
			goto IL_0163;
			IL_0163:
			NotifyThingRefreshed(pawn, map);
			goto IL_00bd;
		}
	}

	private void PollPatientHealth(Map map, Pawn patient, int carrierId, IReadOnlyList<AuthenticatedPeer> peers, bool active)
	{
		(int, int) tuple = (map.uniqueID, patient.thingIDNumber);
		int ticksGame = Current.Game.tickManager.TicksGame;
		PatientSample value;
		bool flag = _patients.TryGetValue(tuple, out value);
		int num = (active ? ticksGame : value.LastActiveTick);
		if (active || ticksGame - num < 600)
		{
			_observedPatients.Add(tuple);
		}
		if (carrierId >= 0 && _pendingRefreshKeys.Contains((map.uniqueID, carrierId)))
		{
			return;
		}
		if (flag && value.CarrierId == carrierId && value.Tick == ticksGame)
		{
			if (active && value.LastActiveTick != ticksGame)
			{
				_patients[tuple] = value with
				{
					LastActiveTick = ticksGame
				};
			}
			return;
		}
		HediffSet hediffSet = patient.health?.hediffSet;
		if (hediffSet == null || !ThingScribeSerializer.TrySerializeExposable(hediffSet, out string xml))
		{
		return;
		}
		string patientImmXml = string.Empty;
		if (patient.health?.immunity?.ImmunityListForReading is { Count: > 0 } &&
		    ThingScribeSerializer.TrySerializeExposable(patient.health.immunity, out string pImm) &&
		   Encoding.UTF8.GetByteCount(pImm) <= 16777216)
		{
		patientImmXml = pImm;
		}
		ulong num2 = ComputeFnv1a64(xml) ^ (ComputeFnv1a64(patientImmXml) * SyncHash.Prime);
			if (!flag || value.CarrierId != carrierId || value.Hash != num2)
			{
				if (Encoding.UTF8.GetByteCount(xml) > 16777216)
				{
					return;
				}
				PawnInspectSyncMessage pawnInspectSyncMessage = new PawnInspectSyncMessage(RimCoopSession.HostEpoch, map.uniqueID, patient.thingIDNumber, "", Array.Empty<PawnNeedEntry>(), xml, "", "", "", "", null, carrierId, ImmunityXml: patientImmXml);
			SendIncrementalCatalogForThing(peers, patient, pawnInspectSyncMessage.HostEpoch);
			Broadcast(peers, PacketType.PawnInspectSync, SyncWireCodec.EncodePawnInspectSync(pawnInspectSyncMessage), dropIfFull: false);
		}
		_patients[tuple] = new PatientSample(carrierId, ticksGame, num, num2);
	}

	internal static ulong ComputePawnTradeInventorySignature(Pawn? p)
	{
		if (p == null)
		{
			return 0uL;
		}
		ulong reference = SyncHash.OffsetBasis;
		Mix(ref reference, (ulong)((p.mindState?.wantsToTradeWithColony ?? false) ? 1 : 0));
		Mix(ref reference, (p.mindState?.inspirationHandler?.CurStateDef?.shortHash).GetValueOrDefault());
		if (p.mindState != null)
		{
			int valueOrDefault = (Current.Game?.tickManager?.TicksGame).GetValueOrDefault();
			bool flag = p.mindState.lastRotStinkTick >= 0 && (valueOrDefault <= 0 || valueOrDefault <= p.mindState.lastRotStinkTick + 1800);
			Mix(ref reference, (ulong)(flag ? 1 : 0));
			Mix(ref reference, flag ? ((uint)(p.mindState.lastRotStinkTick / 600)) : 0u);
			Mix(ref reference, (uint)(p.mindState.lastTakeRecreationalDrugTick / 2500));
			Mix(ref reference, (uint)(p.mindState.lastHumanMeatIngestedTick / 2500));
		}
		if (p.playerSettings != null)
		{
			Mix(ref reference, (ulong)(p.playerSettings.selfTend ? 1 : 0));
			Mix(ref reference, (ulong)p.playerSettings.medCare);
			Mix(ref reference, (uint)p.playerSettings.hostilityResponse);
		}
		if (p.mutant != null)
		{
			Mix(ref reference, p.mutant.Def?.shortHash ?? 0);
			Mix(ref reference, (ulong)(p.mutant.HasTurned ? 1 : 0));
			Mix(ref reference, (ulong)p.mutant.rotStage);
		}
		else
		{
			Mix(ref reference, 0uL);
		}
		Mix(ref reference, ComputeFnv1a64(p.trader?.traderKind?.defName ?? string.Empty));
		Thing thing = p.carryTracker?.CarriedThing;
		if (thing != null)
		{
			Mix(ref reference, (uint)thing.thingIDNumber);
			Mix(ref reference, (uint)thing.stackCount);
		}
		Pawn_InventoryTracker inventory = p.inventory;
		if (inventory != null)
		{
			Mix(ref reference, (ulong)(inventory.UnloadEverything ? 1 : 0));
			ThingOwner<Thing> innerContainer = inventory.innerContainer;
			if (innerContainer != null)
			{
				Mix(ref reference, (ulong)innerContainer.Count);
				for (int i = 0; i < innerContainer.Count; i++)
				{
					Thing thing2 = innerContainer[i];
					if (thing2 != null)
					{
						Mix(ref reference, (uint)thing2.thingIDNumber);
						Mix(ref reference, (uint)thing2.stackCount);
						Mix(ref reference, (uint)thing2.HitPoints);
					}
				}
			}
		}
		List<ThingWithComps> list = p.equipment?.AllEquipmentListForReading;
		if (list != null)
		{
			Mix(ref reference, (ulong)list.Count);
			for (int j = 0; j < list.Count; j++)
			{
				ThingWithComps thingWithComps = list[j];
				if (thingWithComps != null)
				{
				Mix(ref reference, (uint)thingWithComps.thingIDNumber);
				Mix(ref reference, (uint)thingWithComps.HitPoints);
				Mix(ref reference, (thingWithComps.StyleDef ?? thingWithComps.GetComp<CompStyleable>()?.styleDef)?.shortHash ?? 0);
				MixHeldGearItemComps(ref reference, thingWithComps);
				 }
				 }
				}
				List<Apparel> list2 = p.apparel?.WornApparel;
				if (list2 != null)
				{
				Mix(ref reference, (ulong)list2.Count);
				for (int k = 0; k < list2.Count; k++)
				{
				Apparel apparel = list2[k];
				if (apparel != null)
				{
				Mix(ref reference, (uint)apparel.thingIDNumber);
				Mix(ref reference, (uint)apparel.HitPoints);
				Mix(ref reference, (apparel.StyleDef ?? apparel.GetComp<CompStyleable>()?.styleDef)?.shortHash ?? 0);
				Mix(ref reference, (ulong)(apparel.WornByCorpse ? 1 : 0));
				   Mix(ref reference, (ulong)(p.apparel!.IsLocked(apparel) ? 1 : 0));
						MixHeldGearItemComps(ref reference, apparel);
					}
				}
			}
			List<Apparel> forcedApparel = p.outfits?.forcedHandler?.ForcedApparel;
			if (forcedApparel != null)
			{
				Mix(ref reference, (ulong)forcedApparel.Count);
				for (int fa = 0; fa < forcedApparel.Count; fa++)
				{
					Apparel forced = forcedApparel[fa];
					if (forced != null)
					{
						Mix(ref reference, (uint)forced.thingIDNumber);
					}
				}
			}
		if (p.training != null)
		{
			Mix(ref reference, (uint)(p.training.attackTarget?.thingIDNumber ?? 0));
			DefMap<TrainableDef, bool> defMap = TrainingWantedField?.GetValue(p.training) as DefMap<TrainableDef, bool>;
			DefMap<TrainableDef, int> defMap2 = TrainingStepsField?.GetValue(p.training) as DefMap<TrainableDef, int>;
			DefMap<TrainableDef, bool> defMap3 = TrainingLearnedField?.GetValue(p.training) as DefMap<TrainableDef, bool>;
			List<TrainableDef> allDefsListForReading = DefDatabase<TrainableDef>.AllDefsListForReading;
			if (allDefsListForReading != null && (defMap != null || defMap2 != null || defMap3 != null))
			{
				for (int l = 0; l < allDefsListForReading.Count; l++)
				{
					TrainableDef trainableDef = allDefsListForReading[l];
					if (trainableDef != null)
					{
						uint num = (uint)(((defMap != null && defMap[trainableDef]) ? 1 : 0) | ((defMap3 != null && defMap3[trainableDef]) ? 2 : 0));
						int num2 = defMap2?[trainableDef] ?? 0;
						if (num != 0 || num2 != 0)
						{
							Mix(ref reference, trainableDef.shortHash);
							Mix(ref reference, num);
							Mix(ref reference, (uint)num2);
						}
					}
				}
			}
		}
		if (p.guest != null)
		{
		Mix(ref reference, (uint)Mathf.RoundToInt(p.guest.resistance * 10f));
		Mix(ref reference, (uint)Mathf.RoundToInt(p.guest.will * 10f));
		object obj = PawnGuestRecruitableField?.GetValue(p.guest);
		bool flag2 = obj is bool && (bool)obj;
		Mix(ref reference, (ulong)(flag2 ? 1 : 0));
		Mix(ref reference, (ulong)p.guest.GuestStatus);
		 Mix(ref reference, p.guest.ExclusiveInteractionMode?.shortHash ?? 0);
				Mix(ref reference, p.guest.slaveInteractionMode?.shortHash ?? 0);
				Mix(ref reference, (uint)(p.guest.ideoForConversion?.id ?? (-1)));
				Mix(ref reference, (ulong)(p.guest.Released ? 1 : 0));
				Mix(ref reference, (uint)(p.guest.HostFaction?.loadID ?? (-1)));
				Mix(ref reference, (uint)(p.guest.SlaveFaction?.loadID ?? (-1)));
				if (PawnGuestNonExclusiveInteractionsField?.GetValue(p.guest) is DefMap<PrisonerInteractionModeDef, bool> nonExcl)
				{
					List<PrisonerInteractionModeDef> modeDefs = DefDatabase<PrisonerInteractionModeDef>.AllDefsListForReading;
					if (modeDefs != null)
					{
						for (int m = 0; m < modeDefs.Count; m++)
						{
							PrisonerInteractionModeDef md = modeDefs[m];
							if (md != null && nonExcl[md])
							{
								Mix(ref reference, md.shortHash);
							}
						}
					}
				}
			}
		if (p.guilt != null)
		{
			bool flag3 = p.guilt.TicksUntilInnocent > 0 || (p.mindState != null && p.guilt.IsGuilty);
			Mix(ref reference, (ulong)(flag3 ? 1 : 0));
			Mix(ref reference, (ulong)(p.guilt.awaitingExecution ? 1 : 0));
			Mix(ref reference, (uint)(Math.Max(0, p.guilt.TicksUntilInnocent) / 2500));
		}
		if (p.ideo != null)
		{
			Mix(ref reference, (uint)(p.ideo.Ideo?.id ?? (-1)));
			float num3 = ((PawnIdeoCertaintyIntField?.GetValue(p.ideo) is float num4) ? num4 : 0f);
			Mix(ref reference, (uint)Mathf.RoundToInt(num3 * 100f));
		}
		if (p.styleObserver != null)
		{
			Mix(ref reference, (uint)(p.styleObserver.StyleDominanceThoughtIndex + 1));
		}
		if (p.royalty != null)
		{
			List<RoyalTitle> allTitlesForReading = p.royalty.AllTitlesForReading;
			Mix(ref reference, (ulong)(allTitlesForReading?.Count ?? 0));
			if (allTitlesForReading != null)
			{
				for (int m = 0; m < allTitlesForReading.Count; m++)
				{
					RoyalTitle royalTitle = allTitlesForReading[m];
					if (royalTitle != null)
					{
						Mix(ref reference, royalTitle.def?.shortHash ?? 0);
						Mix(ref reference, (uint)(royalTitle.faction?.loadID ?? (-1)));
						if (royalTitle.faction != null)
						{
							Mix(ref reference, (uint)(p.royalty.GetHeir(royalTitle.faction)?.thingIDNumber ?? 0));
						}
					}
				}
			}
			List<FactionPermit> allFactionPermits = p.royalty.AllFactionPermits;
			Mix(ref reference, (ulong)(allFactionPermits?.Count ?? 0));
			if (allFactionPermits != null)
			{
				for (int n = 0; n < allFactionPermits.Count; n++)
				{
					FactionPermit factionPermit = allFactionPermits[n];
					if (factionPermit != null)
					{
						Mix(ref reference, factionPermit.Permit?.shortHash ?? 0);
						Mix(ref reference, (uint)factionPermit.LastUsedTick);
					}
				}
			}
			if (RoyaltyFavorField?.GetValue(p.royalty) is Dictionary<Faction, int> dictionary)
			{
				ulong num5 = 0uL;
				ulong num6 = 0uL;
				foreach (KeyValuePair<Faction, int> item in dictionary)
				{
					ulong num7 = (ulong)(((long)(uint)(item.Key?.loadID ?? (-1)) * 2654435761L) ^ (uint)item.Value);
					num5 += num7;
					num6 ^= num7;
				}
				Mix(ref reference, (ulong)dictionary.Count);
				Mix(ref reference, num5);
				Mix(ref reference, num6);
			}
		}
		if (p.ageTracker != null)
		{
			Mix(ref reference, (ulong)(p.ageTracker.AgeBiologicalTicks / 60000));
			Mix(ref reference, (ulong)p.ageTracker.BirthAbsTicks);
			List<LifeStageAge> list3 = p.def?.race?.lifeStageAges;
			if (list3 != null && list3.Count > 0)
			{
				Mix(ref reference, (uint)p.ageTracker.CurLifeStageIndex);
				if (p.DevelopmentalStage.Juvenile())
				{
					Mix(ref reference, (uint)(int)(p.ageTracker.growthPoints * 2f));
					Mix(ref reference, (uint)p.ageTracker.GrowthTier);
					List<LearningDesireDef> list4 = p.learning?.ActiveLearningDesires;
					Mix(ref reference, (ulong)(list4?.Count ?? 0));
					if (list4 != null)
					{
						for (int num8 = 0; num8 < list4.Count; num8++)
						{
							Mix(ref reference, list4[num8]?.shortHash ?? 0);
						}
					}
				}
			}
		}
		if (p.story != null)
		{
			Mix(ref reference, p.story.Childhood?.shortHash ?? 0);
			Mix(ref reference, p.story.Adulthood?.shortHash ?? 0);
			Mix(ref reference, p.story.hairDef?.shortHash ?? 0);
			Mix(ref reference, p.story.headType?.shortHash ?? 0);
			Mix(ref reference, p.story.bodyType?.shortHash ?? 0);
			Mix(ref reference, p.story.furDef?.shortHash ?? 0);
			Mix(ref reference, ComputeFnv1a64(p.story.title ?? string.Empty));
			Color32 color = ((PawnStoryHairColorField?.GetValue(p.story) is Color color2) ? color2 : Color.white);
			Mix(ref reference, (uint)((color.r << 24) | (color.g << 16) | (color.b << 8) | color.a));
			Color? skinColorOverride = p.story.skinColorOverride;
			if (skinColorOverride.HasValue)
			{
				Color valueOrDefault2 = skinColorOverride.GetValueOrDefault();
				Color32 color3 = valueOrDefault2;
				Mix(ref reference, 1uL);
				Mix(ref reference, (uint)((color3.r << 24) | (color3.g << 16) | (color3.b << 8) | color3.a));
			}
			else
			{
				Mix(ref reference, 0uL);
			}
			List<Trait> list5 = p.story.traits?.allTraits;
			Mix(ref reference, (ulong)(list5?.Count ?? 0));
			if (list5 != null)
			{
				for (int num9 = 0; num9 < list5.Count; num9++)
				{
					Trait trait = list5[num9];
					if (trait != null)
					{
						Mix(ref reference, trait.def?.shortHash ?? 0);
						Mix(ref reference, (uint)trait.Degree);
						Mix(ref reference, (ulong)(trait.Suppressed ? 1 : 0));
					}
				}
			}
		}
		if (p.style != null)
		{
			Mix(ref reference, p.style.beardDef?.shortHash ?? 0);
			Mix(ref reference, p.style.FaceTattoo?.shortHash ?? 0);
			Mix(ref reference, p.style.BodyTattoo?.shortHash ?? 0);
			Mix(ref reference, (ulong)(p.style.LookChangeDesired ? 1 : 0));
		}
		if (p.genes != null)
		{
			Mix(ref reference, p.genes.Xenotype?.shortHash ?? 0);
			Mix(ref reference, ComputeFnv1a64(p.genes.xenotypeName ?? string.Empty));
			List<Gene> genesListForReading = p.genes.GenesListForReading;
			Mix(ref reference, (ulong)(genesListForReading?.Count ?? 0));
			if (genesListForReading != null)
			{
				for (int num10 = 0; num10 < genesListForReading.Count; num10++)
				{
					Gene gene = genesListForReading[num10];
					if (gene == null)
					{
						continue;
					}
					Mix(ref reference, gene.def?.shortHash ?? 0);
					Mix(ref reference, (ulong)(gene.Active ? 1 : 0));
					if (gene is Gene_Resource gene_Resource)
					{
						Mix(ref reference, (uint)(int)(gene_Resource.Value * 20f));
						Mix(ref reference, (uint)(int)(gene_Resource.Max * 20f));
						Mix(ref reference, (uint)(int)(gene_Resource.targetValue * 20f));
						if (gene_Resource is Gene_Hemogen gene_Hemogen)
						{
							Mix(ref reference, (ulong)(gene_Hemogen.hemogenPacksAllowed ? 1 : 0));
						}
					}
					else if (gene is Gene_Deathrest gene_Deathrest)
					{
						Mix(ref reference, (uint)(int)(gene_Deathrest.adjustedDeathrestTicks / 2500f));
						Mix(ref reference, (uint)(int)(gene_Deathrest.DeathrestPercent * 20f));
						Mix(ref reference, (uint)gene_Deathrest.CurrentCapacity);
						Mix(ref reference, (uint)gene_Deathrest.DeathrestCapacity);
						Mix(ref reference, (uint)(gene_Deathrest.BoundBuildings?.Count ?? 0));
					}
				}
			}
		}
		if (p.outfits != null)
		{
			Mix(ref reference, (uint)((PawnOutfitCurPolicyField?.GetValue(p.outfits) as Policy)?.id ?? -1));
		}
		if (p.foodRestriction != null)
		{
			Mix(ref reference, (uint)((PawnFoodCurPolicyField?.GetValue(p.foodRestriction) as Policy)?.id ?? -1));
		}
		if (p.drugs != null)
		{
			Mix(ref reference, (uint)((PawnDrugCurPolicyField?.GetValue(p.drugs) as Policy)?.id ?? -1));
		}
		if (p.reading != null)
		{
			Mix(ref reference, (uint)((PawnReadingCurPolicyField?.GetValue(p.reading) as Policy)?.id ?? -1));
		}
		if (p.timetable?.times is { } timetableTimes)
		{
			Mix(ref reference, (ulong)timetableTimes.Count);
			for (int tIdx = 0; tIdx < timetableTimes.Count; tIdx++)
			{
				Mix(ref reference, timetableTimes[tIdx]?.shortHash ?? 0);
			}
		}
		if (p.flight != null)
		{
			int flightState = PawnFlightStateField?.GetValue(p.flight) is Enum fe ? Convert.ToInt32(fe) : 0;
			Mix(ref reference, (uint)flightState);
			if (flightState is 2 or 3)
			{
				int lerpTick = PawnFlightLerpTickField?.GetValue(p.flight) is int lt ? lt : 0;
				Mix(ref reference, (uint)(lerpTick / 10));
			}
		}
		if (p.creepjoiner != null)
		{
			uint cjFlags =
				((CreepEntryLordEndedField?.GetValue(p.creepjoiner) is true) ? 1u : 0u) |
				((CreepTriggeredDownsideField?.GetValue(p.creepjoiner) is true) ? 2u : 0u) |
				((CreepTriggeredAggressiveField?.GetValue(p.creepjoiner) is true) ? 4u : 0u) |
				((CreepTriggeredRejectionField?.GetValue(p.creepjoiner) is true) ? 8u : 0u) |
				((CreepHasLeftField?.GetValue(p.creepjoiner) is true) ? 16u : 0u) |
				((CreepDuplicatedField?.GetValue(p.creepjoiner) is true) ? 32u : 0u);
			Mix(ref reference, cjFlags);
			Mix(ref reference, (uint)p.creepjoiner.joinedTick);
		}
		return reference;
		static void Mix(ref ulong reference2, ulong v) => SyncHash.Mix(ref reference2, v);
	}

	private static void MixHeldGearItemComps(ref ulong reference, ThingWithComps item)
	{
		List<ThingComp> allComps = item.AllComps;
		if (allComps == null)
		{
			return;
		}
		for (int i = 0; i < allComps.Count; i++)
		{
			ThingComp thingComp = allComps[i];
			if (thingComp is CompShield compShield)
			{
				if (compShield.parent != null)
				{
					SyncHash.Mix(ref reference, (ulong)compShield.ShieldState);
				}
				SyncHash.Mix(ref reference, (uint)(int)(compShield.Energy * 20f));
			}
			else if (thingComp is ICompWithCharges compWithCharges)
			{
				SyncHash.Mix(ref reference, (uint)compWithCharges.RemainingCharges);
			}
			else if (thingComp is CompBiocodable compBiocodable)
			{
				SyncHash.Mix(ref reference, (ulong)(compBiocodable.Biocoded ? 1 : 0));
				SyncHash.Mix(ref reference, (uint)(compBiocodable.CodedPawn?.thingIDNumber ?? 0));
			}
			else if (thingComp is CompColorable compColorable)
			{
				SyncHash.Mix(ref reference, (ulong)(compColorable.Active ? 1 : 0));
				Color32 col = compColorable.Color;
				uint colBits = (uint)col.r | ((uint)col.g << 8) | ((uint)col.b << 16) | ((uint)col.a << 24);
				SyncHash.Mix(ref reference, colBits);
				if (compColorable.DesiredColor is { } desired)
				{
					Color32 dc = desired;
					uint dBits = (uint)dc.r | ((uint)dc.g << 8) | ((uint)dc.b << 16) | ((uint)dc.a << 24);
					SyncHash.Mix(ref reference, 1uL);
					SyncHash.Mix(ref reference, dBits);
				}
				else
				{
					SyncHash.Mix(ref reference, 0uL);
				}
			}
		}
	}

	private static int CountSpawnedPawns()
	{
		List<Map> list = Current.Game?.Maps;
		if (list == null)
		{
			return 0;
		}
		int num = 0;
		for (int i = 0; i < list.Count; i++)
		{
			num += (list[i]?.mapPawns?.AllPawnsSpawnedCount).GetValueOrDefault();
		}
		return num;
	}

	private void FlushCaravanPoseBaseline(IReadOnlyList<AuthenticatedPeer> peers, long epoch, bool force = true)
	{
		if (TryBuildWorldObjectMovePayload(Find.WorldObjects, out string payload, caravansOnly: true) && payload != null)
		{
			ulong num = ComputeFnv1a64(payload);
			if (!force && _hasWorldObjectsMovePayloadHash && _lastWorldObjectsMovePayloadHash == num)
			{
				return;
			}
			MapSubstateScribeMessage msg = new MapSubstateScribeMessage(epoch, -1, MapSubstateKind.WorldObjects, payload);
			if (SendSubstate(peers, SyncWireCodec.EncodeMapSubstateScribe(msg)) == 0)
			{
				_caravanPoseBaselinePending = true;
				return;
			}
			_lastWorldObjectsMovePayloadHash = num;
			_hasWorldObjectsMovePayloadHash = true;
			WorldObjectMoveDeltasSent++;
			SubstatesSent++;
		}
		_caravanPoseBaselinePending = false;
	}

	internal void EndInspectBatch()
	{
		lastInspect = null;
	}

	private void SendPawnInspectSync(AuthenticatedPeer peer, Map map, Pawn pawn)
	{
		int ticksGame = Current.Game.tickManager.TicksGame;
		(Pawn, Map, int, byte[])? tuple = lastInspect;
		if (tuple.HasValue)
		{
			(Pawn, Map, int, byte[]) valueOrDefault = tuple.GetValueOrDefault();
			if (valueOrDefault.Item1 == pawn && valueOrDefault.Item2 == map && valueOrDefault.Item3 == ticksGame)
			{
				goto IL_0062;
			}
		}
		lastInspect = (pawn, map, ticksGame, SyncWireCodec.EncodePawnInspectSync(CapturePawnInspect(map, pawn)));
		goto IL_0062;
		IL_0062:
		if (lastInspect.HasValue)
		{
			byte[] item = lastInspect.Value.Payload;
			SendIncrementalCatalogForThing(peer, pawn, RimCoopSession.HostEpoch);
			RimCoopSession.TrySendToPeer(peer.PeerId, PacketType.PawnInspectSync, item, dropIfFull: true);
		}
	}

	internal static void PublishPawnCorrection(Map map, Pawn pawn, int? onlyPeer)
	{
		AuthenticatedPeer[] array = (from p in RimCoopSession.GetAuthenticatedPeersSnapshot()
			where (!onlyPeer.HasValue || p.PeerId == onlyPeer.Value) && MirrorWorldBootstrap.CanPublish(p.PeerId)
			select p).ToArray();
		if (array.Length != 0)
		{
			PawnInspectSyncMessage msg = CapturePawnInspect(map, pawn);
			SendIncrementalCatalogForThing(array, pawn, RimCoopSession.HostEpoch);
			Broadcast(array, PacketType.PawnInspectSync, SyncWireCodec.EncodePawnInspectSync(msg), dropIfFull: false);
		}
	}

	private static PawnInspectSyncMessage CapturePawnInspect(Map map, Pawn pawn)
	{
		string text = string.Empty;
		try
		{
			text = pawn.GetJobReport() ?? string.Empty;
		}
		catch (Exception ex)
		{
		    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "HostSyncPublisher.Poses.Catch3", ex);
		}
		List<PawnNeedEntry> list = new List<PawnNeedEntry>(8);
		List<Need> list2 = pawn.needs?.AllNeeds;
		if (list2 != null)
		{
			for (int i = 0; i < list2.Count; i++)
			{
				if (list.Count >= 64)
				{
					break;
				}
				Need need = list2[i];
				if (need?.def != null)
				{
					list.Add(new PawnNeedEntry(need.def.defName, need.CurLevel));
				}
			}
		}
		string xml = string.Empty;
		if (pawn.health?.hediffSet != null)
		{
			ThingScribeSerializer.TrySerializeExposable(pawn.health.hediffSet, out xml);
		}
		string xml2 = string.Empty;
		if (pawn.equipment != null)
		{
			ThingScribeSerializer.TrySerializeExposable(pawn.equipment, out xml2);
		}
		string xml3 = string.Empty;
		if (pawn.apparel != null)
		{
			ThingScribeSerializer.TrySerializeExposable(pawn.apparel, out xml3);
		}
		string xml4 = string.Empty;
		if (pawn.abilities != null)
		{
			ThingScribeSerializer.TrySerializeExposable(pawn.abilities, out xml4);
		}
		string xml5 = string.Empty;
		if (pawn.psychicEntropy != null)
		{
			ThingScribeSerializer.TrySerializeExposable(pawn.psychicEntropy, out xml5);
		}
		string xml6 = string.Empty;
		if (pawn.skills != null)
		{
			ThingScribeSerializer.TrySerializeExposable(pawn.skills, out xml6);
		}
		string xml7 = string.Empty;
		MemoryThoughtHandler memoryThoughtHandler = pawn.needs?.mood?.thoughts?.memories;
		if (memoryThoughtHandler != null)
		{
		ThingScribeSerializer.TrySerializeExposable(memoryThoughtHandler, out xml7);
		}
			string xmlImmunity = string.Empty;
			if (pawn.health?.immunity != null)
			{
				ThingScribeSerializer.TrySerializeExposable(pawn.health.immunity, out xmlImmunity);
			}
		List<PawnCustomCompEntry> list3 = null;
		List<ThingComp> allComps = pawn.AllComps;
		if (allComps != null)
		{
			for (int j = 0; j < allComps.Count; j++)
			{
				if ((list3?.Count ?? 0) >= 256)
				{
					break;
				}
				ThingComp comp = allComps[j];
				if (!ThingScribeSerializer.IsSyncablePawnInspectComp(comp))
				{
					continue;
				}
				string text2 = ComponentIdentity.Key(comp);
				if (!string.IsNullOrEmpty(text2) && ThingScribeSerializer.TrySerializeThingComp(comp, out string xml8))
				{
					if (list3 == null)
					{
						list3 = new List<PawnCustomCompEntry>(4);
					}
					list3.Add(new PawnCustomCompEntry(j, text2, xml8));
				}
			}
		}
		long hostEpoch = RimCoopSession.HostEpoch;
		int uniqueID = map.uniqueID;
		int thingIDNumber = pawn.thingIDNumber;
		string jobReport = text;
		string hediffSetXml = xml;
		string equipmentXml = xml2;
		string apparelXml = xml3;
		string abilitiesXml = xml4;
		string psychicEntropyXml = xml5;
		List<PawnCustomCompEntry> customComps = list3;
		string skillsXml = xml6;
		string memoriesXml = xml7;
		return new PawnInspectSyncMessage(hostEpoch, uniqueID, thingIDNumber, jobReport, list, hediffSetXml, equipmentXml, apparelXml, abilitiesXml, psychicEntropyXml, customComps, null, skillsXml, memoriesXml, xmlImmunity);
	}
}
