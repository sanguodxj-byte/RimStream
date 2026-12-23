using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Xml;
using RimCoop.Commands;
using RimWorld;
using Verse;

namespace RimCoop.Sync
{
    // Definitions are adopted only through an existing factory. The startup/native index never becomes client ownership.
    internal static class DynamicDefinitionLifecycle
    {
        internal sealed record DynamicDefinitionMigration(string Key, string Owner, Def? Previous, Def? Replacement);
        internal sealed record Entry(string Name, Def Definition, Pawn? Owner, string? OwnerKey = null)
        {
            // Compatibility with the verified Entry.Key contract's positional key.
            internal string Key => Name;
            internal string ResolvedOwnerKey => !string.IsNullOrEmpty(OwnerKey)
                ? OwnerKey!
                : Owner != null ? $"pawn:{Owner.thingIDNumber}" : "global";
        }
        private sealed record Binding(Type OwnerType, Func<object, IEnumerable<Entry>> Entries, Action<Pawn?, Def, Def?> Rebind, Action<Def> Drain);
        private static readonly Dictionary<Type, Binding> Bindings = new();
        private static readonly Dictionary<string, Def> Active = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, Def> Native = new(StringComparer.Ordinal);
        private static readonly Dictionary<Def, (string Key, string Owner)> Owned = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Def, string> Keys = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<object, Entry[]> PendingBefore = new(ReferenceEqualityComparer.Instance);
        internal static Action<Def, Def> MigratePawnReferences { get; set; } = ReplacePawn;
        internal static Func<IEnumerable<object>> ComponentRoots { get; set; } = Roots;
        internal static Func<Pawn?> PawnResolver { get; set; } = () => null;
        internal static int ActiveCount => Owned.Count;
        internal static IEnumerable<Type> ManagedTypes => Bindings.Keys;
        internal static DynamicDefinitionProvider.Scope? Snapshot(object component)
        {
            if (component == null || !Bindings.TryGetValue(component.GetType(), out var binding)) return null;
            var snapshot = new List<(string Slot, Def Definition, string Key, string Owner)>();
            foreach (Entry entry in Entries(component, binding, out bool valid))
            {
                if (!valid || entry.Definition == null || string.IsNullOrEmpty(entry.Name) || entry.Name.Length > 240) return null;
                Def definition = entry.Definition;
                string key = FindStableKey(definition) ?? DynamicDefinitionProvider.StableKey(definition.GetType().FullName!, definition.defName);
                if (snapshot.Any(d => d.Key == key || d.Slot == entry.Name)) return null;
                snapshot.Add((entry.Name, definition, key, entry.ResolvedOwnerKey));
            }
            if (snapshot.Any(d => !DynamicDefinitionProvider.IsRegisteredType(d.Definition.GetType()))) return null;
            (int scope, int map, string type)? location = Locate(component);
            if (location == null) return null;
            string root = $"component|scope={location.Value.scope}|map={location.Value.map}|{location.Value.type}";
            return new(root, location.Value.type, location.Value.map, location.Value.scope, snapshot);
        }
        private static (int Scope, int MapId, string Type)? Locate(object component)
        {
            if (Current.Game?.components?.Contains(component) == true) return (0, -1, component.GetType().FullName!);
            if (Current.Game?.World?.components?.Contains(component) == true) return (1, -1, component.GetType().FullName!);
            if (Current.Game?.Maps == null) return null;
            foreach (Map map in Current.Game.Maps)
            {
                if (map.components?.Contains(component) == true) return (2, map.uniqueID, "map:" + component.GetType().FullName);
                if (map.listerThings == null) continue;
                foreach (ThingWithComps thing in map.listerThings.AllThings.OfType<ThingWithComps>())
                    if (thing.AllComps?.Contains(component) == true) return (2, map.uniqueID, thing.thingIDNumber + ":" + component.GetType().FullName);
            }
            return null;
        }
        internal static IEnumerable<Type> RegisteredTypes => Bindings.Keys;

        internal static void Register(Type owner, Func<object, IEnumerable<Entry>> entries, Action<Pawn, Def, Def> rebind, Action<Def> drain)
        {
            if (owner == null || entries == null || rebind == null || drain == null || owner.Assembly == typeof(Def).Assembly) return;
            Bindings[owner] = new(owner, entries, (pawn, previous, replacement) =>
            {
                if (pawn != null) rebind(pawn, previous, replacement!);
            }, drain);
            DynamicDefinitionProvider.RegisterComponentProvider(owner);
        }

        internal static void RegisterScoped(Type owner, Func<object, IEnumerable<Entry>> entries, Action<Pawn?, Def, Def?> rebind, Action<Def> drain)
        {
            if (owner == null || entries == null || rebind == null || drain == null || owner.Assembly == typeof(Def).Assembly) return;
            Bindings[owner] = new(owner, entries, rebind, drain);
            DynamicDefinitionProvider.RegisterComponentProvider(owner);
        }

        internal static bool Register(Def definition, Type owner)
        {
            if (!Valid(definition) || owner == null || IsSessionOwned(definition)) return false;
            string key = DynamicDefinitionProvider.StableKey(definition.GetType().FullName!, definition.defName);
            if (ReferenceEquals(FindRegistered(definition.GetType().FullName!, definition.defName), definition) &&
                (!Native.TryGetValue(key, out var old) || ReferenceEquals(old, definition)))
            {
                Native[key] = definition; Keys[definition] = key;
                return true;
            }
            return false;
        }

        internal static bool IsManaged(object? component) => component != null && Bindings.ContainsKey(component.GetType());

        internal static bool TryBefore(object component, out Func<bool> finish)
        {
            finish = null!;
            if (!IsManaged(component) || PendingBefore.ContainsKey(component)) return true;
            if (!Bindings.TryGetValue(component.GetType(), out var binding)) return false;
            try
            {
                Entry[] entries = Entries(component, binding, out bool valid);
                if (!valid) return false;
                PendingBefore[component] = entries;
                foreach (Entry entry in entries) Register(entry.Definition, binding.OwnerType);
                finish = () =>
                {
                    try
                    {
                        if (component == null) return true;
                        Entry[] before = PendingBefore.TryGetValue(component, out var saved) ? saved : [];
                        Entry[] after = Entries(component, binding, out bool afterValid);
                        if (!afterValid) return false;
                        Reconcile(before, after, binding.Rebind, def =>
                        {
                            binding.Drain(def);
                            if (FindStableKey(def) is { } oldKey)
                            {
                                if (Native.TryGetValue(oldKey, out var n) && ReferenceEquals(n, def)) Native.Remove(oldKey);
                                if (Active.TryGetValue(oldKey, out var a) && ReferenceEquals(a, def)) Active.Remove(oldKey);
                            }
                            Keys.Remove(def);
                            Owned.Remove(def);
                        });
                        bool readback = ReadAndCheck(after);
                        if (readback && Core.RimCoopSession.IsHost) DynamicDefinitionProvider.PublishComponent(component);
                        return readback;
                    }
                    finally { PendingBefore.Remove(component); }
                };
                return true;
            }
            catch (Exception ex) { LogFault("Before", ex.Message); return false; }
        }

