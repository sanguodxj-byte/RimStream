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
using RimStream.UI;
using RimStream.Viewports;
static class E {
 static void C(bool ok,string msg){if(!ok)throw new InvalidOperationException(msg);}
 static int Main(){
   string game=@"D:\Steam\steamapps\common\RimWorld";
   AssemblyLoadContext.Default.Resolving+=(ctx,n)=>{string f=Path.Combine(game,n.Name+".dll");return File.Exists(f)?ctx.LoadFromAssemblyPath(f):null;};
   return Run();
 }
 [MethodImpl(MethodImplOptions.NoInlining)]
 static int Run(){
   var sha=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(ClientReplayPipeline).Assembly.Location)));
   C(sha=="60A415940A06503D4B4FEBB2468290E4F630A4E76DF3242971006DDCCF19D0CB","wrong exact candidate");
   using var host=new StreamHostServer(0,()=>0,IPAddress.Loopback);
   var cam=new HostCameraControl();var m=new CameraMap(81,180,120,64,63,6,1);
   using var a=new ClientReplayPipeline();
   C(new RimStreamSettings().PreviewSupportedPawnLayers==false&&!RimStreamMod.Settings.PreviewSupportedPawnLayers,"default was not read-only opt-out");
   a.Connect("127.0.0.1",host.Port,()=>0);a.PanX=18;
   var f=typeof(ClientReplayPipeline).GetProperty("CurrentSnapshot",BindingFlags.NonPublic|BindingFlags.Instance)!;
   FrameSnapshotPacket? Selected()=>(FrameSnapshotPacket?)f.GetValue(a);
   HostCameraSession? S()=>host.PeerCount==1&&cam.TryInspect(host.GetPeersSnapshot().Single(),out var s)?s:null;
   void Tick(){cam.Pump(host,m);a.PumpIncoming();Thread.Sleep(4);}
   void Wait(Func<bool> ok,string s){var w=Stopwatch.StartNew();while(!ok()){if(w.ElapsedMilliseconds>5500)throw new TimeoutException(s+" / "+a.StatusText+" / "+S()?.Current);Tick();}}
   void Idle(int ms){var w=Stopwatch.StartNew();while(w.ElapsedMilliseconds<ms)Tick();}
   byte[] Make(int id,RegionSource? source=null)=>StreamSerializer.WriteFrame(new FrameSnapshotPacket{FrameNumber=id,DeferredDraws=0,Draws=Array.Empty<DrawEntry>(),Region=source});
   void Send(byte[] payload)=>C(host.GetPeersSnapshot().Single().TryEnqueue(PacketType.FrameSnapshot,payload,true),"host send failed");
   var rows=new List<object>();void R(string label)=>rows.Add(new{label,text=a.StatusText,selected=Selected()?.FrameNumber,kind=Selected()?.Region?.Kind.ToString(),hasCpuFrame=a.HasFrame});
   RegionSource Current(RegionContentKind k,long serial){var s=S()!;return new(s.Offer.Epoch,s.Offer.Map.Id,s.Current!.Value.Request.Revision,serial,k,1,0,0,1);}
   try{
     Wait(()=>S() is {RegionRequested:true,PawnRequested:false},"default setting negotiated terrain");
     R("ordinary default while panned (kind3), no radio setting, CPU waiting");
     Send(Make(70,Current(RegionContentKind.PartialTerrain,1)));
     Wait(()=>Selected()?.FrameNumber==70,"old compatible frame");
     C(a.StatusText.Contains("Terrain preview only")&&a.StatusText.Contains("read-only"),"actual text for old terrain");R("old terrain");
     RimStreamMod.Settings.PreviewSupportedPawnLayers=true;
     Wait(()=>S() is {RegionRequested:true,PawnRequested:true}&&Selected()==null,"setting toggle did not reissue kind4 at same camera");
     C(a.StatusText=="Waiting for pawn layer preview (read-only)","wrong blanking status");R("explicit opt-in immediate waits");
     Send(Make(71,Current(RegionContentKind.Unavailable,2)));
     Wait(()=>Selected()?.FrameNumber==71,"new unavailable region CPU");
     C(a.StatusText=="Pawn layers unavailable (read-only)"&&Selected()!.Draws.Length==0&&!Selected().Region!.Value.Interactive,"unavailable mislabeled");
     R("unavailable: zero draws; HasFrame is not evidence of real presentation");
     var partial=Make(72,Current(RegionContentKind.PartialPawnLayersExperimental,3));
     Send(partial);Wait(()=>Selected()?.FrameNumber==72,"exact negotiated CPU payload");
     C(a.StatusText.Contains("Pawn layers only")&&a.StatusText.Contains("incomplete, read-only"),"experimental type shown as complete or controls");
     R("experimental valid status test fixture, no GPU or content");
     RimStreamMod.Settings.PreviewSupportedPawnLayers=false;
     Wait(()=>S() is {RegionRequested:true,PawnRequested:false}&&Selected()==null,"same camera reverted old terrain");
     Send(partial);Idle(150);C(Selected()==null,"old pawn data returned after user toggled off");
     Send(Make(73,Current(RegionContentKind.PartialTerrain,4)));Wait(()=>Selected()?.FrameNumber==73,"new actual terrain reselected");
     R("toggle off rejects prior region payload, accepts new old-terrain revision");
     Console.WriteLine(JsonSerializer.Serialize(new{sha,rows,scope="actual RimStreamMod Settings field and ClientReplayPipeline.PumpIncoming; real isolated TCP host camera receiver and valid CPU frame state strings without actual UI/GPU; no real game settings written, no camera overrides on host or commands"},new JsonSerializerOptions{WriteIndented=true}));
   } finally {RimStreamMod.Settings.PreviewSupportedPawnLayers=false;}
   return 0;
 }
}
