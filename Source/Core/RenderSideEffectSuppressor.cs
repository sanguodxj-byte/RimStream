using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using HarmonyLib;
using RimCoop.Commands;
using RimWorld;
using Verse;

namespace RimCoop.Core;

/// <summary>
/// Engine-level static PE/IL analyzer (R613) that automatically discovers and suppresses
/// non-core mod render-driven static tick schedulers on Mirror Clients without mod-name hardcoding.
/// </summary>
public static class RenderSideEffectSuppressor
{
    private static readonly HashSet<MethodInfo> SuppressedRenderTickSchedulers = new();

    /// <summary>
    /// R613: Discovers and suppresses non-core mod static scheduler services that are triggered as
    /// side-effects of read-only grammar/log text rendering (<see cref="Verse.Grammar.GrammarResolver"/> /
    /// <see cref="LogEntry"/>) and enqueue follow-up simulation items into static collections drained only
    /// by <see cref="Pawn_InteractionsTracker"/> / <see cref="TickManager.DoSingleTick"/> (which are suppressed
    /// on Mirror Clients). Preserves all read-only grammar rules/constraints while preventing undrained
    /// client-side simulation queue accumulation and duplicate-reply errors.
    /// </summary>
    internal static List<MethodInfo> SuppressRenderDrivenTickSchedulers(
        Assembly? targetAssemblyOverride = null,
        bool dryRunForTest = false)
    {
        var discovered = new List<MethodInfo>();
        var runtimePatchesByAsm = CollectRuntimeRenderAndTickPatches(targetAssemblyOverride);
        Assembly[] assemblies = targetAssemblyOverride != null
            ? [targetAssemblyOverride]
            : AppDomain.CurrentDomain.GetAssemblies();

        for (int a = 0; a < assemblies.Length; a++)
        {
            Assembly asm = assemblies[a];
            if (asm == null || asm.IsDynamic)
                continue;
            if (targetAssemblyOverride == null && !IsNonCoreModAssembly(asm))
                continue;

            FileStream? peStream = null;
            PEReader? peReader = null;
            try
            {
                MetadataReader? metaReader = null;
                if (TryGetAssemblyLocation(asm, out string? loc))
                {
                    try
                    {
                        peStream = File.OpenRead(loc);
                        peReader = new PEReader(peStream);
                        if (peReader.HasMetadata)
                            metaReader = peReader.GetMetadataReader();
                    }
                    catch
                    {
                        peReader?.Dispose();
                        peStream?.Dispose();
                        peReader = null;
                        peStream = null;
                    }
                }

                metaReader ??= TryCreateMetadataReader(asm);
                if (metaReader == null)
                    continue;

                var staticCollectionFieldTokens = new HashSet<int>();
                foreach (var fdh in metaReader.FieldDefinitions)
                {
                    try
                    {
                        var fd = metaReader.GetFieldDefinition(fdh);
                        if ((fd.Attributes & FieldAttributes.Static) == 0)
                            continue;
                        string sigType = fd.DecodeSignature(MetadataTypeNameProvider.Instance, null);
                        if (IsCollectionTypeSignature(sigType))
                            staticCollectionFieldTokens.Add(MetadataTokens.GetToken(fdh));
                    }
                    catch
                    {
                    }
                }

                if (staticCollectionFieldTokens.Count == 0)
                    continue;

                var interactionConsumerTokens = new HashSet<int>();
                var tickConsumerTokens = new HashSet<int>();
                var renderPostfixTokens = new HashSet<int>();

                if (runtimePatchesByAsm.TryGetValue(asm, out var runtimeLists))
                {
                    AddMethodTokens(runtimeLists.InteractionConsumers, interactionConsumerTokens);
                    AddMethodTokens(runtimeLists.TickConsumers, tickConsumerTokens);
                    AddMethodTokens(runtimeLists.RenderPostfixes, renderPostfixTokens);
                }

                foreach (var tdh in metaReader.TypeDefinitions)
                {
                    var td = metaReader.GetTypeDefinition(tdh);
                    bool hasTypePatch = TryDecodeHarmonyAttributesFromHandles(
                        metaReader,
                        td.GetCustomAttributes(),
                        out Type? typeTarget,
                        out string? typeMethodName,
                        out _);

                    foreach (var mdh in td.GetMethods())
                    {
                        var md = metaReader.GetMethodDefinition(mdh);
                        if ((md.Attributes & MethodAttributes.Static) == 0)
                            continue;

                        string mName = metaReader.GetString(md.Name);
                        bool hasMethodPatch = TryDecodeHarmonyAttributesFromHandles(
                            metaReader,
                            md.GetCustomAttributes(),
                            out Type? methodTarget,
                            out string? methodTargetName,
                            out bool hasPostfixAttr);

                        if (!hasTypePatch && !hasMethodPatch)
                            continue;

                        bool isHarmonyEntry = hasMethodPatch ||
                                              hasPostfixAttr ||
                                              mName is "Prefix" or "Postfix" or "Transpiler" or "Finalizer";
                        if (!isHarmonyEntry)
                            continue;

                        Type? targetType = methodTarget ?? typeTarget;
                        string? targetMethodName = !string.IsNullOrEmpty(methodTargetName) ? methodTargetName : typeMethodName;
                        if (targetType == null)
                            continue;

                        int methodToken = MetadataTokens.GetToken(mdh);
                        if (targetType == typeof(Pawn_InteractionsTracker) &&
                            targetMethodName is "InteractionsTrackerTickInterval" or "InteractionsTrackerTick" or "TryInteractWith")
                        {
                            interactionConsumerTokens.Add(methodToken);
                        }
                        else if (targetType == typeof(TickManager) &&
                                 targetMethodName is "DoSingleTick" or "TickManagerUpdate")
                        {
                            tickConsumerTokens.Add(methodToken);
                        }
                        else if ((targetType == typeof(Verse.Grammar.GrammarResolver) || typeof(LogEntry).IsAssignableFrom(targetType)) &&
                                 (hasPostfixAttr || string.Equals(mName, "Postfix", StringComparison.Ordinal)))
                        {
                            try
                            {
                                MethodSignature<string> sig = md.DecodeSignature(MetadataTypeNameProvider.Instance, null);
                                if (string.Equals(sig.ReturnType, "Void", StringComparison.Ordinal) &&
                                    !sig.ParameterTypes.Any(static p => p.EndsWith("&", StringComparison.Ordinal)))
                                {
                                    renderPostfixTokens.Add(methodToken);
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                }

                if (interactionConsumerTokens.Count == 0 || renderPostfixTokens.Count == 0)
                    continue;

                var candidateCalleeTokens = new List<(int CalleeToken, TypeDefinitionHandle CallerType)>();
                var callBuf = new List<(OpCode Op, int MethodDefToken)>();
                foreach (int postfixToken in renderPostfixTokens)
                {
                    var postfixMdh = (MethodDefinitionHandle)MetadataTokens.EntityHandle(postfixToken);
                    var postfixMd = metaReader.GetMethodDefinition(postfixMdh);
                    byte[]? il = GetMethodIlBytes(asm, peReader, postfixMd, postfixToken);
                    callBuf.Clear();
                    ScanRawIlTokens(metaReader, il, null, callBuf, out _);
                    TypeDefinitionHandle callerTd = postfixMd.GetDeclaringType();
                    for (int i = 0; i < callBuf.Count; i++)
                    {
                        if (callBuf[i].Op == OpCodes.Call)
                            candidateCalleeTokens.Add((callBuf[i].MethodDefToken, callerTd));
                    }
                }

                if (candidateCalleeTokens.Count == 0)
                    continue;

                var tickDrainedFieldTokens = new HashSet<int>();
                CollectDrainedFieldTokensInSubgraph(asm, peReader, metaReader, interactionConsumerTokens, staticCollectionFieldTokens, maxDepth: 2, tickDrainedFieldTokens);
                CollectDrainedFieldTokensInSubgraph(asm, peReader, metaReader, tickConsumerTokens, staticCollectionFieldTokens, maxDepth: 2, tickDrainedFieldTokens);
                if (tickDrainedFieldTokens.Count == 0)
                    continue;

                for (int i = 0; i < candidateCalleeTokens.Count; i++)
                {
                    var (calleeToken, callerTypeHandle) = candidateCalleeTokens[i];
                    var calleeMdh = (MethodDefinitionHandle)MetadataTokens.EntityHandle(calleeToken);
                    var calleeMd = metaReader.GetMethodDefinition(calleeMdh);
                    if ((calleeMd.Attributes & MethodAttributes.Static) == 0 ||
                        calleeMd.GetDeclaringType() == callerTypeHandle)
                    {
                        continue;
                    }

                    MethodSignature<string> calleeSig;
                    try
                    {
                        calleeSig = calleeMd.DecodeSignature(MetadataTypeNameProvider.Instance, null);
                    }
                    catch
                    {
                        continue;
                    }

                    if (!string.Equals(calleeSig.ReturnType, "Void", StringComparison.Ordinal))
                        continue;

                    if (!SubgraphMutatesTickDrainedFieldTokens(asm, peReader, metaReader, calleeToken, tickDrainedFieldTokens))
                        continue;

                    MethodInfo? callee = ResolveFinalMethodInfo(asm, metaReader, calleeToken);
                    if (callee == null)
                        continue;

                    if (!discovered.Contains(callee))
                        discovered.Add(callee);

                    if (!dryRunForTest && SuppressedRenderTickSchedulers.Add(callee))
                    {
                        if (UniversalActionRelay.SuppressMirrorService(callee))
                        {
                            Log.Message($"[RimCoop.ModCompat] Suppressed render-driven tick scheduler on Mirror Client: {callee.DeclaringType?.FullName}.{callee.Name}");
                        }
                    }
                }
            }
            finally
            {
                peReader?.Dispose();
                peStream?.Dispose();
            }
        }

        return discovered;
    }

    private static bool IsNonCoreModAssembly(Assembly asm)
    {
        string? name = asm.GetName().Name;
        if (string.IsNullOrEmpty(name))
            return false;

        ReadOnlySpan<string> corePrefixes =
        [
            "System", "Microsoft", "mscorlib", "netstandard",
            "UnityEngine", "UnityStubs", "Waylith", "Brutal",
            "Assembly-CSharp", "RimWorld", "0Harmony", "RimCoop",
            "K4os", "NAudio", "Fmod", "PsdSharp", "ZstdSharp",
            "ISharpZipLib", "AssetsTools", "AssetRipper",
            "com.rlabrecque", "CommunityToolkit", "IndexRange", "OggVorbisEncoder"
        ];

        for (int i = 0; i < corePrefixes.Length; i++)
        {
            string p = corePrefixes[i];
            if (name.Equals(p, StringComparison.OrdinalIgnoreCase) ||
                (name.StartsWith(p, StringComparison.OrdinalIgnoreCase) &&
                 name.Length > p.Length &&
                 name[p.Length] is '.' or '_'))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryGetAssemblyLocation(Assembly asm, out string location)
    {
        location = string.Empty;
        try
        {
            string? loc = asm.Location;
            if (!string.IsNullOrEmpty(loc) && File.Exists(loc))
            {
                location = loc;
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    private static void AddMethodTokens(List<MethodInfo> methods, HashSet<int> outTokens)
    {
        for (int i = 0; i < methods.Count; i++)
        {
            try
            {
                int tok = methods[i].MetadataToken;
                if (((tok >> 24) & 0xFF) == 0x06)
                    outTokens.Add(tok);
            }
            catch
            {
            }
        }
    }

    private static bool IsCollectionTypeSignature(string? sigType) =>
        !string.IsNullOrEmpty(sigType) &&
        (sigType.EndsWith("[]", StringComparison.Ordinal) ||
         sigType.StartsWith("System.Collections.", StringComparison.Ordinal));

    private static byte[]? GetMethodIlBytes(Assembly asm, PEReader? peReader, MethodDefinition md, int methodToken)
    {
        if (peReader != null && md.RelativeVirtualAddress != 0)
        {
            try
            {
                return peReader.GetMethodBody(md.RelativeVirtualAddress).GetILBytes();
            }
            catch
            {
            }
        }

        try
        {
            return asm.ManifestModule.ResolveMethod(methodToken)?.GetMethodBody()?.GetILAsByteArray();
        }
        catch
        {
            return null;
        }
    }

    private static MethodInfo? ResolveFinalMethodInfo(Assembly asm, MetadataReader mr, int methodDefToken)
    {
        try
        {
            if (asm.ManifestModule.ResolveMethod(methodDefToken) is MethodInfo mi)
                return mi;
        }
        catch
        {
        }

        try
        {
            var md = mr.GetMethodDefinition((MethodDefinitionHandle)MetadataTokens.EntityHandle(methodDefToken));
            string fullTypeName = GetFullTypeDefName(mr, md.GetDeclaringType());
            string methodName = mr.GetString(md.Name);
            Type? dt = asm.GetType(fullTypeName, throwOnError: false);
            if (dt == null)
                return null;
            MethodInfo[] candidates = dt.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < candidates.Length; i++)
            {
                if (candidates[i].MetadataToken == methodDefToken ||
                    string.Equals(candidates[i].Name, methodName, StringComparison.Ordinal))
                {
                    return candidates[i];
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static string GetFullTypeDefName(MetadataReader mr, TypeDefinitionHandle tdh)
    {
        var td = mr.GetTypeDefinition(tdh);
        string name = mr.GetString(td.Name);
        if (td.IsNested)
            return $"{GetFullTypeDefName(mr, td.GetDeclaringType())}+{name}";
        string ns = mr.GetString(td.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    private static bool IsCollectionAddMemberRef(MetadataReader mr, MemberReferenceHandle mrh)
    {
        try
        {
            var mref = mr.GetMemberReference(mrh);
            string mName = mr.GetString(mref.Name);
            if (mName is not ("Add" or "AddRange" or "Insert" or "Enqueue" or "Push" or "TryAdd"))
                return false;

            string? parentSig = mref.Parent.Kind switch
            {
                HandleKind.TypeSpecification => mr.GetTypeSpecification((TypeSpecificationHandle)mref.Parent)
                    .DecodeSignature(MetadataTypeNameProvider.Instance, null),
                HandleKind.TypeReference => MetadataTypeNameProvider.Instance
                    .GetTypeFromReference(mr, (TypeReferenceHandle)mref.Parent, 0),
                HandleKind.TypeDefinition => MetadataTypeNameProvider.Instance
                    .GetTypeFromDefinition(mr, (TypeDefinitionHandle)mref.Parent, 0),
                _ => null
            };
            return IsCollectionTypeSignature(parentSig);
        }
        catch
        {
            return false;
        }
    }

    private static void ScanRawIlTokens(
        MetadataReader mr,
        byte[]? il,
        HashSet<int>? outFieldTokens,
        List<(OpCode Op, int MethodDefToken)>? outInternalCalls,
        out bool addsToCollection)
    {
        addsToCollection = false;
        if (il == null || il.Length == 0)
            return;

        int pos = 0;
        while (pos < il.Length)
        {
            OpCode op;
            byte b = il[pos++];
            if (b == 0xFE)
            {
                if (pos >= il.Length) break;
                op = TwoByteOpCodes[il[pos++]];
            }
            else
            {
                op = OneByteOpCodes[b];
            }

            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    pos += 1;
                    break;
                case OperandType.InlineVar:
                    pos += 2;
                    break;
                case OperandType.InlineField:
                    if (pos + 4 <= il.Length && outFieldTokens != null)
                    {
                        int tok = BitConverter.ToInt32(il, pos);
                        if (((tok >> 24) & 0xFF) == 0x04)
                            outFieldTokens.Add(tok);
                    }
                    pos += 4;
                    break;
                case OperandType.InlineMethod:
                    if (pos + 4 <= il.Length)
                    {
                        int tok = BitConverter.ToInt32(il, pos);
                        int table = (tok >> 24) & 0xFF;
                        if (table == 0x06)
                        {
                            outInternalCalls?.Add((op, tok));
                        }
                        else if (table == 0x2B)
                        {
                            try
                            {
                                var mspec = mr.GetMethodSpecification((MethodSpecificationHandle)MetadataTokens.EntityHandle(tok));
                                if (mspec.Method.Kind == HandleKind.MethodDefinition)
                                {
                                    outInternalCalls?.Add((op, MetadataTokens.GetToken(mspec.Method)));
                                }
                                else if (mspec.Method.Kind == HandleKind.MemberReference &&
                                         (op == OpCodes.Call || op == OpCodes.Callvirt) &&
                                         IsCollectionAddMemberRef(mr, (MemberReferenceHandle)mspec.Method))
                                {
                                    addsToCollection = true;
                                }
                            }
                            catch
                            {
                            }
                        }
                        else if (table == 0x0A &&
                                 (op == OpCodes.Call || op == OpCodes.Callvirt) &&
                                 IsCollectionAddMemberRef(mr, (MemberReferenceHandle)MetadataTokens.EntityHandle(tok)))
                        {
                            addsToCollection = true;
                        }
                    }
                    pos += 4;
                    break;
                case OperandType.InlineBrTarget:
                case OperandType.InlineI:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                case OperandType.ShortInlineR:
                    pos += 4;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    pos += 8;
                    break;
                case OperandType.InlineSwitch:
                    if (pos + 4 > il.Length) return;
                    int count = BitConverter.ToInt32(il, pos);
                    pos += 4 + (count > 0 ? count * 4 : 0);
                    break;
                default:
                    return;
            }
        }
    }

    private static void CollectDrainedFieldTokensInSubgraph(
        Assembly asm,
        PEReader? peReader,
        MetadataReader mr,
        HashSet<int> roots,
        HashSet<int> staticCollectionFieldTokens,
        int maxDepth,
        HashSet<int> result)
    {
        var visited = new HashSet<int>();
        var queue = new Queue<(int Token, int Depth)>();
        foreach (int root in roots)
        {
            if (visited.Add(root))
                queue.Enqueue((root, 0));
        }

        var fields = new HashSet<int>();
        var calls = new List<(OpCode Op, int MethodDefToken)>();
        while (queue.Count > 0 && visited.Count < 128)
        {
            var (curTok, depth) = queue.Dequeue();
            MethodDefinition md;
            try
            {
                md = mr.GetMethodDefinition((MethodDefinitionHandle)MetadataTokens.EntityHandle(curTok));
            }
            catch
            {
                continue;
            }

            fields.Clear();
            calls.Clear();
            byte[]? il = GetMethodIlBytes(asm, peReader, md, curTok);
            ScanRawIlTokens(mr, il, fields, calls, out _);

            foreach (int fTok in fields)
            {
                if (staticCollectionFieldTokens.Contains(fTok))
                    result.Add(fTok);
            }

            if (depth < maxDepth)
            {
                for (int i = 0; i < calls.Count; i++)
                {
                    var (op, nextTok) = calls[i];
                    if ((op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj) &&
                        visited.Add(nextTok))
                    {
                        queue.Enqueue((nextTok, depth + 1));
                    }
                }
            }
        }
    }

    private static bool SubgraphMutatesTickDrainedFieldTokens(
        Assembly asm,
        PEReader? peReader,
        MetadataReader mr,
        int rootToken,
        HashSet<int> tickDrainedFieldTokens)
    {
        bool touchesDrainedField = false;
        bool addsToCollection = false;
        var visited = new HashSet<int> { rootToken };
        var queue = new Queue<(int Token, int Depth)>();
        queue.Enqueue((rootToken, 0));

        var fields = new HashSet<int>();
        var calls = new List<(OpCode Op, int MethodDefToken)>();
        while (queue.Count > 0 && visited.Count < 128)
        {
            var (curTok, depth) = queue.Dequeue();
            MethodDefinition md;
            try
            {
                md = mr.GetMethodDefinition((MethodDefinitionHandle)MetadataTokens.EntityHandle(curTok));
            }
            catch
            {
                continue;
            }

            fields.Clear();
            calls.Clear();
            byte[]? il = GetMethodIlBytes(asm, peReader, md, curTok);
            ScanRawIlTokens(mr, il, fields, calls, out bool methodAdds);
            if (methodAdds)
                addsToCollection = true;

            foreach (int fTok in fields)
            {
                if (tickDrainedFieldTokens.Contains(fTok))
                    touchesDrainedField = true;
            }

            if (touchesDrainedField && addsToCollection)
                return true;

            if (depth < 3)
            {
                for (int i = 0; i < calls.Count; i++)
                {
                    var (op, nextTok) = calls[i];
                    if ((op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj) &&
                        visited.Add(nextTok))
                    {
                        queue.Enqueue((nextTok, depth + 1));
                    }
                }
            }
        }

        return touchesDrainedField && addsToCollection;
    }

    private static Dictionary<Assembly, (List<MethodInfo> InteractionConsumers, List<MethodInfo> TickConsumers, List<MethodInfo> RenderPostfixes)>
        CollectRuntimeRenderAndTickPatches(Assembly? filterAsm)
    {
        var result = new Dictionary<Assembly, (List<MethodInfo> InteractionConsumers, List<MethodInfo> TickConsumers, List<MethodInfo> RenderPostfixes)>();

        static (List<MethodInfo> InteractionConsumers, List<MethodInfo> TickConsumers, List<MethodInfo> RenderPostfixes) GetBucket(
            Dictionary<Assembly, (List<MethodInfo>, List<MethodInfo>, List<MethodInfo>)> map,
            Assembly a)
        {
            if (!map.TryGetValue(a, out var b))
            {
                b = (new List<MethodInfo>(), new List<MethodInfo>(), new List<MethodInfo>());
                map[a] = b;
            }
            return b;
        }

        void CollectConsumers(Type type, string methodName, bool isInteraction)
        {
            MethodInfo? target;
            try
            {
                target = AccessTools.Method(type, methodName);
            }
            catch
            {
                return;
            }
            if (target == null) return;
            Patches? info;
            try
            {
                info = Harmony.GetPatchInfo(target);
            }
            catch
            {
                return;
            }
            if (info == null) return;
            foreach (var patch in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers))
            {
                var pm = patch?.PatchMethod;
                var ownerAsm = pm?.DeclaringType?.Assembly;
                if (pm == null || ownerAsm == null) continue;
                if (filterAsm != null && ownerAsm != filterAsm) continue;
                if (filterAsm == null && !IsNonCoreModAssembly(ownerAsm)) continue;
                var bucket = GetBucket(result, ownerAsm);
                var list = isInteraction ? bucket.InteractionConsumers : bucket.TickConsumers;
                if (!list.Contains(pm))
                    list.Add(pm);
            }
        }

        void CollectRenderPostfixes(Type type, string methodName)
        {
            MethodInfo[] methods;
            try
            {
                methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            }
            catch
            {
                return;
            }
            for (int i = 0; i < methods.Length; i++)
            {
                if (!string.Equals(methods[i].Name, methodName, StringComparison.Ordinal))
                    continue;
                Patches? info;
                try
                {
                    info = Harmony.GetPatchInfo(methods[i]);
                }
                catch
                {
                    continue;
                }
                if (info == null) continue;
                foreach (var patch in info.Postfixes)
                {
                    var pm = patch?.PatchMethod;
                    var ownerAsm = pm?.DeclaringType?.Assembly;
                    if (pm == null || ownerAsm == null) continue;
                    if (filterAsm != null && ownerAsm != filterAsm) continue;
                    if (filterAsm == null && !IsNonCoreModAssembly(ownerAsm)) continue;
                    var bucket = GetBucket(result, ownerAsm);
                    if (!bucket.RenderPostfixes.Contains(pm))
                        bucket.RenderPostfixes.Add(pm);
                }
            }
        }

        CollectConsumers(typeof(Pawn_InteractionsTracker), "InteractionsTrackerTickInterval", isInteraction: true);
        CollectConsumers(typeof(Pawn_InteractionsTracker), "InteractionsTrackerTick", isInteraction: true);
        CollectConsumers(typeof(Pawn_InteractionsTracker), "TryInteractWith", isInteraction: true);
        CollectConsumers(typeof(TickManager), "DoSingleTick", isInteraction: false);
        CollectConsumers(typeof(TickManager), "TickManagerUpdate", isInteraction: false);
        CollectRenderPostfixes(typeof(Verse.Grammar.GrammarResolver), "TryResolveRecursive");
        CollectRenderPostfixes(typeof(Verse.Grammar.GrammarResolver), "Resolve");
        CollectRenderPostfixes(typeof(Verse.Grammar.GrammarResolver), "ResolveUnsafe");
        CollectRenderPostfixes(typeof(LogEntry), "ToGameStringFromPOV");
        CollectRenderPostfixes(typeof(PlayLogEntry_Interaction), "ToGameStringFromPOV_Worker");

        return result;
    }

    private static unsafe MetadataReader? TryCreateMetadataReader(Assembly asm)
    {
        try
        {
            if (asm.TryGetRawMetadata(out byte* blob, out int length) && blob != null && length > 0)
                return new MetadataReader(blob, length);
        }
        catch
        {
        }
        return null;
    }

    private sealed class MetadataTypeNameProvider : ICustomAttributeTypeProvider<string>, ISignatureTypeProvider<string, object?>
    {
        public static readonly MetadataTypeNameProvider Instance = new();

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSystemType() => "System.Type";
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPinnedType(string elementType) => elementType;
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[]";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
        public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments) => genericType;
        public string GetGenericMethodParameter(object? genericContext, int index) => $"!!{index}";
        public string GetGenericTypeParameter(object? genericContext, int index) => $"!{index}";
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var td = reader.GetTypeDefinition(handle);
            string ns = reader.GetString(td.Namespace);
            string name = reader.GetString(td.Name);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var tr = reader.GetTypeReference(handle);
            string ns = reader.GetString(tr.Namespace);
            string name = reader.GetString(tr.Name);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }

        public string GetTypeFromSerializedName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;
            int comma = name.IndexOf(',');
            return (comma >= 0 ? name[..comma] : name).Trim();
        }

        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;
        public bool IsSystemType(string type) => string.Equals(type, "System.Type", StringComparison.Ordinal);
    }

    private static bool TryDecodeHarmonyPatchBlobStrings(
        MetadataReader metaReader,
        CustomAttribute attr,
        ref string? targetTypeName,
        ref string? targetMethodName)
    {
        try
        {
            var decoded = attr.DecodeValue(MetadataTypeNameProvider.Instance);
            var fixedArgs = decoded.FixedArguments;
            if (fixedArgs.Length >= 2 &&
                fixedArgs[0].Type == "String" && fixedArgs[0].Value is string twoStrType &&
                fixedArgs[1].Type == "String" && fixedArgs[1].Value is string twoStrMethod)
            {
                targetTypeName ??= twoStrType;
                if (string.IsNullOrEmpty(targetMethodName))
                    targetMethodName = twoStrMethod;
            }
            else
            {
                for (int i = 0; i < fixedArgs.Length; i++)
                {
                    if (fixedArgs[i].Type == "System.Type" && fixedArgs[i].Value is string tStr && !string.IsNullOrEmpty(tStr))
                        targetTypeName ??= tStr;
                    else if (fixedArgs[i].Type == "String" && fixedArgs[i].Value is string mStr && !string.IsNullOrEmpty(mStr) && string.IsNullOrEmpty(targetMethodName))
                        targetMethodName = mStr;
                }
            }

            var namedArgs = decoded.NamedArguments;
            for (int i = 0; i < namedArgs.Length; i++)
            {
                if (namedArgs[i].Name is "declaringType" or "typeName" && namedArgs[i].Value is string nt && !string.IsNullOrEmpty(nt))
                    targetTypeName ??= nt;
                else if (namedArgs[i].Name == "methodName" && namedArgs[i].Value is string nm && !string.IsNullOrEmpty(nm))
                    targetMethodName ??= nm;
            }
            if (!string.IsNullOrEmpty(targetTypeName))
                return true;
        }
        catch
        {
        }

        try
        {
            var br = metaReader.GetBlobReader(attr.Value);
            if (br.Length < 4 || br.ReadUInt16() != 0x0001)
                return false;

            string? s1 = br.RemainingBytes > 2 ? br.ReadSerializedString() : null;
            string? s2 = br.RemainingBytes > 2 ? br.ReadSerializedString() : null;
            if (!string.IsNullOrEmpty(s1))
            {
                int comma = s1.IndexOf(',');
                string cleaned1 = (comma >= 0 ? s1[..comma] : s1).Trim();
                if (comma >= 0 || cleaned1.Contains('.'))
                    targetTypeName ??= cleaned1;
                else if (string.IsNullOrEmpty(targetMethodName))
                    targetMethodName = cleaned1;
            }
            if (!string.IsNullOrEmpty(s2) && string.IsNullOrEmpty(targetMethodName))
                targetMethodName = s2.Trim();

            return !string.IsNullOrEmpty(targetTypeName) || !string.IsNullOrEmpty(targetMethodName);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDecodeHarmonyAttributesFromHandles(
        MetadataReader metaReader,
        CustomAttributeHandleCollection attrHandles,
        out Type? targetType,
        out string? targetMethodName,
        out bool hasPostfixAttr)
    {
        targetType = null;
        targetMethodName = null;
        hasPostfixAttr = false;
        bool anyHarmonyAttr = false;
        string? targetTypeName = null;

        foreach (var attrHandle in attrHandles)
        {
            var attr = metaReader.GetCustomAttribute(attrHandle);
            string? attrTypeName = GetCustomAttributeTypeName(metaReader, attr.Constructor);
            if (attrTypeName is "HarmonyPostfix" or "HarmonyPostfixAttribute")
            {
                hasPostfixAttr = true;
                anyHarmonyAttr = true;
                continue;
            }
            if (attrTypeName is "HarmonyPrefix" or "HarmonyPrefixAttribute" or "HarmonyTranspiler" or "HarmonyFinalizer")
            {
                anyHarmonyAttr = true;
                continue;
            }
            if (attrTypeName is not ("HarmonyPatch" or "HarmonyPatchAttribute"))
                continue;

            anyHarmonyAttr = true;
            _ = TryDecodeHarmonyPatchBlobStrings(metaReader, attr, ref targetTypeName, ref targetMethodName);
        }

        if (!string.IsNullOrEmpty(targetTypeName))
            targetType = ResolveCoreTargetType(targetTypeName);
        return anyHarmonyAttr;
    }

    private static Type? ResolveCoreTargetType(string? fullTypeName)
    {
        if (string.IsNullOrEmpty(fullTypeName))
            return null;
        return typeof(Pawn_InteractionsTracker).Assembly.GetType(fullTypeName, throwOnError: false)
               ?? AccessTools.TypeByName(fullTypeName);
    }

    private static string? GetCustomAttributeTypeName(MetadataReader reader, EntityHandle ctorHandle)
    {
        if (ctorHandle.Kind == HandleKind.MemberReference)
        {
            var mr = reader.GetMemberReference((MemberReferenceHandle)ctorHandle);
            if (mr.Parent.Kind == HandleKind.TypeReference)
                return reader.GetString(reader.GetTypeReference((TypeReferenceHandle)mr.Parent).Name);
            if (mr.Parent.Kind == HandleKind.TypeDefinition)
                return reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)mr.Parent).Name);
        }
        else if (ctorHandle.Kind == HandleKind.MethodDefinition)
        {
            var md = reader.GetMethodDefinition((MethodDefinitionHandle)ctorHandle);
            return reader.GetString(reader.GetTypeDefinition(md.GetDeclaringType()).Name);
        }
        return null;
    }

    private static readonly OpCode[] OneByteOpCodes = BuildOpCodeTable(twoByte: false);
    private static readonly OpCode[] TwoByteOpCodes = BuildOpCodeTable(twoByte: true);

    private static OpCode[] BuildOpCodeTable(bool twoByte)
    {
        var table = new OpCode[256];
        var fields = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static);
        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i].GetValue(null) is not OpCode op)
                continue;
            ushort val = (ushort)op.Value;
            if (!twoByte && val < 0x100)
                table[val] = op;
            else if (twoByte && (val & 0xFF00) == 0xFE00)
                table[val & 0xFF] = op;
        }
        return table;
    }
}