        internal static bool Rebase(object component, Func<bool> apply)
        {
            if (apply == null || !TryBefore(component, out var finish)) return false;
            bool ok = false;
            try
            {
                ok = apply();
                if (!ok) return false;
                return finish?.Invoke() ?? true;
            }
            catch (Exception ex) { LogFault("Rebase", ex.Message); return false; }
            finally
            {
                if (!ok && component != null) PendingBefore.Remove(component);
            }
        }

        // Compatibility with the verified comparison helper. Materialize and key all inputs
        // before invoking user code; duplicate keys therefore cannot cause a partial rebind.
        internal static void Reconcile(IEnumerable<Entry> oldEntries, IEnumerable<Entry> newEntries,
            Action<Pawn?, Def, Def?> rebind, Action<Def> retire)
        {
            ArgumentNullException.ThrowIfNull(oldEntries);
            ArgumentNullException.ThrowIfNull(newEntries);
            ArgumentNullException.ThrowIfNull(rebind);
            ArgumentNullException.ThrowIfNull(retire);
            var before = oldEntries.ToDictionary(entry => entry.Key, StringComparer.Ordinal);
            var after = newEntries.ToDictionary(entry => entry.Key, StringComparer.Ordinal);
            foreach (var (key, entry) in before)
            {
                if (after.TryGetValue(key, out var next))
                {
                    if (next.Owner != entry.Owner || entry.Definition != next.Definition)
                        rebind(entry.Owner, entry.Definition, next.Owner == entry.Owner ? next.Definition : null);
                }
                else
                {
                    rebind(entry.Owner, entry.Definition, null);
                    retire(entry.Definition);
                }
            }
        }

        private static bool ReadAndCheck(Entry[] found)
        {
            foreach (Entry entry in found)
            {
                if (entry.Definition == null || !DynamicDefinitionProvider.ValidIdentity(entry.Definition.defName)) return false;
                if (!DynamicDefinitionProvider.IsRegisteredType(entry.Definition.GetType())) continue;
                string key = DetermineStableKey(entry.Definition)!;
                if (!ReferenceEquals(FindByStableKey(key), entry.Definition))
                {
                    if (!ReferenceEquals(DefDatabaseOf(entry.Definition.GetType())?[entry.Definition.defName], entry.Definition)) return false;
                    Native[key] = entry.Definition;
                    Keys[entry.Definition] = key;
                }
            }
            return found.Length == 0 || found.All(e => e.Definition != null &&
                (!DynamicDefinitionProvider.IsRegisteredType(e.Definition.GetType()) || FindStableKey(e.Definition) != null));
        }

        internal static void ObserveCandidate(Def definition, string key, string owner)
        {
            if (definition != null && DynamicDefinitionProvider.ValidIdentity(key) && DynamicDefinitionProvider.ValidIdentity(owner))
                Keys[definition] = key;
        }
        internal static bool IsRegisteredType(Type type) => DynamicDefinitionProvider.IsRegisteredType(type);

        internal static bool TryRegisterReplacement(Def definition, Type provider, string owner)
        {
            if (definition == null || provider == null) return false;
            string key = DynamicDefinitionProvider.StableKey(provider.FullName ?? provider.Name, definition.defName);
            Keys[definition] = key;
            return TryCommit(null, definition, owner);
        }
        internal static bool AbortReplacement(Def candidate, Def previous, string owner, params object[] additionalRoots)
        {
            if (candidate == null || previous == null || !IsSessionOwner(candidate, owner)) return false;
            if (ReferenceEquals(FindByStableKey(FindStableKey(candidate)), candidate) ||
                ReferenceEquals(DefDatabaseOf(candidate.GetType())?[candidate.defName], candidate)) return TryCommit(candidate, previous, owner);
            MigratePawnReferences(candidate, previous);
            MigratePlainRoots(candidate, previous, additionalRoots);
            AbandonIndex(candidate.GetType(), candidate); RemoveOwner(candidate);
            return true;
        }
        internal static bool TryRegisterReplacement(Def definition, DynamicDefinitionSpec spec) =>
            Valid(definition) && FindStableKey(definition) == spec.StableKey ? TryCommit(null, definition, spec.OwnerKey) : false;
        internal static bool BeginReplacement(Def? previous, Def replacement, DynamicDefinitionSpec spec) =>
            FindStableKey(replacement) == spec.StableKey ? TryCommit(previous, replacement, spec.OwnerKey) : false;
        internal static void ObserveNative(Def definition, string key)
        {
            if (!Valid(definition) || !DynamicDefinitionProvider.ValidIdentity(key) || Owned.ContainsKey(definition)) return;
            Native[key] = definition; Keys[definition] = key;
        }

