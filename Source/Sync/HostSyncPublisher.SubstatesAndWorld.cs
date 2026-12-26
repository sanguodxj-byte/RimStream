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
/// HostSyncPublisher map/world substates, WorldObject movement deltas, Research deltas, stateful ModComponent bundles, passive Mod HUDs, and reference/quest sync.
/// </summary>
public sealed partial class HostSyncPublisher
{

	internal sealed class CustomWorldPatherMeta
	{
		public required FieldInfo PatherField { get; init; }

		public PropertyInfo? MovingProp { get; init; }

		public FieldInfo? MovingField { get; init; }

		public FieldInfo? PausedField { get; init; }

		public FieldInfo? DestTileField { get; init; }

		public FieldInfo? NextTileField { get; init; }

		public FieldInfo? CostLeftField { get; init; }

		public FieldInfo? CostTotalField { get; init; }
	}

	internal void NotifyWorldMovementChanged()
	{
		if (ShouldPublish)
		{
			_pendingMapSubstates.Add((-1, MapSubstateKind.WorldObjects));
		}
	}

	private const long ReferenceSigPollIntervalMs = 250L;

	private const long BattlesRelationsPublishIntervalMs = 3000L;

	private const long HistoryStatsPollIntervalMs = 5000L;

	private const long BackgroundHistoryStatsPollIntervalMs = 30000L;

		internal const long BackgroundHistoryAutoGroupsIntervalMs = 300000L;

	private const int MaxIncrementalWorldPawnAdditions = 16;

	private const int MaxIncrementalIdeoUpserts = 8;

	private const double SubstateFlushBudgetMs = 3.5;

	private const int MaxIncrementalBattleUpserts = 16;

	private const int MaxIncrementalRelationUpserts = 64;

	private static readonly FieldInfo? RelationshipRecordReferencesField =
			typeof(RelationshipRecord).GetField("references", BindingFlags.Instance | BindingFlags.NonPublic);

		private long _lastReferenceSigPollMs;

		private long _lastBattlesRelationsPublishMs;

		private long _lastHistoryStatsPollMs;

		private bool _hasSentAutoRecorderGroupsBaseline;

		private ulong _lastSentAutoRecorderGroupsSig;

			private long _lastSentAutoRecorderGroupsMs;

		private bool _hasKnownHostWorldPawnIndex;

		private bool _hasKnownBattleIndex;

		private bool _hasKnownRelationIndex;

		private bool _hasKnownIdeoIndex;

		private bool _worldPawnsDirtyFlag;

		private readonly Dictionary<int, bool> _knownHostWorldPawnDeadById = new Dictionary<int, bool>();

		private readonly Dictionary<int, bool> _scratchHostWorldPawnDeadById = new Dictionary<int, bool>();

		private readonly Dictionary<string, ulong> _knownBattleSigs = new Dictionary<string, ulong>(StringComparer.Ordinal);

		private readonly Dictionary<string, ulong> _scratchBattleSigs = new Dictionary<string, ulong>(StringComparer.Ordinal);

		private readonly Dictionary<int, ulong> _knownRelationSigs = new Dictionary<int, ulong>();

		private readonly Dictionary<int, ulong> _scratchRelationSigs = new Dictionary<int, ulong>();

		private readonly Dictionary<int, ulong> _knownIdeoSigs = new Dictionary<int, ulong>();

		private readonly Dictionary<int, ulong> _scratchIdeoSigs = new Dictionary<int, ulong>();

	private readonly Dictionary<(int MapId, MapSubstateKind Kind), HashSet<int>> _pendingPeerSubstateRetries = new Dictionary<(int, MapSubstateKind), HashSet<int>>();

	public string LastWorldPawnsFallbackReason { get; private set; } = string.Empty;

	public int LastWorldPawnsFallbackBytes { get; private set; }

	public void NotifyIdeoBaselineCommitted(string xml, ulong? contentSig = null)
	{
	(int, MapSubstateKind) ideoKey = (-1, MapSubstateKind.Ideos);
	ulong sig = contentSig ?? ComputeIdeosSignature(Find.IdeoManager);
	_lastPolledCoreSubstateSig[ideoKey] = sig;
	if (!string.IsNullOrEmpty(xml))
	{
	_lastSubstateHash[ideoKey] = ComputeFnv1a64(xml);
	}
	 if (_referenceBaseline.HasValue)
			{
				var b = _referenceBaseline.Value;
				_referenceBaseline = (b.Item1, b.Item2, b.Item3, b.Item4, sig, b.Item6);
			}
			_pendingMapSubstates.Remove(ideoKey);
			_failedSubstates.Remove(ideoKey);
		}

		private void RecordPeerSubstateOutcomes(int mapId, MapSubstateKind kind, IReadOnlyList<AuthenticatedPeer> peers, List<int>? failedPeers)
		{
			(int, MapSubstateKind) key = (mapId, kind);
			if (_pendingPeerSubstateRetries.TryGetValue(key, out HashSet<int>? set))
			{
				for (int i = 0; i < peers.Count; i++)
				{
					int pid = peers[i].PeerId;
					if (failedPeers == null || !failedPeers.Contains(pid))
					{
						set.Remove(pid);
					}
				}
				if (set.Count == 0)
				{
					_pendingPeerSubstateRetries.Remove(key);
				}
			}
			if (failedPeers != null && failedPeers.Count > 0)
			{
				if (!_pendingPeerSubstateRetries.TryGetValue(key, out HashSet<int>? retrySet))
				{
					retrySet = new HashSet<int>();
					_pendingPeerSubstateRetries[key] = retrySet;
				}
				for (int j = 0; j < failedPeers.Count; j++)
				{
					retrySet.Add(failedPeers[j]);
				}
				_pendingMapSubstates.Add(key);
			}
		}

		internal bool HasPendingPeerSubstateRetry(int mapId, MapSubstateKind kind, int? specificPeerId = null)
		{
			(int, MapSubstateKind) key = (mapId, kind);
			if (!_pendingPeerSubstateRetries.TryGetValue(key, out HashSet<int>? set) || set.Count == 0)
			{
				return false;
			}
			return !specificPeerId.HasValue || set.Contains(specificPeerId.Value);
		}

		private bool HasPendingPeerSubstateRetryForAny(int mapId, MapSubstateKind kind, IReadOnlyList<AuthenticatedPeer> peers)
		{
			(int, MapSubstateKind) key = (mapId, kind);
			if (!_pendingPeerSubstateRetries.TryGetValue(key, out HashSet<int>? set) || set.Count == 0)
			{
				return false;
			}
			for (int i = 0; i < peers.Count; i++)
			{
				if (set.Contains(peers[i].PeerId))
				{
					return true;
				}
			}
			return false;
		}

		public void NotifyMapSubstateDirty(Map? map, MapSubstateKind kind)
		{
			if (ShouldPublish)
			{
				int item = map?.uniqueID ?? (-1);
				if (kind == MapSubstateKind.WorldObjects)
				{
					_worldObjectsFullSyncPending = true;
					_worldPawnsDirtyFlag = true;
					_pendingMapSubstates.Add((-1, MapSubstateKind.WorldPawns));
				}
				else if (kind == MapSubstateKind.WorldPawns)
				{
					_worldPawnsDirtyFlag = true;
				}
				_pendingMapSubstates.Add((item, kind));
			}
		}

	private bool HasUnstagedPendingPawnArrivals()
	{
		foreach (var (mapId, thing) in _pendingSpawns)
		{
			if (thing is Pawn pawn && thing.Spawned && pawn.Map != null && pawn.Map.uniqueID == mapId && !_stagedArrivals.Contains(pawn.thingIDNumber))
			{
				return true;
			}
		}
		return false;
	}

	private static ulong ComputeFactionsListSignature(List<Faction>? factions)
	{
		ulong hash = SyncHash.OffsetBasis;
		if (factions == null)
		{
			return hash;
		}
		for (int i = 0; i < factions.Count; i++)
		{
			Faction f = factions[i];
			if (f != null)
			{
				SyncHash.Mix(ref hash, f.loadID);
			}
		}
		return hash;
	}

	private static ulong ComputeSingleBattleSignature(Battle b)
	{
		int h1 = HashCode.Combine(b.GetUniqueLoadID(), b.CreationTimestamp, b.Entries?.Count ?? 0, b.LastEntryTimestamp);
		int h2 = HashCode.Combine(b.AbsorbedBy?.GetUniqueLoadID() ?? string.Empty);
		return ((ulong)(uint)h1 << 32) | (uint)h2;
	}

	private static ulong ComputeBattlesListSignature(List<Battle>? battles)
	{
		ulong hash = SyncHash.OffsetBasis;
		if (battles == null)
		{
			return hash;
		}
		for (int i = 0; i < battles.Count; i++)
		{
			Battle b = battles[i];
			if (b != null)
			{
				SyncHash.Mix(ref hash, ComputeSingleBattleSignature(b));
			}
		}
		return hash;
	}

	private static ulong ComputeSingleRelationSignature(RelationshipRecord r)
	{
		int refCount = 0;
		ulong refXor = 0uL;
		if (RelationshipRecordReferencesField?.GetValue(r) is IEnumerable<Pawn> refs)
		{
			foreach (Pawn p in refs)
			{
				if (p != null)
				{
					refCount++;
					refXor ^= unchecked((ulong)(uint)p.thingIDNumber * 11400714819323198485uL);
				}
			}
		}
		int h1 = HashCode.Combine(r.ID, (int)r.Gender, r.Name ?? string.Empty, refCount);
		return (((ulong)(uint)h1 << 32) | (uint)(refXor ^ (refXor >> 32)));
	}

	private static ulong ComputeRelationsDictionarySignature(IReadOnlyDictionary<int, RelationshipRecord>? records)
	{
		ulong hash = SyncHash.OffsetBasis;
		if (records == null)
		{
			return hash;
		}
		ulong acc = 0uL;
		foreach (KeyValuePair<int, RelationshipRecord> kv in records)
		{
			if (kv.Value == null) continue;
			ulong itemSig = ComputeSingleRelationSignature(kv.Value);
			acc ^= unchecked((itemSig ^ (uint)kv.Key) * 11400714819323198485uL);
		}
		SyncHash.Mix(ref hash, (ulong)records.Count ^ acc);
		return hash;
	}

	private static void CaptureHostBattleIndex(
		List<Battle>? battles,
		Dictionary<string, ulong> dest,
		List<Battle>? outUpserts = null,
		Dictionary<string, ulong>? prevIndex = null)
	{
		dest.Clear();
		if (battles == null) return;
		for (int i = 0; i < battles.Count; i++)
		{
			Battle b = battles[i];
			if (b == null) continue;
			string id = b.GetUniqueLoadID();
			if (string.IsNullOrEmpty(id)) continue;
			ulong sig = ComputeSingleBattleSignature(b);
			dest[id] = sig;
			if (outUpserts != null && (prevIndex == null || !prevIndex.TryGetValue(id, out ulong prevSig) || prevSig != sig))
			{
				outUpserts.Add(b);
			}
		}
	}

	private static void CaptureHostRelationIndex(
		IReadOnlyDictionary<int, RelationshipRecord>? records,
		Dictionary<int, ulong> dest,
		List<RelationshipRecord>? outUpserts = null,
		Dictionary<int, ulong>? prevIndex = null)
	{
		dest.Clear();
		if (records == null) return;
		foreach (KeyValuePair<int, RelationshipRecord> kv in records)
		{
			RelationshipRecord r = kv.Value;
			if (r == null) continue;
			ulong sig = ComputeSingleRelationSignature(r);
			dest[kv.Key] = sig;
			if (outUpserts != null && (prevIndex == null || !prevIndex.TryGetValue(kv.Key, out ulong prevSig) || prevSig != sig))
			{
				outUpserts.Add(r);
			}
		}
	}

	internal void SeedReferenceBaselineFromCurrentWorld()
	{
		if (_referenceBaseline.HasValue)
			return;
		Game game = Current.Game;
		if (game?.World?.factionManager == null || game.World.worldPawns == null)
			return;

		ulong num = ComputeFactionsListSignature(game.World.factionManager.AllFactionsListForReading);
		ulong num2 = ComputeBattlesListSignature(game.battleLog?.Battles);
		ulong num3 = ComputeRelationsDictionarySignature(game.relationshipRecords?.Records);
		ulong num4 = ComputeWorldPawnsSignature(game.World.worldPawns);
		ulong num5 = ComputeIdeosSignature(game.World.ideoManager);
		ulong num6 = WorldReferenceBatch.ComputeFactionRelationsSignature(game.World.factionManager);
		_referenceBaseline = (num, num2, num3, num4, num5, num6);

		CaptureHostWorldPawnIndex(game.World.worldPawns, _knownHostWorldPawnDeadById);
		_hasKnownHostWorldPawnIndex = true;
		CaptureHostBattleIndex(game.battleLog?.Battles, _knownBattleSigs);
		_hasKnownBattleIndex = true;
		CaptureHostRelationIndex(game.relationshipRecords?.Records, _knownRelationSigs);
		_hasKnownRelationIndex = true;
		CaptureHostIdeoIndex(game.World.ideoManager?.IdeosListForReading, _knownIdeoSigs);
		_hasKnownIdeoIndex = true;
		_worldPawnsDirtyFlag = false;
		_lastPolledCoreSubstateSig[(-1, MapSubstateKind.WorldPawns)] = num4;
		_lastPolledCoreSubstateSig[(-1, MapSubstateKind.Ideos)] = num5;
	}

	// T6-06: ComputeIdeosListSignature retired in favor of unified ComputeIdeosSignature(IdeoManager?)
	// so ID-set membership and same-ID content revisions share one authoritative baseline.

	private static void CaptureHostWorldPawnIndex(
		WorldPawns? wp,
		Dictionary<int, bool> dest,
		List<Pawn>? outAddedOrTransitioned = null,
		Dictionary<int, bool>? prevIndex = null)
	{
		dest.Clear();
		if (wp == null)
		{
			return;
		}
		HashSet<Pawn> aliveSet = WorldReferenceBatch.WorldPawnsAliveField?.GetValue(wp) as HashSet<Pawn>;
		HashSet<Pawn> mothballedSet = WorldReferenceBatch.WorldPawnsMothballedField?.GetValue(wp) as HashSet<Pawn>;
		HashSet<Pawn> deadSet = WorldReferenceBatch.WorldPawnsDeadField?.GetValue(wp) as HashSet<Pawn>;
		if (aliveSet != null && mothballedSet != null && deadSet != null)
		{
			ScanSet(aliveSet, isDead: false, dest, outAddedOrTransitioned, prevIndex);
			ScanSet(mothballedSet, isDead: false, dest, outAddedOrTransitioned, prevIndex);
			ScanSet(deadSet, isDead: true, dest, outAddedOrTransitioned, prevIndex);
			return;
		}
		List<Pawn> all = wp.AllPawnsAliveOrDead;
		if (all == null)
		{
			return;
		}
		for (int i = 0; i < all.Count; i++)
		{
			Pawn p = all[i];
			if (p != null && p.thingIDNumber > 0)
			{
				bool isDead = p.Destroyed || (p.health != null && p.Dead);
				dest[p.thingIDNumber] = isDead;
				if (outAddedOrTransitioned != null && (prevIndex == null || !prevIndex.TryGetValue(p.thingIDNumber, out bool wasDead) || wasDead != isDead))
				{
					outAddedOrTransitioned.Add(p);
				}
			}
		}
		static void ScanSet(
			HashSet<Pawn> set,
			bool isDead,
			Dictionary<int, bool> target,
			List<Pawn>? addedList,
			Dictionary<int, bool>? previous)
		{
			foreach (Pawn p in set)
			{
				if (p != null && p.thingIDNumber > 0)
				{
					target[p.thingIDNumber] = isDead;
					if (addedList != null && (previous == null || !previous.TryGetValue(p.thingIDNumber, out bool wasDead) || wasDead != isDead))
					{
						addedList.Add(p);
					}
				}
			}
		}
	}

