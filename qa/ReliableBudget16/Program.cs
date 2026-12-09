using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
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
using Waylith.Graphics.Textures;
using Waylith.Rendering;
using GM=UnityEngine.Matrix4x4;
using GV=UnityEngine.Vector3;
using GQ=UnityEngine.Quaternion;
using CoreMat=Waylith.Rendering.Material;

static class Entry
{
 public static string Sha(byte[] b)=>Convert.ToHexString(SHA256.HashData(b));
 public static int Main(string[] args)
 {
   string dll=Path.GetFullPath(args[0]),game=Path.GetFullPath(args[1]);var sha=Sha(File.ReadAllBytes(dll));
   if(sha!="2F6B69F7C59591FC0AD37AAA89AAABF81D81340AEB7875C359994738E4D9654A" &&
      sha!="A08907FC0608F743009CF430CF0CA998CAF9AF84361A277DB31120BDA8AD469B" &&
      sha!="4ED2087403454B2945CF53B43EF067E93DDBF6A3FA0C3F9B88A5E2FCE0EBDB11")
       throw new InvalidOperationException("Unexpected pure test DLL");
   AssemblyLoadContext.Default.Resolving+=(c,n)=>{
       string p=n.Name=="RimStream"?dll:Path.Combine(game,n.Name+".dll");
       return File.Exists(p)?c.LoadFromAssemblyPath(p):null;
   };
   return Tests.Run(sha,game,args[2],args[3]);
 }
}

static class Tests
{
 static void Need(bool value,string reason){if(!value) throw new InvalidOperationException(reason);}
 static double Ms(long since)=>Math.Round((Stopwatch.GetTimestamp()-since)*1000d/Stopwatch.Frequency,3);
 static double Between(long a,long b)=>Math.Round((b-a)*1000d/Stopwatch.Frequency,3);
 static void Wait(Func<bool> seen,string why)
 {
   long start=Stopwatch.GetTimestamp();
   while(Ms(start)<5500){if(seen())return;Thread.Sleep(1);}
   throw new TimeoutException(why);
 }
 const BindingFlags I=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
 static T Blank<T>() where T:class=>(T)RuntimeHelpers.GetUninitializedObject(typeof(T));
 static void Put(object o,string f,object value,Type? baseType=null)
   =>(baseType??o.GetType()).GetField(f,I)!.SetValue(o,value);
 static readonly MethodInfo ToTarget=typeof(HostCapturePipeline).GetMethod("SendTerrainToPeer",I)!;