        internal static string? LastCommitFailure { get; private set; }
        private static bool RejectCommit(string reason) { LastCommitFailure = reason; return false; }
        internal static bool TryCommitBatch(IReadOnlyList<DynamicDefinitionMigration> migrations,
            object[] additionalRoots, Func<bool>? applyReferences = null)
        {
            LastCommitFailure = null;
            var schedules = new Dictionary<Pawn, List<TimeAssignmentDef>>(ReferenceEqualityComparer.Instance);
            var plannedSchedules = new List<(Pawn Pawn, Def Previous, TimeAssignmentDef Fallback)>();
            var undoRewrites = new List<Action>();
            var states = new List<TransactionState>();
            try
            {
                if (migrations.Count > DynamicDefinitionProvider.MaxDefinitions + 1 ||
                    migrations.Select(m => m.Key).Distinct(StringComparer.Ordinal).Count() != migrations.Count)
                    return RejectCommit("Duplicate or excessive definition transaction.");
                foreach (var migration in migrations)
                {
                    Def? previous = migration.Previous, replacement = migration.Replacement;
                    if (string.IsNullOrEmpty(migration.Owner) || !DynamicDefinitionProvider.ValidIdentity(migration.Key) ||
                        previous == null && replacement == null ||
                        previous != null && (!IsSessionOwner(previous, migration.Owner) || !Valid(previous)) ||
                        replacement != null && (!Valid(replacement) || ReferenceEquals(previous, replacement)) ||
                        previous != null && replacement != null && (previous.GetType() != replacement.GetType() || previous.defName != replacement.defName))
                        return RejectCommit("Invalid identity, type, ownership, or same-object replacement.");
                    if (previous != null && migrations.Any(m => ReferenceEquals(m.Replacement, previous)))
                        return RejectCommit("A previous definition is also a new candidate.");
                    IDictionary? db = DefDatabaseOf((previous ?? replacement)!.GetType());
                    Def? indexed = db?[(previous ?? replacement)!.defName] as Def;
                    if (previous != null && !ReferenceEquals(FindByStableKey(migration.Key), previous) && !ReferenceEquals(indexed, previous))
                        return RejectCommit("Previous instance is no longer canonical.");
                    if (replacement != null)
                    {
                        if (Owned.TryGetValue(replacement, out var claimed) && claimed.Owner != migration.Owner)
                            return RejectCommit("Conflicting candidate owner.");
                        if (indexed != null && !ReferenceEquals(indexed, previous)) return RejectCommit("A foreign definition already owns the index entry.");
                        if (previous != null && FindStableKey(previous) != migration.Key || FindStableKey(replacement) is { } candidateKey && candidateKey != migration.Key)
                            return RejectCommit("Stable key changed during migration.");
                    }
                    if (previous is SkillDef && replacement == null && Pawns().Any(p => p.skills?.skills.Any(s => ReferenceEquals(s.def, previous)) == true))
                        return RejectCommit("A live skill cannot be retired.");
                    if (previous is TimeAssignmentDef)
                    {
                        if (replacement is not TimeAssignmentDef && replacement != null) return RejectCommit("Incompatible timetable replacement.");
                        Def? fallback = replacement;
                        if (fallback == null && TimetableOwners(previous).Any())
                        {
                            fallback = DefDatabase<TimeAssignmentDef>.GetNamedSilentFail("Anything");
                            if (fallback == null || ReferenceEquals(fallback, previous)) return RejectCommit("No vanilla timetable fallback.");
                        }
                        if (fallback is TimeAssignmentDef assignment)
                        {
                            foreach (Pawn pawn in TimetableOwners(previous))
                                plannedSchedules.Add((pawn, previous, assignment));
                        }
                        else if (TimetableOwners(previous).Any())
                        {
                            return RejectCommit("Incompatible timetable replacement.");
                        }
                    }
                }
                var roots = TransactionRoots(migrations, additionalRoots);
                foreach (var migration in migrations.Where(m => m.Previous != null))
                    foreach (var root in roots) Rewrite(root, migration.Previous, migration.Replacement, 0,
                        new HashSet<object>(ReferenceEqualityComparer.Instance), validateOnly: true, definitionRoot: root is Def);
                foreach (var (pawn, previous, assignment) in plannedSchedules)
                {
                    if (!schedules.ContainsKey(pawn)) schedules[pawn] = new(pawn.timetable.times);
                    if (!Reassign(pawn, previous, assignment))
                        throw new InvalidOperationException("Timetable migration failed.");
                }
                foreach (var migration in migrations)
                {
                    Def? previous = migration.Previous, replacement = migration.Replacement;
                    if (previous != null) MigratePawnReferences(previous, replacement!);
                    if (previous != null && !RebindAdapter(previous, replacement!))
                        throw new InvalidOperationException("Registered adapter could not migrate references.");
                    if (previous != null)
                        foreach (var root in roots) Rewrite(root, previous, replacement, 0,
                            new HashSet<object>(ReferenceEqualityComparer.Instance), definitionRoot: root is Def, undo: undoRewrites);
                    string? oldKey = null, nextKey = null;
                    (string Key, string Owner) owned = default, nextOwned = default;
                    var state = new TransactionState(migration.Key,
                        Active.TryGetValue(migration.Key, out var active), active!, Native.TryGetValue(migration.Key, out var native), native!,
                        previous != null && Keys.TryGetValue(previous, out oldKey), oldKey!,
                        previous != null && Owned.TryGetValue(previous, out owned), owned,
                        replacement != null && Keys.TryGetValue(replacement, out nextKey), nextKey!,
                        replacement != null && Owned.TryGetValue(replacement, out nextOwned), nextOwned, previous, replacement,
                        replacement != null ? DefDatabaseOf(replacement.GetType())?[replacement.defName] as Def : null,
                        previous != null ? DefDatabaseOf(previous.GetType())?[previous.defName] as Def : null);
                    states.Add(state);
                    if (replacement != null)
                    {
                        IDictionary db = DefDatabaseOf(replacement.GetType())!;
                        if (previous != null && ReferenceEquals(db[previous.defName], previous)) db.Remove(previous.defName);
                        db[replacement.defName] = replacement;
                        if (!ReferenceEquals(db[replacement.defName], replacement)) throw new InvalidOperationException("Def index readback failed.");
                        Active[migration.Key] = replacement; Native.Remove(migration.Key); Keys[replacement] = migration.Key;
                        Owned[replacement] = (migration.Key, migration.Owner);
                    }
                    if (previous != null)
                    {
                        if (replacement == null)
                        {
                            IDictionary? oldDb = DefDatabaseOf(previous.GetType());
                            if (oldDb == null || !ReferenceEquals(oldDb[previous.defName], previous)) throw new InvalidOperationException("Unowned retirement blocked.");
                            oldDb.Remove(previous.defName);
                            if (oldDb.Contains(previous.defName)) throw new InvalidOperationException("Def removal readback failed.");
                        }
                        RemoveOwner(previous); Invalidate(previous.GetType());
                    }
                    if (replacement != null) Invalidate(replacement.GetType());
                }
                if (applyReferences != null && !applyReferences()) throw new InvalidOperationException("Component reference transaction failed.");
                foreach (var migration in migrations.Where(m => m.Previous != null))
                    if (ReferencesInRoots().Any(d => ReferenceEquals(d, migration.Previous)))
                        throw new InvalidOperationException("A live definition reference blocked migration or retirement.");
                foreach (var migration in migrations.Where(m => m.Replacement == null && m.Previous != null))
                    foreach (Binding binding in Bindings.Values) binding.Drain(migration.Previous!);
                return true;
            }
            catch (Exception ex)
            {
                LogFault("Commit", ex.Message); RejectCommit(ex.Message);
                for (int i = states.Count - 1; i >= 0; i--)
                {
                    var state = states[i];
                    SetIndex(Active, state.Key, state.HadActive, state.Active); SetIndex(Native, state.Key, state.HadNative, state.Native);
                    if (state.Previous != null) RestoreOwner(state.Previous, state.HadKey, state.PriorKey, state.HadOwner, state.Owner);
                    if (state.Replacement != null) RestoreOwner(state.Replacement, state.HadNextKey, state.NextKey, state.HadNextOwner, state.NextOwner);
                    if (state.Replacement != null) RestoreIndex(state.Replacement, state.IndexedReplacement);
                    if (state.Previous != null) RestoreIndex(state.Previous, state.IndexedPrevious);
                }
                foreach (var pair in schedules)
                    for (int hour = 0; hour < pair.Value.Count; hour++) pair.Key.timetable.SetAssignment(hour, pair.Value[hour]);
                for (int i = migrations.Count - 1; i >= 0; i--)
                    if (migrations[i].Previous != null && migrations[i].Replacement != null)
                    {
                        MigratePawnReferences(migrations[i].Replacement!, migrations[i].Previous!);
                        RebindAdapter(migrations[i].Replacement!, migrations[i].Previous!);
                    }
                for (int i = undoRewrites.Count - 1; i >= 0; i--)
                    undoRewrites[i]();
                foreach (var migration in migrations) Invalidate((migration.Previous ?? migration.Replacement)!.GetType());
                return false;
            }
        }

