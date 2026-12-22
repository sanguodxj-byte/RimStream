using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using Verse;
using RimWorld;
using DynamicDefinitionMigration = RimCoop.Sync.DynamicDefinitionLifecycle.DynamicDefinitionMigration;

namespace RimCoop.Sync;

internal enum DynamicDefinitionSource : byte { StartupObservation = 0, SessionRuntime = 1 }
internal enum DynamicDefinitionOrigin : byte { Component = 1, Window = 2, Reconnect = 3, Recovery = 4 }
internal enum DynamicDefinitionReadbackStatus : byte { Pending = 0, LocalReadOnly = 1 }
internal enum DynamicReferenceKind : byte { Component = 1 }

internal sealed record DynamicDefinitionSpec(string StableKey, string DefName, string TypeName,
    string Content, string Fingerprint, string[] Dependencies, string OwnerKey, long Revision,
    DynamicDefinitionSource Source, bool IsSessionRuntime);
internal sealed record DynamicDefinitionReference(string OwnerKey, string[] Dependencies, DynamicReferenceKind Kind,
    int MapId, int Scope, string TypeName, string Payload, string[] ExpectedSlots, string[] ExpectedKeys);
internal sealed record DynamicDefinitionChange(long Epoch, long Version, string ProviderKey, string OwnerKey,
    DynamicDefinitionSpec[] Definitions, DynamicDefinitionReference[] References, string[] Retire);

/// <summary>Pure coordinator. Factories and real reference readback belong to its caller.</summary>
internal sealed class DynamicDefinitionProviderLedger
{
    private readonly Dictionary<string, (string Fingerprint, object Value, bool Owned)> values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Version, string Owner)> versions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> dependencies = new(StringComparer.Ordinal);
    private readonly HashSet<string> unresolved = new(StringComparer.Ordinal);
    internal IReadOnlyCollection<string> UnresolvedReferences => unresolved;
    internal int Count => values.Count;
    internal int Applied { get; private set; }
    internal int Retired { get; private set; }
    internal object? Value(string key) => values.TryGetValue(key, out var result) ? result.Value : null;
    internal string? Fingerprint(string key) => values.TryGetValue(key, out var result) ? result.Fingerprint : null;
    internal bool IsOwned(string key) => values.TryGetValue(key, out var result) && result.Owned;
    internal bool Contains(string key) => values.ContainsKey(key);

    internal static bool TryOrder(DynamicDefinitionSpec[] definitions, out DynamicDefinitionSpec[] ordered, out string reason)
    {
        ordered = []; reason = string.Empty;
        if (definitions == null || definitions.Length > DynamicDefinitionProvider.MaxDefinitions)
        { reason = "definition budget"; return false; }
        var unique = new Dictionary<string, DynamicDefinitionSpec>(StringComparer.Ordinal);
        foreach (var definition in definitions)
            if (definition == null || !DynamicDefinitionProvider.ValidIdentity(definition.StableKey) || !unique.TryAdd(definition.StableKey, definition))
            { reason = "duplicate/unusable stable key"; return false; }
        var state = new Dictionary<string, byte>(StringComparer.Ordinal); var result = new List<DynamicDefinitionSpec>();
        bool Visit(string key)
        {
            if (state.TryGetValue(key, out var stage)) return stage == 2;
            if (state.Count >= DynamicDefinitionProvider.MaxDefinitions || state.Values.Count(v => v == 1) > DynamicDefinitionProvider.MaxDependencies) return false;
            state[key] = 1;
            var definition = unique[key];
            if (definition.Dependencies == null || definition.Dependencies.Length > DynamicDefinitionProvider.MaxDependencies) return false;
            foreach (string dependency in definition.Dependencies)
                if (!DynamicDefinitionProvider.ValidIdentity(dependency) || unique.TryGetValue(dependency, out var other) && !Visit(dependency)) return false;
            state[key] = 2; result.Add(definition); return true;
        }
        foreach (string key in unique.Keys.Order(StringComparer.Ordinal))
            if (!Visit(key)) { reason = state.ContainsValue(1) ? "dependency cycle" : "dependency budget"; return false; }
        ordered = result.ToArray(); return true;
    }

    // Commit through the real index/reference transaction before a dependent definition resolves this key.
    internal bool Apply(DynamicDefinitionSpec[] definitions, Func<string, object?> native,
        Func<DynamicDefinitionSpec, (object Value, bool Owned)?> create,
        Action<DynamicDefinitionSpec, object, object?> migrate, Func<DynamicDefinitionSpec, object, bool> readback,
        Action<DynamicDefinitionSpec, object, object?> abandon, Action rebuild,
        Func<DynamicDefinitionSpec, object, bool>? ownership = null)
    {
        if (!TryOrder(definitions, out var ordered, out _)) { unresolved.UnionWith(definitions.Select(d => d.StableKey)); return false; }
        bool ok = true;
        foreach (var spec in ordered)
        {
            bool hasOld = values.TryGetValue(spec.StableKey, out var prior);
            if (versions.TryGetValue(spec.StableKey, out var oldVersion) && oldVersion.Owner == spec.OwnerKey && spec.Revision < oldVersion.Version) continue;
            if (hasOld && prior.Owned && prior.Fingerprint == spec.Fingerprint && versions.TryGetValue(spec.StableKey, out var currentVersion) && currentVersion.Owner == spec.OwnerKey)
            { Reference(spec, prior.Value, prior.Owned); continue; }
            if (spec.Dependencies.Any(key => !Contains(key) && native(key) == null))
            { unresolved.Add(spec.StableKey); ok = false; continue; }
            var created = create(spec);
            if (created == null) { unresolved.Add(spec.StableKey); ok = false; continue; }
            object? previous = hasOld ? prior.Value : native(spec.StableKey);
            try
            {
                if (created.Value.Value == null || !readback(spec, created.Value.Value)) throw new InvalidDataException("Definition content readback failed.");
                if (spec.Source == DynamicDefinitionSource.StartupObservation && !created.Value.Owned && ReferenceEquals(previous, created.Value.Value))
                { Reference(spec, created.Value.Value, owned: false); continue; }
                migrate(spec, previous!, created.Value.Value); // Commit after every definition's dependencies exist, never construct-and-delete.
                if (!readback(spec, created.Value.Value)) throw new InvalidDataException("Committed definition readback failed.");
                // Ownership is established by the lifecycle commit, not by factory construction.
                bool owned = ownership?.Invoke(spec, created.Value.Value) ?? created.Value.Owned;
                if (spec.Source == DynamicDefinitionSource.SessionRuntime && !owned) throw new InvalidOperationException("Runtime definition has no session owner after commit.");
                Reference(spec, created.Value.Value, owned); Applied++;
            }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "Definitions.Commit." + spec.StableKey, ex); unresolved.Add(spec.StableKey); abandon(spec, created.Value.Value, previous); ok = false; }
        }
        rebuild(); return ok;
    }

    internal void Reference(DynamicDefinitionSpec spec, object value, bool owned)
    {
        values[spec.StableKey] = (spec.Fingerprint, value, owned);
        versions[spec.StableKey] = (spec.Revision, spec.OwnerKey);
        dependencies[spec.StableKey] = spec.Dependencies.ToArray();
        unresolved.Remove(spec.StableKey);
    }
    internal bool Observe(string key, string fingerprint, object value, bool owned) => values.TryAdd(key, (fingerprint, value, owned)) && dependencies.TryAdd(key, []);
    internal bool DependsOn(string key) => dependencies.Values.Any(items => items.Contains(key, StringComparer.Ordinal));
    internal IEnumerable<string> Dependents(string key) => dependencies.Where(pair => pair.Value.Contains(key, StringComparer.Ordinal)).Select(pair => pair.Key);
    internal bool DropReference(string key) { bool removed = values.Remove(key); versions.Remove(key); dependencies.Remove(key); unresolved.Remove(key); return removed; }
    internal IReadOnlyCollection<string> Keys => values.Keys;
    internal void Clear() { values.Clear(); versions.Clear(); dependencies.Clear(); unresolved.Clear(); }
}