	private bool PublishReferences(IReadOnlyList<AuthenticatedPeer> peers, long epoch, long nowMs = 0L, bool forceImmediate = false)
	{
		Game game = Current.Game;
		if (game?.World?.factionManager == null || game.World.worldPawns == null)
		{
			return true;
		}
		if (nowMs <= 0L)
		{
			nowMs = Environment.TickCount64;
		}
		(ulong, ulong, ulong, ulong, ulong, ulong)? referenceBaseline = _referenceBaseline;
		if (!referenceBaseline.HasValue)
		{
			_knownHostWorldPawnDeadById.Clear();
			_hasKnownHostWorldPawnIndex = false;
			_knownBattleSigs.Clear();
			_scratchBattleSigs.Clear();
			_hasKnownBattleIndex = false;
			_knownRelationSigs.Clear();
			_scratchRelationSigs.Clear();
			_hasKnownRelationIndex = false;
			_knownIdeoSigs.Clear();
			_scratchIdeoSigs.Clear();
			_hasKnownIdeoIndex = false;
			_lastReferenceSigPollMs = 0L;
			_lastBattlesRelationsPublishMs = 0L;
		}
		bool immediate = forceImmediate || _isFlushingLifecycle;
		bool hasUnstagedArrivals = HasUnstagedPendingPawnArrivals();
		bool hasWpRetry = HasPendingPeerSubstateRetryForAny(-1, MapSubstateKind.WorldPawns, peers);
		bool hasIdeoRetry = HasPendingPeerSubstateRetryForAny(-1, MapSubstateKind.Ideos, peers);
		if (referenceBaseline.HasValue && !immediate && !hasUnstagedArrivals && !hasWpRetry && !hasIdeoRetry &&
		!_worldPawnsDirtyFlag && _pendingSpawns.Count == 0 &&
		!_pendingMapSubstates.Contains((-1, MapSubstateKind.WorldObjects)) &&
		!_pendingMapSubstates.Contains((-1, MapSubstateKind.WorldPawns)) &&
		    !_pendingMapSubstates.Contains((-1, MapSubstateKind.Quests)) &&
		   _lastReferenceSigPollMs > 0L && nowMs >= _lastReferenceSigPollMs &&
		    nowMs - _lastReferenceSigPollMs < ReferenceSigPollIntervalMs)
		{
		 return true;
		}
		_lastReferenceSigPollMs = nowMs;
		ulong num = ComputeFactionsListSignature(game.World.factionManager.AllFactionsListForReading);
		ulong num2 = ComputeBattlesListSignature(game.battleLog?.Battles);
		ulong num3 = ComputeRelationsDictionarySignature(game.relationshipRecords?.Records);
		ulong num4 = ComputeWorldPawnsSignature(game.World.worldPawns);
		ulong num5 = ComputeIdeosSignature(game.World.ideoManager);
		ulong num6 = WorldReferenceBatch.ComputeFactionRelationsSignature(game.World.factionManager);
		bool ideosDirty = !referenceBaseline.HasValue || referenceBaseline.GetValueOrDefault().Item5 != num5 || hasIdeoRetry;
		bool factionsDirty = !referenceBaseline.HasValue || referenceBaseline.GetValueOrDefault().Item1 != num;
		bool factionRelationsDirty = !referenceBaseline.HasValue || referenceBaseline.GetValueOrDefault().Item6 != num6;
		bool battlesDirty = !referenceBaseline.HasValue || referenceBaseline.GetValueOrDefault().Item2 != num2;
		bool relationsDirty = !referenceBaseline.HasValue || referenceBaseline.GetValueOrDefault().Item3 != num3;
		bool worldSigChanged = (referenceBaseline.HasValue && referenceBaseline.Value.Item4 != num4) || _worldPawnsDirtyFlag || hasWpRetry;
		WorldReferenceBatch worldReferenceBatch = new WorldReferenceBatch
		{
			Ideos = ideosDirty,
			Factions = factionsDirty,
			FactionRelations = factionRelationsDirty,
			Battles = false,
			Relations = false,
			World = false
		};
		bool usedIncrementalIdeos = false;
		if (ideosDirty && !hasIdeoRetry && referenceBaseline.HasValue && _hasKnownIdeoIndex)
		{
			List<Ideo> ideoDiffs = new List<Ideo>(2);
			CaptureHostIdeoIndex(game.World.ideoManager?.IdeosListForReading, _scratchIdeoSigs, ideoDiffs, _knownIdeoSigs);
			bool anyIdeoRemoved = false;
			foreach (KeyValuePair<int, ulong> kvi in _knownIdeoSigs)
			{
				if (!_scratchIdeoSigs.ContainsKey(kvi.Key))
				{
					anyIdeoRemoved = true;
					break;
				}
			}
			if (!anyIdeoRemoved && ideoDiffs.Count > 0 && ideoDiffs.Count <= MaxIncrementalIdeoUpserts)
			{
				worldReferenceBatch.IdeosSubset = ideoDiffs;
				usedIncrementalIdeos = true;
			}
			else
			{
				_scratchIdeoSigs.Clear();
			}
		}
		bool usedIncrementalBattles = false;
		if (battlesDirty)
		{
			if (referenceBaseline.HasValue && _hasKnownBattleIndex)
			{
				CaptureHostBattleIndex(game.battleLog?.Battles, _scratchBattleSigs, worldReferenceBatch.BattlesUpsert, _knownBattleSigs);
				foreach (KeyValuePair<string, ulong> kvb in _knownBattleSigs)
				{
					if (!_scratchBattleSigs.ContainsKey(kvb.Key))
						worldReferenceBatch.BattlesRemovedIds.Add(kvb.Key);
				}
				if (worldReferenceBatch.BattlesUpsert.Count <= MaxIncrementalBattleUpserts &&
				    (worldReferenceBatch.BattlesUpsert.Count > 0 || worldReferenceBatch.BattlesRemovedIds.Count > 0))
				{
					usedIncrementalBattles = true;
				}
				else
				{
					worldReferenceBatch.BattlesUpsert.Clear();
					worldReferenceBatch.BattlesRemovedIds.Clear();
					worldReferenceBatch.Battles = true;
				}
			}
			else
			{
				worldReferenceBatch.Battles = true;
			}
		}
		bool usedIncrementalRelations = false;
		if (relationsDirty)
		{
			if (referenceBaseline.HasValue && _hasKnownRelationIndex)
			{
				CaptureHostRelationIndex(game.relationshipRecords?.Records, _scratchRelationSigs, worldReferenceBatch.RelationsUpsert, _knownRelationSigs);
				foreach (KeyValuePair<int, ulong> kvr in _knownRelationSigs)
				{
					if (!_scratchRelationSigs.ContainsKey(kvr.Key))
						worldReferenceBatch.RelationsRemovedIds.Add(kvr.Key);
				}
				if (worldReferenceBatch.RelationsUpsert.Count <= MaxIncrementalRelationUpserts &&
				    (worldReferenceBatch.RelationsUpsert.Count > 0 || worldReferenceBatch.RelationsRemovedIds.Count > 0))
				{
					usedIncrementalRelations = true;
				}
				else
				{
					worldReferenceBatch.RelationsUpsert.Clear();
					worldReferenceBatch.RelationsRemovedIds.Clear();
					worldReferenceBatch.Relations = true;
				}
			}
			else
			{
				worldReferenceBatch.Relations = true;
			}
		}
		foreach (var (num7, thing) in _pendingSpawns)
		{
		if (thing is Pawn pawn && thing.Spawned && pawn.Map != null && pawn.Map.uniqueID == num7 && !_stagedArrivals.Contains(pawn.thingIDNumber) && !worldReferenceBatch.Arrivals.Contains(pawn))
		 {
		  worldReferenceBatch.Arrivals.Add(pawn);
		 }
		}
		bool usedIncrementalWorldPawns = false;
		string fallbackReason = string.Empty;
		if (!referenceBaseline.HasValue && worldReferenceBatch.Arrivals.Count > 0)
		{
		worldReferenceBatch.World = true;
		fallbackReason = "InitialBaseline";
		}
		else if (worldSigChanged)
		{
		if (hasWpRetry)
		{
		worldReferenceBatch.World = true;
		fallbackReason = "PeerRetryCatchup";
		}
		else if (_hasKnownHostWorldPawnIndex)
		{
		CaptureHostWorldPawnIndex(
		 game.World.worldPawns,
		 _scratchHostWorldPawnDeadById,
		worldReferenceBatch.WorldPawnAdditions,
		 _knownHostWorldPawnDeadById);
		foreach (KeyValuePair<int, bool> kv in _knownHostWorldPawnDeadById)
		{
		 if (!_scratchHostWorldPawnDeadById.ContainsKey(kv.Key))
		 {
		 worldReferenceBatch.WorldPawnRemovedIds.Add(kv.Key);
		}
		}
		if (worldReferenceBatch.WorldPawnAdditions.Count <= MaxIncrementalWorldPawnAdditions &&
		     (worldReferenceBatch.WorldPawnAdditions.Count > 0 || worldReferenceBatch.WorldPawnRemovedIds.Count > 0))
		 {
		  usedIncrementalWorldPawns = true;
		}
		 else if (worldReferenceBatch.WorldPawnAdditions.Count > MaxIncrementalWorldPawnAdditions)
		  {
		   worldReferenceBatch.WorldPawnAdditions.Clear();
		worldReferenceBatch.WorldPawnRemovedIds.Clear();
		   worldReferenceBatch.World = true;
		   fallbackReason = "DeltaExceededLimit";
		 }
		else if (referenceBaseline.HasValue && referenceBaseline.Value.Item4 != num4)
		{
		  worldReferenceBatch.WorldPawnAdditions.Clear();
		 worldReferenceBatch.WorldPawnRemovedIds.Clear();
		  worldReferenceBatch.World = true;
		   fallbackReason = "InPlaceWorldPawnContentChange";
		  }
		 }
		else
		{
		worldReferenceBatch.World = true;
		fallbackReason = "IndexUnavailable";
		}
		}
		bool hasBattlesWork = worldReferenceBatch.Battles || usedIncrementalBattles;
		bool hasRelationsWork = worldReferenceBatch.Relations || usedIncrementalRelations;
		bool hasStructuralWork = worldReferenceBatch.Ideos || worldReferenceBatch.Factions || worldReferenceBatch.FactionRelations ||
		                         worldReferenceBatch.World || usedIncrementalWorldPawns || worldReferenceBatch.Arrivals.Count > 0;
		if (!hasStructuralWork && (hasBattlesWork || hasRelationsWork))
		{
		 if (referenceBaseline.HasValue && !immediate && _lastBattlesRelationsPublishMs > 0L &&
		     nowMs >= _lastBattlesRelationsPublishMs &&
		     nowMs - _lastBattlesRelationsPublishMs < BattlesRelationsPublishIntervalMs)
		{
		  return true;
		 }
		}
		if (!hasStructuralWork && !hasBattlesWork && !hasRelationsWork)
		{
		 if (!_hasKnownHostWorldPawnIndex)
		 {
		  CaptureHostWorldPawnIndex(game.World.worldPawns, _knownHostWorldPawnDeadById);
		  _hasKnownHostWorldPawnIndex = true;
		}
		 if (!_hasKnownBattleIndex)
		 {
		  CaptureHostBattleIndex(game.battleLog?.Battles, _knownBattleSigs);
		  _hasKnownBattleIndex = true;
		 }
		 if (!_hasKnownRelationIndex)
		 {
		 CaptureHostRelationIndex(game.relationshipRecords?.Records, _knownRelationSigs);
		 _hasKnownRelationIndex = true;
		 }
		 if (!_hasKnownIdeoIndex)
			 {
			  CaptureHostIdeoIndex(game.World.ideoManager?.IdeosListForReading, _knownIdeoSigs);
			  _hasKnownIdeoIndex = true;
			 }
			 _worldPawnsDirtyFlag = false;
		 _lastPolledCoreSubstateSig[(-1, MapSubstateKind.WorldPawns)] = num4;
		 _lastPolledCoreSubstateSig[(-1, MapSubstateKind.Ideos)] = num5;
		 return true;
		}
		if (!ThingScribeSerializer.TrySerializeCompactSubstate(worldReferenceBatch, out string xml))
		{
		return false;
		}
		foreach (Pawn arrival in worldReferenceBatch.Arrivals)
		{
		 SendIncrementalCatalogForThing(peers, arrival, epoch);
		}
		MapSubstateScribeMessage msg = new MapSubstateScribeMessage(epoch, -1, MapSubstateKind.WorldReferences, xml);
		byte[] encoded = SyncWireCodec.EncodeMapSubstateScribe(msg);
		if (worldReferenceBatch.World)
		{
		 LastWorldPawnsFallbackReason = fallbackReason;
		 LastWorldPawnsFallbackBytes = encoded.Length;
		 Log.Message($"[RimCoop] WorldPawns full snapshot fallback: reason={fallbackReason}, bytes={encoded.Length}");
		}
		if (SendSubstateWithPeerOutcome(peers, encoded, out List<int>? failedPeers) == 0)
		{
		 if (worldReferenceBatch.World || usedIncrementalWorldPawns)
		{
		 RecordPeerSubstateOutcomes(-1, MapSubstateKind.WorldPawns, peers, failedPeers);
		}
		 if (worldReferenceBatch.Ideos)
		 {
					RecordPeerSubstateOutcomes(-1, MapSubstateKind.Ideos, peers, failedPeers);
				}
				return false;
			}
			ReferenceBatchesSent++;
			if (referenceBaseline.HasValue && (hasBattlesWork || hasRelationsWork))
			{
				_lastBattlesRelationsPublishMs = nowMs;
			}
			_referenceBaseline = (num, num2, num3, num4, num5, num6);
			if (usedIncrementalBattles)
			{
				_knownBattleSigs.Clear();
				foreach (KeyValuePair<string, ulong> kvb2 in _scratchBattleSigs)
					_knownBattleSigs[kvb2.Key] = kvb2.Value;
				_scratchBattleSigs.Clear();
				_hasKnownBattleIndex = true;
			}
			else if (!_hasKnownBattleIndex || worldReferenceBatch.Battles || battlesDirty)
			{
				CaptureHostBattleIndex(game.battleLog?.Battles, _knownBattleSigs);
				_hasKnownBattleIndex = true;
			}
			if (usedIncrementalRelations)
			{
				_knownRelationSigs.Clear();
				foreach (KeyValuePair<int, ulong> kvr2 in _scratchRelationSigs)
					_knownRelationSigs[kvr2.Key] = kvr2.Value;
				_scratchRelationSigs.Clear();
				_hasKnownRelationIndex = true;
			}
			else if (!_hasKnownRelationIndex || worldReferenceBatch.Relations || relationsDirty)
			{
			CaptureHostRelationIndex(game.relationshipRecords?.Records, _knownRelationSigs);
			_hasKnownRelationIndex = true;
			}
				if (usedIncrementalIdeos)
				{
					_knownIdeoSigs.Clear();
					foreach (KeyValuePair<int, ulong> kvi2 in _scratchIdeoSigs)
						_knownIdeoSigs[kvi2.Key] = kvi2.Value;
					_scratchIdeoSigs.Clear();
					_hasKnownIdeoIndex = true;
				}
				else if (!_hasKnownIdeoIndex || worldReferenceBatch.Ideos || ideosDirty)
				{
					CaptureHostIdeoIndex(game.World.ideoManager?.IdeosListForReading, _knownIdeoSigs);
					_hasKnownIdeoIndex = true;
				}
			if (usedIncrementalWorldPawns)
			{
				_knownHostWorldPawnDeadById.Clear();
				foreach (KeyValuePair<int, bool> kv2 in _scratchHostWorldPawnDeadById)
				{
					_knownHostWorldPawnDeadById[kv2.Key] = kv2.Value;
				}
				_scratchHostWorldPawnDeadById.Clear();
				_hasKnownHostWorldPawnIndex = true;
			}
			else if (!_hasKnownHostWorldPawnIndex || worldReferenceBatch.World || worldSigChanged)
			{
				CaptureHostWorldPawnIndex(game.World.worldPawns, _knownHostWorldPawnDeadById);
				_hasKnownHostWorldPawnIndex = true;
			}
			foreach (Pawn arrival2 in worldReferenceBatch.Arrivals)
			{
				_stagedArrivals.Add(arrival2.thingIDNumber);
			}
			if (worldReferenceBatch.World || usedIncrementalWorldPawns)
			{
				(int, MapSubstateKind) tuple2 = (-1, MapSubstateKind.WorldPawns);
				_lastPolledCoreSubstateSig[tuple2] = num4;
				_worldPawnsDirtyFlag = false;
				_pendingMapSubstates.Remove(tuple2);
				RecordPeerSubstateOutcomes(-1, MapSubstateKind.WorldPawns, peers, failedPeers);
				// Mid-cycle mutation guard: if WorldPawns mutated during serialization/send, immediately re-dirty!
				if (ComputeWorldPawnsSignature(game.World.worldPawns) != num4)
				{
					_worldPawnsDirtyFlag = true;
					_pendingMapSubstates.Add(tuple2);
				}
			}
			if (worldReferenceBatch.Ideos)
			{
				(int, MapSubstateKind) ideoTuple = (-1, MapSubstateKind.Ideos);
				_lastPolledCoreSubstateSig[ideoTuple] = num5;
				_pendingMapSubstates.Remove(ideoTuple);
				RecordPeerSubstateOutcomes(-1, MapSubstateKind.Ideos, peers, failedPeers);
			}
			return true;
	}

	private void CheckMovingWorldObjects(long nowMs)
	{
		if (nowMs - _lastWorldObjectsCheckMs < 1000)
		{
			return;
		}
		_lastWorldObjectsCheckMs = nowMs;
		WorldObjectMoveChecks++;
		WorldObjectsHolder worldObjectsHolder = Find.World?.worldObjects;
		if (worldObjectsHolder == null)
		{
			return;
		}
		List<TravellingTransporters> travellingTransporters = worldObjectsHolder.TravellingTransporters;
		bool flag = travellingTransporters != null && travellingTransporters.Count > 0;
		if (!flag && worldObjectsHolder.AllWorldObjects != null)
		{
			List<WorldObject> allWorldObjects = worldObjectsHolder.AllWorldObjects;
			for (int i = 0; i < allWorldObjects.Count; i++)
			{
				if (IsWorldObjectMoving(allWorldObjects[i]))
				{
					flag = true;
					break;
				}
			}
		}
		if (flag)
		{
			_lastWorldObjectsPulseMs = nowMs;
			if (ShouldPublish)
			{
				_pendingMapSubstates.Add((-1, MapSubstateKind.WorldObjects));
			}
		}
		else if (_hadMovingWorldObjectsLastPulse)
		{
			_lastWorldObjectsPulseMs = nowMs;
			NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
		}
		_hadMovingWorldObjectsLastPulse = flag;
	}

