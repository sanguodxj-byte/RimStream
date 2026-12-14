using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

// Read ECMA-335 tables, never load Workshop assemblies into the test process.
if (args.Length != 3) throw new ArgumentException("Expected DLL list JSON, Assembly-CSharp.dll and output JSON");
var files = JsonSerializer.Deserialize<string[]>(File.ReadAllText(args[0]))!;
var index = new Dictionary<(string, string), List<Node>>();
var rows = new List<Node>();
var errors = new List<string>();
var modules = new Dictionary<string,string>();
foreach (var file in files.Prepend(args[1]))
{
    try
    {
        using var stream = File.OpenRead(file);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        string asm = md.GetString(md.GetAssemblyDefinition().Name);
        string module = md.GetGuid(md.GetModuleDefinition().Mvid).ToString();
        modules[file] = module;
        string Full(StringHandle ns, StringHandle name) =>
            ns.IsNil ? md.GetString(name) : md.GetString(ns) + "." + md.GetString(name);
        string Name(TypeDefinitionHandle h)
        {
            var def = md.GetTypeDefinition(h);
            return def.IsNested ? Name(def.GetDeclaringType()) + "+" + md.GetString(def.Name) : Full(def.Namespace, def.Name);
        }
        (string, string) Key(EntityHandle h)
        {
            if (h.IsNil) return ("", "");
            if (h.Kind == HandleKind.TypeDefinition) return (asm, Name((TypeDefinitionHandle)h));
            if (h.Kind != HandleKind.TypeReference) return ("", "");
            var r = md.GetTypeReference((TypeReferenceHandle)h);
            var scope = r.ResolutionScope;
            if (scope.Kind == HandleKind.TypeReference)
            {
                var (owner, parent) = Key(scope);
                return (owner, parent + "+" + md.GetString(r.Name));
            }
            return (scope.Kind == HandleKind.AssemblyReference ?
                md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)scope).Name) : asm, Full(r.Namespace,r.Name));
        }
        bool Patch(CustomAttributeHandleCollection attributes)
        {
            foreach (var attr in attributes)
            {
                var ctor = md.GetCustomAttribute(attr).Constructor;
                if (ctor.Kind == HandleKind.MemberReference &&
                    Key(md.GetMemberReference((MemberReferenceHandle)ctor).Parent).Item2 == "HarmonyLib.HarmonyPatch") return true;
            }
            return false;
        }
        foreach (var h in md.TypeDefinitions)
        {
            var t = md.GetTypeDefinition(h);
            string name = Name(h);
            bool patch = file != args[1] && Patch(t.GetCustomAttributes());
            var methods = new HashSet<string>();
            foreach (var m in t.GetMethods())
            {
                var method = md.GetMethodDefinition(m);
                if (file != args[1] && !patch) patch = Patch(method.GetCustomAttributes());
                if ((method.Attributes & (MethodAttributes.Virtual | MethodAttributes.NewSlot)) == MethodAttributes.Virtual)
                    methods.Add(md.GetString(method.Name));
            }
            var node = new Node(file, module, name, Key(t.BaseType), methods, patch,
                (t.Attributes & TypeAttributes.Abstract) == 0 && t.GetGenericParameters().Count == 0);
            if (!index.TryGetValue((asm,name), out var bucket)) index[(asm,name)] = bucket = [];
            bucket.Add(node);
            if (file != args[1]) rows.Add(node);
        }
    }
    catch (Exception e) when (e is BadImageFormatException or IOException or UnauthorizedAccessException)
    {
        if (file == args[1]) throw;
        errors.Add(file + " | " + e.Message);
    }
}
var roots = new HashSet<string> {
    "Verse.GameComponent","Verse.MapComponent","RimWorld.Planet.WorldComponent","Verse.ThingComp",
    "Verse.HediffComp","RimWorld.AbilityComp","Verse.Gene","Verse.Hediff","RimWorld.Ability",
    "Verse.Command_Toggle","Verse.Command_Target","Verse.Command_VerbTarget","Verse.Command",
    "Verse.Designator","RimWorld.ITab","Verse.Window","RimWorld.FloatMenuOptionProvider",
    "Verse.Gizmo","Verse.Thing","RimWorld.MainTabWindow","RimWorld.Planet.WorldObjectComp"
};
var results = new List<object>();
foreach (var n in rows)
{
    var seen = new HashSet<(string,string)>();
    var methods = new HashSet<string>(n.Methods);
    var key = n.Parent;
    string? root = null;
    while (n.Concrete && seen.Add(key))
    {
        if (key.Item1 == "Assembly-CSharp" && roots.Contains(key.Item2)) { root = key.Item2.Split('.').Last(); break; }
        if (!index.TryGetValue(key, out var bucket)) break;
        var parent = bucket.Count == 1 ? bucket[0] : bucket.Find(b=>b.File==n.File);
        if (parent == null && bucket.All(b => b.Module == bucket[0].Module)) parent = bucket[0];
        if (parent == null) break;
        if (parent.File != args[1]) methods.UnionWith(parent.Methods);
        key = parent.Parent;
    }
    if (root == null && !n.Patch) continue;
    results.Add(new { file=n.File, module=n.Module, type=n.Name, root, patch=n.Patch, methods=methods.Order().ToArray() });
}
File.WriteAllText(args[2], JsonSerializer.Serialize(new { results, errors, modules }));
record Node(string File, string Module, string Name, (string,string) Parent, HashSet<string> Methods, bool Patch, bool Concrete);
