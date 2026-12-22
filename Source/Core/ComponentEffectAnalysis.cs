using System.Reflection;
using System.Reflection.Emit;
using IlOpCodes = System.Reflection.Emit.OpCodes;

namespace RimCoop.Core;

internal enum ComponentEntryKind { Update, OnGui }
internal enum ComponentEffectKind { Unknown, DisplayOnly, InputOnly, InputAndWorldMutation, Mixed, UnknownWorldMutation, None }

[Flags]
internal enum ComponentEffectFlags
{
    None = 0,
    WorldMutation = 1,
    InputRead = 2,
    Display = 4,
    CollectionMutation = 8,
    Unresolved = 16,
}

internal enum ComponentEffectCertainty { Exact, Incomplete }
internal readonly record struct ComponentIlInstruction(int Offset, OpCode OpCode, int OperandToken);
internal readonly record struct ComponentEffectEvidence(string Path, string Detail, bool IsWrite);
internal readonly record struct ComponentMethodIdentity(Guid Mvid, int MetadataToken, string DeclaringGenericContext, string MethodGenericContext)
{
    internal static ComponentMethodIdentity From(MethodBase method)
    {
        string typeContext = method.DeclaringType?.IsGenericType == true
            ? string.Join('|', method.DeclaringType.GetGenericArguments().Select(t => t.AssemblyQualifiedName)) : "";
        string methodContext = method.IsGenericMethod
            ? string.Join('|', method.GetGenericArguments().Select(t => t.AssemblyQualifiedName)) : "";
        return new(method.Module.ModuleVersionId, method.MetadataToken, typeContext, methodContext);
    }
}

/// <summary>
/// Bounded, metadata-only inspection shared by reconciliation and mirror update policy.
/// No gameplay callbacks are invoked. If a call cannot be resolved, its uncertainty is reported.
/// </summary>
internal static class ComponentEffectAnalysis
{
    private const int MaxDepth = 3;
    private const int MaxMethods = 150;
    private const int MaxCachedMethods = 2048;
    private static readonly Dictionary<(int, int), OpCode> OpcodeTable = BuildOpTable();
    private sealed record CachedEffect(ComponentEffectFlags Flags, ComponentEffectEvidence[] Evidence);
    private static readonly Dictionary<ComponentMethodIdentity, CachedEffect> Cache = new();
    private static readonly object Gate = new();
    private static long _totalScans;
    private static long _decodedMethods;
    private static long _decodedInstructions;

    internal static long AnalysisCalls => Interlocked.Read(ref _totalScans);
    internal static long DecodedMethods => Interlocked.Read(ref _decodedMethods);
    internal static long DecodedInstructions => Interlocked.Read(ref _decodedInstructions);
    internal static int CachedMethodCount { get { lock (Gate) return Cache.Count; } }

    internal static ComponentEffectReport Analyze(Type type, ComponentEntryKind entry)
    {
        var trace = new Trace();
        Interlocked.Increment(ref _totalScans);
        var entries = EntryMethods(type, entry).ToArray();
        if (entries.Length == 0) trace.Incomplete = true;
        foreach (var method in entries) Visit(type, method, 0, method.Name, trace);
        if (trace.BudgetExceeded) trace.Evidence.Add(new(type.Name, "method budget exceeded", false));
        return new ComponentEffectReport(type, entry, trace.Flags, trace.Evidence, trace.Visited.Count, trace.Incomplete ? ComponentEffectCertainty.Incomplete : ComponentEffectCertainty.Exact);
    }

    internal static ComponentEffectReport AnalyzeMethod(MethodBase method)
    {
        var trace = new Trace();
        Visit(method.DeclaringType ?? typeof(object), method, 0, method.Name, trace);
        return new ComponentEffectReport(method.DeclaringType ?? typeof(object), ComponentEntryKind.Update, trace.Flags,
            trace.Evidence, trace.Visited.Count, trace.Incomplete ? ComponentEffectCertainty.Incomplete : ComponentEffectCertainty.Exact);
    }