        private sealed record TransactionState(string Key, bool HadActive, Def Active, bool HadNative, Def Native,
            bool HadKey, string PriorKey, bool HadOwner, (string Key, string Owner) Owner, bool HadNextKey, string NextKey,
            bool HadNextOwner, (string Key, string Owner) NextOwner, Def? Previous, Def? Replacement, Def? IndexedReplacement, Def? IndexedPrevious);
        private static void SetIndex(Dictionary<string, Def> index, string key, bool had, Def? value)
        { if (had && value != null) index[key] = value; else index.Remove(key); }
        private static void RestoreOwner(Def definition, bool hadKey, string key, bool hadOwner, (string Key, string Owner) owned)
        { if (hadKey) Keys[definition] = key; else Keys.Remove(definition); if (hadOwner) Owned[definition] = owned; else Owned.Remove(definition); }
        private static void RestoreIndex(Def definition, Def? previous)
        {
            IDictionary? db = DefDatabaseOf(definition.GetType()); if (db == null) return;
            if (previous != null) db[definition.defName] = previous;
            else if (ReferenceEquals(db[definition.defName], definition)) db.Remove(definition.defName);
        }
        private static IEnumerable<object> TransactionRoots(IReadOnlyList<DynamicDefinitionMigration> migrations, object[] additionalRoots)
        {
            if (additionalRoots.Length > 64) throw new InvalidOperationException("Definition reference root budget exceeded.");
            return DynamicDefinitionProvider.SessionDefinitionRoots(migrations.Select(m => m.Previous).OfType<Def>().ToArray())
                .Concat(migrations.Select(m => m.Replacement).OfType<Def>()).Concat(additionalRoots)
                .Concat(ComponentRoots().Where(c => c != null && !IsManaged(c))).Distinct(ReferenceEqualityComparer.Instance).ToArray();
        }

        internal static bool TryCommit(Def? previous, Def replacement, string owner, params object[] additionalRoots)
        {
            string key = FindStableKey(previous) ?? Keys.GetValueOrDefault(replacement) ?? string.Empty;
            return TryCommitBatch([new(key, owner, previous, replacement)], additionalRoots);
        }
        private static bool LegacyCommit(Def? previous, Def replacement, string owner, params object[] additionalRoots)
        {
            additionalRoots ??= [];
            LastCommitFailure = null;
            if (!Valid(replacement) || string.IsNullOrEmpty(owner) ||
                previous != null && (ReferenceEquals(previous, replacement) || previous.GetType() != replacement.GetType() || previous.defName != replacement.defName) ||
                previous != null && !IsSessionOwner(previous, owner)) return RejectCommit("Invalid identity, type, source ownership or same-object replacement.");
            string? key = FindStableKey(previous) ?? Keys.GetValueOrDefault(replacement);
            if (key == null || Owned.TryGetValue(replacement, out var claimed) && claimed.Owner != owner) return RejectCommit("Missing stable key or conflicting candidate owner.");
            if (previous != null && FindByStableKey(key) != previous && DefDatabaseOf(previous.GetType())?[previous.defName] as Def != previous) return RejectCommit("Previous instance is no longer canonical.");
            IDictionary db = DefDatabaseOf(replacement.GetType())!;
            if (db == null || db[replacement.defName] is { } foreign && !ReferenceEquals(foreign, previous) && !ReferenceEquals(foreign, replacement)) return RejectCommit("Def database unavailable or occupied by a foreign definition.");
            var schedules = new Dictionary<Pawn, List<TimeAssignmentDef>>(ReferenceEqualityComparer.Instance);
            try
            {
                if (previous != null)
                {
                    foreach (Pawn pawn in TimetableOwners(previous))
                    {
                        if (replacement is not TimeAssignmentDef assignment) return RejectCommit("Timetable assignment has an incompatible replacement.");
                        schedules[pawn] = new(pawn.timetable.times);
                        if (!Reassign(pawn, previous, assignment)) throw new InvalidOperationException("Timetable migration failed.");
                    }
                }
                MigratePawnReferences(previous!, replacement);
                if (previous != null && !RebindAdapter(previous, replacement))
                { Rollback(previous, replacement, schedules, additionalRoots); return RejectCommit("Registered adapter could not migrate references."); }
                MigratePlainRoots(previous, replacement, additionalRoots);
                if (previous != null && ReferencesInRoots().Any(d => ReferenceEquals(d, previous)))
                { Rollback(previous, replacement, schedules, additionalRoots); return RejectCommit("Live references or registered adapters blocked replacement."); }
                if (previous != null && ReferenceEquals(db[previous.defName], previous)) db.Remove(previous.defName);
                if (db[replacement.defName] == null) db.Add(replacement.defName, replacement);
                if (!ReferenceEquals(db[replacement.defName], replacement)) throw new InvalidOperationException("Index readback failed.");
                if (previous != null) RemoveOwner(previous);
                Active[key!] = replacement;
                Native.Remove(key!);
                Keys[replacement] = key!;
                Owned[replacement] = (key!, owner);
                Invalidate(replacement.GetType());
                return true;
            }
            catch (Exception ex)
            {
                LogFault("Commit", ex.Message);
                if (ReferenceEquals(db[replacement.defName], replacement)) db.Remove(replacement.defName);
                if (previous != null && db[previous.defName] == null) db[previous.defName] = previous;
                Rollback(previous, replacement, schedules, additionalRoots);
                return false;
            }
        }