 record ArtDef(string Name,int W,int H,int Id,string Sha,Texture2D Texture);
 sealed class Art : IDisposable
 {
   public ArtDef Small {get;}
   public ArtDef[] Large {get;}
   public Art(string directory)
   {
     Small=Read(directory,"new_small",128,128);
     Large=[Read(directory,"old1",1920,1080),Read(directory,"old2",1024,768),Read(directory,"old3",1024,768)];
   }
   static ArtDef Read(string dir,string name,int w,int h)
   {
     var bytes=File.ReadAllBytes(Path.Combine(dir,name+".rgba"));
     Need(bytes.Length==w*h*4,"source art dimensions");
     var tex=new Texture2D(w,h,LoadedTextureFormat.Rgba32,false,1,createUninitialized:false){Name=name};
     bytes.CopyTo(tex.CpuData!.Levels[0],0);tex.CpuData.MarkDirty();
     var id=HostAssetRegistry.GetOrCreateTextureId(tex);
     return new(name,w,h,id,Entry.Sha(bytes),tex);
   }
   public void Dispose(){Small.Texture.Dispose();foreach(var a in Large)a.Texture.Dispose();}
 }
 sealed class Scene : IDisposable
 {
   public Map Map {get;}
   public int SizeX=>34;
   public int SizeZ=>17;
   public CameraView Camera {get;}
   SectionLayer_Terrain? leftLayer;
   LayerSubMesh[] originalLeft=Array.Empty<LayerSubMesh>();
   public void OrderLeft(params int[] indices)
   {
      leftLayer!.subMeshes.Clear();
      foreach(int j in indices)leftLayer.subMeshes.Add(originalLeft[j]);
   }
   public Scene(int id,ArtDef[] left,ArtDef[] right)
   {
      var m=Map=Blank<Map>();
      m.uniqueID=id;m.info=new MapInfo{Size=new IntVec3(SizeX,1,SizeZ)};m.cellIndices=new CellIndices(SizeX,SizeZ);
      m.mapDrawer=new MapDrawer(m);m.fogGrid=new FogGrid(m);
      var grid=new Section[2,1];Put(m.mapDrawer,"sections",grid);
      for(int x=0;x<2;x++)
      {
         var s=Blank<Section>();s.botLeft=new IntVec3(x*17,0,0);Put(s,"map",m);grid[x,0]=s;
         var layer=Blank<SectionLayer_Terrain>();Put(layer,"subMeshes",new List<LayerSubMesh>(),typeof(MapDrawLayer));
         Put(s,"layers",new List<SectionLayer>{layer});
         var used=x==0?left:right;
         for(int i=0;i<used.Length;i++)
         {
           var mesh=new UnityEngine.Mesh();
           mesh.vertices=new[]{new GV(x*17+i,0,0),new GV(x*17+i+1,0,0),new GV(x*17+i,0,1)};
           mesh.triangles=new[]{0,2,1};
           var material=Blank<UnityEngine.Material>();
           var mat=CoreMat.CreateUnseeded($"native-fixture-{id}-{x}-{i}");
           mat.SetTexture(ShaderPropertyId.GetOrCreate("_MainTex"),used[i].Texture);
           Put(material,"_engineMaterial",mat);
           layer.subMeshes.Add(new LayerSubMesh(mesh,material){renderLayer=0,finalized=true});
         }
         if(x==0){leftLayer=layer;originalLeft=layer.subMeshes.ToArray();}
      }
      var view=GM.ToNumerics(GM.Scale(new GV(1,1,-1))*GM.Rotate(GQ.Inverse(GQ.Euler(90,0,0)))*GM.Translate(new GV(-8,-35,-8)));
      var projection=GM.ToNumerics(GM.Ortho(-1,1,-1,1,.3f,1000));
      Camera=new(view,projection,projection*view,-1);
   }
   public AppliedView At(int x,long rev)
   {
     Need(AppliedView.TryBind(new(Map.uniqueID,rev,x,8,1,1),Map.uniqueID,SizeX,SizeZ,out var applied),"fixture geometry");
     return applied;
   }
   public HostCameraSession Session(long epoch)=>new(new CameraOffer(epoch,new(Map.uniqueID,SizeX,SizeZ,8,8,1,1)));
   public void Dispose()=>Map.fogGrid.Dispose();
 }
 static void Offer(HostCapturePipeline h,Pipe p,Scene scene,int number,AppliedView target,HostCameraSession route)
 {
   using var f=MeshDrawFrame.Rent(number,scene.Camera,MeshDrawFrame.RentList(),MeshDrawFrame.RentList(),Vector3.UnitY);
   ToTarget.Invoke(h,new object[]{p.Peer,p.State,f,scene.Map,route,target});
 }
 record Wire(string Kind,int Id,int Bytes,long At,int Frame=0,int Map=0,long View=0,int Deferred=-1,int Draws=0,int Region=-1,bool CpuRenderable=false,string? DataSha=null,long StateAt=0);
 sealed class Pipe:IDisposable
 {
   readonly TcpListener end=new(IPAddress.Loopback,0);
   readonly TcpClient rx=new();
   readonly ManualResetEventSlim parked=new(false),release=new(false);
   readonly Task reader;
   int remaining;
   public readonly StreamPeer Peer;
   public readonly PeerAssetState State=new();
   public readonly ConcurrentQueue<Wire> Seen=new();
   public Exception? Failure;
   public Pipe(int artificialMs)
   {
     end.Start();rx.Connect(IPAddress.Loopback,((IPEndPoint)end.LocalEndpoint).Port);
     Peer=new StreamPeer(1,end.AcceptTcpClient(),_=>{},_=>{},new NetStats(),()=>{
       if(Volatile.Read(ref remaining)>0 && Interlocked.Decrement(ref remaining)==0)
       {parked.Set();if(!release.Wait(4000))throw new TimeoutException("reserved packet fixture");}
       return artificialMs;
     });
     reader=Task.Run(Read);
   }
   public void Reserve(int ordinal){parked.Reset();release.Reset();Volatile.Write(ref remaining,ordinal);}
   public void WaitParked()=>Need(parked.Wait(3500),"production packet reserved before switch");
   public void Unpark()=>release.Set();
   void Read()
   {
     using var store=new ClientAssetStore();
     var trim=new Dictionary<int,int[]>();
     try
     {
        var s=rx.GetStream();byte[] h=new byte[6];
        while(true)
        {
           s.ReadExactly(h);var len=BinaryPrimitives.ReadInt32LittleEndian(h);
           Need(len>=0&&len<=16*1024*1024,"fixed known asset sizes");
           var body=new byte[len];s.ReadExactly(body);long time=Stopwatch.GetTimestamp();
           var data=FrameCodec.DecodeBody(h[5],body);
           switch((PacketType)h[4])
           {
             case PacketType.Ping:
               Seen.Enqueue(new("ping",data[0],len+6,time));
               break;
             case PacketType.MeshDefine:
               var mesh=StreamSerializer.ReadMesh(data);store.ApplyMesh(mesh);
               Seen.Enqueue(new("mesh",mesh.MeshId,len+6,time));break;
             case PacketType.TextureDefine:
               var texture=StreamSerializer.ReadTexture(data);store.ApplyTexture(texture);
               Need(store.TryGetTexture(texture.TextureId,out var present),"actual texture reached real CPU asset store");
               var sum=Entry.Sha(present!.CpuData!.Levels[0]);
               Seen.Enqueue(new("texture",texture.TextureId,len+6,time,DataSha:sum));break;
             case PacketType.MaterialDefine:
               var mat=StreamSerializer.ReadMaterial(data);
               trim[mat.MaterialId]=mat.Properties.Where(x=>x.Kind==PropValueKind.Texture&&x.TextureId>0).Select(x=>x.TextureId).ToArray();
               store.ApplyMaterial(mat);
               Seen.Enqueue(new("material",mat.MaterialId,len+6,time));break;
             case PacketType.FrameSnapshot:
               var frame=StreamSerializer.ReadFrame(data);
               if(frame.Region is not { } region)throw new InvalidOperationException("actual targeted capture must have region source");
               bool all=frame.Draws.Length>0&&frame.Draws.All(d=>store.TryGetMesh(d.MeshId,out _)&&store.TryGetMaterial(d.MaterialId,out _)
                  &&trim.TryGetValue(d.MaterialId,out var each)&&each.Length==1&&each.All(i=>store.TryGetTexture(i,out _)))&&store.FallbackTextureCount==0;
               Seen.Enqueue(new("frame",0,len+6,time,frame.FrameNumber,region.MapId,region.ViewRevision,frame.DeferredDraws,
                   frame.Draws.Length,(int)region.Kind,all,StateAt:Stopwatch.GetTimestamp()));break;
             default:throw new InvalidOperationException("unknown fixture packet");
           }
        }
     }
     catch(Exception ex) when(ex is EndOfStreamException or ObjectDisposedException or IOException or SocketException){}
     catch(Exception ex){Failure=ex;}
   }
   public void Dispose(){release.Set();Peer.Dispose();rx.Dispose();reader.Wait(1500);end.Stop();}
 }