/// <summary>Provider/type declaration registry and bounded CustomModSync change receiver.</summary>
internal static partial class DynamicDefinitionProvider
{
    internal const byte WireVersion = 1;
    internal const string Channel = "rimcoop.dynamic_definitions.v1";
    private const string FetchChannel = "rimcoop.dynamic_definitions.fetch.v1";
    internal const int MaxDefinitions = 64;
    private const int MaxFields = 160, MaxContentBytes = 128 * 1024, MaxPending = 32;
    internal const int MaxPacketBytes = 240 * 1024;
    internal const int MaxDependencies = 128;
    private sealed class Waiting
    {
        internal required DynamicDefinitionChange Change { get; init; }
        internal required long Due { get; init; }
        internal long NextTry { get; set; }
        internal DynamicDefinitionReadbackStatus Status { get; set; }
        internal int Fetches { get; set; }
        internal string Reason { get; set; } = string.Empty;
    }

    private static readonly Dictionary<Def, string> Preparing = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<string, Def> PreparingByKey = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Type> Types = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Func<Def>> Factories = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Def> Registered = new(StringComparer.Ordinal);
    private static readonly Dictionary<Def, string> Identities = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<string, DynamicDefinitionProviderLedger> RootLedgers = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Waiting> WaitingRoots = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, DynamicDefinitionChange> Published = new(StringComparer.Ordinal);
    private static readonly HashSet<string> LocalReadOnlyRoots = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, (long Epoch, long Revision)> Applied = new(StringComparer.Ordinal);
    internal static Func<DynamicDefinitionReference, bool>? ReferenceApplierForTest { get; set; }
    internal static Func<DynamicDefinitionReference, (bool Applied, Action Undo)>? ReferenceTransactionForTest { get; set; }
    private static long nextRevision;
    private static bool wired;
    internal static int PendingRoots => WaitingRoots.Count;
    internal static int CompletedChanges { get; private set; }
    internal static int DirectedFetches { get; private set; }
    internal static DynamicDefinitionReadbackStatus Status(string root) => LocalReadOnlyRoots.Contains(root) ? DynamicDefinitionReadbackStatus.LocalReadOnly :
        WaitingRoots.TryGetValue(root, out var state) ? state.Status : DynamicDefinitionReadbackStatus.Pending;
    internal static bool IsLocalWriteBlocked(object component) => DynamicDefinitionLifecycle.Snapshot(component) is { } scope && LocalReadOnlyRoots.Contains(scope.Root);

    internal static string StableKey(string provider, string identity) =>
        (provider.EndsWith("/v1", StringComparison.Ordinal) ? provider : provider + "/v1") + "|" + identity;
    internal static bool ValidIdentity(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && value.IndexOfAny(['\0', '\r', '\n']) < 0;
    internal static string Fingerprint(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static string Digest(string content, string[] dependencies) => Fingerprint(content + "|" + string.Join('\u001f', dependencies));
    internal static Type? ResolveRegisteredType(string typeName) => Types.GetValueOrDefault(typeName);
    internal static Def? ResolveRootDef(string key) => Registered.GetValueOrDefault(key) ?? DynamicDefinitionLifecycle.FindByStableKey(key);
    internal static string? ResolveRootKey(Def definition) => Identities.GetValueOrDefault(definition);

    internal static void RegisterProvider(Type exact, Func<Def> factory)
    {
        ArgumentNullException.ThrowIfNull(exact); ArgumentNullException.ThrowIfNull(factory);
        if (exact.IsAbstract || exact.ContainsGenericParameters || !typeof(Def).IsAssignableFrom(exact)) throw new ArgumentException("Concrete Def factory required.");
        Types[exact.FullName!] = exact; Factories[exact.FullName!] = factory;
    }
    private static void Builtins()
    {
        if (!Types.ContainsKey(typeof(TimeAssignmentDef).FullName!)) RegisterProvider(typeof(TimeAssignmentDef), () => new TimeAssignmentDef());
        if (!Types.ContainsKey(typeof(SkillDef).FullName!)) RegisterProvider(typeof(SkillDef), () => new SkillDef());
    }
    internal static void RegisterComponentProvider(Type component)
    {
        Builtins(); Bind();
    }

    internal static bool TryDescribe(string key, Def definition, string owner, DynamicDefinitionSource source, out DynamicDefinitionSpec spec)
    {
        Builtins(); spec = null!;
        if (!ValidIdentity(key) || definition == null || !ValidIdentity(definition.defName) || !ValidIdentity(owner)) return false;
        string typeName = definition.GetType().FullName!;
        if (!Factories.ContainsKey(typeName) || key != StableKey(typeName, definition.defName)) return false;
        if (source == DynamicDefinitionSource.StartupObservation &&
            (!ReferenceEquals(DynamicDefinitionLifecycle.FindRegistered(typeName, definition.defName), definition) || DynamicDefinitionLifecycle.IsSessionOwned(definition))) return false;
        try
        {
            string content = Capture(definition, out var dependencies);
            if (!ValidDependencies(dependencies)) return false;
            spec = new(key, definition.defName, typeName, content, Digest(content, dependencies), dependencies, owner, ++nextRevision, source, source == DynamicDefinitionSource.SessionRuntime);
            return true;
        }
        catch (Exception ex) { Fault("Definitions.Describe", ex); return false; }
    }

    internal static bool RegisterNativeForTest(Def definition, string key)
    {
        DynamicDefinitionLifecycle.ObserveNative(definition, key);
        Registered[key] = definition; Identities[definition] = key;
        return ReferenceEquals(DynamicDefinitionLifecycle.FindByStableKey(key), definition);
    }

    private static bool Ignored(FieldInfo field) => field.DeclaringType == typeof(Def) && field.Name is
        "index" or "shortHash" or "cachedLabel" or "cachedDescription" or "cachedLabelCap" or "modContentPack" or "fileName" or "defNameHash";
    private static bool NullableTerminal(Type type) => !type.IsValueType && type != typeof(string) && !typeof(Def).IsAssignableFrom(type);
    private static FieldInfo[] Fields(Type type)
    {
        var result = new List<FieldInfo>();
        for (Type? current = type; current != null && current != typeof(object); current = current.BaseType)
            result.AddRange(current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        return result.OrderBy(f => f.Name, StringComparer.Ordinal).ThenBy(f => f.DeclaringType?.FullName, StringComparer.Ordinal).ToArray();
    }
    private static string FieldPath(FieldInfo field) => field.DeclaringType?.FullName + "/" + field.Name;
    private static bool Scalar(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal);
    private static string Text(object value) => value is IFormattable formatted ? formatted.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty : value.ToString() ?? string.Empty;
    private static object? ParseValue(Type type, string text)
    {
        if (type == typeof(string)) return text;
        if (type.IsEnum)
        {
            object value = Enum.Parse(type, text);
            if (!Enum.IsDefined(type, value)) throw new InvalidDataException("Unsupported enum.");
            return value;
        }
        return type == typeof(decimal) ? decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture) : Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
    }

    // The field visitor supports direct scalar values and direct Def references only. Unknown
    // collections are not silently truncated: a provider whose full Def is not representable stays read-only.
    internal static string Capture(Def definition, out string[] dependencies)
    {
        var fields = Fields(definition.GetType());
        if (fields.Length > MaxFields) throw new InvalidDataException("Definition field budget.");
        var dependenciesFound = new List<string>();
        var text = new StringBuilder();
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { OmitXmlDeclaration = true, Indent = false }))
        {
            writer.WriteStartElement("D"); writer.WriteAttributeString("name", definition.defName);
            foreach (var field in fields)
            {
                if (Ignored(field)) continue;
                object? value = field.GetValue(definition);
                if (value == null && NullableTerminal(field.FieldType))
                {
                    writer.WriteStartElement("N"); writer.WriteAttributeString("field", FieldPath(field)); writer.WriteEndElement();
                }
                else if (value is System.Collections.IList { Count: 0 } && field.FieldType != typeof(string))
                {
                    writer.WriteStartElement("E"); writer.WriteAttributeString("field", FieldPath(field)); writer.WriteEndElement();
                }
                else if (value is UnityEngine.Color color)
                {
                    writer.WriteStartElement("C"); writer.WriteAttributeString("field", FieldPath(field));
                    writer.WriteAttributeString("rgba", string.Join(",", new[] { color.r, color.g, color.b, color.a }.Select(v => v.ToString("R", CultureInfo.InvariantCulture)))); writer.WriteEndElement();
                }
                else if (Scalar(field.FieldType))
                {
                    writer.WriteStartElement("F"); writer.WriteAttributeString("field", FieldPath(field));
                    if (value == null) writer.WriteAttributeString("nil", "1"); else writer.WriteString(Text(value));
                    writer.WriteEndElement();
                }
                else if (typeof(Def).IsAssignableFrom(field.FieldType))
                {
                    Def? dependency = (Def?)value;
                    if (dependency == definition) throw new InvalidDataException("Direct Def self-reference.");
                    string key = string.Empty;
                    if (dependency != null)
                    {
                        key = Preparing.GetValueOrDefault(dependency) ?? Identities.GetValueOrDefault(dependency) ?? DynamicDefinitionLifecycle.FindStableKey(dependency) ?? StableKey(dependency.GetType().FullName + "/v1", dependency.defName);
                        if (!ValidIdentity(key)) throw new InvalidDataException("Dependency stable key.");
                        dependenciesFound.Add(key);
                    }
                    writer.WriteStartElement("R"); writer.WriteAttributeString("field", FieldPath(field)); writer.WriteAttributeString("key", key); writer.WriteEndElement();
                }
                else throw new InvalidDataException("Definition field is not completely representable: " + FieldPath(field));
            }
            writer.WriteEndElement();
        }
        dependencies = dependenciesFound.Distinct(StringComparer.Ordinal).ToArray();
        return text.ToString();
    }