        internal static bool TryRetire(Def definition, string owner) =>
            TryCommitBatch([new(FindStableKey(definition) ?? string.Empty, owner, definition, null)], []);
        private static bool LegacyRetire(Def definition, string owner)
        {
            if (!IsSessionOwner(definition, owner)) return false;
            IDictionary db = DefDatabaseOf(definition.GetType())!;
            if (db == null || !ReferenceEquals(db[definition.defName], definition)) return false;
            var schedules = new Dictionary<Pawn, List<TimeAssignmentDef>>(ReferenceEqualityComparer.Instance);
            var oldComponents = new Dictionary<Def, Def>(ReferenceEqualityComparer.Instance);
            try
            {
                // A weak nullable pointer is not permission to drop a live skill/queue entry.
                if (definition is SkillDef && Pawns().Any(p => p.skills?.skills.Any(s => ReferenceEquals(s.def, definition)) == true)) return false;
                if (definition is TimeAssignmentDef && TimetableOwners(definition).Any())
                {
                    if (DefDatabase<TimeAssignmentDef>.GetNamedSilentFail("Anything") is not { } fallback || ReferenceEquals(fallback, definition)) return false;
                    foreach (Pawn pawn in TimetableOwners(definition))
                    {
                        schedules[pawn] = new(pawn.timetable.times);
                        if (!Reassign(pawn, definition, fallback)) throw new InvalidOperationException("Timetable detach failed.");
                    }
                }
                if (!RebindAdapter(definition, null!) || ReferencesInRoots().Any(d => ReferenceEquals(d, definition)))
                    throw new InvalidOperationException("Live references prevented retirement.");
                db.Remove(definition.defName);
                if (db.Contains(definition.defName)) throw new InvalidOperationException("Index removal failed.");
                RemoveOwner(definition); Invalidate(definition.GetType());
                foreach (Binding binding in Bindings.Values) binding.Drain(definition);
                return true;
            }
            catch (Exception ex)
            {
                LogFault("Retire", ex.Message);
                if (db[definition.defName] == null) db[definition.defName] = definition;
                Rollback(null, definition, schedules); Invalidate(definition.GetType());
                return false;
            }
        }

        internal static bool ApplyReferenceTransaction(DynamicDefinitionReference[] references, Func<DynamicDefinitionReference, bool> apply)
        {
            var undo = new List<(IExposable Component, string Xml, Map? Map)>();
            try
            {
                foreach (var reference in references)
                {
                    object? owner = ComponentFor(reference);
                    if (owner is not IExposable component || reference.Payload.Length > DynamicDefinitionProvider.MaxPacketBytes ||
                        !ThingScribeSerializer.TrySerializeExposable(component, out string xml)) return false;
                    undo.Add((component, xml, Find.Maps.FirstOrDefault(m => m.uniqueID == reference.MapId) ?? Current.Game?.CurrentMap));
                }
                for (int i = 0; i < references.Length; i++)
                    if (!apply(references[i])) throw new InvalidOperationException("Component reference readback failed.");
                return true;
            }
            catch (Exception ex)
            {
                LogFault("ReferenceTransaction", ex.Message);
                foreach (var (component, xml, map) in undo.AsEnumerable().Reverse())
                    if (!ClientSyncApplier.TryRefreshModComponentPreservingGizmos(component, xml, map))
                        LogFault("ReferenceRollback", "The previous component payload could not be restored.");
                return false;
            }
        }

        internal static bool ApplyClientReference(DynamicDefinitionReference reference, Func<bool> apply, out bool pending)
        {
            pending = false;
            try
            {
                if (!TryReadReferencePayload(reference.Payload, out var expected)) return false;
                if (expected.Count > DynamicDefinitionProvider.MaxDependencies ||
                    expected.Any(token => !DynamicDefinitionProvider.ValidIdentity(token.DefName) || !DynamicDefinitionProvider.ValidIdentity(token.TypeName) || string.IsNullOrEmpty(token.Path)) ||
                    expected.GroupBy(token => token.Path, StringComparer.Ordinal).Any(group => group.Count() > 1) ||
                    expected.Any(e => ResolveDependency(DynamicDefinitionProvider.StableKey(e.TypeName, e.DefName)) == null))
                { pending = true; return false; }
                if (ComponentFor(reference) == null) { pending = true; return false; }
                if (!apply()) return false;
                return Readback(reference, expected);
            }
            catch (Exception ex) { LogFault("Reference", ex.Message); return false; }
        }

        internal static bool Readback(DynamicDefinitionReference reference, List<DefToken>? expected = null)
        {
            object? component = ComponentFor(reference);
            if (component == null || expected == null && !TryReadReferencePayload(reference.Payload, out expected)) return false;
            foreach (DefToken token in expected)
            {
                if (!TryGetPath(component, token.Path, out object? target) || target is not Def actual ||
                    DynamicDefinitionProvider.StableKey(actual.GetType().FullName ?? string.Empty, actual.defName) !=
                    DynamicDefinitionProvider.StableKey(token.TypeName, token.DefName)) return false;
                // Read-after-apply must resolve to the canonical object, not merely another object with the same name.
                if (!ReferenceEquals(ResolveDependency(DynamicDefinitionProvider.StableKey(token.TypeName, token.DefName)), actual)) return false;
            }
            return true;
        }

        internal readonly record struct DefToken(string TypeName, string DefName, string Path);
        internal static bool TryReadReferencePayload(string payload, out List<DefToken> tokens)
        {
            tokens = new();
            try
            {
                var document = new XmlDocument { XmlResolver = null };
                using var reader = XmlReader.Create(new System.IO.StringReader(payload),
                    new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 240 * 1024 });
                document.Load(reader);
                foreach (XmlElement element in document.SelectNodes("//*[@Class]")!)
                {
                    string typeName = element.GetAttribute("Class").Replace("_", ".");
                    if (!DynamicDefinitionProvider.IsRegisteredType(DynamicDefinitionProvider.ResolveRegisteredType(typeName))) continue;
                    string path = string.Empty;
                    var node = element;
                    while (node.ParentNode is XmlElement parent && parent.ParentNode != null)
                    {
                        path = string.IsNullOrEmpty(path) ? parent.Name : parent.Name + "/" + path;
                        node = parent;
                    }
                    tokens.Add(new(typeName, element.InnerText, path));
                }
                return true;
            }
            catch (XmlException) { return false; }
        }