    internal static bool TryCollectPersistedFields(
        Type rootCompType,
        MethodBase method,
        HashSet<MethodBase> visited,
        HashSet<(Module Module, int MetadataToken)> fields,
        int depth)
    {
        // Keep the established reconciliation contract: recursion is a completed branch, unknown serialization is a conservative fallback.
        if (depth > 4) return false;
        if (!visited.Add(method)) return true;
        byte[]? il;
        try { il = method.GetMethodBody()?.GetILAsByteArray(); }
        catch { return false; }
        if (il == null || il.Length == 0) return true;
        if (!TryDecode(il, out var decoded) || !decoded.Valid) return false;
        for (int i = 0; i < decoded.Items.Count; i++)
        {
            var instruction = decoded.Items[i];
            if (instruction.OpCode == IlOpCodes.Ldfld || instruction.OpCode == IlOpCodes.Ldflda || instruction.OpCode == IlOpCodes.Stfld)
            {
                if (!TryResolveMember(method, instruction.OperandToken, out var member)) return false;
                if (member is FieldInfo { IsStatic: false, DeclaringType: { } declaring } f &&
                    f.DeclaringType != typeof(Verse.ThingComp) && declaring.IsAssignableFrom(rootCompType))
                    fields.Add((f.Module, f.MetadataToken));
            }
            else if (instruction.OpCode == IlOpCodes.Call || instruction.OpCode == IlOpCodes.Callvirt)
            {
                if (!TryResolveMember(method, instruction.OperandToken, out var member)) return false;
                if (member is not MethodBase callee || callee.DeclaringType is not { } declaring) continue;
                if (declaring == typeof(Verse.ThingComp) || declaring == typeof(object)) continue;
                if (declaring.IsAssignableFrom(rootCompType) ||
                    (declaring.DeclaringType != null && declaring.DeclaringType.IsAssignableFrom(rootCompType)))
                {
                    if (!TryCollectPersistedFields(rootCompType, callee, visited, fields, depth + 1)) return false;
                }
                else if (!IsSafePassiveSerializer(declaring))
                {
                    foreach (var parameter in callee.GetParameters())
                    {
                        var type = parameter.ParameterType;
                        if (type.IsByRef) type = type.GetElementType()!;
                        if (type.IsAssignableFrom(rootCompType) || type == typeof(Verse.ThingComp) || type.FullName == "Verse.IExposable" || type == typeof(object)) return false;
                    }
                }
            }
        }
        return true;
    }

    private static bool IsSafePassiveSerializer(Type declaringType)
    {
        string ns = declaringType.Namespace ?? "";
        if (ns.StartsWith("System", StringComparison.Ordinal) || ns.StartsWith("UnityEngine", StringComparison.Ordinal)) return true;
        return declaringType.Name.StartsWith("Scribe", StringComparison.Ordinal) || declaringType.Name is "Log" or "GenText" or "BackCompatibility";
    }