    private static bool ReadValues(Def definition, DynamicDefinitionSpec spec, bool write)
    {
        if (definition == null || definition.GetType().FullName != spec.TypeName || !ValidDependencies(spec.Dependencies)) return false;
        try
        {
            XmlElement? root = Parse(spec.Content).DocumentElement;
            if (root == null || root.Name != "D" || root.GetAttribute("name") != spec.DefName || root.ChildNodes.Count > MaxFields) return false;
            var values = new List<(FieldInfo Field, object? Value)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (XmlElement node in root.ChildNodes)
            {
                string path = node.GetAttribute("field");
                FieldInfo? field = Fields(definition.GetType()).SingleOrDefault(f => FieldPath(f) == path);
                if (field == null || !seen.Add(path) || field.IsLiteral || field.Name is "index" or "shortHash" or "cachedLabel" or "cachedDescription") return false;
                object? value;
                if (node.Name == "R")
                {
                    if (!typeof(Def).IsAssignableFrom(field.FieldType)) return false;
                    string key = node.GetAttribute("key");
                    value = key.Length == 0 ? null : Resolve(key);
                    if (key.Length > 0 && (value == null || !field.FieldType.IsInstanceOfType(value))) return false;
                }
                else if (!TryEncodedValue(node, field, out value)) return false;
                if (value is Def dependency && !field.FieldType.IsInstanceOfType(dependency)) return false;
                if (!field.IsInitOnly || field.Name == "defName" || field.IsLiteral) { } else return false;
                values.Add((field, value));
            }
            // Check every field before the first write; constructor/registry effects follow validation.
            if (values.Count == 0 || values.Any(v => v.Field.IsInitOnly && v.Field.Name != "defName" || v.Field.IsLiteral)) return false;
            string priorName = definition.defName;
            if (write)
            {
                definition.defName = spec.DefName;
                foreach (var (field, value) in values) field.SetValue(definition, value);
            }
            else if (!string.Equals(priorName, spec.DefName, StringComparison.Ordinal)) return false;
            foreach (var (field, expected) in values)
            {
                object? actual = field.GetValue(definition);
                if (field.FieldType.IsAssignableFrom(typeof(Def)) && !ReferenceEquals(actual, expected)) return false;
            }
            string actualContent = Capture(definition, out string[] dependencies);
            return actualContent == spec.Content && dependencies.SequenceEqual(spec.Dependencies) && Digest(actualContent, dependencies) == spec.Fingerprint;
        }
        catch (Exception ex) { Fault("Definitions.ReadValues", ex); return false; }
    }

    private static bool TryEncodedValue(XmlElement node, FieldInfo field, out object? value)
    {
        value = null;
        try
        {
            if (Ignored(field)) return false;
            if (node.Name == "N") return NullableTerminal(field.FieldType) && !node.HasChildNodes && node.Attributes.Count == 1;
            if (node.Name == "C" && field.FieldType == typeof(UnityEngine.Color))
            {
                string[] rgba = node.GetAttribute("rgba").Split(',');
                if (rgba.Length != 4 || rgba.Any(v => !float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) || node.HasChildNodes) return false;
                value = new UnityEngine.Color(float.Parse(rgba[0], CultureInfo.InvariantCulture), float.Parse(rgba[1], CultureInfo.InvariantCulture),
                    float.Parse(rgba[2], CultureInfo.InvariantCulture), float.Parse(rgba[3], CultureInfo.InvariantCulture));
                return true;
            }
            if (node.Name == "E")
            {
                if (node.HasChildNodes || !typeof(System.Collections.IList).IsAssignableFrom(field.FieldType)) return false;
                if (field.FieldType.IsArray) { value = Array.CreateInstance(field.FieldType.GetElementType()!, 0); return true; }
                if (field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(List<>))
                { value = Activator.CreateInstance(field.FieldType); return true; }
                return false;
            }
            if (node.Name == "R")
            {
                if (!typeof(Def).IsAssignableFrom(field.FieldType)) return false;
                string identity = node.GetAttribute("key");
                value = identity.Length == 0 ? null : Resolve(identity);
                return identity.Length == 0 || value != null;
            }
            if (node.Name != "F" || !Scalar(field.FieldType)) return false;
            value = node.GetAttribute("nil") == "1" ? null : ParseValue(field.FieldType, node.InnerText);
            return value != null || !field.FieldType.IsValueType;
        }
        catch { value = null; return false; }
    }