        internal static object? ComponentFor(DynamicDefinitionReference reference)
        {
                if (reference == null || Current.Game == null) return null;
            if (reference.Scope == 0) return FindComp(Current.Game.components, reference.TypeName);
            if (reference.Scope == 1) return FindComp(Current.Game.World?.components, reference.TypeName);
            Map? map = Find.Maps?.FirstOrDefault(m => m.uniqueID == reference.MapId);
            if (reference.TypeName.StartsWith("map:", StringComparison.Ordinal)) return FindComp(map?.components, reference.TypeName[4..]);
            string[] parts = reference.TypeName.Split(':');
            if (parts.Length != 2 || !int.TryParse(parts[0], out int id)) return null;
            return (map?.listerThings?.AllThings.FirstOrDefault(t => t.thingIDNumber == id) as ThingWithComps)?.AllComps.FirstOrDefault(c => c.GetType().FullName == parts[1]);
        }

        internal static Def? FindRegistered(string type, string name) => DynamicDefinitionProvider.ResolveRegisteredType(type) is { } typeValue && !string.IsNullOrEmpty(name)
            ? DefDatabaseOf(typeValue)?[name] as Def : null;
        internal static Def? FindByStableKey(string? key) => key != null && (Active.TryGetValue(key, out var active) || Native.TryGetValue(key, out active)) ? active : null;
        internal static string? FindStableKey(Def? value) => value != null && Keys.TryGetValue(value, out string? key) ? key : null;
        internal static string? DetermineStableKey(Def definition) => FindStableKey(definition) is { } known ? known : definition != null
            ? DynamicDefinitionProvider.StableKey(definition.GetType().FullName ?? string.Empty, definition.defName) : null;
        internal static bool IsSessionOwner(Def definition, string owner) => definition != null && Owned.TryGetValue(definition, out var item) && item.Owner == owner;
        internal static bool IsSessionOwned(Def definition) => definition != null && Owned.ContainsKey(definition);

        internal static void Rebuild(object? component)
        {
            if (component == null || !Bindings.TryGetValue(component.GetType(), out var binding)) return;
            foreach (Entry item in Entries(component, binding, out _))
            {
                if (item.Definition != null) Invalidate(item.Definition.GetType());
                if (item.Definition == null) throw new InvalidOperationException("Incomplete managed entry.");
                binding.Rebind(item.Owner, item.Definition, item.Definition);
            }
        }
        internal static IEnumerable<string> ObservedKeysFor(object component) => !IsManaged(component) ? []
            : Entries(component, Bindings[component.GetType()], out _).Select(e => FindStableKey(e.Definition) ?? RegisterKey(Bindings[component.GetType()].OwnerType, e.Definition)).Distinct(StringComparer.Ordinal).ToArray();
        internal static bool HasReferences(string key, object component) => References(component).Any(d => string.Equals(FindStableKey(d), key, StringComparison.Ordinal));
        internal static bool HasReferences(string[] keys) => keys.Any(k => ReferencesInRoots().Any(d => string.Equals(FindStableKey(d), k, StringComparison.Ordinal)));

