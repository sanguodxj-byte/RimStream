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
  string fixturePath=@"D:\rimmod\RimStream\qa\Pawn08I\route\model-fixture";
 Directory.CreateDirectory(Path.Combine(fixturePath,"Config"));var core=new Waylith.Runtime.WaylithRuntime();var bridge=new Waylith.UnityCompat.UnityRuntime(core);bridge.ConfigurePaths(resourceRoot,fixturePath,fixturePath,fixturePath,fixturePath);
 File.WriteAllText(Path.Combine(fixturePath,"Config","ModsConfig.xml"),"<ModsConfigData><version>1.7.5028</version><activeMods/><knownExpansions/></ModsConfigData>");
 void Static(Type t,string key,object val)=>t.GetField(key,BindingFlags.Static|BindingFlags.NonPublic)!.SetValue(null,val);
 Static(typeof(GenFilePaths),"saveDataPath",fixturePath);Static(typeof(GenFilePaths),"modsFolderPath",fixturePath);Static(typeof(GenFilePaths),"officialModsFolderPath",fixturePath);
 Static(typeof(UnityData),"mainThreadId",Environment.CurrentManagedThreadId);Static(typeof(Prefs),"data",Blank<PrefsData>());Static(typeof(ModLister),"mods",new List<ModMetaData>());Static(typeof(ModLister),"modListBuilt",true);
 var installedDir=Path.Combine(resourceRoot,"Data/Core/Defs");
 var treeFile=System.Xml.Linq.XDocument.Load(Path.Combine(installedDir,"PawnRenderTreeDefs/PawnRenderTreeDefs.xml"));
 var treeDef=treeFile.Root!.Elements().Single(t=>(string?)t.Element("defName")=="Humanlike");
 float Base(string tag){var e=treeDef.Descendants().Single(x=>(string?)x.Element("tagDef")==tag);return float.Parse((string?)e.Element("baseLayer")??"0",System.Globalization.CultureInfo.InvariantCulture);}
 var appFile=System.Xml.Linq.XDocument.Load(Path.Combine(installedDir,"ThingDefs_Misc/Apparel_Various.xml"));
 var shirtXml=appFile.Root!.Elements().Single(e=>(string?)e.Element("defName")=="Apparel_CollarShirt");
 var app=shirtXml.Element("apparel")!;var asset=(string)app.Element("wornGraphicPath")!;
 if((string?)app.Element("layers")?.Element("li")!="OnSkin")throw new Exception("unexpected installed layer");
 var shirtDef=new ThingDef{defName=(string)shirtXml.Element("defName")!,graphicData=new GraphicData{drawSize=Vector2.one,color=Color.white},apparel=new ApparelProperties{wornGraphicPath=asset,layers=new(){new ApparelLayerDef{defName="OnSkin"}}}};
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

 var wearer=a;var tree=a.Drawer.renderer.renderTree;var rootNode=tree.rootNode;
 var item=a.apparel.WornApparel.Single();
 var stdBodyParent=Blank<PawnRenderNode>();stdBodyParent.tree=tree;var parentProps=new PawnRenderNodeProperties_Parent { baseLayer=Base("ApparelBody") };
 Put(stdBodyParent,typeof(PawnRenderNode),"props",parentProps);
 PawnRenderNodeTagDefOf.ApparelBody=new PawnRenderNodeTagDef{defName="ApparelBody"};PawnRenderNodeTagDefOf.ApparelHead=new PawnRenderNodeTagDef{defName="ApparelHead"};
 Put(tree,typeof(PawnRenderTree),"nodesByTag",new Dictionary<PawnRenderNodeTagDef,PawnRenderNode>{{PawnRenderNodeTagDefOf.ApparelBody,stdBodyParent}});
 var result=new DynamicPawnRenderNodeSetup_Apparel().GetDynamicNodes(a,tree).ToList();
 C(result.Count==1&&result[0].node is PawnRenderNode_Apparel&&result[0].node.apparel==item&&result[0].parent==stdBodyParent&&result[0].node.Props.baseLayer==Base("ApparelBody")&&result[0].node.Props.workerClass==typeof(PawnRenderNodeWorker_Apparel_Body),"original dynamic setup constructs actual worn item node and resolves native apparel parent/worker/layer; no substituted node");
 var issued=result[0].node;var resolved=ApparelGraphicRecordGetter.TryGetGraphicApparel(item,a.story.bodyType,false,out var rec);
 C(resolved&&rec.sourceApparel==item&&rec.graphic is Graphic_Multi,"unaltered original ApparelGraphicRecordGetter resolves worn item to real four-direction graphic");
 var matS=rec.graphic.MatSouth;Console.WriteLine($"NATIVE_RESOLVED_MATERIAL name={matS?.name} shader={matS?.shader?.name} tex={matS?.mainTexture?.name} path={(matS?.mainTexture as UnityEngine.Texture2D)?.CoreTexture?.SourcePath}");
 byte[] bytes=refs[2].Texture.CoreTexture!.TryGetCpuMip0()!;
 C(matS?.mainTexture is UnityEngine.Texture2D tex&&tex.CoreTexture.TryGetCpuMip0() is {} graphicBytes&&graphicBytes.AsSpan().SequenceEqual(bytes),"native Graphic_Multi south contains exact installed source shirt bytes");
 var origCloth=rootNode.children.Last();var ancestry=Get<Dictionary<PawnRenderNode,List<PawnRenderNode>>>(tree,typeof(PawnRenderTree),"nodeAncestors");
 issued.EnsureInitialized(PawnRenderFlags.Clothes|PawnRenderFlags.Headgear);
 C(issued.PrimaryGraphic==rec.graphic,"native EnsureInitialized binds the actual apparel record graphic without seeding graphics or material");
 var realMesh=issued.MeshSetFor(a);C(realMesh!=null&&issued.PrimaryGraphic?.MatSouth!=null,"ordinary apparel native mesh resolution produces a mesh set");
 rootNode.children=rootNode.children.Select(n=>ReferenceEquals(n,origCloth)?issued:n).ToArray();issued.parent=rootNode;ancestry[issued]=new(){issued};

 IndependentRoute.Run(map,rootNode,refs.Select(r=>r.Texture.CoreTexture!.TryGetCpuMip0()!).ToArray());
 return 0;
 }finally{cur.SetValue(null,old);map.fogGrid.Dispose();}
 }}