    private static Def? Create(DynamicDefinitionSpec spec)
    {
        Builtins();
        if (!Factories.TryGetValue(spec.TypeName, out var factory) || !ValidIdentity(spec.StableKey) ||
            spec.StableKey != StableKey(spec.TypeName, spec.DefName) || !KnownContent(spec)) return null;
        Def? current = ResolveRootDef(spec.StableKey), byName = DynamicDefinitionLifecycle.FindRegistered(spec.TypeName, spec.DefName);
        try
        {
            if (spec.Source == DynamicDefinitionSource.StartupObservation && ReferenceEquals(current, byName) && current != null &&
                !DynamicDefinitionLifecycle.IsSessionOwned(current) && ReadValues(current, spec, false))
            {
                DynamicDefinitionLifecycle.ObserveNative(current, spec.StableKey);
                Identities[current] = spec.StableKey;
                return current;
            }
            if (current != null)
            {
                if (spec.Source == DynamicDefinitionSource.StartupObservation || !DynamicDefinitionLifecycle.IsSessionOwner(current, spec.OwnerKey)) return null;
                if (ReadValues(current, spec, false)) return current;
                // Same owner, different validated content: allocate and migrate a new candidate.
            }
            if (spec.Source == DynamicDefinitionSource.StartupObservation)
            {
                if (byName == null || !ReadValues(byName, spec, false) || DynamicDefinitionLifecycle.IsSessionOwned(byName)) return null;
                Registered[spec.StableKey] = byName; Identities[byName] = spec.StableKey;
                DynamicDefinitionLifecycle.ObserveNative(byName, spec.StableKey);
                return byName;
            }
            if (byName != null && !ReferenceEquals(byName, current)) return null; // A runtime edit may not replace startup/native or other-session content.
            Def candidate = factory();
            if (candidate.GetType().FullName != spec.TypeName) return null;
            candidate.defName = spec.DefName; // validating a factory result is not registering it.
            if (!ReadValues(candidate, spec, true)) return null;
            DynamicDefinitionLifecycle.ObserveCandidate(candidate, spec.StableKey, spec.OwnerKey);
            return candidate; // An uncommitted factory object is never inserted into a DefDatabase.
        }
        catch (Exception ex) { Fault("Definitions.Create", ex); return null; }
    }

    private static Def? Resolve(string key)
    {
        if (PreparingByKey.TryGetValue(key, out var prepared)) return prepared;
        if (ResolveRootDef(key) is { } found) return found;
        int separator = key.IndexOf('|');
        if (separator <= 4) return null;
        string prefix = key[..separator];
        if (!prefix.EndsWith("/v1", StringComparison.Ordinal)) return null;
        string typeName = prefix[..^3], defName = key[(separator + 1)..];
        if (!ValidIdentity(defName) || defName.Contains('/')) return null;
        Def? native = DynamicDefinitionLifecycle.FindRegistered(typeName, defName);
        if (native != null) { Identities[native] = key; DynamicDefinitionLifecycle.ObserveNative(native, key); }
        return native;
    }