    internal static IEnumerable<MethodBase> EntryMethods(Type type, ComponentEntryKind entry)    {
        string[] names = entry == ComponentEntryKind.Update
            ? new[] { "Update", "CompTick", "CompTickRare", "CompTickLong", "FrameUpdate", "MapComponentUpdate", "MapComponentDraw", "GameComponentUpdate", "WorldComponentUpdate" }
            : new[] { "OnGUI", "OnGui", "DrawOnGUI", "WindowUpdate", "MapComponentOnGUI", "GameComponentOnGUI", "WorldComponentOnGUI" };
        for (Type? current = type; current != null && current != typeof(object); current = current.BaseType)
        {
            foreach (var method in current.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (Array.IndexOf(names, method.Name) >= 0) yield return method;
        }
    }

    private static void Visit(Type contextType, MethodBase method, int depth, string path, Trace trace)
    {
        if (trace.Visited.Count >= MaxMethods)
        {
            trace.BudgetExceeded = true;
            trace.Flags |= ComponentEffectFlags.Unresolved;
            trace.Incomplete = true;
            return;
        }
        if (!trace.Visited.Add(method)) return;
        var identity = ComponentMethodIdentity.From(method);
        var flagsBefore = trace.Flags;
        lock (Gate)
        {
            if (Cache.TryGetValue(identity, out var cached))
            {
                trace.Flags |= cached.Flags;
                if ((cached.Flags & ComponentEffectFlags.Unresolved) != 0) trace.Incomplete = true;
                foreach (var evidence in cached.Evidence)
                    if (trace.Evidence.Count < 64) trace.Evidence.Add(evidence);
                return;
            }
        }
        var direct = new Trace();
        void Commit()
        {
            var completeEffect = direct.Flags | (trace.Flags & ~flagsBefore);
            trace.Flags |= completeEffect;
            if (direct.Incomplete) trace.Incomplete = true;
            foreach (var evidence in direct.Evidence)
                if (trace.Evidence.Count < 64) trace.Evidence.Add(evidence);
            lock (Gate)
            {
                if (Cache.Count >= MaxCachedMethods) Cache.Remove(Cache.Keys.First());
                Cache[identity] = new CachedEffect(completeEffect, direct.Evidence.ToArray());
            }
        }
        byte[]? il;
        try { il = method.GetMethodBody()?.GetILAsByteArray(); }
        catch (Exception ex)
        {
            Unknown(direct, path, "method body unavailable: " + ex.GetType().Name);
            Commit();
            return;
        }
        if (il == null) { Commit(); return; }
        if (!TryDecode(il, out var instructions) || !instructions.Valid)
        {
            Unknown(direct, path, instructions.Error);
            Commit();
            return;
        }
        Interlocked.Increment(ref _decodedMethods);
        Interlocked.Add(ref _decodedInstructions, instructions.Items.Count);
        foreach (var instruction in instructions.Items)
        {
            AspectCall(method, instruction, contextType, path, direct);
            if (instruction.OpCode == IlOpCodes.Call || instruction.OpCode == IlOpCodes.Callvirt)
            {
                if (!TryResolveMember(method, instruction.OperandToken, out var callMember))
                {
                    Unknown(direct, path, "unresolved call token");
                    continue;
                }
                if (callMember is not MethodBase callee) continue;
                if (callee == method)
                {
                    Unknown(direct, path + " -> " + callee.Name, "recursive call bounded");
                    continue;
                }
                if (!ShouldFollow(contextType, callee)) continue;
                if (callee.Module != method.Module)
                {
                    Unknown(direct, path + " -> " + callee.Name, "unreadable external helper");
                    continue;
                }
                if (callee.GetMethodBody() == null)
                {
                    Unknown(direct, path + " -> " + callee.Name, "abstract or dynamic dispatch cannot be resolved");
                    continue;
                }
                if (depth >= MaxDepth) Unknown(direct, path + " -> " + callee.Name, "call-depth budget exceeded");
                else if (trace.Visited.Contains(callee)) Unknown(direct, path + " -> " + callee.Name, "recursive call bounded");
                else
                {
                    Visit(contextType, callee, depth + 1, path + " -> " + callee.Name, trace);
                }
            }
            else if (instruction.OpCode == IlOpCodes.Ldftn &&
                TryResolveMember(method, instruction.OperandToken, out var delegatedMember) && delegatedMember is MethodBase delegated)
            {
                if (delegated.Module != method.Module || depth >= MaxDepth || trace.Visited.Contains(delegated))
                    Unknown(direct, path + " -> " + delegated.Name, "delegate target cannot be followed within budget");
                else Visit(contextType, delegated, depth + 1, path + " -> delegate " + delegated.Name, trace);
            }
        }
        Commit();
    }

    private static void AspectCall(MethodBase owner, ComponentIlInstruction instruction, Type contextType, string path, Trace trace)
    {
        // A delegate invocation is opaque unless its target was captured through ldftn/ldvirtftn.
        if (instruction.OpCode == IlOpCodes.Calli)
        {
            Unknown(trace, path, "dynamic calli cannot be traced");
            return;
        }
        if ((instruction.OpCode != IlOpCodes.Call && instruction.OpCode != IlOpCodes.Callvirt && instruction.OpCode != IlOpCodes.Newobj &&
            instruction.OpCode != IlOpCodes.Stfld && instruction.OpCode != IlOpCodes.Stsfld && instruction.OpCode != IlOpCodes.Ldftn && instruction.OpCode != IlOpCodes.Ldvirtftn)) return;
        if (!TryResolveMember(owner, instruction.OperandToken, out var member))
        {
            Unknown(trace, path, "cannot resolve field/method token with actual generic context");
            return;
        }
        if (member is FieldInfo field)
        {
            if (IsPresentationType(field.FieldType)) local(trace, path, ComponentEffectFlags.Display, field.Name + " presentation field");
            else if (field.IsStatic)
            {
                trace.Flags |= ComponentEffectFlags.WorldMutation;
                local(trace, path, 0, field.Name + " static write", true);
            }
            return;
        }
        if (member is not MethodBase callee) return;
        var type = callee.DeclaringType;
        string name = callee.Name;
        if (IsInput(type, name)) trace.Flags |= ComponentEffectFlags.InputRead;
        if (IsDisplay(type, name)) trace.Flags |= ComponentEffectFlags.Display;
        if (IsCollectionMutation(type, name))
        {
            trace.Flags |= ComponentEffectFlags.CollectionMutation;
            local(trace, path, 0, type!.Name + "." + name + " collection mutation");
        }
        if (IsWorldMutation(type, name))
        {
            trace.Flags |= ComponentEffectFlags.WorldMutation;
            local(trace, path, 0, type!.FullName + "." + name, true);
        }
        if (typeof(MulticastDelegate).IsAssignableFrom(type) && name == "Invoke")
            Unknown(trace, path, "delegate invocation without a resolvable target");
    }

    private static bool ShouldFollow(Type contextType, MethodBase method)
    {
        if (method.DeclaringType == null || method.DeclaringType == contextType) return true;
        return method.DeclaringType.IsAssignableFrom(contextType) || method.DeclaringType.Assembly == contextType.Assembly;
    }

    private static bool IsInput(Type? type, string name)
    {
        if (type == typeof(UnityEngine.Input) || type == typeof(UnityEngine.Event)) return true;
        if (type == typeof(Verse.Widgets) && name.StartsWith("Button", StringComparison.Ordinal)) return true;
        return name.StartsWith("GetKey", StringComparison.Ordinal) || name.StartsWith("GetMouse", StringComparison.Ordinal) ||
            name.StartsWith("GetInput", StringComparison.Ordinal) || name is "IsMouseOver" or "get_clicked" or "get_button";
    }

    private static bool IsDisplay(Type? type, string name)
    {
        if (type == null) return false;
        if ((type.Namespace?.StartsWith("UnityEngine", StringComparison.Ordinal) ?? false) &&
            type.Name is "GUI" or "GUILayout" or "GUIUtility") return true;
        if (typeof(Verse.Widgets).IsAssignableFrom(type) || typeof(Verse.GenUI).IsAssignableFrom(type)) return true;
        return (name.StartsWith("Draw", StringComparison.Ordinal) || name.StartsWith("Render", StringComparison.Ordinal)) &&
            !name.Contains("Damage", StringComparison.Ordinal);
    }

    private static bool IsCollectionMutation(Type? type, string name) =>
        type != null && name is "Clear" or "Add" or "AddRange" or "Remove" or "RemoveAt" or "RemoveAll" or "Insert" or "TryAdd" or "Enqueue" or "Dequeue" or "Push" or "Pop" or "set_Item";

    private static bool IsWorldMutation(Type? type, string name)
    {
        if (type == null) return false;
        if (type == typeof(Verse.GenSpawn) && name is "Spawn" or "SpawnMultipleCells") return true;
        if (type == typeof(Verse.Thing) && name is "Destroy" or "SpawnSetup" or "DeSpawn" or "SetFactionDirect") return true;
        if (type == typeof(Verse.Pawn) && name is "Kill" or "SpawnSetup" or "Destroy") return true;
        if (name is "AcceptUnit" or "AcceptThing" or "TryAcceptThing" or "AddHediff" or "TakeDamage" or "ApplyDamageStage" or "ConsumeFromMap")
            return type.Assembly != typeof(object).Assembly;
        return name is "set_CurrentMap" or "set_Position";
    }

    private static bool IsPresentationType(Type? type)
    {
        if (type == null) return false;
        string name = type.Name;
        return type.IsValueType || name is "Material" or "Mesh" or "Texture" or "Graphic" or "SoundDef" or "Font";
    }

    private static void Unknown(Trace trace, string path, string detail)
    {
        trace.Flags |= ComponentEffectFlags.Unresolved;
        trace.Incomplete = true;
        Add(trace, path, detail);
    }

    private static void local(Trace trace, string path, ComponentEffectFlags flags, string detail, bool write = false)
    {
        trace.Flags |= flags;
        Add(trace, path, detail, write);
    }
    private static void Add(Trace trace, string path, string detail, bool write = false)
    {
        if (trace.Evidence.Count < 64) trace.Evidence.Add(new(path, detail, write));
    }
    internal static void ResetForTests()
    {
        lock (Gate) Cache.Clear();
        Interlocked.Exchange(ref _totalScans, 0);
        Interlocked.Exchange(ref _decodedMethods, 0);
        Interlocked.Exchange(ref _decodedInstructions, 0);
    }

    private static Dictionary<(int, int), OpCode> BuildOpTable()
    {
        var table = new Dictionary<(int, int), OpCode>();
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (f.GetValue(null) is not OpCode op) continue;
            ushort value = unchecked((ushort)op.Value);
            if (value == 0xFE) continue;
            table[(value >> 8 == 0xFE ? 2 : 1, value & 0xff)] = op;
        }
        return table;
    }