 static object RunOne(Art art,bool switchMap,int oldCount,int delay,bool reserveFirstTexture,bool budgeted)
 {
   using var host=new HostCapturePipeline();
   using var p=new Pipe(delay);
   using var oldScene=new Scene(19,art.Large.Take(oldCount).ToArray(),[art.Small]);
   using var newScene=switchMap?new Scene(20,[art.Small],[]):null;
   var oldView=oldScene.At(8,1);var oldEpoch=oldScene.Session(211);
   var next=newScene??oldScene;
   var newView=next.At(switchMap?8:25,switchMap?1:2);
   var newEpoch=switchMap?next.Session(212):oldEpoch;
   var artIds=art.Large.Take(oldCount).Select(v=>v.Id).ToHashSet();
   var oldRegion=PeerTerrainSource.Collect(oldScene.Map,oldView);
   var newRegion=PeerTerrainSource.Collect(next.Map,newView);
   Need(oldRegion.Draws.Count==oldCount&&newRegion.Draws.Count==1,"independent actual region scene data");
   int[] oldMesh=oldRegion.Draws.Select(x=>x.Mesh.Id).ToArray(),
       oldMat=oldRegion.Draws.Select(x=>x.Material.Id).ToArray();
   int reserve=(oldCount>0&&reserveFirstTexture)?2:1;
   p.Reserve(reserve);
   if(oldCount==0)
      Need(p.Peer.TryEnqueue(PacketType.Ping,new byte[]{17}),"same held tiny reservation in control");
   else
      Offer(host,p,oldScene,90,oldView,oldEpoch);
   p.WaitParked();
   bool IsNew(Wire w)=>w.Kind=="frame"&&w.Map==next.Map.uniqueID&&w.View==newView.Request.Revision;
   bool Complete(Wire w)=>IsNew(w)&&w.Region==1&&w.Draws==1&&w.Deferred==0&&w.CpuRenderable;
   int oldAcceptedBeforeSwitch=artIds.Count(p.State.SentTextures.ContainsKey);
   Need(oldAcceptedBeforeSwitch==(budgeted?Math.Min(1,oldCount):oldCount),"admission before source change, not queue cancel");
   long t0=Stopwatch.GetTimestamp();
   int attempt=0;
   Offer(host,p,next,100+ ++attempt,newView,newEpoch);
   p.Unpark();
   long nextOffer=Stopwatch.GetTimestamp()+Stopwatch.Frequency/50;
   Wait(()=>{
      if(p.Failure!=null)throw p.Failure;
      if(p.Seen.Any(Complete))return true;
      if(Stopwatch.GetTimestamp()>=nextOffer)
      {
         Offer(host,p,next,100+ ++attempt,newView,newEpoch);
         nextOffer=Stopwatch.GetTimestamp()+Stopwatch.Frequency/50;
      }
      return false;
   },"new region complete CPU");
   Need(p.Peer.TryEnqueue(PacketType.Ping,new byte[]{99}),"actual wire drain marker");
   Wait(()=>p.Seen.Any(w=>w.Kind=="ping"&&w.Id==99),"ordinary old and new queue drained");
   var all=p.Seen.ToArray();
   var full=all.First(Complete);
   var firstView=all.First(IsNew);
   bool PriorTarget(Wire w)=>w.Kind=="frame"&&w.Map==oldScene.Map.uniqueID&&w.View==1;
   bool OldAsset(Wire w)=>(w.Kind=="mesh"&&oldMesh.Contains(w.Id))||
       (w.Kind=="material"&&oldMat.Contains(w.Id))||(w.Kind=="texture"&&artIds.Contains(w.Id));
   var oldTextures=all.Where(w=>w.Kind=="texture"&&artIds.Contains(w.Id)).ToArray();
   Need(oldTextures.Length==oldAcceptedBeforeSwitch&&oldTextures.All(w=>art.Large.Single(a=>a.Id==w.Id).Sha==w.DataSha),"all old accepted definitions actually sent once and match");
   Need(oldCount==0?(all[0].Kind=="ping"&&all[0].Id==17):(all[0].Kind=="mesh"&&oldMesh.Contains(all[0].Id)),"already reserved wire item preserved");
   if(reserveFirstTexture)Need(all[1].Kind=="texture"&&oldTextures[0].Id==all[1].Id,"first old texture was already reserved, never interrupted");
   Need(all.Count(w=>w.Kind=="texture"&&w.Id==art.Small.Id)==1,"new texture sent once");
   Need(all.First(w=>w.Kind=="texture"&&w.Id==art.Small.Id).DataSha==art.Small.Sha,"new CPU art matches");
   var reliableBeforeComplete=all.TakeWhile(w=>!Complete(w)).Where(OldAsset).ToArray();
   Need(reliableBeforeComplete.Count(w=>w.Kind=="texture")==oldAcceptedBeforeSwitch,"no old asset bypass in tested current FIFO");
   return new{switchKind=switchMap?"new-map":"new-view-revision",oldCount,senderWaitMs=delay,reserveFirstTexture,oldExpectedCoalescibleFrames=0,
      budgeted,oldAcceptedBeforeSwitch,newCaptureAttempts=attempt,newFramesOnWire=all.Count(IsNew),priorFramesOnWire=all.Count(PriorTarget),
      firstNewWireMs=Between(t0,firstView.At),firstCompleteRegionCpuMs=Between(t0,full.StateAt),
      firstNewWireDeferred=firstView.Deferred,firstNewWireDraws=firstView.Draws,
      fullTargetKind=full.Region,fullTargetMap=full.Map,fullTargetView=full.View,
      oldReliableBytesAheadOfComplete=reliableBeforeComplete.Sum(w=>(long)w.Bytes),
      oldTextureBytesAheadOfComplete=oldTextures.Sum(w=>(long)w.Bytes),
      newTextureBytesWire=all.First(w=>w.Kind=="texture"&&w.Id==art.Small.Id).Bytes,
      pendingNotStartedTexturesAtSwitch=oldAcceptedBeforeSwitch-(reserveFirstTexture?1:0),
      trace=all.Where(w=>w.Kind!="ping").Select(w=>new{w.Kind,w.Id,w.Frame,w.Map,w.View,w.Deferred,w.Region,w.Draws,w.Bytes,arrivalMs=Between(t0,w.At),w.DataSha})};
 }

