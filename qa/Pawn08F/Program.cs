using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using RimStream.Net;
using RimStream.Render;
using RimStream.Sync;
using RimStream.Viewports;
using Verse;
using Waylith.Rendering;
using M=UnityEngine.Matrix4x4;
using V=UnityEngine.Vector3;
using Q=UnityEngine.Quaternion;
using CM=Waylith.Rendering.Material;
using V3=System.Numerics.Vector3;

static class Entry {
 public static string Sha(string f)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)));
 static int Main(string[] a) {
    string game=Path.GetFullPath(a[0]);
    AssemblyLoadContext.Default.Resolving+=(c,n)=>{string p=Path.Combine(game,n.Name+".dll");return File.Exists(p)?c.LoadFromAssemblyPath(p):null;};
    return Test.Go(game,Path.GetFullPath(a[1]));
 }
}
static class Test {
 const BindingFlags All=BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Instance;
 const string Pin="C28DA6E8A0E4F3BD0264268678BD5067917AD8E5068686BD021BE302EF9DBD5B";
 static void C(bool ok,string why){if(!ok)throw new InvalidOperationException(why);}
 static T Blank<T>() where T:class=>(T)RuntimeHelpers.GetUninitializedObject(typeof(T));
 static void F(object o,string key,object value,Type? t=null)=>(t??o.GetType()).GetField(key,All)!.SetValue(o,value);
 sealed class Old:IDisposable {
   readonly object shim;
   readonly Type type;
   readonly string expected;
   public Old(int port,string root,string game,string folder,string digest,string pinShim) {
      string dir=Path.Combine(root,folder), dll=Path.Combine(dir,"RimStream.dll"), adapter=Path.Combine(dir,"OldShim.dll");
      expected=digest;
      C(Entry.Sha(dll)==digest&&Entry.Sha(adapter)==pinShim,"old reader + adapter digest mismatch");
      var alc=new AssemblyLoadContext(folder,true);
      alc.Resolving+=(ctx,n)=>{var file=Path.Combine(dir,n.Name+".dll");if(!File.Exists(file))file=Path.Combine(game,n.Name+".dll");return File.Exists(file)?ctx.LoadFromAssemblyPath(file):null;};
      C(Entry.Sha(alc.LoadFromAssemblyPath(dll).Location)==digest,"old code was not explicitly loaded in this context");
      type=alc.LoadFromAssemblyPath(adapter).GetType("LegacyPeer")!;
      shim=Activator.CreateInstance(type,port)!;
   }
   object? Call(string s)=>type.GetMethod(s)!.Invoke(shim,null);
   public void Pump()=>Call("Pump");
   public bool Request()=>(bool)Call("Request")!;
   public int Seen=>(int)type.GetField("Seen")!.GetValue(shim)!;
   public Note? Latest {
      get {string? s=(string?)type.GetField("Result")!.GetValue(shim);if(s==null)return null; var row=JsonSerializer.Deserialize<Note>(s); C(row?.reader==expected,"runtime old decoder used wrong assembly: "+row?.reader); return row;}
   }
   public void Dispose()=>Call("Dispose");
 }
 sealed record Note(int frame,int draws,int kind,string reader,string bytes);
 sealed class New:IDisposable {
    public readonly StreamClientConnection Link;
    public readonly ClientCameraControl Cam=new();
    public CameraOffer Offer;
    public FrameSnapshotPacket? Latest;
    public int Definitions;
    public New(int port){Link=new("127.0.0.1",port,()=>0);}
    public void Pump(){
      while(Link.TryDequeue(out var p)){
        if(p!.PeerId!=Link.ActiveGeneration)continue;
        switch(p.Type) {
           case PacketType.ClientCamera:if(CameraWire.TryOffer(p.Payload,out var o))Offer=o;Cam.ObserveOffer(p.Payload);break;
           case PacketType.FrameSnapshot:Latest=StreamSerializer.ReadFrame(p.Payload);break;
           case PacketType.MeshDefine:case PacketType.TextureDefine:case PacketType.MaterialDefine:Definitions++;break;
        }
      }
    }
    public void Move(float dx,long tick){C(Cam.TrySend(Link,Link.ActiveGeneration,dx,0,1,1,tick),"legitimate camera request not enqueued");}
    public bool Has(RegionContentKind k)=>Latest?.Region is RegionSource s&&s.Kind==k&&s.Epoch==Offer.Epoch&&s.MapId==Offer.Map.Id&&!s.Interactive;
    public void Dispose()=>Link.Dispose();
 }
 [MethodImpl(MethodImplOptions.NoInlining)]
 public static int Go(string game,string authorRoot){
    string hash=Entry.Sha(typeof(HostCapturePipeline).Assembly.Location);
    C(hash==Pin,"invalid 08f test identity");
    using var assets=Waylith.Assets.AssetPack.TryOpen(Path.Combine(game,"Assets.zip"))!; ShaderSourceLoader.UseAssetPack(assets);
    var m=Blank<Map>();m.uniqueID=61;m.info=new MapInfo{Size=new IntVec3(102,1,34)};m.cellIndices=new CellIndices(102,34);m.mapDrawer=new MapDrawer(m);m.fogGrid=new FogGrid(m);
    var g=Blank<Game>();F(g,"maps",new List<Map>{m});g.currentMapIndex=0;
    var current=typeof(Current).GetFields(BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Static).Single(x=>x.FieldType==typeof(Game));
    current.SetValue(null,g);
    try {
       var grid=new Section[6,2];F(m.mapDrawer,"sections",grid);
       for(int x=0;x<6;x++)for(int z=0;z<2;z++){
          var sec=Blank<Section>();sec.botLeft=new IntVec3(x*17,0,z*17);F(sec,"map",m);grid[x,z]=sec;
          var history=Blank<SectionLayer_Terrain>();F(history,"subMeshes",new List<LayerSubMesh>(),typeof(MapDrawLayer));F(sec,"layers",new List<SectionLayer>{history});
          var mesh=new UnityEngine.Mesh{vertices=[new V(x*17,0,z*17),new V(x*17+2,0,z*17),new V(x*17,0,z*17+2)],triangles=[0,2,1]};
          var mat=Blank<UnityEngine.Material>();F(mat,"_engineMaterial",CM.CreateUnseeded($"08f-qa-{x}-{z}"));
          history.subMeshes.Add(new(mesh,mat){finalized=true,renderLayer=3});
       }
       using var server=new StreamHostServer(0,()=>0,IPAddress.Loopback);
       using var host=new HostCapturePipeline();
       F(host,"_server",server);
       var control=(HostCameraControl)typeof(HostCapturePipeline).GetField("_cameraControl",All)!.GetValue(host)!;
       using var old=new Old(server.Port,authorRoot,game,"oldMirror","C7D966F5F32F1377DCBAB6A3F8460B76A51926F2E91DF8AA70988059E51CA223","59500279C417284744E17D0D3C581BE8B259729405FCE266CF201F7F28C193F0");
       using var terrain=new Old(server.Port,authorRoot,game,"oldTerrain","362F6DA8834482A59DC611B4D5C5ABCA0910563B5D255E9CC845A4E7A41392E5","6577973EA90D35D5A026D12F5BFEDD76CCC0C8BCF1D0486D7E9DFD1CC8CB6F61");
       using var hi=new New(server.Port);
       var extras=new List<New>{hi};
       var rows=new List<object>();
       int frame=0;
       var v=M.ToNumerics(M.Scale(new V(1,1,-1))*M.Rotate(Q.Inverse(Q.Euler(90,0,0)))*M.Translate(new V(-8,-35,-8)));
       var p=M.ToNumerics(M.Ortho(-1,1,-1,1,.3f,1000));var view=new CameraView(v,p,p*v,-1);
       void Step(){
          using var f=MeshDrawFrame.Rent(++frame,view,MeshDrawFrame.RentList(),MeshDrawFrame.RentList(),V3.UnitY);
          host.OnMapFrameCaptured(f,200);
          old.Pump();terrain.Pump();foreach(var c in extras)c.Pump();
          Thread.Sleep(7);
       }
       void Wait(Func<bool> ok,string why){var sw=Stopwatch.StartNew();while(!ok()){if(sw.ElapsedMilliseconds>6000)throw new TimeoutException(why+" | old="+old.Latest+" terrain="+terrain.Latest+" new="+string.Join(" / ",extras.Select(e=>$"epoch={e.Offer.Epoch}, map={e.Offer.Map.Id},frame={e.Latest?.FrameNumber}, region={e.Latest?.Region}, defs={e.Definitions}"))+" host="+string.Join(" / ",Sessions().Select(s=>$"{s.Offer.Epoch}: {s.Current?.Request}, pawn={s.PawnRequested} region={s.RegionRequested}"))+" center="+hi.Offer.Map);Step();}}
       HostCameraSession[] Sessions()=>server.GetPeersSnapshot().Select(peer=>control.TryInspect(peer,out var s)?s! :null!).Where(o=>o!=null).ToArray();
       HostCameraSession Session(New x)=>Sessions().Single(q=>q.Offer==x.Offer);
       Wait(()=>old.Seen>=3&&terrain.Seen>=3&&hi.Cam.PawnAdvertised&&hi.Latest!=null,"initial offer/dispatch");
       C(old.Latest?.kind==-1&&terrain.Latest?.kind==-1&&hi.Latest!.Region==null&&!hi.Cam.EnablePawnPreview,"advertisement alone changed actual map route");
       C(old.Request()&&terrain.Request(),"actual older readers failed to opt into their supported old modes");
       hi.Move(66,1000);
       Wait(()=>old.Latest?.kind==-1&&terrain.Latest?.kind==1&&terrain.Latest?.draws>=1&&hi.Has(RegionContentKind.PartialTerrain),"actual C7D9 mirror, 362F terrain, default new terrain");
       C(Sessions().Length==3 && Sessions().Select(s=>s.Offer.Epoch).Distinct().Count()==3&&Sessions().All(s=>!s.PawnRequested),"independent peer state and no implicit new mode");
       C(hi.Latest!.Draws.Length>0&&hi.Definitions>0,"new disabled client didn't receive actual terrain geometry");
       rows.Add(new{caseName="actual old/default compatibility",legacy=old.Latest,terrain=terrain.Latest,newDraws=hi.Latest.Draws.Length,distinctEpochs=3});
       using var fresh=new New(server.Port);extras.Add(fresh);
       Wait(()=>fresh.Cam.PawnAdvertised&&fresh.Latest!=null,"new selected client offer");
       int activeRaw=fresh.Link.ActiveGeneration;
       C(fresh.Definitions==0&&fresh.Latest!.Region==null,"pristine experimental viewer not actually cold");
       fresh.Cam.EnablePawnPreview=true;fresh.Move(65,2000);
       Wait(()=>fresh.Has(RegionContentKind.Unavailable)&&Session(fresh).PawnRequested,"supported optional path emitted no fail-closed marker");
       var unavailable=fresh.Latest!.Region!.Value;
       C(unavailable.Unsupported==1&&fresh.Latest.Draws.Length==0&&fresh.Definitions==0&&!unavailable.Interactive&&fresh.Cam.AcceptSource(unavailable),"unknown producer meaning or leaked content");
       // In-memory peer dispatch contract, not a production Pawn draw: this candidate has no such capture producer.
       var exp=unavailable with{Kind=RegionContentKind.PartialPawnLayersExperimental,ContentFrame=unavailable.ContentFrame+1};
       C(Session(fresh).MaySend(exp.Kind)&&!Session(hi).MaySend(exp.Kind)&&Sessions().Count(s=>s.PawnRequested)==1,"cross-peer opt-in inheritance");
       var round=StreamSerializer.ReadFrame(StreamSerializer.WriteFrame(new FrameSnapshotPacket{FrameNumber=1100,Region=exp,DeferredDraws=0,Draws=Array.Empty<DrawEntry>()}));
       C(round.Region==exp&&!round.Region.Value.Interactive&&fresh.Cam.AcceptSource(exp)&&!hi.Cam.AcceptSource(exp),"same exact experimental marker accepted outside the selected view");
       C(hi.Has(RegionContentKind.PartialTerrain)&&terrain.Latest?.kind==1&&old.Latest?.kind==-1,"other links changed when one joined");
       rows.Add(new{caseName="only opting in gets real Unavailable, old peers continue; synthetic known marker separately validates contract",actualKind=unavailable.Kind.ToString(),actualDraws=fresh.Latest.Draws.Length,definitions=fresh.Definitions,unsupported=unavailable.Unsupported,interaction=false});
       var lostEpoch=fresh.Offer.Epoch;
       fresh.Move(0,2300);
       Wait(()=>fresh.Latest?.Region==null&&!Session(fresh).PawnRequested,"return to host mirror");
       C(!fresh.Cam.AcceptSource(unavailable)&&!fresh.Cam.AcceptSource(exp),"retired region was eligible after ordinary return");
       C(fresh.Definitions==0,"plain mirror contains no controlled offscreen definitions");
       fresh.Move(65,2600);
       Wait(()=>fresh.Has(RegionContentKind.Unavailable)&&Session(fresh).PawnRequested,"re-select before normal leave");
       int before=hi.Latest!.FrameNumber;
       extras.Remove(fresh);fresh.Dispose();
       Wait(()=>server.PeerCount==3&&hi.Latest!.FrameNumber>before+3,"ordinary closing disturbed other peers");
       using var reconnect=new New(server.Port);extras.Add(reconnect);
       Wait(()=>reconnect.Cam.PawnAdvertised&&reconnect.Latest!=null&&server.PeerCount==4,"new physical socket");
       C(reconnect.Link.ActiveGeneration==activeRaw&&reconnect.Offer.Epoch!=lostEpoch&&!Session(reconnect).PawnRequested&&!reconnect.Cam.AcceptSource(exp)&&reconnect.Latest!.Region==null,"same raw generation inherited old view");
       reconnect.Move(60,3000);
       Wait(()=>reconnect.Has(RegionContentKind.PartialTerrain)&&hi.Has(RegionContentKind.PartialTerrain),"fresh default terrain after prior machine opted into pawn");
       C(!Session(reconnect).PawnRequested&&!reconnect.Cam.AcceptSource(exp)&&terrain.Latest?.kind==1,"ordinary reconnect/source mismatch not isolated");
       reconnect.Cam.EnablePawnPreview=true;reconnect.Move(60,3300);
       Wait(()=>reconnect.Has(RegionContentKind.Unavailable)&&Session(reconnect).PawnRequested,"explicit re-opt on new connection");
       rows.Add(new{caseName="normal exit/reconnect/renewed opt-in, others receive new frames",rawBefore=activeRaw,rawAfter=reconnect.Link.ActiveGeneration,oldEpoch=lostEpoch,newEpoch=reconnect.Offer.Epoch,unchangedOthers=true,lastOtherFrame=hi.Latest!.FrameNumber});
       long preMap=reconnect.Offer.Epoch;var prevStamp=reconnect.Latest!.Region!.Value;
       m.uniqueID=62;
       Wait(()=>reconnect.Offer.Map.Id==62&&reconnect.Latest?.Region==null&&hi.Offer.Map.Id==62,"ordinary real map projection reseed");
       C(reconnect.Offer.Epoch!=preMap&&reconnect.Cam.PawnAdvertised&&!reconnect.Cam.RequestsPawn&&!Session(reconnect).PawnRequested&&!reconnect.Cam.AcceptSource(prevStamp),"same-client new map inherited old selection");
       reconnect.Move(61,3600);
       Wait(()=>reconnect.Has(RegionContentKind.Unavailable)&&Session(reconnect).PawnRequested,"explicit new map opt-in");
       rows.Add(new{caseName="same link new map requires own explicit revision",epochBefore=preMap,epochAfter=reconnect.Offer.Epoch,mapId=62,frame=reconnect.Latest!.FrameNumber,readOnly=true});
       Console.WriteLine(JsonSerializer.Serialize(new{utc=DateTime.UtcNow,sha256=hash,driverSha256=Entry.Sha(typeof(Test).Assembly.Location),rows,scope="Real TCP loopback, exact two old readers via frozen adapter and new candidate, actual HostCapturePipeline.OnMapFrameCaptured over a synthetic Verse game/map with distinct sections. Experimental positive marker codec/policy only, not emitted by this host route. No account identity, game executable, window, GPU, image or input path exercised.",actualGame="NOT_RUN",pawnProducer="NOT_WIRED",canEnterCommands=false},new JsonSerializerOptions{WriteIndented=true}));
       return 0;
    }finally{current.SetValue(null,null);m.fogGrid.Dispose();}
 }
}