    private readonly record struct DecodedIl(List<ComponentIlInstruction> Items, bool Valid, string Error);
    internal static (bool IsValid, string Error) DecodeForTests(byte[] bytes)
    {
        TryDecode(bytes, out var decoded);
        return (decoded.Valid, decoded.Error);
    }

    private static bool TryDecode(byte[] bytes, out DecodedIl result)
    {
        var list = new List<ComponentIlInstruction>();
        for (int pos = 0; pos < bytes.Length;)
        {
            int start = pos;
            int prefix = bytes[pos++], size;
            bool wide = prefix == 0xFE;
            if (wide)
            {
                if (pos >= bytes.Length) { result = new(list, false, "truncated opcode"); return false; }
                size = bytes[pos++];
            }
            else size = prefix;
            if (!OpcodeTable.TryGetValue((wide ? 2 : 1, size), out var op))
            {
                result = new(list, false, "unknown opcode");
                return false;
            }
            int operand = op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineI or OperandType.ShortInlineBrTarget or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.ShortInlineR or OperandType.InlineBrTarget or OperandType.InlineI or OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok or OperandType.InlineType or OperandType.InlineMethod or OperandType.InlineField => 4,
                OperandType.InlineSwitch => -1,
                _ => -2,
            };
            if (operand == -1)
            {
                if (!CanRead(bytes, pos, 4)) { result = new(list, false, "truncated switch"); return false; }
                int count = BitConverter.ToInt32(bytes, pos);
                if (count < 0 || count > int.MaxValue / 4 || !CanRead(bytes, pos + 4, count * 4)) { result = new(list, false, "malformed switch"); return false; }
                list.Add(new(start, op, 0));
                pos += 4 + count * 4;
            }
            else if (operand < 0 || !CanRead(bytes, pos, operand))
            {
                result = new(list, false, "truncated operand");
                return false;
            }
            else
            {
                list.Add(new(start, op, operand == 4 ? BitConverter.ToInt32(bytes, pos) : 0));
                pos += operand;
            }
        }
        result = new(list, true, "");
        return true;
    }

    private static bool CanRead(byte[] data, int pos, int count) => pos >= 0 && count >= 0 && pos <= data.Length - count;
    private static bool TryResolveMember(MethodBase owner, int token, out MemberInfo member)
    {
        try
        {
            Type[]? typeArgs = owner.DeclaringType?.IsGenericType == true ? owner.DeclaringType.GetGenericArguments() : null;
            Type[]? methodArgs = owner.IsGenericMethod ? owner.GetGenericArguments() : null;
            member = owner.Module.ResolveMember(token, typeArgs, methodArgs)!;
            return member != null;
        }
        catch
        {
            member = null!;
            return false;
        }
    }

    private sealed class Trace
    {
        internal readonly HashSet<MethodBase> Visited = new();
        internal readonly List<ComponentEffectEvidence> Evidence = new();
        internal ComponentEffectFlags Flags;
        internal bool Incomplete;
        internal bool BudgetExceeded;
    }
}

internal sealed record ComponentEffectReport(
    Type Type,
    ComponentEntryKind Entry,
    ComponentEffectFlags Flags,
    IReadOnlyList<ComponentEffectEvidence> Evidence,
    int MethodsVisited,
    ComponentEffectCertainty Certainty)
{
    internal bool Has(ComponentEffectFlags flags) => (Flags & flags) != 0;
}