    private static XmlDocument Parse(string xml)
    {
        var document = new XmlDocument { XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxContentBytes });
        document.Load(reader); return document;
    }
    private static void Fault(string operation, Exception ex) => SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, operation, ex);

    internal static void PublishComponent(object component)
    {
        try
        {
            Scope? snapshot = DynamicDefinitionLifecycle.Snapshot(component);
            if (snapshot == null || !Core.RimCoopSession.IsHost || Core.RimCoopSession.HostEpoch <= 0) return;
            var definitions = snapshot.Definitions.Select(d => TryDescribe(d.Key, d.Definition, snapshot.Root,
                DynamicDefinitionSource.SessionRuntime, out var spec) ? spec : throw new InvalidDataException("Unsupported dynamic definition.")).ToArray();
            string[] retire = Published.TryGetValue(snapshot.Root, out var previous) ? previous.Definitions
                .Where(definition => definition.Source == DynamicDefinitionSource.SessionRuntime)
                .Select(definition => definition.StableKey).Except(definitions.Select(definition => definition.StableKey), StringComparer.Ordinal).ToArray() : [];
            var locator = new DynamicDefinitionReference(snapshot.Root,
                definitions.SelectMany(d => d.Dependencies.Concat([d.StableKey])).Distinct(StringComparer.Ordinal).ToArray(),
                DynamicReferenceKind.Component, snapshot.MapId, snapshot.ScopeId, snapshot.Type, string.Empty,
                snapshot.Definitions.Select(d => d.Slot).ToArray(), definitions.Select(d => d.StableKey).ToArray());
            if (!ThingScribeSerializer.TrySerializeExposable((IExposable)component, out string xml)) return;
            locator = locator with { Payload = xml };
            var change = new DynamicDefinitionChange(Core.RimCoopSession.HostEpoch, ++nextRevision, snapshot.Root, snapshot.Root, definitions, [locator], retire);
            byte[] data = Encode(change); Published[snapshot.Root] = change;
            CommandSessionBridge.BroadcastCustomModToClients(Channel, data);
        }
        catch (Exception ex) { Fault("Definitions.Publish", ex); }
    }
    internal sealed record Scope(string Root, string Type, int MapId, int ScopeId, List<(string Slot, Def Definition, string Key, string Owner)> Definitions);

    internal static byte[] EncodeHostChange(string root, string type, DynamicDefinitionSpec[] definitions,
        string[] slots, string[] keys, string[]? retired = null)
    {
        if (!ValidIdentity(type) || definitions.Length != slots.Length || slots.Length != keys.Length) throw new InvalidDataException("Incoherent host declaration.");
        int scope = root.Contains("|game=", StringComparison.Ordinal) ? 0 : root.Contains("|world=", StringComparison.Ordinal) ? 1 : 2;
        int map = scope == 2 ? int.Parse(root.Split("|map=").Last(), CultureInfo.InvariantCulture) : -1;
        var locator = new DynamicDefinitionReference(root, definitions.SelectMany(d => d.Dependencies.Concat([d.StableKey])).Distinct(StringComparer.Ordinal).ToArray(),
            DynamicReferenceKind.Component, map, scope, type, string.Empty, slots, keys);
        object owner = DynamicDefinitionLifecycle.ComponentFor(locator) ?? throw new InvalidDataException("Definition owner disappeared.");
        if (!ThingScribeSerializer.TrySerializeExposable((IExposable)owner, out string payload)) throw new InvalidDataException("Owner XML unavailable.");
        locator = locator with { Payload = payload };
        var change = new DynamicDefinitionChange(RimCoopSession.HostEpoch, ++nextRevision, type, root, definitions, [locator], retired ?? []);
        byte[] data = Encode(change); Published[root] = change; return data;
    }

    internal static byte[] Encode(DynamicDefinitionChange change)
    {
        var text = new StringBuilder();
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { OmitXmlDeclaration = true, Indent = false }))
        {
            writer.WriteStartElement("C"); Attr(writer, "wire", "1"); Attr(writer, "epoch", Long(change.Epoch)); Attr(writer, "version", Long(change.Version));
            Attr(writer, "provider", change.ProviderKey); Attr(writer, "owner", change.OwnerKey);
            foreach (var def in change.Definitions)
            {
                writer.WriteStartElement("D"); Attr(writer, "key", def.StableKey); Attr(writer, "name", def.DefName); Attr(writer, "type", def.TypeName);
                Attr(writer, "owner", def.OwnerKey); Attr(writer, "revision", Long(def.Revision)); Attr(writer, "source", ((byte)def.Source).ToString());
                Attr(writer, "hash", def.Fingerprint); PutArray(writer, "Depends", def.Dependencies);
                writer.WriteStartElement("Content");
                Parse(def.Content).DocumentElement?.WriteTo(writer); writer.WriteEndElement();
                writer.WriteEndElement();
            }
            foreach (var reference in change.References)
            {
                writer.WriteStartElement("R"); Attr(writer, "owner", reference.OwnerKey); Attr(writer, "kind", "1");
                Attr(writer, "map", reference.MapId.ToString(CultureInfo.InvariantCulture)); Attr(writer, "scope", reference.Scope.ToString(CultureInfo.InvariantCulture));
                Attr(writer, "type", reference.TypeName); PutArray(writer, "Depends", reference.Dependencies);
                PutArray(writer, "Slots", reference.ExpectedSlots); PutArray(writer, "Keys", reference.ExpectedKeys);
                if (!string.IsNullOrEmpty(reference.Payload))
                {
                    writer.WriteStartElement("Payload"); Parse(reference.Payload).DocumentElement?.WriteTo(writer); writer.WriteEndElement();
                }
                writer.WriteEndElement();
            }
            PutArray(writer, "Retire", change.Retire);
            writer.WriteEndElement();
        }
        byte[] bytes = Encoding.UTF8.GetBytes(text.ToString());
        if (bytes.Length > MaxPacketBytes) throw new InvalidDataException("Definition packet budget exceeded."); return bytes;
    }

    internal static bool Decode(byte[]? data, out DynamicDefinitionChange change)
    {
        change = null!;
        if (data == null || data.Length == 0 || data.Length > MaxPacketBytes) return false;
        try
        {
            XmlElement? root = Parse(Encoding.UTF8.GetString(data)).DocumentElement;
            if (root == null || root.Name != "C" || root.GetAttribute("wire") != "1") return false;
            if (!Positive(root.GetAttribute("epoch"), out long epoch) || !Positive(root.GetAttribute("version"), out long version)) return false;
            string provider = root.GetAttribute("provider"), owner = root.GetAttribute("owner");
            if (!ValidIdentity(provider) || !ValidIdentity(owner)) return false;
            var definitions = new List<DynamicDefinitionSpec>(); var references = new List<DynamicDefinitionReference>(); var retired = new List<string>();
            foreach (XmlElement node in root.ChildNodes)
            {
                if (node.Name == "D")
                {
                    string key = node.GetAttribute("key"), name = node.GetAttribute("name"), type = node.GetAttribute("type");
                    if (definitions.Count >= MaxDefinitions || !Factories.ContainsKey(type) || key != StableKey(type, name) ||
                        !ValidIdentity(name) || !ValidIdentity(node.GetAttribute("owner")) ||
                        !Positive(node.GetAttribute("revision"), out long revision) || !byte.TryParse(node.GetAttribute("source"), out byte source) || source > 1) return false;
                    string[] dependencies = GetArray(node["Depends"]);
                    string hash = node.GetAttribute("hash"); XmlElement? content = node["Content"];
                    if (content?.FirstChild is not XmlElement body) return false;
                    if (!ValidDependencies(dependencies) || hash.Length != 64 || Digest(body.OuterXml, dependencies) != hash) return false;
                    var spec = new DynamicDefinitionSpec(key, name, type, body.OuterXml, hash, dependencies, node.GetAttribute("owner"), revision, (DynamicDefinitionSource)source, source == 1);
                    if (!KnownContent(spec)) return false;
                    definitions.Add(spec);
                }
                else if (node.Name == "R")
                {
                    string ownerKey = node.GetAttribute("owner"), type = node.GetAttribute("type");
                    string[] dependencies = GetArray(node["Depends"]), slots = GetArray(node["Slots"]), keys = GetArray(node["Keys"]);
                    if (references.Count >= 16 || node.GetAttribute("kind") != "1" || ownerKey != owner || !ValidIdentity(type) || !ValidDependencies(dependencies) ||
                        slots == null || keys == null || slots.Length != keys.Length || slots.Length > MaxDefinitions ||
                        slots.Distinct(StringComparer.Ordinal).Count() != slots.Length || keys.Distinct(StringComparer.Ordinal).Count() != keys.Length || keys.Any(k => !ValidIdentity(k)) ||
                        !int.TryParse(node.GetAttribute("map"), out int map) || !int.TryParse(node.GetAttribute("scope"), out int scope) || scope is < 0 or > 2) return false;
                    XmlElement? payload = node["Payload"]?.FirstChild as XmlElement;
                    references.Add(new(ownerKey, dependencies, DynamicReferenceKind.Component, map, scope, type, payload?.OuterXml ?? string.Empty, slots, keys));
                }
                else if (node.Name == "Retire")
                {
                    string[] value = GetArray(node); if (value == null) return false;
                    retired.AddRange(value); if (retired.Count > MaxDefinitions || retired.Any(key => !ValidIdentity(key))) return false;
                }
                else return false;
            }
            if (!DynamicDefinitionProviderLedger.TryOrder(definitions.ToArray(), out _, out _) ||
                definitions.Select(d => d.StableKey).Concat(retired).Distinct(StringComparer.Ordinal).Count() != definitions.Count + retired.Count) return false;
            change = new(epoch, version, provider, owner, definitions.ToArray(), references.ToArray(), retired.Distinct(StringComparer.Ordinal).ToArray()); return true;
        }
        catch { return false; }
    }

    private static bool KnownContent(DynamicDefinitionSpec spec)
    {
        try
        {
            XmlElement? root = Parse(spec.Content).DocumentElement;
            if (root == null || root.Name != "D" || root.GetAttribute("name") != spec.DefName || root.ChildNodes.Count > MaxFields) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal); var dependencies = new List<string>();
            foreach (XmlElement node in root.ChildNodes)
            {
                if (node.Name is not ("F" or "R" or "N" or "E" or "C")) return false;
                string path = node.GetAttribute("field");
                FieldInfo? field = Fields(Types[spec.TypeName]).SingleOrDefault(f => FieldPath(f) == path);
                if (field == null || Ignored(field) || !seen.Add(path) || field.IsInitOnly && field.Name != "defName" || field.Name is "index" or "shortHash" or "cachedLabel" or "cachedDescription") return false;
                if (node.Name == "R")
                {
                    if (!typeof(Def).IsAssignableFrom(field.FieldType) || node.HasChildNodes) return false;
                    string key = node.GetAttribute("key");
                    if (key.Length > 0 && !ValidIdentity(key)) return false;
                    if (key.Length == 0) continue;
                    dependencies.Add(key);
                }
                else if (!TryEncodedValue(node, field, out _)) return false;
            }
            return dependencies.Distinct(StringComparer.Ordinal).SequenceEqual(spec.Dependencies);
        }
        catch { return false; }
    }

    private static void Attr(XmlWriter writer, string name, string text) => writer.WriteAttributeString(name, text);
    private static string Long(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static bool Positive(string text, out long value) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;
    private static bool ValidDependencies(string[]? dependencies) => dependencies != null && dependencies.Length <= 128 && dependencies.All(ValidIdentity) && dependencies.Distinct(StringComparer.Ordinal).Count() == dependencies.Length;
    private static void PutArray(XmlWriter writer, string name, string[] items) { writer.WriteStartElement(name); foreach (string item in items) Element(writer, "i", item); writer.WriteEndElement(); }
    private static void Element(XmlWriter writer, string name, string text) { writer.WriteStartElement(name); writer.WriteString(text); writer.WriteEndElement(); }
    private static string[] GetArray(XmlElement? node) => node?.ChildNodes.Cast<XmlNode>().All(n => n is XmlElement { Name: "i" }) == true ? node.ChildNodes.OfType<XmlElement>().Select(n => n.InnerText).ToArray() : null!;

    internal static bool ApplyDefinitionReference(DynamicDefinitionReference reference, out bool pending)
    {
        pending = false;
        if (ReferenceApplierForTest is { } testApply)
        {
            pending = !testApply(reference);
            return !pending;
        }
        object? owner = DynamicDefinitionLifecycle.ComponentFor(reference);
        if (owner is not IExposable exposable) { pending = true; return false; }
        return DynamicDefinitionLifecycle.ApplyClientReference(reference, () =>
            ClientSyncApplier.TryRefreshModComponentPreservingGizmos(exposable, reference.Payload,
                Find.Maps.FirstOrDefault(m => m.uniqueID == reference.MapId) ?? Current.Game?.CurrentMap), out pending);
    }

    internal static bool IsRegisteredType(Type? type) => type != null && Types.ContainsKey(type.FullName ?? string.Empty);

    internal static void Bind()
    {
        Builtins();
        if (wired) return;
        wired = true;
        UniversalIntentRouter.Shared.RegisterCustomModClientHandler(Channel, packet =>
        {
            if (MirrorWorldBootstrap.IsCurrentGameMirror) ApplyOnClient(packet.HostEpoch, packet.Data);
        });
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(FetchChannel, (peer, packet) =>
        {
            if (!RimCoopSession.IsHost || !MirrorWorldBootstrap.CanPublish(peer) || packet.HostEpoch != RimCoopSession.HostEpoch ||
                !TryFetch(packet.Data, out string root) || !Published.TryGetValue(root, out var change)) return;
            CommandSessionBridge.SendCustomModToPeer(peer, RimCoopSession.HostEpoch, Channel, Encode(change));
        });
        RimCoopSession.ClientDisconnected += _ => ResetRuntime();
        RimCoopSession.NetworkPumped += Pump;
    }

    internal static bool ApplyOnClient(long epoch, byte[] data)
    {
        Bind();
        if (Core.RimCoopSession.IsHost || !RimCoopSession.IsMirrorClient || !Core.RimCoopSession.IsClientConnected || RimCoopSession.HostEpoch != epoch || !Decode(data, out var change) || change.Epoch != epoch) return false;
        return ApplyChange(change, Environment.TickCount64, retryPending: true);
    }

    private static bool ApplyPreparedChange(DynamicDefinitionChange change, long now)
    {
        if (!RootLedgers.TryGetValue(change.OwnerKey, out var ledger)) RootLedgers.Add(change.OwnerKey, ledger = new());
        Preparing.Clear(); PreparingByKey.Clear();
        try
        {
            if (!DynamicDefinitionProviderLedger.TryOrder(change.Definitions, out var ordered, out string reason))
            { Wait(change, now, reason, terminal: true); return false; }
            var accepted = new List<(DynamicDefinitionSpec Spec, Def Value)>();
            var migrations = new List<DynamicDefinitionMigration>();
            foreach (var spec in ordered)
            {
                if (spec.Fingerprint != Digest(spec.Content, spec.Dependencies) || spec.Dependencies.Any(key => Resolve(key) == null))
                { Wait(change, now, "definition content/dependency gate"); return false; }
                if (Create(spec) is not { } candidate) { Wait(change, now, "registered factory/content/readback gate"); return false; }
                Def? previous = ledger.Value(spec.StableKey) as Def ?? ResolveRootDef(spec.StableKey);
                if (!ReferenceEquals(candidate, previous)) migrations.Add(new(spec.StableKey, spec.OwnerKey, previous, candidate));
                accepted.Add((spec, candidate)); Preparing[candidate] = spec.StableKey; PreparingByKey[spec.StableKey] = candidate;
            }
            foreach (string key in change.Retire)
            {
                string[] explicitlyDetached = ordered.Where(spec => !spec.Dependencies.Contains(key, StringComparer.Ordinal))
                    .Select(spec => spec.StableKey).ToArray();
                if (RootLedgers.Any(pair => pair.Key != change.OwnerKey && pair.Value.DependsOn(key)) ||
                    ledger.Dependents(key).Except(explicitlyDetached, StringComparer.Ordinal).Any())
                { Wait(change, now, "a live definition still depends on this definition"); return false; }
                if (ResolveRootDef(key) is not { } old) continue;
                if (!DynamicDefinitionLifecycle.IsSessionOwner(old, change.OwnerKey))
                { Wait(change, now, "startup, foreign, or unowned retirement", terminal: true); return false; }
                migrations.Add(new(key, change.OwnerKey, old, null));
            }
            if (change.References.Any(reference => reference.Dependencies.Concat(reference.ExpectedKeys).Any(key => Resolve(key) == null)))
            { Wait(change, now, "component dependencies/expected keys not ready"); return false; }
            if (!DynamicDefinitionLifecycle.TryCommitBatch(migrations, [], () => ApplyReferenceTransaction(change.References)))
            { Wait(change, now, "definition/component transaction: " + DynamicDefinitionLifecycle.LastCommitFailure); return false; }
            foreach (var (spec, value) in accepted)
            {
                ledger.Reference(spec, value, DynamicDefinitionLifecycle.IsSessionOwner(value, spec.OwnerKey));
                Registered[spec.StableKey] = value; Identities[value] = spec.StableKey;
                if (!ReadValues(value, spec, false) || !ReferenceEquals(ResolveRootDef(spec.StableKey), value))
                    throw new InvalidOperationException($"Post-commit definition identity/readback failed: key={spec.StableKey}, expected={spec.Content}, actual={Capture(value, out _)}, resolved={DynamicDefinitionLifecycle.FindStableKey(ResolveRootDef(spec.StableKey))}");
            }
            foreach (string key in change.Retire) { Registered.Remove(key); ledger.DropReference(key); }
            foreach (var reference in change.References) DynamicDefinitionLifecycle.Rebuild(DynamicDefinitionLifecycle.ComponentFor(reference));
            WaitingRoots.Remove(change.OwnerKey); LocalReadOnlyRoots.Remove(change.OwnerKey);
            Applied[change.OwnerKey] = (change.Epoch, change.Version);
            while (Applied.Count > 256) Applied.Remove(Applied.Keys.First());
            CompletedChanges++; return true;
        }
        catch (Exception ex)
        {
            Fault("Definitions.Transaction", ex); Wait(change, now, "exceptional transaction rejection");
            return false;
        }
        finally { Preparing.Clear(); PreparingByKey.Clear(); }
    }

    private static bool ApplyReferenceTransaction(DynamicDefinitionReference[] references)
    {
        if (ReferenceTransactionForTest is { } testTransaction)
        {
            var undos = new List<Action>();
            foreach (var reference in references)
            {
                (bool applied, Action undo) = testTransaction(reference); undos.Add(undo);
                if (!applied)
                {
                    undos.AsEnumerable().Reverse().ToList().ForEach(action => action());
                    return false;
                }
            }
            return true;
        }
        return DynamicDefinitionLifecycle.ApplyReferenceTransaction(references, reference => ApplyDefinitionReference(reference, out _));
    }

    internal static bool ApplyChange(DynamicDefinitionChange change, long now, bool offline = false, bool retryPending = false)
    {
        if (!offline && (Core.RimCoopSession.IsHost || !Core.RimCoopSession.IsMirrorClient || !Core.RimCoopSession.IsClientConnected || change.Epoch != RimCoopSession.HostEpoch)) return false;
        if (Applied.TryGetValue(change.OwnerKey, out var applied) &&
            (applied.Epoch > change.Epoch || applied.Epoch == change.Epoch && applied.Revision >= change.Version)) return true;
        WaitingRoots.TryGetValue(change.OwnerKey, out var waiting);
        if (waiting != null && (waiting.Change.Epoch > change.Epoch || waiting.Change.Epoch == change.Epoch && waiting.Change.Version > change.Version)) return true;
        if (waiting != null && waiting.Change.Epoch == change.Epoch && waiting.Change.Version == change.Version)
        {
            if (!waiting.Change.Definitions.Select(d => d.StableKey).SequenceEqual(change.Definitions.Select(d => d.StableKey)))
            { Wait(change, now, "same revision conflicts with retained definitions", terminal: true); return false; }
            change = waiting.Change with { References = waiting.Change.References.Concat(change.References)
                .GroupBy(r => r.TypeName + "|" + r.MapId + "|" + r.Scope + "|" + string.Join('\u001f', r.ExpectedSlots), StringComparer.Ordinal)
                .Select(g => g.Last()).ToArray(), Retire = waiting.Change.Retire.Union(change.Retire, StringComparer.Ordinal).ToArray() };
            if (change.References.Length > 16 || change.Retire.Length > MaxDefinitions)
            { Wait(change, now, "coalesced budget", terminal: true); return false; }
        }
        // A read-only root is released only after a newer revision commits and reads back successfully.
        return ApplyPreparedChange(change, now);

    }

    private static bool LegacyApplyChange(DynamicDefinitionChange change, long now, bool offline = false, bool retryPending = false)
    {
        if (!offline && (Core.RimCoopSession.IsHost || !Core.RimCoopSession.IsMirrorClient || !Core.RimCoopSession.IsClientConnected || change.Epoch != RimCoopSession.HostEpoch)) return false;
        if (Applied.TryGetValue(change.OwnerKey, out var applied) &&
            (applied.Epoch > change.Epoch || applied.Epoch == change.Epoch && applied.Revision >= change.Version)) return true;
        WaitingRoots.TryGetValue(change.OwnerKey, out var waiting);
        if (waiting != null && !retryPending && waiting.Change.Epoch == change.Epoch && waiting.Change.Version == change.Version) return false;
        if (waiting != null && retryPending && waiting.Change.Epoch == change.Epoch && waiting.Change.Version == change.Version &&
            waiting.Change.Definitions.Select(definition => definition.StableKey).SequenceEqual(change.Definitions.Select(definition => definition.StableKey)))
        {
            // Merge references sharing a root/version; retain their original bounded deadline.
            change = waiting.Change with { References = waiting.Change.References.Concat(change.References)
                .GroupBy(r => r.TypeName + "|" + string.Join('\u001f', r.ExpectedSlots), StringComparer.Ordinal)
                .Select(g => g.Last()).ToArray(), Retire = waiting.Change.Retire.Union(change.Retire, StringComparer.Ordinal).ToArray() };
        }
        if (waiting != null && (waiting.Change.Epoch > change.Epoch || waiting.Change.Epoch == change.Epoch && waiting.Change.Version > change.Version))
            return true;

        if (change.Definitions.Any(d => d.Fingerprint != Digest(d.Content, d.Dependencies)) ||
            !DynamicDefinitionProviderLedger.TryOrder(change.Definitions, out _, out _))
        { Wait(change, now, "cycle/fingerprint/budget", terminal: true); return false; }
        LocalReadOnlyRoots.Remove(change.OwnerKey); // Only a later, authenticated host revision can lift this provider's local read-only state.
        if (!RootLedgers.TryGetValue(change.OwnerKey, out var ledger))
            RootLedgers.Add(change.OwnerKey, ledger = new());
        bool ready = true;
        ready &= ledger.Apply(change.Definitions, Resolve,
            spec => Create(spec) is { } value ? (value, DynamicDefinitionLifecycle.IsSessionOwner(value, spec.OwnerKey)) : null,
            (spec, previous, replacement) =>
            {
                if (replacement is not Def next ||
                    !DynamicDefinitionLifecycle.TryCommit(previous as Def, next, spec.OwnerKey,
                        previous is Def old ? SessionDefinitionRoots(old) : SessionDefinitionRoots()))
                {
                    throw new InvalidOperationException("Provider reference migration failed: " + DynamicDefinitionLifecycle.LastCommitFailure);
                }
            },
            (spec, value) => ReadValues((Def)value, spec, false),
            (spec, value, previous) => AbandonChange(value, previous, spec.OwnerKey, spec.StableKey),
            () => { },
            (spec, value) => DynamicDefinitionLifecycle.IsSessionOwner((Def)value, spec.OwnerKey));
        foreach (var definition in change.Definitions)
            if (ledger.Value(definition.StableKey) is Def value) { Registered[definition.StableKey] = value; Identities[value] = definition.StableKey; }
        foreach (var reference in change.References)
        {
            if (reference.Dependencies.Any(key => Resolve(key) == null)) { ready = false; continue; }
            if (!ApplyDefinitionReference(reference, out bool pending))
            { ready = false; Wait(change, now, pending ? "component/expected-key readback" : "component apply/readback rejected"); }
        }
        if (!ready) { Wait(change, now, "missing definition/dependency/reference"); return false; }
        foreach (var reference in change.References)
            DynamicDefinitionLifecycle.Rebuild(DynamicDefinitionLifecycle.ComponentFor(reference));
        foreach (string key in change.Retire)
        {
            if (ResolveRootDef(key) is not { } old) continue;
            string defKey = DynamicDefinitionLifecycle.FindStableKey(old) ?? key;
            if (HasDefinitionDependency(defKey) || DynamicDefinitionLifecycle.HasReferences([defKey])) { Wait(change, now, "live definition/component reference before retirement; dependencies=" + HasDefinitionDependency(defKey) + ", components=" + DynamicDefinitionLifecycle.HasReferences([defKey])); return false; }
            if (!DynamicDefinitionLifecycle.TryRetire(old, change.OwnerKey)) { Wait(change, now, "startup/unowned retirement rejected"); return false; }
            Registered.Remove(key); ledger.DropReference(key);
        }
        WaitingRoots.Remove(change.OwnerKey);
        Applied[change.OwnerKey] = (change.Epoch, change.Version);
        while (Applied.Count > 256) Applied.Remove(Applied.Keys.First());
        CompletedChanges++;
        return true;
    }

    private static bool HasDefinitionDependency(string key) => RootLedgers.Values.Any(ledger => ledger.DependsOn(key));

    internal static object[] SessionDefinitionRoots(params Def[] exclude) => Registered.Values.Where(value => !exclude.Contains(value, ReferenceEqualityComparer.Instance))
        .Distinct<Def>(ReferenceEqualityComparer.Instance).Where(DynamicDefinitionLifecycle.IsSessionOwned).ToArray();

    private static void AbandonChange(object value, object? previous, string owner, string stableKey)
    {
        if (value is not Def definition) return;
        if (previous is Def old && !ReferenceEquals(old, definition))
        {
            DynamicDefinitionLifecycle.AbortReplacement(definition, old, owner, SessionDefinitionRoots(definition));
            Registered[stableKey] = old; Identities[old] = stableKey;
        }
        else if (ResolveRootDef(stableKey) == definition)
        {
            DynamicDefinitionLifecycle.Abandon(definition, owner);
            Registered.Remove(stableKey); Identities.Remove(definition);
        }
    }

    private static void Wait(DynamicDefinitionChange change, long now, string reason, bool terminal = false)
    {
        if (!WaitingRoots.TryGetValue(change.OwnerKey, out var state) || state.Change.Epoch != change.Epoch || state.Change.Version != change.Version)
            WaitingRoots[change.OwnerKey] = new() { Change = change, Due = now + 4000, NextTry = now, Reason = reason };
        var retained = WaitingRoots[change.OwnerKey];
        retained.Reason = reason;
        if (terminal) LocalReadOnlyRoots.Add(change.OwnerKey);
        if (terminal) retained.Status = DynamicDefinitionReadbackStatus.LocalReadOnly;
        while (WaitingRoots.Count > MaxPending)
        {
            string oldest = WaitingRoots.OrderBy(p => p.Value.Due).ThenBy(p => p.Key, StringComparer.Ordinal).First().Key;
            MarkReadOnly(oldest);
            WaitingRoots.Remove(oldest);
        }
    }
    private static void MarkReadOnly(string root)
    {
        LocalReadOnlyRoots.Add(root);
        if (WaitingRoots.TryGetValue(root, out var waiting)) waiting.Status = DynamicDefinitionReadbackStatus.LocalReadOnly;
    }
    internal static void Pump()
    {
        long now = Environment.TickCount64;
        foreach (var (root, waiting) in WaitingRoots.ToArray())
        {
            if (now >= waiting.Due)
            {
                waiting.Status = DynamicDefinitionReadbackStatus.LocalReadOnly; LocalReadOnlyRoots.Add(root);
                if (RimCoopSession.IsMirrorClient && RimCoopSession.IsClientConnected && waiting.Fetches < 2)
                {
                        waiting.Fetches++; DirectedFetches++;
                    var bytes = Encoding.UTF8.GetBytes("<fetch v=\"1\" root=\"" + System.Security.SecurityElement.Escape(root) + "\"/>");
                    CommandSessionBridge.SendCustomModToHost(FetchChannel, bytes);
                }
            }
            else if (waiting.Status == DynamicDefinitionReadbackStatus.Pending && now >= waiting.NextTry)

            {
                waiting.NextTry = now + 100;
                ApplyChange(waiting.Change, now, retryPending: true);
            }
        }
    }
    internal static void AdvanceForTest(long now)
    {
        foreach (var (root, waiting) in WaitingRoots.ToArray())
        {
            if (now < waiting.Due && waiting.Status == DynamicDefinitionReadbackStatus.Pending)
            {
                waiting.NextTry = now;
                ApplyChange(waiting.Change, now, offline: true, retryPending: true);
            }
            else if (now >= waiting.Due && waiting.Status != DynamicDefinitionReadbackStatus.LocalReadOnly)
            {
                waiting.Status = DynamicDefinitionReadbackStatus.LocalReadOnly; LocalReadOnlyRoots.Add(root);
                if (waiting.Fetches < 2) { waiting.Fetches++; DirectedFetches++; }
            }
        }
    }
    private static bool TryFetch(byte[] data, out string root)
    {
        root = string.Empty;
        try
        {
            if (data.Length > 2048) return false;
            var element = Parse(Encoding.UTF8.GetString(data)).DocumentElement;
            root = element is { Name: "fetch" } && element.GetAttribute("v") == "1" ? element.GetAttribute("root") : string.Empty;
            return ValidIdentity(root);
        }
        catch { return false; }
    }
    internal static Def? ResolveDependency(string key) => Resolve(key);
    internal static long AppliedRevision(string root) => Applied.TryGetValue(root, out var value) ? value.Revision : 0;
    internal static int PendingRows(string root) => WaitingRoots.ContainsKey(root) ? 1 : 0;

    internal static bool HasDependencyForTest(string root, string key) => RootLedgers.GetValueOrDefault(root)?.DependsOn(key) == true;
    internal static string PendingDiagnostic(string root) => WaitingRoots.TryGetValue(root, out var waiting)
        ? waiting.Reason + "; unresolved=" + string.Join(",", RootLedgers.GetValueOrDefault(root)?.UnresolvedReferences ?? [])
        : "applied=" + AppliedRevision(root) + ", pending=" + PendingRoots;

    internal static void ResetRuntime()
    {
        DynamicDefinitionLifecycle.ClearOwnership();
        Registered.Clear(); Identities.Clear(); RootLedgers.Clear(); WaitingRoots.Clear(); Published.Clear(); Applied.Clear(); LocalReadOnlyRoots.Clear();
        ReferenceApplierForTest = null; ReferenceTransactionForTest = null; CompletedChanges = 0; DirectedFetches = 0;
    }
    internal static void ResetForTest() { ResetRuntime(); Types.Clear(); Factories.Clear(); }
}