 static object Stable(Art art,bool budgeted,bool lateNew)
 {
   using var host=new HostCapturePipeline();
   using var p=new Pipe(20);
   using var scene=new Scene(31,art.Large,[]);
   var view=scene.At(8,1);var route=scene.Session(313);
   if(lateNew)scene.OrderLeft(0,1);
   int startCount=lateNew?2:3;
   p.Reserve(1);
   long start=Stopwatch.GetTimestamp();
   int offered=0;
   Offer(host,p,scene,200+ ++offered,view,route);
   p.WaitParked();
   int admittedAtFirst=art.Large.Count(t=>p.State.SentTextures.ContainsKey(t.Id));
   Need(admittedAtFirst==(budgeted?1:startCount),"initial reliable admission count before any write");
   if(lateNew)scene.OrderLeft(2,1,0); // newest offered first; older still needed must not starve
   p.Unpark();
   long next=Stopwatch.GetTimestamp()+Stopwatch.Frequency/50;
   bool Full(Wire w)=>w.Kind=="frame"&&w.Map==31&&w.View==1&&w.Region==1&&w.Draws==3&&w.Deferred==0&&w.CpuRenderable;
   Wait(()=>{
      if(p.Failure!=null)throw p.Failure;
      if(p.Seen.Any(Full))return true;
      if(Stopwatch.GetTimestamp()>=next)
      {
         Offer(host,p,scene,200+ ++offered,view,route);
         next=Stopwatch.GetTimestamp()+Stopwatch.Frequency/50;
      }
      return false;
   },"same active view: every large texture must eventually be accepted");
   Need(p.Peer.TryEnqueue(PacketType.Ping,new byte[]{72}),"settle same-view line");
   Wait(()=>p.Seen.Any(w=>w.Kind=="ping"&&w.Id==72),"same-view drained");
   var obs=p.Seen.ToArray();
   var textures=obs.Where(x=>x.Kind=="texture").Select(x=>x.Id).ToArray();
   Need(textures.SequenceEqual(art.Large.Select(x=>x.Id)),"row newly proposed first cannot skip older active dependency; no redefinitions");
   var firstFull=obs.First(Full);
   var firstRenderable=obs.First(w=>w.Kind=="frame"&&w.CpuRenderable);
   return new{budgeted,newRequestMovedToHead=lateNew,admittedAtFirstCapture=admittedAtFirst,
       firstRenderableMs=Between(start,firstRenderable.StateAt),firstRenderableDraws=firstRenderable.Draws,
       firstRenderableDeferred=firstRenderable.Deferred,allThreeCpuMs=Between(start,firstFull.StateAt),
       sameViewCaptureOffers=offered,onWireTextureIds=textures,
       onWireTextureBytes=obs.Where(x=>x.Kind=="texture").Sum(x=>(long)x.Bytes)};
 }

