using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
static class E {
 const BindingFlags Stat=BindingFlags.NonPublic|BindingFlags.Static;
 const string Pin="510A667A7E810CAA4527711FD21BF009DE362ED28CE4C46D27E7CD160523AD5F";
 static void Need(bool ok,string why){if(!ok)throw new InvalidOperationException(why);}
 static string Sha(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
 static int Main(string[] args){
   string dll=Path.GetFullPath(args[0]),root=Path.GetFullPath(args[1]),mode=args[2];
   Need(Sha(dll)==Pin,"wrong compiled subject");
   Need(Path.GetRelativePath(@"D:\rimmod\RimStream\qa\HaReadOnly\Frozen510A",root).StartsWith("case-",StringComparison.Ordinal)&&Directory.Exists(root),"not private non-game QA scratch");
   AssemblyLoadContext.Default.Resolving+=(c,n)=>{
     string game=@"D:\Steam\steamapps\common\RimWorld";
     string p=n.Name=="0Harmony"?@"D:\Steam\steamapps\workshop\content\294100\2009463077\1.7\Assemblies\0Harmony.dll":Path.Combine(game,n.Name+".dll");
     return File.Exists(p)?c.LoadFromAssemblyPath(p):null;
   };
   var a=AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
   var exp=a.GetType("RimStream.DiagnosticDraft.HaApprovedLocalExport",true)!;
   var pol=a.GetType("RimStream.DiagnosticDraft.HaPrivatePolicy",true)!;
   var optional=a.GetType("RimStream.NativePresentDraft.OptionalNativePresentLink",true)!;
   bool On()=>(bool)pol.GetProperty("TraceSelected",Stat)!.GetValue(null)!;
   bool Attached()=>(bool)optional.GetField("attached",Stat)!.GetValue(null)!;
   bool Active()=>exp.GetField("active",Stat)!.GetValue(null)!=null;
   bool Attempted()=>(bool)exp.GetField("attempted",Stat)!.GetValue(null)!;
   object? Call(string s,params object?[] data)=>exp.GetMethod(s,Stat)!.Invoke(null,data);
   bool Bool(string s,params object?[] data)=>(bool)Call(s,data)!;
   string Pr(string child)=>Path.Combine(root,child);
   (string,bool) Parse(params string[] input) {
      object?[] x={input,null};return ParseInternal(x);
   }
   (string,bool) ParseInternal(object?[] x) {bool ok=Bool("SaveFolderArgument",x);return ((string)x[1]!,ok);}
   string[] Before()=>Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).Cast<string>().Order().ToArray();
   var before=Before();
   var assertions=new Dictionary<string,bool>{["properFlagState"]=On()==(mode=="wrong-root"),["notAttachedAtStart"]=!Attached(),["noSessionAtStart"]=!Active()};
   if(!On()){
      Call("OnOriginalRootPass"); // missing flags: returns before game state or any install/file path
      assertions["defaultCallerHasNoOwnerOrWork"]=!Active()&&!Attempted();
   }else{
      // Both flags only evaluate the negative resolver, never the runtime callback or installer.
      object?[] state={"A",27481,null};assertions["qualifiedButNonApprovedScratchRootRejected"]=!Bool("TryResolve",state)&&state[2]==null;
   }
   assertions["spaceArgumentPreserved"]=Parse("test","-savedatafolder",Pr("space gap"))==(Pr("space gap"),true);
   assertions["equalsArgumentPreserved"]=Parse("test","-savedatafolder="+root)==(root,true);
   assertions["noArgRejected"]=!Parse("test","-anything").Item2;
   assertions["blankArgRejected"]=!Parse("test","-savedatafolder=").Item2;
   assertions["duplicateRejected"]=!Parse("test","-savedatafolder",root,"-savedatafolder="+root).Item2;
   assertions["nonEngineSeparatorRejected"]=!Parse("test","-savedatafolder:"+root).Item2;
   assertions["ordinaryDirectoryAcceptedAsTypeOnly"]=Bool("NoLinkedDirectories",Pr("real"));
   assertions["missingDirectoryRejected"]=!Bool("NoLinkedDirectories",Pr("missing"));
   assertions["normalFileAcceptedAsTypeOnly"]=Bool("OrdinaryFile",Pr("plain.txt"));
   assertions["realSingleLinkAcceptedAsTypeOnly"]=Inspect(Pr("plain.txt"));
   assertions["realHardLinkRejected"]=!Inspect(Pr("hardlink.txt"))&&!Inspect(Pr("hard-source.txt"));
   assertions["realJunctionDirectoryRejected"]=!Bool("NoLinkedDirectories",Pr("jump"))&&!Bool("NoLinkedDirectories",Path.Combine(Pr("jump"),"nested"));
   bool soft=File.Exists(Pr("softlink.txt"));
   if(soft)assertions["realFileSymlinkRejected"]=!Bool("OrdinaryFile",Pr("softlink.txt"));
   assertions["noExportOrRuntimeState"]=before.SequenceEqual(Before())&&!Active()&&!Attempted()&&!Attached();
   Need(assertions.Values.All(x=>x),string.Join(", ",assertions.Where(x=>!x.Value).Select(x=>x.Key)));
   Console.WriteLine(JsonSerializer.Serialize(new{sha=Pin,qa=Sha(typeof(E).Assembly.Location),mode,assertions,optionalFileSymlinkWasCreated=soft,
      realNative="NOT_RUN",realHostSending="NOT_WIRED",actualDualWindows="NOT_RUN",readyForCommands=false,
      boundary="No listener/Unity/Harmony installer/renderer, no approval marker, no game path touched; real filesystem object guards only in private QA scratch"},new JsonSerializerOptions{WriteIndented=true}));return 0;
   bool Inspect(string path){using(var f=File.OpenRead(path))return Bool("SingleLink",f.SafeFileHandle);}
 }
}
