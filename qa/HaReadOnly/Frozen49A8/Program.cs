using System.Diagnostics;
using System.Net;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using RimStream.DiagnosticDraft;
using RimStream.Net;
using RimStream.Render;
using RimStream.Sync;
using RimStream.Viewports;

class Entry {
 const string Candidate="49A80160BE899FF3CBACF616C92812907E28BA0E9FE687105142EA2B24DAE663";
 public static string Hash(byte[] p)=>Convert.ToHexString(SHA256.HashData(p));
 public static void C(bool b,string why){if(!b)throw new InvalidOperationException(why);}
 public static int Main(string[] args){
   var game=Path.GetFullPath(args[0]);AssemblyLoadContext.Default.Resolving+=(c,n)=>{
     var a=Path.Combine(game,n.Name+".dll");return File.Exists(a)?c.LoadFromAssemblyPath(a):null;
   };
   return Run(args[1]);
 }
 [MethodImpl(MethodImplOptions.NoInlining)]
 static int Run(string mode) {
   var sha=Hash(File.ReadAllBytes(typeof(ClientReplayPipeline).Assembly.Location));
   C(sha==Candidate,"unexpected target");
   bool trace=mode=="with";
   var field=typeof(ClientReplayPipeline).GetField("_privatePayloadProbe",BindingFlags.Instance|BindingFlags.NonPublic)!;
   var chosen=typeof(ClientReplayPipeline).GetField("_latestFrame",BindingFlags.Instance|BindingFlags.NonPublic)!;
   var policy=typeof(ClientReplayPipeline).Assembly.GetType("RimStream.DiagnosticDraft.HaPrivatePolicy")!;
   C((bool)policy.GetProperty("TraceSelected",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)! == trace,"command line gating mismatch");
   using var host=new StreamHostServer(0,()=>0,IPAddress.Loopback);
   using var client=new ClientReplayPipeline();
   FrameSnapshotPacket? Current()=>(FrameSnapshotPacket?)chosen.GetValue(client);
   void Wait(Func<bool> ready,string why){
     var elapsed=Stopwatch.StartNew();
     while(!ready()){client.PumpIncoming();if(elapsed.ElapsedMilliseconds>5500)throw new TimeoutException(why);Thread.Sleep(3);}
   }
   void Drain(ReplayPayloadLink p,List<ReplayLinkRow> rows){while(p.TryRead(out var next))rows.Add(next);}
   void Write(StreamPeer p,PacketType k,byte[] body){C(p.TryEnqueue(k,body,true),"ordinary fixture send failed");}
   byte[] Make(int n,float color,RegionSource? r=null)=>StreamSerializer.WriteFrame(new FrameSnapshotPacket{
     FrameNumber=n,BackgroundColor=new Vector4(color,color/2,0,1),DeferredDraws=0,Draws=Array.Empty<DrawEntry>(),Region=r});
   const int frame=460;
   var o1=new CameraOffer(521,new(12,200,200,44,53,7,1));
   var o2=new CameraOffer(761,new(13,200,200,52,59,7,1));
   byte[] first=Make(frame,.25f),alternate=Make(frame,.75f),third=Make(frame,.5f),
     foreign=Make(frame,.125f,new(o1.Epoch,o1.Map.Id,1,1,RegionContentKind.PartialTerrain,1,0,0,0));
   client.Connect("127.0.0.1",host.Port,()=>0);
   if(mode=="default") {
      C(!client.IsRunning&&host.PeerCount==0&&field.GetValue(client)==null,"absent flags did not deny test connection");
      Console.WriteLine(JsonSerializer.Serialize(new{sha,trace,firstObserver=Array.Empty<int>(),secondObserver=Array.Empty<int>(),nativePresent="NOT_RUN",defaultDeny=true,ReadyForCommands=false},new JsonSerializerOptions{WriteIndented=true}));return 0;
   }
   Wait(()=>host.PeerCount==1&&client.IsConnected,"first physical connection");
   var p0=host.GetPeersSnapshot().Single();
   var old=(ReplayPayloadLink?)field.GetValue(client);
   C((old!=null)==trace,"observer unexpectedly installed by default/absent when explicitly selected");
   var records=new List<ReplayLinkRow>();var flags=new List<string>();
   Write(p0,PacketType.ClientCamera,CameraWire.Offer(o1));
   Write(p0,PacketType.FrameSnapshot,first);
   Wait(()=>Current()?.BackgroundColor.X==.25f,"first exact bytes not consumed");
   var firstObject=Current();
   Write(p0,PacketType.FrameSnapshot,alternate);
   Wait(()=>Current()?.BackgroundColor.X==.75f,"different payload same frame number not selected");
   C(!ReferenceEquals(firstObject,Current()),"same map frame code recycled object incorrectly");
   Write(p0,PacketType.FrameSnapshot,foreign); // ordinary late region after returning/non-opted source
   Write(p0,PacketType.ClientCamera,CameraWire.Offer(o2)); // genuine new-map offer, no selected frame yet
   Wait(()=>Current()==null,"current snapshot did not withdraw on ordinary map change");
   C(!client.HasFrame,"camera offer alone looked like presentation");
   if(old!=null){
      Drain(old,records);
      var initial=records.Where(r=>r.Status==ReplayLinkStatus.AcceptedInnerPayload).ToArray();
      C(initial.Length==2,"observer logged unselected late region or lost accepted frames");
      C(initial[0].Origin?.WireFrame==frame&&initial[1].Origin?.WireFrame==frame&&records.Any(s=>s.Status==ReplayLinkStatus.SourceWithdrawn),"separate accepted same frame and source epoch withdrawal absent");
      C(initial[0].InnerPayloadSha256==Hash(first)&&initial[1].InnerPayloadSha256==Hash(alternate)&&
        initial[0].Origin?.InnerBytes==first.Length&&initial[1].Origin?.InnerBytes==alternate.Length&&
        initial.All(a=>a.Origin is {HostEpoch:null,HostMap:null,HostContentFrame:null,HostViewRevision:null}),"observer rebuilt bytes or invented a host scope for legacy");
      C(!old.MatchNativeCapture(null,out var n)&&n==null&&!old.IsExactNativePacketStillLinked(null,null),"missing native frame somehow authorized");
      flags.Add("exact accepted bytes preserved; same wire ordinal did not replace identity; unknown host source had no invented scope; old source withdraw");
   }
   client.Disconnect();
   Wait(()=>host.PeerCount==0&&!client.IsConnected,"normal disconnect");
   client.Connect("127.0.0.1",host.Port,()=>0);
   Wait(()=>host.PeerCount==1&&client.IsConnected,"second physical connection");
   var p1=host.GetPeersSnapshot().Single();C(!ReferenceEquals(p1,p0),"actually reused old peer");
   var fresh=(ReplayPayloadLink?)field.GetValue(client);
   C((fresh!=null)==trace&&!ReferenceEquals(p1,p0),"new connection diagnostic default changed");
   Write(p1,PacketType.ClientCamera,CameraWire.Offer(o2));
   Write(p1,PacketType.FrameSnapshot,third);
   Wait(()=>Current()?.BackgroundColor.X==.5f,"new connection wasn't functional");
   var later=new List<ReplayLinkRow>();
   if(fresh!=null){
       C(!ReferenceEquals(old,fresh),"observer reused across actual connection objects");
       Drain(old!,records);Drain(fresh,later);
       var a=records.First(s=>s.Status==ReplayLinkStatus.AcceptedInnerPayload);
       var b=later.Single(s=>s.Status==ReplayLinkStatus.AcceptedInnerPayload);
       C(a.Origin?.RawGeneration==1&&b.Origin?.RawGeneration==1&&a.Origin?.ConnectionStamp!=b.Origin?.ConnectionStamp&&b.InnerPayloadSha256==Hash(third),"same generation/number poisoned other physical connection");
       flags.Add("two real independent connections both raw generation 1, distinct observer and identity, same number with different exact payload");
   }
   C(!records.Concat(later).Any(r=>r.Status is ReplayLinkStatus.BuiltExactMesh or ReplayLinkStatus.NativePacketMatched),"unexpected native claim");
   var unknown=records.Concat(later).Where(r=>r.Status==ReplayLinkStatus.AcceptedInnerPayload).Select(r=>r.Origin?.HostEpoch).ToArray();
   C(unknown.All(x=>x==null),"made up remote map receipt");
   Console.WriteLine(JsonSerializer.Serialize(new{sha,driverSha=Hash(File.ReadAllBytes(typeof(Entry).Assembly.Location)),trace,flags,firstDigest=Hash(first),alternateDigest=Hash(alternate),freshDigest=Hash(third),firstObserver=records,secondObserver=later,nativePresent="NOT_RUN",HActualWriteCorrelation="NOT_OBSERVABLE",export="NOT_WIRED",ReadyForCommands=false,permittedTest="real ClientReplayPipeline + local TCP sending ordinary product frames, fixture sender only; no game, no native hooks, no calls to TryInstall or Queue.PresentKHR"},new JsonSerializerOptions{WriteIndented=true}));return 0;
 }
}