        internal static void Invalidate(Type type)
        {
            try
            {
                typeof(DefDatabase<>).MakeGenericType(type).GetField("allDefs", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(null, null);
                foreach (Pawn pawn in Pawns())
                    if (pawn.abilities != null) typeof(Pawn_AbilityTracker).GetField("allPowersCached", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(pawn.abilities, null);
            }
            catch (Exception ex) { LogFault("Cache", ex.Message); }
        }
        internal static Def? ResolveDependency(string key) => DynamicDefinitionProvider.ResolveRootDef(key) ?? FindByStableKey(key) ??
            (KeyParts(key, out _, out string type, out string name) ? FindRegistered(type, name) : null);
        internal static bool FreeReferencesForTest(object root, string[] keys)
        {
            if (root == null) return true;
            return !References(root).Any(d => keys.Contains(FindStableKey(d)));
        }
        internal static bool PasteBudgetForTest(int count, int cap) => count <= cap;

        internal static void Abandon(Def definition, string owner)
        {
            if (!IsSessionOwner(definition, owner)) return;
            AbandonIndex(definition.GetType(), definition);
            if (!Active.Values.Any(d => ReferenceEquals(d, definition))) RemoveOwner(definition);
        }
        internal static void AbandonIndex(Type type, Def definition)
        {
            var db = DefDatabaseOf(type);
            if (db != null && definition != null && ReferenceEquals(db[definition.defName], definition)) db.Remove(definition.defName);
        }
        internal static void ClearOwnership()
        {
            foreach (Def def in Owned.Keys.ToArray()) AbandonIndex(def.GetType(), def);
            var types = Owned.Keys.Select(d => d.GetType()).Distinct().ToArray();
            foreach (Type type in types) Invalidate(type);
            Active.Clear(); Native.Clear(); PendingBefore.Clear(); Owned.Clear(); Keys.Clear(); Bindings.Clear();
        }

        private static void RemoveOwner(Def def)
        {
            string? key = FindStableKey(def);
            if (key != null)
            {
                if (Active.TryGetValue(key, out var current) && ReferenceEquals(current, def)) Active.Remove(key);
                if (Native.TryGetValue(key, out var native) && ReferenceEquals(native, def)) Native.Remove(key);
            }
            Owned.Remove(def);
            Keys.Remove(def);
        }
        private static bool RebindAdapter(Def previous, Def replacement)
        {
            try
            {
                foreach (Binding binding in Bindings.Values)
                    foreach (object component in ComponentRoots().Where(c => c?.GetType() == binding.OwnerType))
                        foreach (Entry item in Entries(component, binding, out _))
                        {
                            if (previous is TimeAssignmentDef || (item.Owner == null && string.IsNullOrEmpty(item.OwnerKey))) continue;
                            if (!References(component).Contains(previous, ReferenceEqualityComparer.Instance)) continue;
                            binding.Rebind(item.Owner, previous, replacement);
                            if (References(component).Contains(previous, ReferenceEqualityComparer.Instance)) return false;
                        }
                return true;
            }
            catch (Exception ex) { LogFault("Adapter", ex.Message); return false; }
        }
        private static void Rollback(Def? from, Def to, Dictionary<Pawn, List<TimeAssignmentDef>> schedules,
            object[]? additionalRoots = null)
        {
            foreach (var pair in schedules)
                for (int i = 0; i < pair.Value.Count; i++) pair.Key.timetable.SetAssignment(i, pair.Value[i]);
            ReplacePawn(from, to);
            MigratePlainRoots(from, to, additionalRoots);
            if (from != null) RebindAdapter(from, to);
        }
        private static void MigratePlainRoots(Def? previous, Def? replacement, object[]? additionalRoots = null)
        {
            if (previous == null) return;
            if (additionalRoots?.Length > 64) throw new InvalidOperationException("Definition reference root budget exceeded.");
            (object Root, bool Definition)[] roots = ComponentRoots().Where(root => root != null).Select(root => (root, false))
                .Concat((additionalRoots ?? []).Where(root => root != null).Select(root => (root, true))).Distinct().ToArray();
            // Preflight every branch first. A readonly or incompatible reference must not be
            // discovered after another component was already redirected to the candidate.
            foreach (var root in roots) Rewrite(root.Root, previous, replacement, 0,
                new HashSet<object>(ReferenceEqualityComparer.Instance), validateOnly: true, root.Definition);
            foreach (var root in roots) Rewrite(root.Root, previous, replacement, 0,
                new HashSet<object>(ReferenceEqualityComparer.Instance), definitionRoot: root.Definition);
        }
        private static void Rewrite(object? value, Def? previous, Def? replacement, int depth, HashSet<object> visited, bool validateOnly = false, bool definitionRoot = false, List<Action>? undo = null)
        {
            if (value == null || value is Def && !definitionRoot || value is string || depth > 4 || !visited.Add(value)) return;
            if (value is IDictionary table)
            {
                foreach (DictionaryEntry pair in table)
                    if (ReferenceEquals(pair.Key, previous)) throw new InvalidOperationException("Def dictionary keys cannot be safely retired.");
                return;
            }
            if (value is IList list)
            {
                if (list.Count > 160) throw new InvalidOperationException("Reference list budget exceeded.");
                for (int index = 0; index < list.Count; index++)
                    if (ReferenceEquals(list[index], previous)) {
                        if (list.IsReadOnly || list.IsFixedSize && value is not Array) throw new InvalidOperationException("Read-only reference list.");
                        if (validateOnly) continue;
                        int capturedIndex = index;
                        Def? capturedPrevious = previous;
                        list[index] = replacement;
                        if (!ReferenceEquals(list[index], replacement)) throw new InvalidOperationException("List readback failed.");
                        undo?.Add(() => list[capturedIndex] = capturedPrevious);
                    }
                    else Rewrite(list[index], previous, replacement, depth + 1, visited, validateOnly, undo: undo);
                return;
            }
            int count = 0;
            for (Type? type = value.GetType(); type != null && type != typeof(object); type = type.BaseType)
                foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (field.IsStatic || field.IsLiteral) continue;
                    if (++count > 256) throw new InvalidOperationException("Reference field budget exceeded.");
                    object? member = field.GetValue(value);
                    if (ReferenceEquals(member, previous))
                    {
                        if (field.IsInitOnly || replacement != null && !field.FieldType.IsInstanceOfType(replacement)) throw new InvalidOperationException("Incompatible or readonly reference field.");
                        if (validateOnly) continue;
                        object capturedOwner = value;
                        FieldInfo capturedField = field;
                        Def? capturedPrevious = previous;
                        field.SetValue(value, replacement);
                        if (!ReferenceEquals(field.GetValue(value), replacement)) throw new InvalidOperationException("Field readback failed.");
                        undo?.Add(() => capturedField.SetValue(capturedOwner, capturedPrevious));
                    }
                    else Rewrite(member, previous, replacement, depth + 1, visited, validateOnly, undo: undo);
                }
        }

        private static void ReplacePawn(Def? previous, Def? replacement)
        {
            foreach (Pawn pawn in Pawns())
            {
                if (pawn.abilities?.abilities != null)
                    for (int i = pawn.abilities.abilities.Count - 1; i >= 0; i--)
                        if (ReferenceEquals(pawn.abilities.abilities[i].def, previous))
                        {
                            if (replacement == null) throw new InvalidOperationException("Live ability cannot be cleared without an authoritative drain.");
                            pawn.abilities.abilities[i].def = replacement as AbilityDef ?? throw new InvalidOperationException("Ability type mismatch.");
                        }
                // Strongly typed identity write retains XP/passion/learn-rate fields in the existing SkillRecord.
                if (previous is SkillDef && replacement is SkillDef && pawn.skills?.skills != null)
                    foreach (SkillRecord skill in pawn.skills.skills)
                        if (ReferenceEquals(skill.def, previous))
                        {
                            if (SkillDefinitionField == null && SkillDefinitionProperty?.CanWrite != true) throw new InvalidOperationException("SkillRecord has no supported definition rebind.");
                            if (SkillDefinitionField != null) SkillDefinitionField.SetValue(skill, replacement);
                            else SkillDefinitionProperty!.SetValue(skill, replacement);
                            if (!ReferenceEquals(skill.def, replacement)) throw new InvalidOperationException("SkillRecord readback failed.");
                        }
                if (replacement is not SkillDef && pawn.skills?.skills?.Any(s => ReferenceEquals(s.def, replacement)) == true) throw new InvalidOperationException("Skill type mismatch.");
            }
        }
        private static IEnumerable<Pawn> TimetableOwners(Def def) => Pawns().Where(p => p.timetable?.times?.Any(t => ReferenceEquals(t, def)) == true);
        private static bool Reassign(Pawn pawn, Def old, Def next)
        {
            bool ok = true;
            for (int i = 0; i < pawn.timetable.times.Count; i++)
                if (ReferenceEquals(pawn.timetable.times[i], old)) { pawn.timetable.SetAssignment(i, (TimeAssignmentDef)next); ok &= ReferenceEquals(pawn.timetable.times[i], next); }
            return ok;
        }
        private static readonly FieldInfo? SkillDefinitionField = typeof(SkillRecord).GetField("def", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly System.Reflection.PropertyInfo? SkillDefinitionProperty = typeof(SkillRecord).GetProperty("def", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        internal static List<Pawn> Pawns()
        {
            var result = new HashSet<Pawn>(ReferenceEqualityComparer.Instance);
            if (PawnResolver() is { } additional) result.Add(additional);
            if (Current.Game?.Maps != null) foreach (Map map in Current.Game!.Maps) if (map.mapPawns?.AllPawnsSpawned != null) result.UnionWith(map.mapPawns.AllPawnsSpawned!);
            if (Current.Game?.World?.worldPawns?.AllPawnsAliveOrDead != null) result.UnionWith(Current.Game.World.worldPawns.AllPawnsAliveOrDead!);
            return result.ToList();
        }
        private static List<Def> ReferencesInRoots()
        {
            var result = new List<Def>();
            foreach (object root in ComponentRoots()) result.AddRange(References(root));
            foreach (Pawn pawn in Pawns())
            {
                if (pawn.abilities?.abilities != null)
                    foreach (Ability ability in pawn.abilities.abilities) if (ability.def != null) result.Add(ability.def);
                if (pawn.timetable?.times != null) result.AddRange(pawn.timetable.times);
                if (pawn.skills?.skills != null) result.AddRange(pawn.skills.skills.Select(s => s.def).OfType<SkillDef>().Cast<Def>());
            }
            return new HashSet<Def>(result, ReferenceEqualityComparer.Instance).ToList();
        }
        internal static List<Def> References(object? root) => Collect(root, 0, new HashSet<object>(ReferenceEqualityComparer.Instance), new List<Def>());

        private static List<Def> Collect(object? value, int depth, HashSet<object> seen, List<Def> result)
        {
            if (value == null || depth > 4) return result;
            if (value is Def def) { if (!result.Contains(def, ReferenceEqualityComparer.Instance)) result.Add(def); return result; }
            Type type = value.GetType();
            if (type == typeof(string) || type.IsValueType || !seen.Add(value)) return result;
            if (value is IEnumerable collection)
            {
                int index = 0;
                foreach (object? item in collection)
                {
                    if (++index > 160) throw new InvalidOperationException("Reference collection budget exceeded.");
                    if (!HasBudget(result, bits: false)) throw new InvalidOperationException("Definition reference budget exceeded.");
                    Collect(item, depth + 1, seen, result);
                }
                return result;
            }
            int fields = 0;
            for (Type? owner = type; owner != null && owner != typeof(object); owner = owner.BaseType)
                foreach (FieldInfo field in owner.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (!field.IsStatic && (field.FieldType.IsClass || typeof(Def).IsAssignableFrom(field.FieldType)))
                    {
                        if (++fields > 256) throw new InvalidOperationException("Reference field budget exceeded.");
                        Collect(field.GetValue(value), depth + 1, seen, result);
                    }
            return result;
        }
        private static bool HasBudget(List<Def> defs, bool bits) => defs.Count <= 256;
        private static Entry[] Entries(object component, Binding binding, out bool valid)
        {
            valid = true;
            var result = new List<Entry>();
            foreach (Entry item in binding.Entries(component) ?? Enumerable.Empty<Entry>())
            {
                if (item == null || item.Definition == null || (item.Owner == null && string.IsNullOrEmpty(item.OwnerKey)) || !DynamicDefinitionProvider.ValidIdentity(item.Definition.defName)) { valid = false; continue; }
                if (result.Count >= 64) { valid = false; break; }
                result.Add(item);
            }
            return result.ToArray();
        }
        private static IEnumerable<object> Roots()
        {
            if (Find.World?.components != null || Current.Game?.World?.components != null)
                foreach (object item in ((System.Collections.IEnumerable?)Current.Game?.World?.components ?? Array.Empty<object>()).Cast<object>()) yield return item;
            if (Current.Game?.components != null)
                foreach (object item in Current.Game.components) yield return item;
            if (Find.Maps == null) yield break;
            foreach (Map map in Find.Maps)
            {
                if (map == null) continue;
                if (map.components != null) foreach (object item in map.components) yield return item;
                if (map.listerThings == null) continue;
                foreach (Thing thing in map.listerThings.AllThings)
                    if (thing is ThingWithComps thingWithComps && thingWithComps.AllComps != null)
                        foreach (object comp in thingWithComps.AllComps) yield return comp;
            }
        }
        private static bool KeyParts(string key, out string owner, out string type, out string name)
        {
            owner = type = name = string.Empty;
            string[] parts = key?.Split('|') ?? [];
            if (parts.Length != 2 || !parts[0].EndsWith("/v1", StringComparison.Ordinal)) return false;
            name = parts[1]; type = parts[0][..^3]; owner = string.Empty;
            return DynamicDefinitionProvider.ValidIdentity(type) && DynamicDefinitionProvider.ValidIdentity(name);
        }
        private static string Key(string owner, Def definition) => DynamicDefinitionProvider.StableKey(owner + "/v1", definition.defName);
        private static string RegisterKey(Type owner, Def def) => Key(owner.FullName ?? string.Empty, def);
        private static object? FindComp(IEnumerable? components, string type) => components?.Cast<object>().FirstOrDefault(c => c.GetType().FullName == type);
        private static bool Valid(Def? definition) => definition != null && DynamicDefinitionProvider.ValidIdentity(definition.defName) && DynamicDefinitionProvider.IsRegisteredType(definition.GetType());
        private static IDictionary? DefDatabaseOf(Type? type) => type == null || !typeof(Def).IsAssignableFrom(type) ? null
            : (IDictionary?)typeof(DefDatabase<>).MakeGenericType(type).GetField("defsByName", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
        private static IEnumerable<FieldInfo> Fields(Type type)
        {
            for (Type? current = type; current != null && current != typeof(object); current = current.BaseType)
                foreach (FieldInfo field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) yield return field;
        }
        private static bool TryGetPath(object root, string path, out object? value)
        {
            value = root;
            if (string.IsNullOrEmpty(path)) return false;
            foreach (string segment in path.Split('/'))
            {
                if (value == null) return false;
                FieldInfo? field = Fields(value.GetType()).FirstOrDefault(f => f.Name == segment);
                if (field == null) return false;
                value = field.GetValue(value);
            }
            return true;
        }
        // No consumer of a client-forced Def index remains: a session-owned definition is
        // removed only from the real index, then the vanilla derivative caches are invalidated.
        private static void LogFault(string operation, string error)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply,
                "DynamicDefinitions." + operation, new InvalidOperationException(error));
        }
    }
}