	public static bool IsWorldObjectMoving(WorldObject? worldObj)
	{
		if (worldObj == null)
		{
			return false;
		}
		Type type = worldObj.GetType();
		if (type.Assembly != typeof(WorldObject).Assembly)
		{
			if (!CustomWorldPatherCache.TryGetValue(type, out (FieldInfo, PropertyInfo)? value))
			{
				value = ResolveCustomWorldPather(type);
				CustomWorldPatherCache[type] = value;
			}
			if (value.HasValue)
			{
				var (fieldInfo, propertyInfo) = value.GetValueOrDefault();
				try
				{
					object value2 = fieldInfo.GetValue(worldObj);
					int num;
					if (value2 != null)
					{
						object value3 = propertyInfo.GetValue(value2);
						num = ((value3 is bool && (bool)value3) ? 1 : 0);
					}
					else
					{
						num = 0;
					}
					return (byte)num != 0;
				}
				catch (Exception ex)
				{
				    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "HostSyncPublisher.Substates.Catch1", ex);
					return false;
				}
			}
			if (!CustomWorldTraveledPctCache.TryGetValue(type, out FieldInfo value4))
			{
				value4 = ResolveCustomTraveledPctField(type);
				CustomWorldTraveledPctCache[type] = value4;
			}
			if (value4 != null)
			{
				try
				{
					if (value4.GetValue(worldObj) is float num2 && num2 > 0f && num2 < 1f)
					{
						return true;
					}
				}
				catch (Exception ex)
				{
				    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "HostSyncPublisher.Substates.Catch2", ex);
				}
			}
		}
		if (worldObj is Caravan { pather: not null } caravan)
		{
			try
			{
				if (caravan.pather.Moving)
				{
					return true;
				}
			}
			catch (Exception ex)
			{
			    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "HostSyncPublisher.Substates.Catch3", ex);
				object obj4 = CaravanPatherMovingField?.GetValue(caravan.pather);
				if (obj4 is bool && (bool)obj4)
				{
					return true;
				}
			}
		}
		return false;
	}

	internal static bool TryGetCustomWorldPather(WorldObject? worldObj, out object? patherObj, out CustomWorldPatherMeta? meta)
	{
		patherObj = null;
		meta = null;
		if (worldObj == null || worldObj is Caravan)
		{
			return false;
		}
		Type type = worldObj.GetType();
		if (type.Assembly == typeof(WorldObject).Assembly)
		{
			return false;
		}
		if (!CustomWorldPatherMetaCache.TryGetValue(type, out meta))
		{
			meta = ResolveCustomWorldPatherMeta(type);
			CustomWorldPatherMetaCache[type] = meta;
		}
		if (meta == null)
		{
			return false;
		}
		try
		{
			patherObj = meta.PatherField.GetValue(worldObj);
			return patherObj != null;
		}
		catch (Exception ex)
		{
		    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "HostSyncPublisher.Substates.Catch4", ex);
			patherObj = null;
			return false;
		}
	}

	private static CustomWorldPatherMeta? ResolveCustomWorldPatherMeta(Type worldObjType)
	{
		(FieldInfo, PropertyInfo)? tuple = ResolveCustomWorldPather(worldObjType);
		if (!tuple.HasValue)
		{
			return null;
		}
		FieldInfo item = tuple.Value.Item1;
		Type fieldType = item.FieldType;
		return new CustomWorldPatherMeta
		{
			PatherField = item,
			MovingProp = tuple.Value.Item2,
			MovingField = FindFieldInHierarchy(fieldType, "moving", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
			PausedField = FindFieldInHierarchy(fieldType, "paused", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
			DestTileField = FindFieldInHierarchy(fieldType, "destTile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
			NextTileField = FindFieldInHierarchy(fieldType, "nextTile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
			CostLeftField = FindFieldInHierarchy(fieldType, "nextTileCostLeft", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
			CostTotalField = FindFieldInHierarchy(fieldType, "nextTileCostTotal", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
		};
	}

	private static FieldInfo? FindFieldInHierarchy(Type? type, string fieldName, BindingFlags flags)
	{
		Type type2 = type;
		while (type2 != null && type2 != typeof(object))
		{
			FieldInfo field = type2.GetField(fieldName, flags | BindingFlags.DeclaredOnly);
			if (field != null)
			{
				return field;
			}
			type2 = type2.BaseType;
		}
		return null;
	}

	internal static bool TryReadTileField(object target, FieldInfo? field, out (int TileId, int LayerId) tile)
	{
		tile = (TileId: -1, LayerId: 0);
		if (field == null)
		{
			return false;
		}
		try
		{
			object value = field.GetValue(target);
			if (value is PlanetTile pt)
			{
				tile = ExtractPlanetTile(pt);
				return true;
			}
			if (value is int item)
			{
				tile = (TileId: item, LayerId: 0);
				return true;
			}
		}
		catch (Exception ex)
		{
		    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "HostSyncPublisher.Substates.Catch5", ex);
		}
		return false;
	}

	internal static bool TryReadFloatField(object target, FieldInfo? field, out float value)
	{
		value = 0f;
		if (field == null)
		{
			return false;
		}
		try
		{
			object value2 = field.GetValue(target);
			if (value2 is float num)
			{
				value = num;
				return true;
			}
			if (value2 is int num2)
			{
				value = num2;
				return true;
			}
		}
		catch (Exception ex)
		{
		    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "HostSyncPublisher.Substates.Catch6", ex);
		}
		return false;
	}

	private static (FieldInfo PatherField, PropertyInfo MovingProp)? ResolveCustomWorldPather(Type worldObjType)
	{
		Type type = worldObjType;
		while (type != null && type != typeof(WorldObject) && type != typeof(object))
		{
			FieldInfo[] fields = type.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			foreach (FieldInfo fieldInfo in fields)
			{
				if (!(fieldInfo.FieldType == typeof(Caravan_PathFollower)) && (fieldInfo.Name.Contains("pather", StringComparison.OrdinalIgnoreCase) || fieldInfo.FieldType.Name.Contains("PathFollower", StringComparison.OrdinalIgnoreCase)))
				{
					PropertyInfo property = fieldInfo.FieldType.GetProperty("Moving", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					if (property != null && property.PropertyType == typeof(bool) && property.CanRead)
					{
						return (fieldInfo, property);
					}
				}
			}
			type = type.BaseType;
		}
		return null;
	}

	private static FieldInfo? ResolveCustomTraveledPctField(Type worldObjType)
	{
		Type type = worldObjType;
		while (type != null && type != typeof(WorldObject) && type != typeof(object))
		{
			FieldInfo field = type.GetField("traveledPct", BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (field != null && field.FieldType == typeof(float))
			{
				return field;
			}
			type = type.BaseType;
		}
		return null;
	}

	private void PollCoreSubstateVersions(long nowMs, IReadOnlyList<AuthenticatedPeer> peers, bool force)
	{
		if (!force && nowMs - _lastCoreSubstatePollMs < 150)
		{
			return;
		}
		_lastCoreSubstatePollMs = nowMs;
		if (Find.ResearchManager != null)
		{
			CheckKey(-1, MapSubstateKind.Research, ComputeResearchSignature(Find.ResearchManager));
		}
		if (Find.World != null && Find.WorldObjects != null)
		{
			CheckKey(-1, MapSubstateKind.WorldObjects, ComputeWorldObjectsStructureSignature(Find.WorldObjects));
			ulong num = ComputeWorldObjectsMovementSignature(Find.WorldObjects);
			if (!_hasWorldObjectsMoveSig)
			{
				_lastWorldObjectsMoveSig = num;
				_hasWorldObjectsMoveSig = true;
			}
			else if (_lastWorldObjectsMoveSig != num)
			{
				_lastWorldObjectsMoveSig = num;
				if (ShouldPublish)
				{
					_pendingMapSubstates.Add((-1, MapSubstateKind.WorldObjects));
				}
			}
		}
		// T6-03 & T6-06: WorldPawns and Ideos are authoritatively published via PublishReferences;
		// only seed _lastPolledCoreSubstateSig when no referenceBaseline exists yet so PollCoreSubstateVersions
		// does not run duplicate per-cycle full signatures or emit duplicate full packets.
		if (!_referenceBaseline.HasValue)
		{
		 if (Find.World != null && Find.WorldPawns != null)
		{
		  CheckKey(-1, MapSubstateKind.WorldPawns, ComputeWorldPawnsSignature(Find.WorldPawns));
				}
				if (Find.World != null && Find.IdeoManager != null)
				{
					CheckKey(-1, MapSubstateKind.Ideos, ComputeIdeosSignature(Find.IdeoManager));
				}
			}
		if (Find.EntityCodex != null)
		{
			CheckKey(-1, MapSubstateKind.EntityCodex, ComputeEntityCodexSignature(Find.EntityCodex));
		}
		if (Find.AnalysisManager != null)
		{
			CheckKey(-1, MapSubstateKind.Analysis, ComputeAnalysisSignature(Find.AnalysisManager));
		}
		if (Find.HiddenItemsManager != null)
		{
			CheckKey(-1, MapSubstateKind.HiddenItems, ComputeHiddenItemsSignature(Find.HiddenItemsManager));
		}
		if (Find.History != null || Find.StoryWatcher?.statsRecord != null)
		{
		bool hasHistoryBaseline = _lastPolledCoreSubstateSig.ContainsKey((-1, MapSubstateKind.HistoryStats));
		bool historyWindowOpen = Find.WindowStack?.IsOpen<MainTabWindow_History>() == true;
		long effectiveHistoryIntervalMs = historyWindowOpen ? HistoryStatsPollIntervalMs : BackgroundHistoryStatsPollIntervalMs;
		if (force || !hasHistoryBaseline || nowMs < _lastHistoryStatsPollMs || nowMs - _lastHistoryStatsPollMs >= effectiveHistoryIntervalMs)
		{
		_lastHistoryStatsPollMs = nowMs;
		bool includeAutoGroupsInPoll = ShouldRefreshHistoryAutoRecorderGroups(force, historyWindowOpen, _hasSentAutoRecorderGroupsBaseline, nowMs, _lastSentAutoRecorderGroupsMs);
		 ulong autoGroupsSigForPoll = includeAutoGroupsInPoll
		   ? ComputeAutoRecorderGroupsSignature(Find.History)
						: _lastSentAutoRecorderGroupsSig;
					CheckKey(-1, MapSubstateKind.HistoryStats, ComputeHistoryStatsSignature(Find.History, Find.StoryWatcher?.statsRecord, autoGroupsSigForPoll));
				}
			}
		if (Find.World?.gameConditionManager != null)
		{
			CheckKey(-1, MapSubstateKind.WorldConditions, ComputeConditionsSignature(Find.World.gameConditionManager));
		}
		_latestPolledPassiveModHuds = CollectActivePassiveModHudPayload(Find.WindowStack?.Windows);
		if (!string.Equals(_latestPolledPassiveModHuds, _lastPublishedPassiveModHuds ?? string.Empty, StringComparison.Ordinal))
		{
			_pendingMapSubstates.Add((-1, MapSubstateKind.ModComponents));
		}
		List<Map> list = Current.Game?.Maps;
		if (list == null)
		{
			return;
		}
		_observedPatients.Clear();
		for (int i = 0; i < list.Count; i++)
		{
			Map map = list[i];
			if (map == null)
			{
				continue;
			}
			int uniqueID = map.uniqueID;
			if (map.zoneManager != null)
			{
				CheckKey(uniqueID, MapSubstateKind.Zones, ComputeZonesSignature(map.zoneManager));
			}
			if (map.areaManager != null)
			{
				CheckKey(uniqueID, MapSubstateKind.Areas, ComputeAreasSignature(map.areaManager));
			}
			if (map.storageGroups != null)
			{
				CheckKey(uniqueID, MapSubstateKind.StorageGroups, ComputeStorageGroupsSignature(map.storageGroups));
			}
			if (map.planManager != null)
			{
				CheckKey(uniqueID, MapSubstateKind.Plans, ComputePlansSignature(map.planManager));
			}
			if (map.weatherManager != null)
			{
				CheckKey(uniqueID, MapSubstateKind.Weather, ComputeWeatherSignature(map.weatherManager));
			}
			if (map.gameConditionManager != null)
			{
				CheckKey(uniqueID, MapSubstateKind.GameConditions, ComputeConditionsSignature(map.gameConditionManager));
			}
			if (map.lordManager != null)
			{
			CheckKey(uniqueID, MapSubstateKind.Lords, ComputeCombinedLordsSignature(map.lordManager));
			}
			if (map.passingShipManager != null)
			{
				CheckKey(uniqueID, MapSubstateKind.PassingShips, ComputePassingShipsSignature(map.passingShipManager));
			}
			if (map.gasGrid != null)
			{
				CheckKey(uniqueID, MapSubstateKind.GasGrid, ComputeGasGridSignature(map.gasGrid));
			}
			if (map.regionGrid != null)
			{
				CheckKey(uniqueID, MapSubstateKind.RoomTemperatures, ComputeRoomTemperaturesSignature(map));
			}
			if (ModsConfig.OdysseyActive)
			{
				List<WaterBody> list2 = map.waterBodyTracker?.Bodies;
				if (list2 != null && list2.Count > 0)
				{
					CheckKey(uniqueID, MapSubstateKind.WaterBodies, ComputeWaterBodiesSignature(map.waterBodyTracker));
				}
			}
			string text = WorkReservationSync.Capture(map);
			if (text.Length != 0)
			{
				(int, MapSubstateKind) tuple = (uniqueID, MapSubstateKind.WorkReservations);
				ulong num2 = ComputeFnv1a64(text);
				if (!_lastSubstateHash.TryGetValue(tuple, out var value) || num2 != value)
				{
					_pendingWorkReservations[uniqueID] = text;
					_pendingMapSubstates.Add(tuple);
				}
				else
				{
					_pendingWorkReservations.Remove(uniqueID);
					_pendingMapSubstates.Remove(tuple);
				}
			}
			PollSpawnedPawnTradeAndInventory(map, peers);
			PollColonistCustomComps(map, peers, nowMs);
		}
		foreach (var key2 in _patients.Keys)
		{
			if (!_observedPatients.Contains(key2))
			{
				_patients.Remove(key2);
			}
		}
		void CheckKey(int mapId, MapSubstateKind kind, ulong sig)
		{
			(int, MapSubstateKind) key = (mapId, kind);
			if (!_lastPolledCoreSubstateSig.TryGetValue(key, out var value2))
			{
				_lastPolledCoreSubstateSig[key] = sig;
			}
			else if (value2 != sig)
			{
				_lastPolledCoreSubstateSig[key] = sig;
				NotifyMapSubstateDirty((mapId >= 0) ? FindMapById(mapId) : null, kind);
			}
		}
	}

	internal static ulong ComputeAutoRecorderGroupsSignature(History? history)
	{
		if (history == null)
		{
			return 0uL;
		}
		ulong sig = SyncHash.OffsetBasis;
		List<HistoryAutoRecorderGroup> list = history.Groups();
		if (list != null)
		{
			SyncHash.Mix(ref sig, (ulong)list.Count);
			for (int i = 0; i < list.Count; i++)
			{
				HistoryAutoRecorderGroup historyAutoRecorderGroup = list[i];
				if (historyAutoRecorderGroup?.recorders == null)
				{
					continue;
				}
				SyncHash.Mix(ref sig, (ulong)historyAutoRecorderGroup.recorders.Count);
				for (int j = 0; j < historyAutoRecorderGroup.recorders.Count; j++)
				{
					HistoryAutoRecorder historyAutoRecorder = historyAutoRecorderGroup.recorders[j];
					if (historyAutoRecorder?.records != null)
					{
						int count = historyAutoRecorder.records.Count;
						SyncHash.Mix(ref sig, (uint)count);
						if (count > 0)
						{
							SyncHash.Mix(ref sig, (uint)(int)Mathf.Round(historyAutoRecorder.records[count - 1] * 10f));
						}
					}
				}
			}
		}
		return sig;
	}

	internal static bool ShouldRefreshHistoryAutoRecorderGroups(
	 bool force,
	bool historyWindowOpen,
	bool hasSentBaseline,
	long nowMs,
	long lastSentMs)
	{
	if (force || !hasSentBaseline || historyWindowOpen)
	{
	return true;
			}
			return nowMs < lastSentMs || nowMs - lastSentMs >= BackgroundHistoryAutoGroupsIntervalMs;
		}

		internal static ulong ComputeHistoryStatsSignature(History? history, StatsRecord? stats) =>
			ComputeHistoryStatsSignature(history, stats, ComputeAutoRecorderGroupsSignature(history));

		internal static ulong ComputeHistoryStatsSignature(History? history, StatsRecord? stats, ulong autoGroupsSignature)
		{
			if (history == null && stats == null)
			{
				return 0uL;
			}
			ulong reference = SyncHash.OffsetBasis;
			if (history != null)
			{
				Mix(ref reference, autoGroupsSignature);
			HistoryEventsManager historyEventsManager = history.historyEventsManager;
			if (historyEventsManager != null)
			{
				List<HistoryEventDef> allDefsListForReading = DefDatabase<HistoryEventDef>.AllDefsListForReading;
				if (allDefsListForReading != null)
				{
					for (int k = 0; k < allDefsListForReading.Count; k++)
					{
						HistoryEventDef historyEventDef = allDefsListForReading[k];
						if (historyEventDef != null && historyEventsManager.Any(historyEventDef))
						{
							Mix(ref reference, historyEventDef.shortHash);
							Mix(ref reference, (uint)historyEventsManager.GetLastTicksGame(historyEventDef));
						}
					}
				}
				if (HistoryEventsAffectingFactionField?.GetValue(historyEventsManager) is IDictionary dictionary)
				{
					ulong num = 0uL;
					ulong num2 = 0uL;
					ulong num3 = 0uL;
					foreach (object key in dictionary.Keys)
					{
						if (!(key is Faction faction))
						{
							continue;
						}
						num++;
						ulong num4 = (uint)faction.loadID;
						if (allDefsListForReading != null)
						{
							for (int l = 0; l < allDefsListForReading.Count; l++)
							{
								HistoryEventDef historyEventDef2 = allDefsListForReading[l];
								if (historyEventDef2 != null && historyEventsManager.Any(historyEventDef2, faction))
								{
									SyncHash.Mix(ref num4, historyEventDef2.shortHash);
									SyncHash.Mix(ref num4, (uint)historyEventsManager.GetLastTicksGame(historyEventDef2, faction));
								}
							}
						}
						num2 += num4;
						num3 ^= num4;
					}
					Mix(ref reference, num);
					Mix(ref reference, num2);
					Mix(ref reference, num3);
				}
			}
			Mix(ref reference, (uint)history.lastPsylinkAvailable);
			Mix(ref reference, (uint)history.lastTickPlayerRaidedSomeone);
			uint num5 = (history.mechanitorEverDied ? 1u : 0u) | (uint)(history.mechlinkEverAvailable ? 2 : 0) | (uint)(history.mechanoidDatacoreOpportunityAvailable ? 4 : 0) | (uint)(history.mechanoidDatacoreReadOrLost ? 8 : 0) | (uint)(history.everThirdTrimesterPregnancy ? 16 : 0) | (uint)(history.everCapturedUnrecruitablePawn ? 32 : 0) | (uint)(history.duplicateSicknessDiscovered ? 64 : 0);
			Mix(ref reference, num5);
		}
		if (stats != null)
		{
			Mix(ref reference, (uint)stats.numRaidsEnemy);
			Mix(ref reference, (uint)stats.numThreatBigs);
			Mix(ref reference, (uint)stats.colonistsKilled);
			Mix(ref reference, (uint)stats.colonistsLaunched);
			Mix(ref reference, (uint)stats.greatestPopulation);
		}
		return reference;
		static void Mix(ref ulong reference2, ulong v) => SyncHash.Mix(ref reference2, v);
	}

	internal static ulong ComputeHiddenItemsSignature(HiddenItemsManager? mgr)
	{
		if (mgr == null)
		{
			return 0uL;
		}
		if (!(HiddenItemsDefsField?.GetValue(mgr) is Dictionary<ThingDef, bool> dictionary))
		{
			return 0uL;
		}
		ulong num = 0uL;
		ulong num2 = 0uL;
		ulong num3 = 0uL;
		foreach (KeyValuePair<ThingDef, bool> item in dictionary)
		{
			if (item.Key != null && !item.Value)
			{
				ulong num4 = (ulong)((long)item.Key.shortHash * 2654435761L) ^ ComputeFnv1a64(item.Key.defName ?? string.Empty);
				num++;
				num2 += num4;
				num3 ^= num4;
			}
		}
		ulong h = SyncHash.OffsetBasis;
		SyncHash.Mix(ref h, num);
		SyncHash.Mix(ref h, num2);
		SyncHash.Mix(ref h, num3);
		return h;
	}

	internal static ulong ComputeEntityCodexSignature(EntityCodex? codex)
	{
		if (codex == null)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		SyncHash.Mix(ref num, (ulong)(codex.debug_UnhideAllResearch ? 1 : 0));
		if (EntityCodexDiscoveredEntitiesField?.GetValue(codex) is HashSet<ThingDef> hashSet)
		{
			ulong num2 = 0uL;
			ulong num3 = 0uL;
			foreach (ThingDef item in hashSet)
			{
				if (item != null)
				{
					ulong num4 = ComputeFnv1a64(item.defName ?? string.Empty);
					num2 += num4;
					num3 ^= num4;
				}
			}
			SyncHash.Mix(ref num, (ulong)hashSet.Count);
			SyncHash.Mix(ref num, num2);
			SyncHash.Mix(ref num, num3);
		}
		if (EntityCodexHiddenEntriesField?.GetValue(codex) is Dictionary<EntityCodexEntryDef, bool> dictionary)
		{
			ulong num5 = 0uL;
			ulong num6 = 0uL;
			foreach (KeyValuePair<EntityCodexEntryDef, bool> item2 in dictionary)
			{
				if (item2.Key != null)
				{
					ulong num7 = ComputeFnv1a64(item2.Key.defName ?? string.Empty) ^ (ulong)(item2.Value ? (-7046029254386353131L) : 0);
					num5 += num7;
					num6 ^= num7;
				}
			}
			SyncHash.Mix(ref num, (ulong)dictionary.Count);
			SyncHash.Mix(ref num, num5);
			SyncHash.Mix(ref num, num6);
		}
		if (EntityCodexHiddenCategoriesField?.GetValue(codex) is Dictionary<EntityCategoryDef, bool> dictionary2)
		{
			ulong num8 = 0uL;
			ulong num9 = 0uL;
			foreach (KeyValuePair<EntityCategoryDef, bool> item3 in dictionary2)
			{
				if (item3.Key != null)
				{
					ulong num10 = ComputeFnv1a64(item3.Key.defName ?? string.Empty) ^ (ulong)(item3.Value ? (-7046029254386353131L) : 0);
					num8 += num10;
					num9 ^= num10;
				}
			}
			SyncHash.Mix(ref num, (ulong)dictionary2.Count);
			SyncHash.Mix(ref num, num8);
			SyncHash.Mix(ref num, num9);
		}
		return num;
	}

	internal static ulong ComputeRoomTemperaturesSignature(Map? map)
	{
		IReadOnlyList<Room> readOnlyList = map?.regionGrid?.AllRooms;
		if (readOnlyList == null || readOnlyList.Count == 0)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		int num2 = 0;
		for (int i = 0; i < readOnlyList.Count; i++)
		{
			Room room = readOnlyList[i];
			if (room != null && !room.UsesOutdoorTemperature && room.CellCount > 0)
			{
				num2++;
				int num3 = Mathf.RoundToInt(room.Temperature * 10f);
				int num4 = Mathf.RoundToInt(((RoomVacuumField?.GetValue(room) is float num5) ? num5 : 0f) * 50f);
				SyncHash.Mix(ref num, (uint)room.ID);
				SyncHash.Mix(ref num, (uint)num3);
				SyncHash.Mix(ref num, (uint)num4);
			}
		}
		if (num2 != 0)
		{
			return num ^ (uint)num2;
		}
		return 0uL;
	}

	internal static string BuildRoomTemperaturesPayload(Map? map)
	{
		IReadOnlyList<Room> readOnlyList = map?.regionGrid?.AllRooms;
		if (readOnlyList == null || readOnlyList.Count == 0)
		{
			return string.Empty;
		}
		StringBuilder stringBuilder = new StringBuilder(128);
		for (int i = 0; i < readOnlyList.Count; i++)
		{
			Room room = readOnlyList[i];
			if (room == null || room.UsesOutdoorTemperature || room.CellCount <= 0)
			{
				continue;
			}
			IntVec3 intVec = IntVec3.Invalid;
			using (IEnumerator<IntVec3> enumerator = room.Cells.GetEnumerator())
			{
				if (enumerator.MoveNext())
				{
					intVec = enumerator.Current;
				}
			}
			if (intVec.IsValid)
			{
				float num = Mathf.Round(room.Temperature * 10f) * 0.1f;
				float num2 = Mathf.Round(((RoomVacuumField?.GetValue(room) is float num3) ? num3 : 0f) * 50f) * 0.02f;
				stringBuilder.Append(intVec.x.ToString(CultureInfo.InvariantCulture)).Append(',').Append(intVec.z.ToString(CultureInfo.InvariantCulture))
					.Append(',')
					.Append(num.ToString("0.#", CultureInfo.InvariantCulture))
					.Append(',')
					.Append(num2.ToString("0.##", CultureInfo.InvariantCulture))
					.Append(';');
			}
		}
		return stringBuilder.ToString();
	}

	internal static ulong ComputeWaterBodiesSignature(WaterBodyTracker? tracker)
	{
		List<WaterBody> list = tracker?.Bodies;
		if (list == null || list.Count == 0)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		int num2 = 0;
		for (int i = 0; i < list.Count; i++)
		{
			WaterBody waterBody = list[i];
			if (waterBody != null)
			{
				num2++;
				int num3 = Mathf.RoundToInt(waterBody.Population * 10f);
				SyncHash.Mix(ref num, (uint)waterBody.rootCell.x);
				SyncHash.Mix(ref num, (uint)waterBody.rootCell.z);
				SyncHash.Mix(ref num, (uint)num3);
			}
		}
		if (num2 != 0)
		{
			return num ^ (uint)num2;
		}
		return 0uL;
	}

	internal static string BuildWaterBodiesPayload(WaterBodyTracker? tracker)
	{
		List<WaterBody> list = tracker?.Bodies;
		if (list == null || list.Count == 0)
		{
			return string.Empty;
		}
		StringBuilder stringBuilder = new StringBuilder(64);
		for (int i = 0; i < list.Count; i++)
		{
			WaterBody waterBody = list[i];
			if (waterBody != null)
			{
				float num = Mathf.Round(waterBody.Population * 10f) * 0.1f;
				stringBuilder.Append(waterBody.rootCell.x.ToString(CultureInfo.InvariantCulture)).Append(',').Append(waterBody.rootCell.z.ToString(CultureInfo.InvariantCulture))
					.Append(',')
					.Append(num.ToString("0.#", CultureInfo.InvariantCulture))
					.Append(';');
			}
		}
		return stringBuilder.ToString();
	}

	internal static ulong ComputeGasGridSignature(GasGrid? gas)
	{
		if (gas == null || !gas.CalculateGasEffects)
		{
			return 0uL;
		}
		if (!(GasGridDensityField?.GetValue(gas) is uint[] array) || array.Length == 0)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		int num2 = 0;
		for (int i = 0; i < array.Length; i++)
		{
			uint num3 = array[i];
			if (num3 != 0)
			{
				num2++;
				SyncHash.Mix(ref num, ((ulong)(uint)i << 32) | num3);
			}
		}
		if (num2 != 0)
		{
			return num ^ (uint)num2;
		}
		return 0uL;
	}

	internal static ulong ComputeAnalysisSignature(AnalysisManager? am)
	{
		if (am == null)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		int num2 = 0;
		ulong num3 = 0uL;
		ulong num4 = 0uL;
		IEnumerable<AnalysisDetails> analysisDetailsForReading = am.AnalysisDetailsForReading;
		if (analysisDetailsForReading != null)
		{
			foreach (AnalysisDetails item in analysisDetailsForReading)
			{
				if (item != null)
				{
					num2++;
					ulong num5 = unchecked((ulong)(uint)item.id * SyncHash.Prime) ^ ((ulong)(uint)item.timesDone << 17) ^ ((ulong)(uint)item.required << 37);
					num3 += num5;
					num4 ^= num5;
				}
			}
		}
		SyncHash.Mix(ref num, (ulong)num2);
		SyncHash.Mix(ref num, num3);
		SyncHash.Mix(ref num, num4);
		return num;
	}

	private const ulong StencilDrawersNullMarker = 0x53544E434C4E554CUL;
	private const ulong StencilDrawersEmptyMarker = 0x53544E434C454D50UL;

	private sealed class StencilDrawersSigCache
	{
		public bool HasValue;
		public ulong Signature;
	}

	private sealed class LordStencilDrawersProxy : IExposable
	{
		public List<StencilDrawerForCells>? Drawers;

		public LordStencilDrawersProxy(List<StencilDrawerForCells>? drawers) => Drawers = drawers;

		public void ExposeData()
		{
			Scribe_Collections.Look(ref Drawers, "stencilDrawers", LookMode.Deep);
		}
	}

	private readonly ConditionalWeakTable<LordManager, StencilDrawersSigCache> _lordStencilDrawersSigCache = new();

	internal bool TryComputeLordStencilDrawersSignature(LordManager lm, out ulong sig)
	{
		var drawers = lm.stencilDrawers;
		if (drawers == null)
		{
			sig = StencilDrawersNullMarker;
			return true;
		}
		if (drawers.Count == 0)
		{
			sig = StencilDrawersEmptyMarker;
			return true;
		}
		var proxy = new LordStencilDrawersProxy(drawers);
		if (!ThingScribeSerializer.TrySerializeExposable(proxy, out string xml) || string.IsNullOrEmpty(xml))
		{
			sig = 0uL;
			return false;
		}
		sig = ComputeFnv1a64(xml);
		return true;
	}

	internal ulong ComputeCombinedLordsSignature(LordManager lm)
	{
		ulong combined = ComputeLordsSignature(lm);
		var cache = _lordStencilDrawersSigCache.GetOrCreateValue(lm);
		ulong stencilSig;
		if (TryComputeLordStencilDrawersSignature(lm, out ulong liveSig))
		{
			cache.HasValue = true;
			cache.Signature = liveSig;
			stencilSig = liveSig;
		}
		else
		{
			stencilSig = cache.HasValue ? cache.Signature : 0uL;
		}
		combined ^= stencilSig;
		return combined * SyncHash.Prime;
	}

	internal static ulong ComputeLordsSignature(LordManager? lm)
	{
		List<Lord> list = lm?.lords;
		if (list == null)
		{
			return 0uL;
		}
		ulong reference = SyncHash.OffsetBasis;
		Mix(ref reference, (ulong)list.Count);
		for (int i = 0; i < list.Count; i++)
		{
			Lord lord = list[i];
			if (lord == null)
			{
				continue;
			}
			Mix(ref reference, (uint)lord.loadID);
			Mix(ref reference, (uint)(lord.faction?.loadID ?? (-1)));
			Mix(ref reference, ComputeFnv1a64(lord.LordJob?.GetType().FullName ?? string.Empty));
			Mix(ref reference, ComputeFnv1a64(lord.CurLordToil?.GetType().FullName ?? string.Empty));
			Mix(ref reference, (uint)(Math.Max(0, lord.ticksInToil) / 250));
			if (lord.ownedPawns != null)
			{
			Mix(ref reference, (ulong)lord.ownedPawns.Count);
			for (int j = 0; j < lord.ownedPawns.Count; j++)
			{
			Pawn pawn = lord.ownedPawns[j];
			if (pawn != null)
			{
			 Mix(ref reference, (uint)pawn.thingIDNumber);
			 }
			 }
			}
			if (lord.ownedBuildings != null)
			{
			Mix(ref reference, (ulong)lord.ownedBuildings.Count);
			for (int k = 0; k < lord.ownedBuildings.Count; k++)
			{
			Building building = lord.ownedBuildings[k];
			if (building != null)
			{
			 Mix(ref reference, (uint)building.thingIDNumber);
			 }
			 }
				}
				if (lord.ownedCorpses != null)
				{
					Mix(ref reference, (ulong)lord.ownedCorpses.Count);
					for (int c = 0; c < lord.ownedCorpses.Count; c++)
					{
						Corpse corpse = lord.ownedCorpses[c];
						if (corpse != null)
						{
							Mix(ref reference, (uint)corpse.thingIDNumber);
						}
					}
				}
			if (lord.extraForbiddenThings == null)
			{
				continue;
			}
			Mix(ref reference, (ulong)lord.extraForbiddenThings.Count);
			for (int l = 0; l < lord.extraForbiddenThings.Count; l++)
			{
				Thing thing = lord.extraForbiddenThings[l];
				if (thing != null)
				{
					Mix(ref reference, (uint)thing.thingIDNumber);
				}
			}
		}
		return reference;
		static void Mix(ref ulong reference2, ulong v) => SyncHash.Mix(ref reference2, v);
	}

	internal static ulong ComputePassingShipsSignature(PassingShipManager? psm)
	{
		List<PassingShip> list = psm?.passingShips;
		if (list == null)
		{
			return 0uL;
		}
		ulong reference = SyncHash.OffsetBasis;
		Mix(ref reference, (ulong)list.Count);
		for (int i = 0; i < list.Count; i++)
		{
			PassingShip passingShip = list[i];
			if (passingShip == null)
			{
				continue;
			}
			string text = string.Empty;
			try
			{
				text = passingShip.GetUniqueLoadID();
			}
			catch (Exception ex)
			{
			    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "HostSyncPublisher.Substates.Catch7", ex);
			}
			Mix(ref reference, ComputeFnv1a64(text));
			Mix(ref reference, (ulong)(passingShip.Departed ? 1 : 0));
			if (!(passingShip is IThingHolder thingHolder))
			{
				continue;
			}
			ThingOwner thingOwner = null;
			try
			{
				thingOwner = thingHolder.GetDirectlyHeldThings();
			}
			catch (Exception ex)
			{
			    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "HostSyncPublisher.Substates.Catch8", ex);
			}
			if (thingOwner == null)
			{
				continue;
			}
			Mix(ref reference, (ulong)thingOwner.Count);
			for (int j = 0; j < thingOwner.Count; j++)
			{
				Thing thing = thingOwner[j];
				if (thing != null)
				{
					Mix(ref reference, (uint)thing.thingIDNumber);
					Mix(ref reference, (uint)thing.stackCount);
				}
			}
		}
		return reference;
		static void Mix(ref ulong reference2, ulong v) => SyncHash.Mix(ref reference2, v);
	}

	internal static ulong ComputeIdeosSignature(IdeoManager? im)
	{
		List<Ideo> list = im?.IdeosListForReading;
		if (im == null || list == null)
		{
			return 0uL;
		}
		ulong reference = SyncHash.OffsetBasis;
		Mix(ref reference, (ulong)(im.classicMode ? 1 : 0));
		List<StyleCategoryDef> selectedStyleCategories = im.selectedStyleCategories;
		Mix(ref reference, (ulong)(selectedStyleCategories?.Count ?? 0));
		if (selectedStyleCategories != null)
		{
			for (int i = 0; i < selectedStyleCategories.Count; i++)
			{
				Mix(ref reference, ComputeFnv1a64(selectedStyleCategories[i]?.defName ?? string.Empty));
			}
		}
		Mix(ref reference, (ulong)list.Count);
		for (int j = 0; j < list.Count; j++)
		{
		Ideo ideo = list[j];
		if (ideo == null)
		{
		continue;
		}
		Mix(ref reference, ComputeSingleIdeoSignature(ideo));
		}
		return reference;
		static void Mix(ref ulong reference2, ulong v) => SyncHash.Mix(ref reference2, v);
		}

		private static void CaptureHostIdeoIndex(
		List<Ideo>? ideos,
		Dictionary<int, ulong> dest,
		List<Ideo>? outUpserts = null,
		Dictionary<int, ulong>? prevIndex = null)
		{
		dest.Clear();
		if (ideos == null) return;
		for (int i = 0; i < ideos.Count; i++)
		{
		Ideo ideo = ideos[i];
		if (ideo == null) continue;
		ulong sig = ComputeSingleIdeoSignature(ideo);
		dest[ideo.id] = sig;
		if (outUpserts != null && (prevIndex == null || !prevIndex.TryGetValue(ideo.id, out ulong prevSig) || prevSig != sig))
		{
		outUpserts.Add(ideo);
		}
		}
		}

		internal static ulong ComputeSingleIdeoSignature(Ideo? ideo)
		{
		if (ideo == null) return 0uL;
		ulong reference = SyncHash.OffsetBasis;
		Mix(ref reference, (uint)ideo.id);
		Mix(ref reference, ComputeFnv1a64(ideo.name ?? string.Empty));
		Mix(ref reference, ComputeFnv1a64(ideo.description ?? string.Empty));
		Mix(ref reference, ComputeFnv1a64(ideo.iconDef?.defName ?? string.Empty));
		Mix(ref reference, ComputeFnv1a64(ideo.colorDef?.defName ?? string.Empty));
		Mix(ref reference, (ulong)(ideo.Fluid ? 1 : 0));
		if (ideo.development != null)
		{
		Mix(ref reference, (uint)ideo.development.points);
		Mix(ref reference, (uint)ideo.development.reformCount);
		Mix(ref reference, (uint)ideo.development.lastTickRaidingApproved);
		}
		if (ideo.memes != null)
		{
		Mix(ref reference, (ulong)ideo.memes.Count);
		for (int k = 0; k < ideo.memes.Count; k++)
		{
		 Mix(ref reference, ComputeFnv1a64(ideo.memes[k]?.defName ?? string.Empty));
		}
		}
		if (ideo.thingStyleCategories != null)
		{
		Mix(ref reference, (ulong)ideo.thingStyleCategories.Count);
		for (int l = 0; l < ideo.thingStyleCategories.Count; l++)
		{
		ThingStyleCategoryWithPriority thingStyleCategoryWithPriority = ideo.thingStyleCategories[l];
		if (thingStyleCategoryWithPriority != null)
		{
		 Mix(ref reference, ComputeFnv1a64(thingStyleCategoryWithPriority.category?.defName ?? string.Empty));
		 Mix(ref reference, (uint)thingStyleCategoryWithPriority.priority);
		}
		}
		}
		if (ideo.style != null && IdeoStyleForThingDefField?.GetValue(ideo.style) is Dictionary<ThingDef, StyleCategoryPair> dictionary)
		{
		Mix(ref reference, (ulong)dictionary.Count);
		ulong num = 0uL;
		foreach (KeyValuePair<ThingDef, StyleCategoryPair> item in dictionary)
		{
		ulong num2 = ComputeFnv1a64(item.Key?.defName ?? string.Empty);
		SyncHash.Mix(ref num2, ComputeFnv1a64(item.Value?.category?.defName ?? string.Empty));
		SyncHash.Mix(ref num2, ComputeFnv1a64(item.Value?.styleDef?.defName ?? string.Empty));
		num ^= num2;
		}
		Mix(ref reference, num);
		}
		List<Precept> preceptsListForReading = ideo.PreceptsListForReading;
		if (preceptsListForReading != null)
		{
		Mix(ref reference, (ulong)preceptsListForReading.Count);
		for (int m = 0; m < preceptsListForReading.Count; m++)
		{
		Precept precept = preceptsListForReading[m];
		if (precept == null)
		{
		continue;
		}
		Mix(ref reference, (uint)precept.Id);
		Mix(ref reference, ComputeFnv1a64(precept.def?.defName ?? string.Empty));
		if (precept is Precept_Ritual precept_Ritual)
		{
		Mix(ref reference, (uint)precept_Ritual.lastFinishedTick);
		List<RitualObligation> activeObligations = precept_Ritual.activeObligations;
		Mix(ref reference, (ulong)(activeObligations?.Count ?? 0));
		if (activeObligations != null)
		 {
		   for (int n = 0; n < activeObligations.Count; n++)
		    {
		     RitualObligation ritualObligation = activeObligations[n];
		     if (ritualObligation != null)
		      {
									Mix(ref reference, (uint)ritualObligation.ID);
									if (ritualObligation.targetA.HasThing && ritualObligation.targetA.Thing != null)
									{
										Mix(ref reference, (uint)ritualObligation.targetA.Thing.thingIDNumber);
									}
								}
							}
						}
						Mix(ref reference, (ulong)(precept_Ritual.completedObligations?.Count ?? 0));
					}
					else if (precept is Precept_Role precept_Role)
					{
						foreach (Pawn item2 in precept_Role.ChosenPawns())
						{
							if (item2 != null)
							{
								Mix(ref reference, (uint)item2.thingIDNumber);
							}
						}
					}
				}
			}
			return reference;
			static void Mix(ref ulong reference2, ulong v) => SyncHash.Mix(ref reference2, v);
		}

	internal static ulong ComputeResearchSignature(ResearchManager? rm)
	{
		if (rm == null)
		{
			return 0uL;
		}
		ulong reference = SyncHash.OffsetBasis;
		ResearchProjectDef researchProjectDef = ResearchCurrentProjField?.GetValue(rm) as ResearchProjectDef;
		Mix(ref reference, (uint)((researchProjectDef != null) ? ComputeFnv1a64(researchProjectDef.defName ?? string.Empty) : 0u));
		Mix(ref reference, (ulong)(rm.gravEngineInspected ? 1 : 0));
		if (ResearchProgressField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> dictionary)
		{
			Mix(ref reference, (ulong)dictionary.Count);
			ulong num = 0uL;
			ulong num2 = 0uL;
			foreach (KeyValuePair<ResearchProjectDef, float> item in dictionary)
			{
				if (item.Key != null)
				{
					ulong num3 = ComputeFnv1a64(item.Key.defName ?? string.Empty) ^ (ulong)((long)(uint)BitConverter.SingleToInt32Bits(item.Value) * 2654435761L);
					num ^= num3;
					num2 += num3;
				}
			}
			Mix(ref reference, num);
			Mix(ref reference, num2);
		}
		if (ResearchTechprintsField?.GetValue(rm) is Dictionary<ResearchProjectDef, int> dictionary2)
		{
			Mix(ref reference, (ulong)dictionary2.Count);
			ulong num4 = 0uL;
			ulong num5 = 0uL;
			foreach (KeyValuePair<ResearchProjectDef, int> item2 in dictionary2)
			{
				if (item2.Key != null)
				{
					ulong num6 = ComputeFnv1a64(item2.Key.defName ?? string.Empty) ^ (ulong)((long)(uint)item2.Value * 2246822519L);
					num4 ^= num6;
					num5 += num6;
				}
			}
			Mix(ref reference, num4);
			Mix(ref reference, num5);
		}
		if (ResearchAnomalyKnowledgeField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> dictionary3)
		{
			Mix(ref reference, (ulong)dictionary3.Count);
			ulong num7 = 0uL;
			foreach (KeyValuePair<ResearchProjectDef, float> item3 in dictionary3)
			{
				if (item3.Key != null)
				{
					num7 ^= ComputeFnv1a64(item3.Key.defName ?? string.Empty) ^ (ulong)((long)(uint)BitConverter.SingleToInt32Bits(item3.Value) * 3266489917L);
				}
			}
			Mix(ref reference, num7);
		}
		MixResearchAnomalyProjectsAndTabs(rm, ref reference);
		return reference;
		static void Mix(ref ulong reference2, ulong v) => SyncHash.Mix(ref reference2, v);
	}

	internal static ulong ComputeResearchStructuralSignature(ResearchManager? rm)
	{
		if (rm == null)
		{
			return 0uL;
		}
		ulong reference = SyncHash.OffsetBasis;
		Mix(ref reference, (ulong)(rm.gravEngineInspected ? 1 : 0));
		if (ResearchProgressField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> dictionary)
		{
			ulong num = 0uL;
			ulong num2 = 0uL;
			foreach (KeyValuePair<ResearchProjectDef, float> item in dictionary)
			{
				ResearchProjectDef key = item.Key;
				if (key != null && key.baseCost > 0f && item.Value >= key.baseCost)
				{
					num++;
					num2 ^= ComputeFnv1a64(key.defName ?? string.Empty);
				}
			}
			Mix(ref reference, num);
			Mix(ref reference, num2);
		}
		if (ResearchTechprintsField?.GetValue(rm) is Dictionary<ResearchProjectDef, int> dictionary2)
		{
			Mix(ref reference, (ulong)dictionary2.Count);
			ulong num3 = 0uL;
			ulong num4 = 0uL;
			foreach (KeyValuePair<ResearchProjectDef, int> item2 in dictionary2)
			{
				if (item2.Key != null)
				{
					ulong num5 = ComputeFnv1a64(item2.Key.defName ?? string.Empty) ^ (ulong)((long)(uint)item2.Value * 2246822519L);
					num3 ^= num5;
					num4 += num5;
				}
			}
			Mix(ref reference, num3);
			Mix(ref reference, num4);
		}
		if (ResearchAnomalyKnowledgeField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> dictionary3)
		{
			Mix(ref reference, (ulong)dictionary3.Count);
			ulong num6 = 0uL;
			foreach (KeyValuePair<ResearchProjectDef, float> item3 in dictionary3)
			{
				if (item3.Key != null)
				{
					num6 ^= ComputeFnv1a64(item3.Key.defName ?? string.Empty) ^ (ulong)((long)(uint)BitConverter.SingleToInt32Bits(item3.Value) * 3266489917L);
				}
			}
			Mix(ref reference, num6);
		}
		MixResearchAnomalyProjectsAndTabs(rm, ref reference);
		return reference;
		static void Mix(ref ulong reference2, ulong v) => SyncHash.Mix(ref reference2, v);
	}

	private static void MixResearchAnomalyProjectsAndTabs(ResearchManager rm, ref ulong hash)
	{
		if (ResearchCurrentAnomalyKnowledgeProjectsField?.GetValue(rm) is List<ResearchManager.KnowledgeCategoryProject> list)
		{
			SyncHash.Mix(ref hash, (ulong)list.Count);
			for (int i = 0; i < list.Count; i++)
			{
				ResearchManager.KnowledgeCategoryProject knowledgeCategoryProject = list[i];
				if (knowledgeCategoryProject != null)
				{
					SyncHash.Mix(ref hash, (knowledgeCategoryProject.category != null) ? ComputeFnv1a64(knowledgeCategoryProject.category.defName ?? string.Empty) : 0);
					SyncHash.Mix(ref hash, (knowledgeCategoryProject.project != null) ? ComputeFnv1a64(knowledgeCategoryProject.project.defName ?? string.Empty) : 0);
				}
			}
		}
		if (!(ResearchTabInfoVisibilityField?.GetValue(rm) is DefMap<ResearchTabDef, bool> defMap))
		{
			return;
		}
		ulong num = 0uL;
		ulong num2 = 0uL;
		foreach (KeyValuePair<ResearchTabDef, bool> item in defMap)
		{
			if (item.Key != null)
			{
				ulong num3 = ComputeFnv1a64(item.Key.defName ?? string.Empty) ^ (ulong)(item.Value ? (-7046029254386353131L) : 0);
				num ^= num3;
				num2 += num3;
			}
		}
		SyncHash.Mix(ref hash, num);
		SyncHash.Mix(ref hash, num2);
	}

	internal static bool TryBuildResearchDeltaPayload(ResearchManager? rm, string? prevCurProjDefName, IReadOnlyDictionary<string, int> prevProgressBits, out string payload, out bool hasChange)
	{
		payload = string.Empty;
		hasChange = false;
		if (rm == null)
		{
			return false;
		}
		string text = (ResearchCurrentProjField?.GetValue(rm) as ResearchProjectDef)?.defName ?? string.Empty;
		bool flag = !string.Equals(text, prevCurProjDefName ?? string.Empty, StringComparison.Ordinal);
		StringBuilder stringBuilder = new StringBuilder(128);
		stringBuilder.Append("RESDELTA:");
		stringBuilder.Append(text);
		int num = 0;
		if (ResearchProgressField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> dictionary)
		{
			foreach (KeyValuePair<ResearchProjectDef, float> item in dictionary)
			{
				string text2 = item.Key?.defName;
				if (!string.IsNullOrEmpty(text2))
				{
					int num2 = BitConverter.SingleToInt32Bits(item.Value);
					if (!prevProgressBits.TryGetValue(text2, out var value) || value != num2)
					{
						stringBuilder.Append('\n');
						stringBuilder.Append(text2);
						stringBuilder.Append('=');
						stringBuilder.Append(num2.ToString(CultureInfo.InvariantCulture));
						num++;
					}
				}
			}
			if (prevProgressBits.Count > dictionary.Count)
			{
				return false;
			}
		}
		hasChange = flag || num > 0;
		if (hasChange)
		{
			payload = stringBuilder.ToString();
		}
		return true;
	}

	private void SnapshotResearchBaseline(ResearchManager rm, ulong structSig, long nowMs)
	{
		_lastResearchStructuralSig = structSig;
		_lastResearchCurProjDefName = (ResearchCurrentProjField?.GetValue(rm) as ResearchProjectDef)?.defName ?? string.Empty;
		_lastResearchProgressBits.Clear();
		if (ResearchProgressField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> dictionary)
		{
			foreach (KeyValuePair<ResearchProjectDef, float> item in dictionary)
			{
				string text = item.Key?.defName;
				if (!string.IsNullOrEmpty(text))
				{
					_lastResearchProgressBits[text] = BitConverter.SingleToInt32Bits(item.Value);
				}
			}
		}
		_hasResearchBaseline = true;
		_lastFullResearchSyncMs = nowMs;
	}

	internal static ulong ComputeWorldPawnsSignature(WorldPawns? wp)
	{
		if (wp == null)
		{
			return 0uL;
		}
		ulong num = 0uL;
		ulong num2 = 0uL;
		ulong num3 = 0uL;
		HashSet<Pawn> aliveSet = WorldReferenceBatch.WorldPawnsAliveField?.GetValue(wp) as HashSet<Pawn>;
		HashSet<Pawn> mothballedSet = WorldReferenceBatch.WorldPawnsMothballedField?.GetValue(wp) as HashSet<Pawn>;
		HashSet<Pawn> deadSet = WorldReferenceBatch.WorldPawnsDeadField?.GetValue(wp) as HashSet<Pawn>;
		if (aliveSet != null && mothballedSet != null && deadSet != null)
		{
			AccumulateSet(aliveSet, deadSalt: 0uL, ref num, ref num2, ref num3);
			AccumulateSet(mothballedSet, deadSalt: 0uL, ref num, ref num2, ref num3);
			AccumulateSet(deadSet, deadSalt: 0x9E3779B97F4A7C15uL, ref num, ref num2, ref num3);
			ulong h = SyncHash.OffsetBasis;
			SyncHash.Mix(ref h, num);
			SyncHash.Mix(ref h, num2);
			SyncHash.Mix(ref h, num3);
			return h;
		}
		List<Pawn> list = wp.AllPawnsAliveOrDead;
		if (list == null)
		{
			return 0uL;
		}
		for (int i = 0; i < list.Count; i++)
		{
			Pawn pawn = list[i];
			if (pawn != null)
			{
				num++;
				bool isDead = pawn.Destroyed || (pawn.health != null && pawn.Dead);
				ulong num4 = ((ulong)(uint)pawn.thingIDNumber * 2654435761uL) ^ (isDead ? 0x9E3779B97F4A7C15uL : 0uL);
				num2 ^= num4;
				num3 += num4;
			}
		}
		ulong hAll = SyncHash.OffsetBasis;
		SyncHash.Mix(ref hAll, num);
		SyncHash.Mix(ref hAll, num2);
		SyncHash.Mix(ref hAll, num3);
		return hAll;
		static void AccumulateSet(HashSet<Pawn> set, ulong deadSalt, ref ulong count, ref ulong xorAcc, ref ulong sumAcc)
		{
			foreach (Pawn pawn in set)
			{
				if (pawn != null)
				{
					count++;
					ulong mixed = ((ulong)(uint)pawn.thingIDNumber * 2654435761uL) ^ deadSalt;
					xorAcc ^= mixed;
					sumAcc += mixed;
				}
			}
		}
	}

	internal static ulong ComputeWorldObjectsStructureSignature(WorldObjectsHolder? wo)
	{
		List<WorldObject> list = wo?.AllWorldObjects;
		if (list == null)
		{
			return 0uL;
		}
		ulong reference = SyncHash.OffsetBasis;
		Mix(ref reference, (ulong)list.Count);
		for (int i = 0; i < list.Count; i++)
		{
			WorldObject worldObject = list[i];
			if (worldObject == null)
			{
				continue;
			}
			Mix(ref reference, (uint)worldObject.ID);
			Mix(ref reference, ComputeFnv1a64(worldObject.def?.defName ?? string.Empty));
			Mix(ref reference, (uint)(worldObject.Faction?.loadID ?? (-1)));
			if (!(worldObject is Caravan { pawns: not null, PawnsListForReading: var pawnsListForReading }))
			{
				continue;
			}
			Mix(ref reference, (ulong)pawnsListForReading.Count);
			for (int j = 0; j < pawnsListForReading.Count; j++)
			{
				Pawn pawn = pawnsListForReading[j];
				if (pawn != null)
				{
					Mix(ref reference, (uint)pawn.thingIDNumber);
				}
			}
		}
		return reference;
		static void Mix(ref ulong reference2, ulong v) => SyncHash.Mix(ref reference2, v);
	}

	internal static ulong ComputeWorldObjectsMovementSignature(WorldObjectsHolder? wo)
	{
		List<WorldObject> list = wo?.AllWorldObjects;
		if (list == null)
		{
			return 0uL;
		}
		ulong reference = SyncHash.OffsetBasis;
		for (int i = 0; i < list.Count; i++)
		{
			WorldObject worldObject = list[i];
			if (worldObject == null)
			{
				continue;
			}
			Mix(ref reference, (uint)worldObject.ID);
			Mix(ref reference, worldObject.Tile.Valid ? ((uint)worldObject.Tile.tileId) : uint.MaxValue);
			bool flag = IsWorldObjectMoving(worldObject);
			Mix(ref reference, (ulong)(flag ? 1 : 0));
			object patherObj;
			CustomWorldPatherMeta meta;
			float pct;
			if (worldObject is Caravan { pather: not null } caravan)
			{
				object obj = CaravanPatherPausedField?.GetValue(caravan.pather);
				Mix(ref reference, (ulong)(int)((obj is bool && (bool)obj) ? 1u : 0u));
				if (CaravanPatherDestTileField?.GetValue(caravan.pather) is PlanetTile planetTile)
				{
					Mix(ref reference, planetTile.Valid ? ((uint)planetTile.tileId) : uint.MaxValue);
				}
				if (CaravanPatherNextTileField?.GetValue(caravan.pather) is PlanetTile planetTile2)
				{
					Mix(ref reference, planetTile2.Valid ? ((uint)planetTile2.tileId) : uint.MaxValue);
				}
				if (CaravanPatherCostLeftField?.GetValue(caravan.pather) is float value)
				{
					Mix(ref reference, (uint)BitConverter.SingleToInt32Bits(value));
				}
				if (CaravanPatherCostTotalField?.GetValue(caravan.pather) is float value2)
				{
					Mix(ref reference, (uint)BitConverter.SingleToInt32Bits(value2));
				}
				if (caravan.tweener != null)
				{
					Vector3 tweenedPos = caravan.tweener.TweenedPos;
					Mix(ref reference, (uint)BitConverter.SingleToInt32Bits(tweenedPos.x));
					Mix(ref reference, (uint)BitConverter.SingleToInt32Bits(tweenedPos.y));
					Mix(ref reference, (uint)BitConverter.SingleToInt32Bits(tweenedPos.z));
				}
			}
			else if (TryGetCustomWorldPather(worldObject, out patherObj, out meta) && patherObj != null && meta != null)
			{
				if (meta.PausedField?.GetValue(patherObj) is bool flag2)
				{
					Mix(ref reference, (ulong)(flag2 ? 1 : 0));
				}
				if (TryReadTileField(patherObj, meta.DestTileField, out (int, int) tile))
				{
					Mix(ref reference, (uint)tile.Item1);
				}
				if (TryReadTileField(patherObj, meta.NextTileField, out (int, int) tile2))
				{
					Mix(ref reference, (uint)tile2.Item1);
				}
				if (TryReadFloatField(patherObj, meta.CostLeftField, out var value3))
				{
					Mix(ref reference, (uint)BitConverter.SingleToInt32Bits(value3));
				}
				if (TryReadFloatField(patherObj, meta.CostTotalField, out var value4))
				{
					Mix(ref reference, (uint)BitConverter.SingleToInt32Bits(value4));
				}
			}
			else if (TryReadWorldObjectTraveledPct(worldObject, out pct))
			{
				Mix(ref reference, (uint)BitConverter.SingleToInt32Bits(pct));
			}
		}
		return reference;
		static void Mix(ref ulong reference2, ulong v) => SyncHash.Mix(ref reference2, v);
	}

	private static bool TryReadWorldObjectTraveledPct(WorldObject wo, out float pct)
	{
		pct = 0f;
		if (wo is TravellingTransporters && TransporterTraveledPctField?.GetValue(wo) is float num)
		{
			pct = num;
			return true;
		}
		Type type = wo.GetType();
		if (type.Assembly != typeof(WorldObject).Assembly)
		{
			if (!CustomWorldTraveledPctCache.TryGetValue(type, out FieldInfo value))
			{
				value = ResolveCustomTraveledPctField(type);
				CustomWorldTraveledPctCache[type] = value;
			}
			if (value != null && value.GetValue(wo) is float num2)
			{
				pct = num2;
				return true;
			}
		}
		return false;
	}

	private static (int TileId, int LayerId) ExtractPlanetTile(PlanetTile pt)
	{
		if (!pt.Valid)
		{
			return (TileId: -1, LayerId: 0);
		}
		int item = ((Find.World?.grid != null) ? (pt.Layer?.LayerID ?? 0) : 0);
		return (TileId: pt.tileId, LayerId: item);
	}

	internal static bool TryBuildWorldObjectMovePayload(WorldObjectsHolder? wo, out string payload, bool caravansOnly = false)
	{
		payload = string.Empty;
		List<WorldObject> list = wo?.AllWorldObjects;
		if (list == null)
		{
			return false;
		}
		StringBuilder stringBuilder = new StringBuilder(160);
		stringBuilder.Append("WORLDMOVE:");
		int num = 0;
		for (int i = 0; i < list.Count; i++)
		{
			WorldObject worldObject = list[i];
			if (worldObject == null)
			{
				continue;
			}
			bool flag = worldObject is Caravan caravan && caravan.pather != null;
			if (caravansOnly && !flag)
			{
				continue;
			}
			bool flag2 = worldObject is TravellingTransporters;
			object patherObj = null;
			CustomWorldPatherMeta meta = null;
			bool flag3 = !flag && TryGetCustomWorldPather(worldObject, out patherObj, out meta) && patherObj != null && meta != null;
			int num2;
			if (!flag || !(worldObject is Caravan { pather: not null } caravan2))
			{
				num2 = (IsWorldObjectMoving(worldObject) ? 1 : 0);
			}
			else
			{
				object obj = CaravanPatherMovingField?.GetValue(caravan2.pather);
				num2 = ((obj is bool && (bool)obj) ? 1 : 0);
			}
			bool flag4 = (byte)num2 != 0;
			if (flag4 && !flag && !flag2 && !flag3 && !TryReadWorldObjectTraveledPct(worldObject, out var _))
			{
				return false;
			}
			if (!flag4 && !flag && !flag2 && !flag3)
			{
				continue;
			}
			(int TileId, int LayerId) tuple = ExtractPlanetTile(worldObject.Tile);
			int item = tuple.TileId;
			int item2 = tuple.LayerId;
			int num3 = -1;
			int num4 = 0;
			int num5 = -1;
			int num6 = 0;
			int num7 = 0;
			int num8 = 0;
			int num9 = BitConverter.SingleToInt32Bits(float.NaN);
			float pct2;
			if (flag && worldObject is Caravan { pather: not null } caravan3)
			{
				if (CaravanPatherDestTileField?.GetValue(caravan3.pather) is PlanetTile pt)
				{
					(num3, num4) = ExtractPlanetTile(pt);
				}
				if (CaravanPatherNextTileField?.GetValue(caravan3.pather) is PlanetTile pt2)
				{
					(num5, num6) = ExtractPlanetTile(pt2);
				}
				if (CaravanPatherCostLeftField?.GetValue(caravan3.pather) is float value)
				{
					num7 = BitConverter.SingleToInt32Bits(value);
				}
				if (CaravanPatherCostTotalField?.GetValue(caravan3.pather) is float value2)
				{
					num8 = BitConverter.SingleToInt32Bits(value2);
				}
			}
			else if (flag3 && patherObj != null && meta != null)
			{
				if (TryReadTileField(patherObj, meta.DestTileField, out (int, int) tile))
				{
					(num3, num4) = tile;
				}
				if (TryReadTileField(patherObj, meta.NextTileField, out (int, int) tile2))
				{
					(num5, num6) = tile2;
				}
				if (TryReadFloatField(patherObj, meta.CostLeftField, out var value3))
				{
					num7 = BitConverter.SingleToInt32Bits(value3);
				}
				if (TryReadFloatField(patherObj, meta.CostTotalField, out var value4))
				{
					num8 = BitConverter.SingleToInt32Bits(value4);
				}
			}
			else if (TryReadWorldObjectTraveledPct(worldObject, out pct2))
			{
				num9 = BitConverter.SingleToInt32Bits(pct2);
			}
			stringBuilder.Append('\n');
			StringBuilder stringBuilder2 = stringBuilder.Append(worldObject.ID.ToString(CultureInfo.InvariantCulture)).Append('|').Append(item.ToString(CultureInfo.InvariantCulture))
				.Append('|')
				.Append(item2.ToString(CultureInfo.InvariantCulture))
				.Append('|')
				.Append(flag4 ? '1' : '0')
				.Append('|')
				.Append(num3.ToString(CultureInfo.InvariantCulture))
				.Append('|')
				.Append(num4.ToString(CultureInfo.InvariantCulture))
				.Append('|')
				.Append(num5.ToString(CultureInfo.InvariantCulture))
				.Append('|')
				.Append(num6.ToString(CultureInfo.InvariantCulture))
				.Append('|')
				.Append(num7.ToString(CultureInfo.InvariantCulture))
				.Append('|')
				.Append(num8.ToString(CultureInfo.InvariantCulture))
				.Append('|')
				.Append(num9.ToString(CultureInfo.InvariantCulture))
				.Append('|');
			int num10;
			if (flag4 && worldObject is Caravan caravan4)
			{
				object obj2 = CaravanPatherPausedField?.GetValue(caravan4.pather);
				if (obj2 is bool && (bool)obj2)
				{
					num10 = 49;
					goto IL_04c5;
				}
			}
			else if (flag4 && flag3 && patherObj != null)
			{
				object obj3 = meta?.PausedField?.GetValue(patherObj);
				if (obj3 is bool && (bool)obj3)
				{
					num10 = 49;
					goto IL_04c5;
				}
			}
			num10 = 48;
			goto IL_04c5;
			IL_04c5:
			stringBuilder2.Append((char)num10);
			if (flag && worldObject is Caravan { tweener: { TweenedPos: var tweenedPos } } && float.IsFinite(tweenedPos.x) && float.IsFinite(tweenedPos.y) && float.IsFinite(tweenedPos.z))
			{
				stringBuilder.Append('|').Append(BitConverter.SingleToInt32Bits(tweenedPos.x).ToString(CultureInfo.InvariantCulture)).Append('|')
					.Append(BitConverter.SingleToInt32Bits(tweenedPos.y).ToString(CultureInfo.InvariantCulture))
					.Append('|')
					.Append(BitConverter.SingleToInt32Bits(tweenedPos.z).ToString(CultureInfo.InvariantCulture));
			}
			num++;
		}
		if (num == 0)
		{
			return false;
		}
		payload = stringBuilder.ToString();
		return true;
	}

	private static ulong ComputeWorldObjectsSignature(WorldObjectsHolder wo)
	{
		return ComputeWorldObjectsStructureSignature(wo);
	}

	private static ulong ComputeZonesSignature(ZoneManager zm)
	{
		List<Zone> allZones = zm.AllZones;
		if (allZones == null)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		SyncHash.Mix(ref num, (ulong)allZones.Count);
		for (int i = 0; i < allZones.Count; i++)
		{
			Zone zone = allZones[i];
			if (zone != null)
			{
				SyncHash.Mix(ref num, (uint)zone.ID);
				SyncHash.Mix(ref num, (uint)zone.CellCount);
				object obj = ZoneHiddenField?.GetValue(zone);
				SyncHash.Mix(ref num, obj is bool && (bool)obj);
				if (!string.IsNullOrEmpty(zone.label))
				{
					SyncHash.Mix(ref num, ComputeFnv1a64(zone.label));
				}
				if (zone is IPlantToGrowSettable plantToGrowSettable)
				{
					string text = plantToGrowSettable.GetPlantDefToGrow()?.defName ?? string.Empty;
					SyncHash.Mix(ref num, ComputeFnv1a64(text));
				}
				if (zone is Zone_Growing zone_Growing)
				{
					SyncHash.Mix(ref num, (uint)((zone_Growing.allowSow ? 1 : 0) | (zone_Growing.allowCut ? 2 : 0)));
				}
				if (zone is Zone_Fishing zone_Fishing)
				{
					SyncHash.Mix(ref num, (uint)zone_Fishing.repeatMode);
					SyncHash.Mix(ref num, (uint)zone_Fishing.repeatCount);
					SyncHash.Mix(ref num, (uint)zone_Fishing.targetCount);
					SyncHash.MixFloatBits(ref num, zone_Fishing.targetPopulationPct);
					SyncHash.Mix(ref num, (uint)((zone_Fishing.pauseWhenSatisfied ? 1 : 0) | (zone_Fishing.Allowed ? 2 : 0)));
					SyncHash.Mix(ref num, (uint)zone_Fishing.unpauseAtCount);
				}
			}
		}
		return num;
	}

	internal static ulong ComputePlansSignature(PlanManager? pm)
	{
		List<Plan> list = pm?.AllPlans;
		if (list == null)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		SyncHash.Mix(ref num, (ulong)list.Count);
		for (int i = 0; i < list.Count; i++)
		{
			Plan plan = list[i];
			if (plan == null)
			{
				continue;
			}
			SyncHash.Mix(ref num, ComputeFnv1a64(plan.GetUniqueLoadID()));
			if (!string.IsNullOrEmpty(plan.label))
			{
				SyncHash.Mix(ref num, ComputeFnv1a64(plan.label));
			}
			SyncHash.Mix(ref num, plan.Hidden);
			string text = plan.Color?.defName;
			if (text != null && text.Length > 0)
			{
				SyncHash.Mix(ref num, ComputeFnv1a64(text));
			}
			SyncHash.Mix(ref num, (uint)plan.CellCount);
			ulong num2 = 0uL;
			ulong num3 = 0uL;
			foreach (IntVec3 item in plan)
			{
				ulong num4 = (ulong)(((long)(uint)item.x * 2654435761L) ^ ((long)(uint)item.z * 2246822519L));
				num2 ^= num4;
				num3 += num4;
			}
			SyncHash.Mix(ref num, num2);
			SyncHash.Mix(ref num, num3);
		}
		return num;
	}

	internal static ulong ComputeStorageGroupsSignature(StorageGroupManager? sgm)
	{
		List<StorageGroup> list = sgm?.StorageGroupsForReading;
		if (list == null)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		SyncHash.Mix(ref num, (ulong)list.Count);
		for (int i = 0; i < list.Count; i++)
		{
			StorageGroup storageGroup = list[i];
			if (storageGroup == null)
			{
				continue;
			}
			SyncHash.Mix(ref num, (uint)storageGroup.loadID);
			SyncHash.Mix(ref num, (uint)storageGroup.MemberCount);
			if (!string.IsNullOrEmpty(storageGroup.RenamableLabel))
			{
				SyncHash.Mix(ref num, ComputeFnv1a64(storageGroup.RenamableLabel));
			}
			StorageSettings storeSettings = storageGroup.GetStoreSettings();
			if (storeSettings != null)
			{
				SyncHash.Mix(ref num, (ulong)storeSettings.Priority);
				SyncHash.Mix(ref num, (uint)(storeSettings.filter?.AllowedDefCount ?? 0));
			}
			if (storageGroup.members != null)
			{
				for (int j = 0; j < storageGroup.members.Count; j++)
				{
					int num2 = (storageGroup.members[j] as Thing)?.thingIDNumber ?? (-1);
					SyncHash.Mix(ref num, (uint)num2);
				}
			}
		}
		return num;
	}

	internal static ulong ComputeAreasSignature(AreaManager am)
	{
		List<Area> allAreas = am.AllAreas;
		if (allAreas == null)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		SyncHash.Mix(ref num, (ulong)allAreas.Count);
		for (int i = 0; i < allAreas.Count; i++)
		{
			Area area = allAreas[i];
			if (area != null)
			{
				SyncHash.Mix(ref num, (uint)area.ID);
				SyncHash.Mix(ref num, (uint)area.TrueCount);
				SyncHash.Mix(ref num, ComputeFnv1a64(area.Label ?? string.Empty));
				Color32 c = area.Color;
				uint colorBits = (uint)c.r | ((uint)c.g << 8) | ((uint)c.b << 16) | ((uint)c.a << 24);
				SyncHash.Mix(ref num, colorBits);
				if (area.TrueCount > 0)
				{
					BoolGrid? inner = AreaInnerGridField?.GetValue(area) as BoolGrid;
					if (inner != null && BoolGridArrField?.GetValue(inner) is bool[] arr)
					{
						ReadOnlySpan<byte> bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(arr.AsSpan());
						ReadOnlySpan<ulong> chunks = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(bytes);
						for (int k = 0; k < chunks.Length; k++)
						{
							SyncHash.Mix(ref num, chunks[k]);
						}
						for (int t = chunks.Length * 8; t < bytes.Length; t++)
						{
							SyncHash.Mix(ref num, bytes[t]);
						}
					}
					else if (area.ActiveCells is { } activeCells)
					{
						foreach (IntVec3 cell in activeCells)
						{
							ulong ch = ((ulong)(uint)cell.x * 73856093uL) ^ ((ulong)(uint)cell.z * 83492791uL) ^ ((ulong)(uint)cell.y * 19349663uL);
							num ^= ch * 0x9E3779B97F4A7C15uL;
							num = (num << 13) | (num >> 51);
							num = unchecked(num * SyncHash.Prime);
						}
					}
				}
			}
		}
		return num;
	}

	internal static ulong ComputeWeatherSignature(WeatherManager wm)
	{
		ulong num = SyncHash.OffsetBasis;
		SyncHash.Mix(ref num, (wm.curWeather != null) ? ComputeFnv1a64(wm.curWeather.defName ?? string.Empty) : 0);
		SyncHash.Mix(ref num, (wm.lastWeather != null) ? ComputeFnv1a64(wm.lastWeather.defName ?? string.Empty) : 0);
		int num2 = ((wm.curWeatherAge >= 0) ? Math.Min(wm.curWeatherAge / 500, 8) : 0);
		SyncHash.Mix(ref num, (ulong)num2);
		return num;
	}

	internal static ulong ComputeConditionsSignature(GameConditionManager gcm)
	{
		List<GameCondition> activeConditions = gcm.ActiveConditions;
		if (activeConditions == null)
		{
			return 0uL;
		}
		ulong num = SyncHash.OffsetBasis;
		if (gcm.ownerMap != null)
		{
			float num2 = 1f;
			object obj = GameConditionMapBrightnessTrackerField?.GetValue(gcm);
			if (obj != null && MapBrightnessCurBrightnessProp?.GetValue(obj) is float num3)
			{
				num2 = num3;
			}
			SyncHash.Mix(ref num, (uint)Mathf.RoundToInt(num2 * 20f));
		}
		SyncHash.Mix(ref num, (ulong)activeConditions.Count);
		for (int i = 0; i < activeConditions.Count; i++)
		{
			GameCondition gameCondition = activeConditions[i];
			if (gameCondition != null)
			{
				SyncHash.Mix(ref num, (gameCondition.def != null) ? ComputeFnv1a64(gameCondition.def.defName ?? string.Empty) : 0);
				SyncHash.Mix(ref num, gameCondition.Permanent);
				SyncHash.Mix(ref num, (uint)gameCondition.uniqueID);
				SyncHash.Mix(ref num, (uint)gameCondition.startTick);
				SyncHash.Mix(ref num, (uint)gameCondition.Duration);
			}
		}
		return num;
	}

	internal static bool IsPassiveModHudWindow(Window? win)
	{
		if (win == null)
		{
			return false;
		}
		if (win.layer != WindowLayer.GameUI)
		{
			return false;
		}
		if (win.forcePause || win.absorbInputAroundWindow || win.closeOnAccept || win.closeOnCancel || win.draggable || win.doCloseX || win.resizeable)
		{
			return false;
		}
		if (win is MainTabWindow || win is FloatMenu || win is Dialog_NodeTree || win is ImmediateWindow || win is Page)
		{
			return false;
		}
		Type type = win.GetType();
		if (!ThingScribeSerializer.IsNonCoreModType(type) || type.Assembly == typeof(HostSyncPublisher).Assembly)
		{
			return false;
		}
		string text = type.FullName ?? type.Name;
		if (text.IndexOf("MiniMap", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Analyzer", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Toolbar", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Sidebar", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("ExpandBar", StringComparison.OrdinalIgnoreCase) >= 0)
		{
			return false;
		}
		if (!ParameterlessWindowCtorCache.TryGetValue(type, out var value))
		{
			value = type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) != null;
			ParameterlessWindowCtorCache[type] = value;
		}
		return value;
	}

	internal static string CollectActivePassiveModHudPayload(IList<Window>? windows)
	{
		if (windows == null || windows.Count == 0)
		{
			return string.Empty;
		}
		List<string> list = null;
		for (int i = 0; i < windows.Count; i++)
		{
			Window window = windows[i];
			if (!IsPassiveModHudWindow(window))
			{
				continue;
			}
			string fullName = window.GetType().FullName;
			if (!string.IsNullOrEmpty(fullName))
			{
				if (list == null)
				{
					list = new List<string>(2);
				}
				if (!list.Contains(fullName))
				{
					list.Add(fullName);
				}
			}
		}
		if (list == null || list.Count == 0)
		{
			return string.Empty;
		}
		if (list.Count > 1)
		{
			list.Sort(StringComparer.Ordinal);
		}
		return string.Join("\n", list);
	}

	private void CheckStatefulModComponents(long nowMs, bool force)
	{
		if (!force && nowMs - _lastModComponentsPulseMs < 1500)
		{
			return;
		}
		_lastModComponentsPulseMs = nowMs;
		if (HasAnyStatefulModGlobalComponent() || !string.IsNullOrEmpty(_latestPolledPassiveModHuds) || !string.IsNullOrEmpty(_lastPublishedPassiveModHuds))
		{
			_pendingMapSubstates.Add((-1, MapSubstateKind.ModComponents));
		}
		List<Map> list = Current.Game?.Maps;
		if (list == null)
		{
			return;
		}
		for (int i = 0; i < list.Count; i++)
		{
			Map map = list[i];
			if (map != null && HasAnyStatefulModMapComponent(map))
			{
				_pendingMapSubstates.Add((map.uniqueID, MapSubstateKind.ModComponents));
			}
		}
	}

	internal static bool IsStatefulModComponentType(Type? compType, Type baseType)
	{
		if (compType == null || !ThingScribeSerializer.IsSyncableComponentType(compType))
		{
			return false;
		}
		if (StatefulModCompTypeCache.TryGetValue(compType, out var value))
		{
			return value;
		}
		Type type = compType.GetMethod("ExposeData", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.DeclaringType;
		bool flag = (object)type != null && type != baseType && ThingScribeSerializer.IsSyncableComponentType(type);
		StatefulModCompTypeCache[compType] = flag;
		return flag;
	}

	private static bool HasAnyStatefulModGlobalComponent()
	{
		List<GameComponent> list = Current.Game?.components;
		if (list != null)
		{
			for (int i = 0; i < list.Count; i++)
			{
				if (list[i] != null && IsStatefulModComponentType(list[i].GetType(), typeof(GameComponent)))
				{
					return true;
				}
			}
		}
		List<WorldComponent> list2 = Current.Game?.World?.components;
		if (list2 != null)
		{
			for (int j = 0; j < list2.Count; j++)
			{
				if (list2[j] != null && IsStatefulModComponentType(list2[j].GetType(), typeof(WorldComponent)))
				{
					return true;
				}
			}
		}
		return false;
	}

	private static bool HasAnyStatefulModMapComponent(Map map)
	{
		List<MapComponent> components = map.components;
		if (components == null)
		{
			return false;
		}
		for (int i = 0; i < components.Count; i++)
		{
			if (components[i] != null && IsStatefulModComponentType(components[i].GetType(), typeof(MapComponent)))
			{
				return true;
			}
		}
		return false;
	}

	internal const int MaxModComponentXmlDiffChars = 262_144;

	internal static bool TryEncodeModComponentDelta(string? previousXml, string currentXml, bool forceFull, out string wireXml)
	{
	if (!forceFull && string.Equals(previousXml, currentXml, StringComparison.Ordinal))
	{
	 wireXml = string.Empty;
	 return false;
	}
	if (!forceFull &&
	   !string.IsNullOrEmpty(previousXml) &&
	    previousXml.Length <= MaxModComponentXmlDiffChars &&
	    currentXml.Length <= MaxModComponentXmlDiffChars &&
	    ThingScribeSerializer.TryBuildSnapshotDiff(previousXml, currentXml, out string diffXml) &&
	     !string.IsNullOrEmpty(diffXml) &&
			    diffXml.Length + "DIFF:".Length < currentXml.Length)
			{
				wireXml = "DIFF:" + diffXml;
				return true;
			}
			wireXml = currentXml;
			return true;
		}

	private bool TryBuildModComponentsPayload(int mapId, bool forceFull, ModComponentBaselines.Batch commit, out string xml, out int next)
	{
		xml = string.Empty;
		List<ModComponentStateEntry> entries = commit.Entries;
		int skip = ((!forceFull) ? _componentCursor.GetValueOrDefault(mapId) : 0);
		int index = 0;
		int captured = 0;
		int fastSkipped = 0;
		bool paused = false;
			long start = Stopwatch.GetTimestamp();
		if (mapId < 0)
		{
			List<GameComponent> list = Current.Game?.components;
			if (list != null)
			{
				for (int i = 0; i < list.Count; i++)
				{
					if (paused)
					{
						break;
					}
					if (entries.Count >= 256)
					{
						break;
					}
					TryAppend<GameComponent>(0, list, list[i]);
				}
			}
			List<WorldComponent> list2 = Current.Game?.World?.components;
			if (list2 != null)
			{
				for (int j = 0; j < list2.Count; j++)
				{
					if (paused)
					{
						break;
					}
					if (entries.Count >= 256)
					{
						break;
					}
					TryAppend<WorldComponent>(1, list2, list2[j]);
				}
			}
			string text = (_latestPolledPassiveModHuds = CollectActivePassiveModHudPayload(Find.WindowStack?.Windows));
			bool flag = ((_lastPublishedPassiveModHuds == null) ? (!string.IsNullOrEmpty(text)) : (!string.Equals(_lastPublishedPassiveModHuds, text, StringComparison.Ordinal)));
			if (entries.Count < 256 && (flag || (forceFull && !string.IsNullOrEmpty(text))))
			{
				commit.Huds = text;
				string xml2 = (string.IsNullOrEmpty(text) ? "<none/>" : text);
				entries.Add(new ModComponentStateEntry(3, "__RimCoop.PassiveModHudWindows__", xml2));
			}
		}
		else
		{
			List<MapComponent> list3 = FindMapById(mapId)?.components;
			if (list3 != null)
			{
				for (int k = 0; k < list3.Count; k++)
				{
					if (paused)
					{
						break;
					}
					if (entries.Count >= 256)
					{
						break;
					}
					TryAppend<MapComponent>(2, list3, list3[k]);
				}
			}
		}
		next = (paused ? index : 0);
		commit.Finish();
		if (entries.Count == 0)
		{
			return false;
		}
		xml = SyncWireCodec.PackModComponentsXml(entries);
		return !string.IsNullOrEmpty(xml);
		void TryAppend<T>(byte scope, List<T> components, T? comp) where T : class, IExposable
		{
		if (!paused && index++ >= skip && comp != null && IsStatefulModComponentType(comp.GetType(), typeof(T)))
		{
		if (!forceFull && ((captured > 0 && (captured >= 12 || Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 1.0)) || fastSkipped >= 64))
		{
		paused = true;
		index--;
		 return;
		}
		if (!ComponentIdentity.TryGetUniqueKey(components, comp, out string key))
		{
		captured++;
		return;
		}
		ulong? fastDigest = null;
		if (SectorIntegrityReconciler.TryComputeFastModComponentDigest(comp, out ulong computedDigest))
		{
		 fastDigest = computedDigest;
		  if (commit.TryShouldSkipUnchangedFastDigest(scope, key, computedDigest))
		   {
							fastSkipped++;
							return;
						}
					}
					else if (commit.TryShouldThrottleHeavyPoll(scope, key, isPaused: Current.Game?.tickManager?.Paused == true))
					{
						fastSkipped++;
						return;
					}
					bool hadDeliveredBaseline = commit.HasDeliveredBaseline(scope, key);
					captured++;
					if (ThingScribeSerializer.TrySerializeExposable(comp, out string xml3))
					{
						SnapshotPawnCollections.PruneHostOrphanPawnRefs(comp, ref xml3);
						xml3 = LocalUiScribeFilter.StripLocalUiFields(xml3);
						commit.Add(scope, key, xml3, fastDigest);
						if (!forceFull && hadDeliveredBaseline && xml3.Length > ModComponentBaselines.MaxRefreshBytes)
						{
							paused = true;
						}
					}
				}
			}
	}

	public int LastPublishedQuestXmlChars { get; private set; }

	internal bool PublishQuests(long nowMs)
	{
		if (!ShouldPublish || (Find.World == null || Find.WorldPawns == null) || Find.TransportShipManager == null)
		{
			return false;
		}
		AuthenticatedPeer[] array = (from p in RimCoopSession.GetAuthenticatedPeersSnapshot()
			where MirrorWorldBootstrap.CanPublish(p.PeerId)
			select p).ToArray();
		if (array.Length == 0)
		{
			return false;
		}
		FlushPendingLifecycleBeforeWorldEvent();
		// T6-03: FlushPendingLifecycleBeforeWorldEvent -> PublishReferences already publishes any
		// dirty WorldPawns delta/snapshot BEFORE QuestSnapshot is encoded; only embed full WorldPawns
		// inside QuestSnapshot if WorldPawns is still pending (e.g. a peer had a send retry pending).
		(int, MapSubstateKind) tuple = (-1, MapSubstateKind.WorldPawns);
		(int, MapSubstateKind) questKey = (-1, MapSubstateKind.Quests);
		bool wpSigDrifted = _referenceBaseline.HasValue &&
		                    ComputeWorldPawnsSignature(Find.WorldPawns) != _referenceBaseline.Value.World;
		bool flag = _pendingMapSubstates.Contains(tuple) ||
		            _worldPawnsDirtyFlag ||
		            wpSigDrifted ||
		            HasPendingPeerSubstateRetryForAny(-1, MapSubstateKind.WorldPawns, array);
		if (!ThingScribeSerializer.TrySerializeExposable(new ThingScribeSerializer.QuestSnapshot(flag), out string xml))
		{
		 return false;
		}
		LastPublishedQuestXmlChars = xml.Length;
		ulong questXmlHash = ComputeFnv1a64(xml);
		if (!flag &&
		    !HasPendingPeerSubstateRetryForAny(-1, MapSubstateKind.Quests, array) &&
		    _lastSubstateHash.TryGetValue(questKey, out ulong prevQuestHash) &&
		    prevQuestHash == questXmlHash)
		{
		 SubstatesDeduplicated++;
		 return true;
		}
		try
		{
		MapSubstateScribeMessage msg = new MapSubstateScribeMessage(RimCoopSession.HostEpoch, -1, MapSubstateKind.Quests, xml);
		byte[] questEncoded = SyncWireCodec.EncodeMapSubstateScribe(msg);
		if (SendSubstateWithPeerOutcome(array, questEncoded, out List<int>? questFailedPeers) == 0)
		{
		 RecordPeerSubstateOutcomes(-1, MapSubstateKind.Quests, array, questFailedPeers);
		 if (flag)
		 {
		  RecordPeerSubstateOutcomes(-1, MapSubstateKind.WorldPawns, array, questFailedPeers);
		}
		return false;
		}
		SubstatesSent++;
		_lastSubstateHash[questKey] = questXmlHash;
		_lastSubstateSentMs[questKey] = nowMs;
		RecordPeerSubstateOutcomes(-1, MapSubstateKind.Quests, array, questFailedPeers);
		if (flag)
		{
		  ulong wpSig = ComputeWorldPawnsSignature(Find.WorldPawns);
		  LastWorldPawnsFallbackReason = "EmbeddedInQuestSnapshot";
		  LastWorldPawnsFallbackBytes = questEncoded.Length;
		  Log.Message($"[RimCoop] WorldPawns full snapshot fallback: reason={LastWorldPawnsFallbackReason}, bytes={LastWorldPawnsFallbackBytes}");
		  _pendingMapSubstates.Remove(tuple);
		  _worldPawnsDirtyFlag = false;
		  _lastSubstateHash.Remove(tuple);
		  _lastPolledCoreSubstateSig[tuple] = wpSig;
		  if (_referenceBaseline.HasValue)
		  {
		      var b = _referenceBaseline.Value;
		      _referenceBaseline = (b.Factions, b.Battles, b.Relations, wpSig, b.Ideos, b.FactionRelations);
		  }
		  CaptureHostWorldPawnIndex(Find.WorldPawns, _knownHostWorldPawnDeadById);
		  _hasKnownHostWorldPawnIndex = true;
		  _lastSubstateSentMs[tuple] = nowMs;
		  RecordPeerSubstateOutcomes(-1, MapSubstateKind.WorldPawns, array, questFailedPeers);
		}
				return true;
			}
		catch (InvalidDataException ex)
		{
			SubstatesEncodeFailed++;
			Log.Warning("[RimCoop] Quest snapshot requires full resync: " + ex.Message);
			MirrorWorldBootstrap.ResyncAllReadyPeers();
			return false;
		}
	}

	private void AdvanceComponents(int mapId, int next)
	{
		if (next == 0)
		{
			_componentCursor.Remove(mapId);
			return;
		}
		_componentCursor[mapId] = next;
		_pendingMapSubstates.Add((mapId, MapSubstateKind.ModComponents));
		ComponentYields++;
	}

	private void FlushMapSubstates(IReadOnlyList<AuthenticatedPeer> peers, long epoch, long nowMs, bool force)
	{
		if (_pendingMapSubstates.Count == 0)
		{
			return;
		}
		int num = int.MaxValue;
		int num2 = int.MaxValue;
		if (!force)
		{
			foreach (var pendingMapSubstate in _pendingMapSubstates)
			{
				if (pendingMapSubstate.Kind == MapSubstateKind.ModComponents && (_componentCursor.ContainsKey(pendingMapSubstate.MapId) || !_lastSubstateSentMs.TryGetValue(pendingMapSubstate, out var value) || nowMs - value >= 150))
				{
					num = Math.Min(num, pendingMapSubstate.MapId);
					if (pendingMapSubstate.MapId > _lastSliceMap)
					{
						num2 = Math.Min(num2, pendingMapSubstate.MapId);
					}
				}
			}
		}
		int num3 = ((num2 != int.MaxValue) ? num2 : num);
		(int MapId, MapSubstateKind Kind)[] array = _pendingMapSubstates.ToArray();
		Array.Sort(array, ((int MapId, MapSubstateKind Kind) a, (int MapId, MapSubstateKind Kind) b) => Order(a.Kind).CompareTo(Order(b.Kind)));
		(int, MapSubstateKind)[] array2 = array;
		long substateSliceStarted = Stopwatch.GetTimestamp();
		int substateWorkCount = 0;
		foreach ((int, MapSubstateKind) tuple in array2)
		{
		if (!force && substateWorkCount > 0 && Stopwatch.GetElapsedTime(substateSliceStarted).TotalMilliseconds >= SubstateFlushBudgetMs)
		{
		 break;
		}
		(int, MapSubstateKind) tuple2 = tuple;
		int item = tuple2.Item1;
		MapSubstateKind item2 = tuple2.Item2;
		long num5 = (item2 == MapSubstateKind.WorldPawns) ? 8000 : ((item2 == MapSubstateKind.GasGrid) ? 500 : 150);
		int next = 0;
		if ((!force && item2 == MapSubstateKind.ModComponents && item != num3) || (!force && item2 != MapSubstateKind.ModComponents && _lastSubstateSentMs.TryGetValue(tuple, out var value2) && nowMs - value2 < num5))
		{
		 continue;
		}
		// T6-03 & T6-06: PublishReferences is the authoritative publisher for WorldPawns and Ideos;
		// skip them in FlushMapSubstates during steady state/peer retries so no duplicate full packet is emitted.
				if (!force && _referenceBaseline.HasValue &&
				    (item2 == MapSubstateKind.WorldPawns || item2 == MapSubstateKind.Ideos))
				{
					continue;
				}
				_pendingMapSubstates.Remove(tuple);
				substateWorkCount++;
			ModComponentBaselines.Batch batch = null;
			ulong? num6 = null;
			bool flag = false;
			ulong lastWorldObjectsMovePayloadHash = 0uL;
			bool flag2 = false;
			bool flag3 = false;
			ulong structSig = 0uL;
			bool sentFullHistoryAutoGroups = false;
				ulong pendingHistoryAutoGroupsSig = 0uL;
				string xml;
			string payload;
			if (item2 == MapSubstateKind.WorkReservations)
			{
				if (!_pendingWorkReservations.TryGetValue(item, out string value3) || value3 == null)
				{
					continue;
				}
				xml = value3;
				num6 = ComputeFnv1a64(xml);
			}
			else if (item2 == MapSubstateKind.RoomTemperatures)
			{
				string text = BuildRoomTemperaturesPayload(FindMapById(item));
				if (string.IsNullOrEmpty(text))
				{
					continue;
				}
				ulong num7 = ComputeFnv1a64(text);
				if (!force && _lastSubstateHash.TryGetValue(tuple, out var value4) && value4 == num7)
				{
					SubstatesDeduplicated++;
					continue;
				}
				xml = text;
				num6 = num7;
			}
			else if (item2 == MapSubstateKind.WaterBodies)
			{
				string text2 = BuildWaterBodiesPayload(FindMapById(item)?.waterBodyTracker);
				if (string.IsNullOrEmpty(text2))
				{
					continue;
				}
				ulong num8 = ComputeFnv1a64(text2);
				if (!force && _lastSubstateHash.TryGetValue(tuple, out var value5) && value5 == num8)
				{
					SubstatesDeduplicated++;
					continue;
				}
				xml = text2;
				num6 = num8;
			}
			else if (item2 == MapSubstateKind.ModComponents)
			{
				batch = new ModComponentBaselines.Batch(_componentBaselines, item, nowMs, force);
				_lastSliceMap = item;
				long timestamp = Stopwatch.GetTimestamp();
				bool num9 = TryBuildModComponentsPayload(item, force, batch, out xml, out next);
				LastComponentSliceMs = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
				if (!num9)
				{
					AdvanceComponents(item, next);
					SubstatesDeduplicated++;
					continue;
				}
			}
			else if (item2 == MapSubstateKind.WorldObjects && !force && !_worldObjectsFullSyncPending && Find.WorldObjects != null && TryBuildWorldObjectMovePayload(Find.WorldObjects, out payload) && payload != null)
			{
				ulong num10 = ComputeFnv1a64(payload);
				if (_hasWorldObjectsMovePayloadHash && _lastWorldObjectsMovePayloadHash == num10)
				{
					SubstatesDeduplicated++;
					continue;
				}
				xml = payload;
				flag = true;
				lastWorldObjectsMovePayloadHash = num10;
			}
			else if (item2 == MapSubstateKind.Research && Find.ResearchManager != null)
			{
				ResearchManager researchManager = Find.ResearchManager;
				ulong num11 = ComputeResearchStructuralSignature(researchManager);
				if (!force && _hasResearchBaseline && num11 == _lastResearchStructuralSig && nowMs - _lastFullResearchSyncMs < 15000 && TryBuildResearchDeltaPayload(researchManager, _lastResearchCurProjDefName, _lastResearchProgressBits, out string payload2, out bool hasChange))
				{
					if (!hasChange)
					{
						SubstatesDeduplicated++;
						continue;
					}
					xml = payload2;
					flag2 = true;
					structSig = num11;
				}
				else
				{
					if (!ThingScribeSerializer.TrySerializeExposable(researchManager, out xml))
					{
						continue;
					}
					ulong num12 = ComputeFnv1a64(xml);
					if (!force && _lastSubstateHash.TryGetValue(tuple, out var value6) && value6 == num12)
					{
						SubstatesDeduplicated++;
						continue;
					}
					num6 = num12;
					flag3 = true;
					structSig = num11;
				}
			}
			else
			{
				IExposable exposable = item2 switch
				{
					MapSubstateKind.Zones => FindMapById(item)?.zoneManager, 
					MapSubstateKind.Areas => FindMapById(item)?.areaManager, 
					MapSubstateKind.StorageGroups => FindMapById(item)?.storageGroups, 
					MapSubstateKind.Plans => FindMapById(item)?.planManager, 
					MapSubstateKind.Research => Find.ResearchManager, 
					MapSubstateKind.Weather => FindMapById(item)?.weatherManager, 
					MapSubstateKind.GameConditions => FindMapById(item)?.gameConditionManager, 
					MapSubstateKind.WorldConditions => Find.World?.gameConditionManager, 
					MapSubstateKind.WorldPawns => Find.WorldPawns, 
					MapSubstateKind.WorldObjects => Find.WorldObjects, 
					MapSubstateKind.Lords => FindMapById(item)?.lordManager, 
					MapSubstateKind.PassingShips => FindMapById(item)?.passingShipManager, 
					MapSubstateKind.GasGrid => FindMapById(item)?.gasGrid, 
					MapSubstateKind.Ideos => Find.IdeoManager, 
					MapSubstateKind.EntityCodex => Find.EntityCodex, 
					MapSubstateKind.Analysis => Find.AnalysisManager, 
					MapSubstateKind.HiddenItems => Find.HiddenItemsManager, 
					MapSubstateKind.HistoryStats => BuildHistoryStatsProxy(force, nowMs, out sentFullHistoryAutoGroups, out pendingHistoryAutoGroupsSig), 
					_ => null, 
					};
				if (exposable == null || !ThingScribeSerializer.TrySerializeExposable(exposable, out xml))
				{
					continue;
				}
				ulong num13 = ComputeFnv1a64(xml);
				if (!force && _lastSubstateHash.TryGetValue(tuple, out var value7) && value7 == num13)
				{
					if (item2 == MapSubstateKind.WorldObjects && !_caravanPoseBaselinePending)
					{
						FlushCaravanPoseBaseline(peers, epoch, force: false);
					}
					SubstatesDeduplicated++;
					continue;
				}
				num6 = num13;
			}
			try
			{
				if (_failedSubstates.TryGetValue(tuple, out var value8) && value8 == ComputeFnv1a64(xml))
				{
					continue;
				}
				byte[] encoded = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(epoch, item, item2, xml));
				if (SendSubstateWithPeerOutcome(peers, encoded, out List<int>? subFailedPeers) > 0)
				{
				if (batch != null)
				{
				batch.Commit();
				AdvanceComponents(item, next);
				if (batch.Huds != null)
				{
				_lastPublishedPassiveModHuds = batch.Huds;
				}
				}
				if (num6.HasValue)
				{
				_lastSubstateHash[tuple] = num6.Value;
				}
				if (item2 == MapSubstateKind.HistoryStats && sentFullHistoryAutoGroups && (subFailedPeers == null || subFailedPeers.Count == 0))
				{
				_lastSentAutoRecorderGroupsSig = pendingHistoryAutoGroupsSig;
				_hasSentAutoRecorderGroupsBaseline = true;
				 _lastSentAutoRecorderGroupsMs = nowMs;
						}
					if (item2 == MapSubstateKind.WorkReservations)
				{
				_pendingWorkReservations.Remove(item);
				}
				switch (item2)
				{
				case MapSubstateKind.WorldObjects:
				if (flag)
				{
				_lastWorldObjectsMovePayloadHash = lastWorldObjectsMovePayloadHash;
				_hasWorldObjectsMovePayloadHash = true;
				_caravanPoseBaselinePending = false;
				WorldObjectMoveDeltasSent++;
				}
				else
				{
				_worldObjectsFullSyncPending = false;
				_hasWorldObjectsMovePayloadHash = false;
				_caravanPoseBaselinePending = true;
				}
				break;
				case MapSubstateKind.Research:
				if (Find.ResearchManager != null)
				{
				if (flag2)
				{
				SnapshotResearchBaseline(Find.ResearchManager, structSig, _lastFullResearchSyncMs);
				ResearchDeltasSent++;
				}
				else if (flag3)
				{
				SnapshotResearchBaseline(Find.ResearchManager, structSig, nowMs);
				}
				}
				break;
				}
				_lastSubstateSentMs[tuple] = nowMs;
				_failedSubstates.Remove(tuple);
				RecordPeerSubstateOutcomes(item, item2, peers, subFailedPeers);
				 SubstatesSent++;
				}
				else if (peers.Count > 0)
				{
				 RecordPeerSubstateOutcomes(item, item2, peers, subFailedPeers);
						_pendingMapSubstates.Add(tuple);
					}
			}
			catch (Exception ex)
			{
				SubstatesEncodeFailed++;
				ulong num14 = ComputeFnv1a64(xml);
				if (!_failedSubstates.TryGetValue(tuple, out var value9) || value9 != num14)
				{
					_failedSubstates[tuple] = num14;
					MirrorWorldBootstrap.ResyncAllReadyPeers();
				}
				_lastSubstateSentMs[tuple] = nowMs;
				Log.Warning($"[RimCoop] Skipped oversized or invalid MapSubstate '{item2}' (map={item}, chars={xml.Length}): {ex.Message}");
			}
		}
		static int Order(MapSubstateKind k) => NetStateCatchupDomainPolicy.GetFlushOrder(k);
	}

	internal void FlushWorldTradeSubstatesToPeerNow(int peerId)
	{
		if (peerId <= 0 || !RimCoopSession.IsHost || RimCoopSession.HostEpoch <= 0 || !MirrorWorldBootstrap.CanPublish(peerId))
		{
			return;
		}
		long hostEpoch = RimCoopSession.HostEpoch;
		IReadOnlyList<AuthenticatedPeer> authenticatedPeersSnapshot = RimCoopSession.GetAuthenticatedPeersSnapshot();
		AuthenticatedPeer authenticatedPeer = null;
		for (int i = 0; i < authenticatedPeersSnapshot.Count; i++)
		{
			if (authenticatedPeersSnapshot[i].PeerId == peerId)
			{
				authenticatedPeer = authenticatedPeersSnapshot[i];
				break;
			}
		}
		if (authenticatedPeer != null)
		{
			AuthenticatedPeer[] peers = new AuthenticatedPeer[1] { authenticatedPeer };
			if (Find.WorldPawns != null && ThingScribeSerializer.TrySerializeExposable(Find.WorldPawns, out string xml))
			{
				byte[] encoded = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(hostEpoch, -1, MapSubstateKind.WorldPawns, xml));
				SendSubstate(peers, encoded);
			}
			if (Find.WorldObjects != null && ThingScribeSerializer.TrySerializeExposable(Find.WorldObjects, out string xml2))
			{
				byte[] encoded2 = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(hostEpoch, -1, MapSubstateKind.WorldObjects, xml2));
				SendSubstate(peers, encoded2);
			}
			NotifyMapSubstateDirty(null, MapSubstateKind.WorldPawns);
			NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
		}
	}

	private IExposable? BuildHistoryStatsProxy(bool force, long nowMs, out bool includeGroups, out ulong autoGroupsSig)
	{
	includeGroups = false;
	autoGroupsSig = 0uL;
	if (Find.History == null && Find.StoryWatcher == null)
	{
	return null;
	}
	bool historyWindowOpen = Find.WindowStack?.IsOpen<MainTabWindow_History>() == true;
	bool allowGroupsRefresh = ShouldRefreshHistoryAutoRecorderGroups(
	 force,
	  historyWindowOpen,
				_hasSentAutoRecorderGroupsBaseline,
				nowMs,
				_lastSentAutoRecorderGroupsMs);
			if (allowGroupsRefresh)
			{
				autoGroupsSig = ComputeAutoRecorderGroupsSignature(Find.History);
				includeGroups = force || !_hasSentAutoRecorderGroupsBaseline || autoGroupsSig != _lastSentAutoRecorderGroupsSig;
			}
			return new ThingScribeSerializer.HistoryStatsSyncProxy(Find.History, Find.StoryWatcher, includeGroups);
		}

	private static int SendSubstate(IReadOnlyList<AuthenticatedPeer> peers, byte[] encoded) =>
	 SendSubstateWithPeerOutcome(peers, encoded, out _);

	private static int SendSubstateWithPeerOutcome(
	IReadOnlyList<AuthenticatedPeer> peers,
	byte[] encoded,
	out List<int>? failedPeerIds)
	{
	failedPeerIds = null;
	if (peers.Count == 0)
	{
	return 0;
	}
	if (encoded.Length <= 16777216)
	{
	int sent = 0;
	for (int i = 0; i < peers.Count; i++)
	{
	 int peerId = peers[i].PeerId;
	 if (RimCoopSession.TrySendToPeer(peerId, PacketType.MapSubstateScribe, encoded, dropIfFull: false))
	{
	  sent++;
	  }
	  else
	   {
						(failedPeerIds ??= new List<int>()).Add(peerId);
					}
				}
				return sent;
			}
			List<AuthenticatedPeer> list = new List<AuthenticatedPeer>(peers);
			foreach (byte[] item in SubstateTransfer.Split(encoded))
			{
				for (int num = list.Count - 1; num >= 0; num--)
				{
					int peerId = list[num].PeerId;
					if (!RimCoopSession.TrySendToPeer(peerId, PacketType.MapSubstateChunk, item))
					{
						(failedPeerIds ??= new List<int>()).Add(peerId);
						RimCoopSession.HostServer?.DisconnectPeer(peerId);
						list.RemoveAt(num);
					}
				}
				if (list.Count == 0)
				{
					break;
				}
			}
			return list.Count;
		}
}
