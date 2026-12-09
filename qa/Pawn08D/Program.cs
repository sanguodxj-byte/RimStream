using System.Reflection;using System.Runtime.CompilerServices;using System.Runtime.Loader;using RimStream.Viewports;using RimWorld;using Verse;using Unity.Collections;using UnityEngine;
class Program
{
 static int Main(){AssemblyLoadContext.Default.Resolving+=(ctx,n)=>{string f=Path.Combine(@"D:\Steam\steamapps\common\RimWorld",n.Name+".dll");return File.Exists(f)?ctx.LoadFromAssemblyPath(f):null;};return Run();}
 static T Blank<T>() where T:class=>(T)RuntimeHelpers.GetUninitializedObject(typeof(T));
 static void Put(object o,Type t,string k,object x)=>t.GetField(k,BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public)!.SetValue(o,x);
 static T Get<T>(object o,Type t,string k)=>(T)t.GetField(k,BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public)!.GetValue(o)!;
 [MethodImpl(MethodImplOptions.NoInlining)]static int Run()
 {
 using var zip=Waylith.Assets.AssetPack.TryOpen(@"D:\Steam\steamapps\common\RimWorld\Assets.zip")!;Waylith.Rendering.ShaderSourceLoader.UseAssetPack(zip);
  string resourceRoot=@"D:\Steam\steamapps\common\RimWorld";
 Waylith.Assets.ContentPack.Use(zip,resourceRoot,zip.ContentHashes);
  string fixturePath=@"D:\rimmod\RimStream\qa\Pawn08D\model-fixture";
 Directory.CreateDirectory(Path.Combine(fixturePath,"Config"));
 File.WriteAllText(Path.Combine(fixturePath,"Config","ModsConfig.xml"),"<ModsConfigData><version>1.7.5028</version><activeMods/><knownExpansions/></ModsConfigData>");
 void Static(Type t,string key,object val)=>t.GetField(key,BindingFlags.Static|BindingFlags.NonPublic)!.SetValue(null,val);
 Static(typeof(GenFilePaths),"saveDataPath",fixturePath);Static(typeof(GenFilePaths),"modsFolderPath",fixturePath);Static(typeof(GenFilePaths),"officialModsFolderPath",fixturePath);
 Static(typeof(Prefs),"data",Blank<PrefsData>());Static(typeof(ModLister),"mods",new List<ModMetaData>());Static(typeof(ModLister),"modListBuilt",true);
 var installedDir=Path.Combine(resourceRoot,"Data/Core/Defs");
 var treeFile=System.Xml.Linq.XDocument.Load(Path.Combine(installedDir,"PawnRenderTreeDefs/PawnRenderTreeDefs.xml"));
 var treeDef=treeFile.Root!.Elements().Single(t=>(string?)t.Element("defName")=="Humanlike");
 float Base(string tag){var e=treeDef.Descendants().Single(x=>(string?)x.Element("tagDef")==tag);return float.Parse((string?)e.Element("baseLayer")??"0",System.Globalization.CultureInfo.InvariantCulture);}
 var appFile=System.Xml.Linq.XDocument.Load(Path.Combine(installedDir,"ThingDefs_Misc/Apparel_Various.xml"));
 var shirtXml=appFile.Root!.Elements().Single(e=>(string?)e.Element("defName")=="Apparel_CollarShirt");
 var app=shirtXml.Element("apparel")!;var asset=(string)app.Element("wornGraphicPath")!;
 if((string?)app.Element("layers")?.Element("li")!="OnSkin")throw new Exception("unexpected installed layer");
 var shirtDef=new ThingDef{defName=(string)shirtXml.Element("defName")!,apparel=new ApparelProperties{wornGraphicPath=asset,layers=new(){new ApparelLayerDef{defName="OnSkin"}}}};
 var refs=new List<(string Key, UnityEngine.Texture2D Texture)>();
 foreach(var key in new[]{"Resources/Textures/Things/Pawn/Humanlike/Bodies/Naked_Male_south.png","Resources/Textures/Things/Pawn/Humanlike/Heads/Male/Male_Average_Normal_south.png","Resources/Textures/"+asset+"_Male_south.png","Resources/Textures/Things/Pawn/Humanlike/Bodies/Naked_Thin_south.png","Resources/Textures/Things/Pawn/Humanlike/Heads/Male/Male_Narrow_Pointy_south.png"})
 {
     var path=Path.Combine(resourceRoot,key);
     var tex=Waylith.Rendering.Texture2D.LoadFromFile(path);
     Console.WriteLine($"TEX {key} {tex.Name} {tex.width}x{tex.height} from={tex.SourcePath} data={tex.EnsureCpuData()?.Levels.FirstOrDefault()?.Length}");
     if(tex.width<16||tex.height<16||!string.Equals(tex.SourcePath,Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase))throw new Exception("native asset load returned a placeholder or unbound path");
     var wrapper=(UnityEngine.Texture2D)Activator.CreateInstance(typeof(UnityEngine.Texture2D),BindingFlags.NonPublic|BindingFlags.Instance,null,new object[]{tex},null)!;
     refs.Add((key,wrapper));
 }
 var map=Blank<Map>();map.info=new MapInfo{Size=new IntVec3(100,1,36)};map.uniqueID=8;map.cellIndices=new CellIndices(100,36);map.fogGrid=new FogGrid(map);map.dynamicDrawManager=new DynamicDrawManager(map);
 var game=Blank<Game>();game.tickManager=Blank<TickManager>();Put(game,typeof(Game),"maps",new List<Map>{map});game.currentMapIndex=0;var cur=typeof(Current).GetField("gameInt",BindingFlags.Static|BindingFlags.NonPublic)!;var old=cur.GetValue(null);cur.SetValue(null,game);
 int n=0;void C(bool b,string what){if(!b)throw new Exception(what);Console.WriteLine($"PASS {++n}: {what}");}
 try{
 var sharedDef=new ThingDef{defName="Human",race=new RaceProperties{intelligence=Intelligence.Humanlike}};ThingDefOf.Human=sharedDef;var all=Get<List<Thing>>(map.dynamicDrawManager,typeof(DynamicDrawManager),"drawThings");var samples=new Dictionary<Pawn,PawnWindow.Sample>();var called=new List<int>();var no=new HashSet<Pawn>();
 AppliedView V(float x,long rev){AppliedView.TryBind(new(8,rev,x,12,4,1),8,100,36,out var a);return a;}
 void Move(Pawn p,int x){Put(p,typeof(Thing),"positionInt",new IntVec3(x,0,12));}
 Pawn Make(int id,int x){var p=Blank<Pawn>();p.thingIDNumber=id;Put(p,typeof(Thing),"rotationInt",Rot4.South);p.health=Blank<Pawn_HealthTracker>();Put(p.health,typeof(Pawn_HealthTracker),"healthState",PawnHealthState.Mobile);p.story=Blank<Pawn_StoryTracker>();p.story.headType=new HeadTypeDef();p.story.bodyType=new BodyTypeDef{defName="Male",headOffset=new Vector2(.10f,.32f)};p.ageTracker=Blank<Pawn_AgeTracker>();Put(p.ageTracker,typeof(Pawn_AgeTracker),"pawn",p);Put(p.ageTracker,typeof(Pawn_AgeTracker),"cachedLifeStageIndex",0);p.def=sharedDef;p.apparel=new Pawn_ApparelTracker(p);Apparel? gear=null;
 if(id==1){gear=Blank<Apparel>();gear.thingIDNumber=501;gear.def=shirtDef;p.apparel.WornApparel.Add(gear);}p.health.hediffSet=Blank<HediffSet>();Put(p.health.hediffSet,typeof(HediffSet),"hediffs",new List<Hediff>());Put(p.health.hediffSet,typeof(HediffSet),"cachedHasHead",true);p.def.race.lifeStageAges=new(){new LifeStageAge{def=new LifeStageDef{bodySizeFactor=1}}};Move(p,x);Put(p,typeof(Thing),"mapIndexOrState",(sbyte)0);all.Add(p);
          var tracker=Blank<Pawn_DrawTracker>(); Put(tracker,typeof(Pawn_DrawTracker),"pawn",p);tracker.tweener=Blank<PawnTweener>();Put(tracker.tweener,typeof(PawnTweener),"pawn",p);Put(tracker.tweener,typeof(PawnTweener),"lastDrawFrame",RealTime.frameCount);Put(tracker.tweener,typeof(PawnTweener),"tweenedPos",new Vector3(x+.5f,.02f,12.5f));tracker.leaner=Blank<PawnLeaner>();Put(tracker,typeof(Pawn_DrawTracker),"jitterer",Blank<JitterHandler>());var renderer=Blank<PawnRenderer>();renderer.flasher=new DamageFlasher(p);Put(renderer,typeof(PawnRenderer),"firefoamOverlays",Blank<PawnFirefoamDrawer>());Put(renderer,typeof(PawnRenderer),"pawn",p);Put(tracker,typeof(Pawn_DrawTracker),"renderer",renderer);Put(p,typeof(Pawn),"drawer",tracker);
     var tree=Blank<PawnRenderTree>();tree.pawn=p;renderer.renderTree=tree;Put(tree,typeof(PawnRenderTree),"drawRequests",new List<PawnGraphicDrawRequest>{default});var ancestry=new Dictionary<PawnRenderNode,List<PawnRenderNode>>();Put(tree,typeof(PawnRenderTree),"nodeAncestors",ancestry);
     var parms=PawnDrawParms.Default;parms.pawn=p;parms.matrix=Matrix4x4.TRS(new(x+.5f,.02f,12.5f),Quaternion.identity,Vector3.one);
     var reqs=new List<PawnGraphicDrawRequest>();var nodes=new List<PawnRenderNode>();
     foreach(int i in (gear==null?new[]{0,1}:new[]{0,1,2})){bool head=i==1,cloth=i==2;PawnRenderNode nd=head?Blank<PawnRenderNode_Head>():cloth?Blank<PawnRenderNode_Apparel>():Blank<PawnRenderNode_Body>();if(cloth)nd.apparel=gear;nodes.Add(nd);nd.tree=tree;nd.debugScale=1f;nd.debugPivotOffset=DrawData.PivotCenter;nd.debugEnabled=true;ancestry[nd]=new(){nd};var props=new PawnRenderNodeProperties{baseLayer=Base(head?"Head":cloth?"ApparelBody":"Body"),workerClass=cloth?typeof(PawnRenderNodeWorker_Apparel_Body):head?typeof(PawnRenderNodeWorker_Head):typeof(PawnRenderNodeWorker_Body)};Put(nd,typeof(PawnRenderNode),"props",props);
       var material=Blank<Material>();Put(material,typeof(Material),"_textures",new Dictionary<int,Texture>());Put(material,typeof(Material),"_engineMaterial",Waylith.Rendering.Material.CreateUnseeded($"fixture-{id}-{i}"));
              var tex=refs[id==2?i+3:i].Texture;Get<Dictionary<int,Texture>>(material,typeof(Material),"_textures")[Shader.PropertyToID("_MainTex")]=tex;material.engineMaterial.SetTexture("_MainTex",tex.CoreTexture);
       var graphic=Blank<Graphic_Single>();Put(graphic,typeof(Graphic_Single),"mat",material);Put(nd,typeof(PawnRenderNode),"primaryGraphic",graphic);Put(nd,typeof(PawnRenderNode),"graphics",new List<Graphic>{graphic});var mesh=MeshMakerPlanes.NewPlaneMesh(1f,false,true);Put(nd,typeof(PawnRenderNode),"meshSet",new GraphicMeshSet(mesh));
       nd.Worker.AppendDrawRequests(nd,parms,reqs);if(reqs.Count!=i+1)throw new Exception("native node worker emitted no current request");
       var req=reqs[^1];if(!tree.TryGetMatrix(nd,parms,out var m))throw new Exception("native matrix missing");req.preDrawnComputedMatrix=m;Console.WriteLine($"POSE {id} {nd.GetType().Name} {m.m03:F3} {m.m13:F3} {m.m23:F3}");reqs[^1]=req;
     }
     tree.rootNode=nodes[0];nodes[0].children=nodes.Skip(1).ToArray();foreach(var child in nodes.Skip(1))child.parent=nodes[0];samples[p]=new(p,map,10,p.Position,parms,reqs);return p;}

 var a=Make(1,10);var b=Make(2,79);var h=Make(3,44);var host=V(44,1);var hostStart=host;
 PawnWindow.Coverage At(float x,long f=90)=>PawnWindow.Select(map,V(x,1),f,p=>PawnPoseSource.Current(map,p,f,out _),PawnPoseSource.Eligible);
 var left=At(10);var right=At(79);var na=a.Drawer.renderer.renderTree.rootNode;var apparel=na.children.Last();
 Console.WriteLine($"A nodes = {left.Layers.Count}, B nodes = {right.Layers.Count}, why={PawnPoseSource.Current(map,a,90,out var why)?.Requests.Count} {why}.");
 C(left.Layers.Count==3&&right.Layers.Count==2&&left.Layers.All(x=>x.Pawn==a)&&right.Layers.All(x=>x.Pawn==b),"native apparel worker emits only in its owning peer region");
 var mesh=left.Layers.Single(l=>l.Material.mainTexture==refs[2].Texture);
 var hh=left.Layers.Single(l=>l.Material.mainTexture==refs[1].Texture);var body=left.Layers.Single(l=>l.Material.mainTexture==refs[0].Texture);
 C(body.Draw.Matrix.M24<mesh.Draw.Matrix.M24&&mesh.Draw.Matrix.M24<hh.Draw.Matrix.M24&&Math.Abs(mesh.Draw.Matrix.M34-body.Draw.Matrix.M34)<.01f,"actual native altitude projects installed Body(0) < ApparelBody(20) < Head(50), shirt uses body offset");
 C(host==hostStart&&At(44).Layers.All(l=>l.Pawn==h),"host fixture stays at x=44 while remote requests independently use x=10 and 79");
 var unknown=Blank<PawnRenderNode>();var orig=na.children;na.children=orig.Append(unknown).ToArray();
 var blocked=At(10);C(blocked.Layers.Count==0&&blocked.Unsupported>0&&At(79).Layers.Count==2,"unknown graph atomically refuses clothed pawn; no nude fallback and other peer unaffected");na.children=orig;
 na.children=orig.Where(q=>q!=apparel).ToArray();C(At(10).Unsupported>0&&At(10).Layers.Count==0,"worn shirt without matching draw node never becomes naked");na.children=orig;
 var mat=apparel.PrimaryGraphic.MatSingle;var tex=mat.mainTexture;var props=Get<Dictionary<int,Texture>>(mat,typeof(Material),"_textures");props[Shader.PropertyToID("_MainTex")]=refs[1].Texture;mat.engineMaterial.SetTexture("_MainTex",refs[1].Texture.CoreTexture);
 C(At(10).Layers.Count==0,"head texture cannot substitute for the defined original shirt, even in same installed pack");
 props[Shader.PropertyToID("_MainTex")]=tex;mat.engineMaterial.SetTexture("_MainTex",tex.CoreTexture);
 var fog=Get<NativeBitArray>(map.fogGrid,typeof(FogGrid),"fogGrid");fog.Set(map.cellIndices.CellToIndex(a.Position),true);var fogged=At(10);C(fogged.Layers.Count==0&&At(79).Layers.Count==2,"fogged shirt and underlying pawn suppressed; other peer unchanged");fog.Set(map.cellIndices.CellToIndex(a.Position),false);
 var recovered=At(10);C(recovered.Layers.Count==3,"unfog restores three current source nodes"); 
 QAReceivers.Check(recovered,right,blocked,fogged,refs.Select(r=>r.Texture.CoreTexture!.TryGetCpuMip0()??throw new Exception()).ToArray(),C);
 Move(a,93);C(At(10).Layers.Count==0,"leaving region evicts all three layers");
 C(!left.Interactive&&!right.Interactive,"capture cannot authorize input");
 Console.WriteLine("No live game or GPU; constructed three-node graph with native workers and installed XML-selected garment/source; full default Humanlike tree explicitly not claimed.");return 0;
 }finally{cur.SetValue(null,old);map.fogGrid.Dispose();}
 }}