 // Independent dual-peer addition: the second client's complete intended frame must appear
 // before the first client can release its older queued wire item.
 static object HealthyAlongsideHeld(Art art,bool budgeted,bool newSpace)
 {
   using var h=new HostCapturePipeline();
   using var a=new Pipe(20);
   using var b=new Pipe(0);
   using var old=new Scene(41,art.Large,[art.Small]);
   using var now=new Scene(42,[art.Small],[]);
   var viewOld=old.At(8,1);var routeOld=old.Session(8127);
   var viewB=old.At(25,1);var routeB=old.Session(9913);
   var dest=newSpace?now:old;
   var v=dest.At(newSpace?8:25,newSpace?1:2);
   var route=newSpace?now.Session(8129):routeOld;
   a.Reserve(1);
   Offer(h,a,old,150,viewOld,routeOld);
   a.WaitParked();
   int oldActual=art.Large.Count(t=>a.State.SentTextures.ContainsKey(t.Id));
   Need(oldActual==(budgeted?1:3),"A old admitted reliable obligations changed");
   Offer(h,a,dest,151,v,route);
   Offer(h,b,old,160,viewB,routeB);
   Wait(()=>b.Seen.Any(r=>r.Kind=="frame"&&r.CpuRenderable&&r.Frame==160&&r.Map==41&&r.Draws==1&&r.Deferred==0),"B new view did not reach while A's real send was parked");
   Need(a.Seen.Count==0&&b.Seen.Count(r=>r.Kind=="texture") ==1&&!b.Seen.Any(r=>r.Kind=="texture"&&art.Large.Any(a=>a.Id==r.Id)),"A woke early or B received unrelated reliable textures");
   var before=Stopwatch.GetTimestamp();
   a.Unpark();
   bool complete(Wire w)=>w.Kind=="frame"&&w.CpuRenderable&&w.Map==dest.Map.uniqueID&&w.View==v.Request.Revision&&w.Draws==1&&w.Deferred==0;
   int f=151;
   long planned=Stopwatch.GetTimestamp()+Stopwatch.Frequency/45;
   Wait(()=>{
     if(a.Failure!=null)throw a.Failure;
     if(a.Seen.Any(complete))return true;
     if(Stopwatch.GetTimestamp()>=planned){Offer(h,a,dest,++f,v,route);planned+=Stopwatch.Frequency/45;}
     return false;
   },"A didn't recover next capture after a legitimate source switch");
   var full=a.Seen.First(complete);
   Need(a.Seen.Count(r=>r.Kind=="texture"&&r.Id==art.Small.Id)==1,"A redefined same intended target resource");
   Need(a.Seen.Where(r=>r.Kind=="texture"&&r.Id==art.Small.Id).Single().DataSha==art.Small.Sha&&
        b.Seen.Where(r=>r.Kind=="texture").Single().DataSha==art.Small.Sha,"authoritative CPU pixels changed across A/B");
   return new{newSpace,budgeted,aWasBlockedWhileBComplete=true,bFrame=160,bTexture=art.Small.Sha,aOldTexturesAtSwitch=oldActual,
              aCompleteFrame=full.Frame,aCompleteMsAfterUnpark=Between(before,full.StateAt),
              aOldTexturesOnWire=a.Seen.Count(w=>w.Kind=="texture"&&art.Large.Any(o=>o.Id==w.Id)),
              bOnlyOwnResource=b.Seen.Count(w=>w.Kind=="texture")==1,completedIndependentDraws=2};
 }

 [MethodImpl(MethodImplOptions.NoInlining)]
 public static int Run(string hash,string game,string folder,string output)
 {
   using var pack=Waylith.Assets.AssetPack.TryOpen(Path.Combine(game,"Assets.zip"))??throw new Exception("installed pack");
   ShaderSourceLoader.UseAssetPack(pack);
   using var art=new Art(folder);
   var rows=new List<object>();
   bool budgeted=hash.StartsWith("4ED20874");
   _=RunOne(art,false,0,0,false,budgeted); // shared JIT and engine init, not measured in rows
   foreach(var isNewMap in new[]{false,true})
      foreach(var (oldCount,delay,firstAlreadyStarted) in new (int,int,bool)[]{(0,0,false),(3,0,false),(0,20,false),(1,20,false),(3,20,false),(1,20,true)})
      {
         rows.Add(RunOne(art,isNewMap,oldCount,delay,firstAlreadyStarted,budgeted));
         Console.WriteLine($"PASS {(isNewMap?"map":"view")} switch; {oldCount} old large page(s); artificial send wait {delay}; started texture={firstAlreadyStarted}");
      }
   var stable=new[]{Stable(art,budgeted,false),Stable(art,budgeted,true)};
   Console.WriteLine("PASS stable retained region reaches all 3 independent definitions, a newer item moved to the head cannot skip accepted/fairness order");
   var result=new{sha256=hash,
      scope="Actual SendTerrainToPeer directly for same-map view revisions or a different native Map object, actual local TCP/LZ4 and CPU ClientAssetStore. No game host, no real GPU/presentation or dialogue. Region=PartialTerrain even after its one selected draw is complete.",
      timing="From dispatching first destination capture after old work is queued. Controlled pre-write start gate reserves an existing outgoing item and is released immediately after the first destination offer. 20 ms is an artificial delay before each queued send, not WAN bandwidth/RTT.",
      limit="Four existing vanilla/DLC RGBA images (3 large old, 1 small new), two actual native section objects per map; no standalone root listener other than Loopback.",
      rows,stable,independentDual=new[]{HealthyAlongsideHeld(art,budgeted,false),HealthyAlongsideHeld(art,budgeted,true)}};
   File.WriteAllText(output,JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
   return 0;
 }
}