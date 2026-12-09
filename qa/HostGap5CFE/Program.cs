using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using RimStream.Net; using RimStream.Viewports; using RimStream.ClientInput;
class GapTrial{
 static readonly string product="5CFE084F1796646C376ABBCCF1D27E083ECB0C6F4E52C9EAC328F286C06F3AA5", component="F30DF04077FF0DFF1D9397D997B16D7CB7BF58AB65FC7FE4E07C2033DF0F27F0";
 static string Hash(Type t)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(t.Assembly.Location)));
 static void Assert(bool ok,string tag){if(!ok)throw new Exception(tag);}
 static void Wait(Func<bool> done){var sw=Stopwatch.StartNew();while(!done()){if(sw.ElapsedMilliseconds>5000)throw new TimeoutException();Thread.Sleep(1);}}
 sealed class Hit:IMapHitSnapshot{public bool Allows(int b,bool d,UiPoint p)=>true;}
 record F(ViewStamp Stamp,PointerStart Start,Gesture Up);
 static TcpClient Join(int port){var t=new TcpClient(AddressFamily.InterNetwork){NoDelay=true,ReceiveTimeout=3000,SendTimeout=3000};t.Connect(IPAddress.Loopback,port);return t;}
 static void Echo(TcpClient t){NetworkStream s=t.GetStream();for(int i=0;i<10;i++){byte[] head=new byte[6];s.ReadExactly(head);byte[] data=new byte[BitConverter.ToInt32(head,0)];s.ReadExactly(data);if((PacketType)head[4]!=PacketType.Pong)continue;var nonce=FrameCodec.DecodeBody(head[5],data);Assert(nonce.Length==16,"test receipt");s.Write(FrameCodec.Encode(PacketType.Ping,nonce,out _));return;}throw new Exception("grant receipt");}
 static object Run(int trial){
 Assert(Hash(typeof(StreamHostServer))==product&&Hash(typeof(GapInputCoordinator))==component,"subject identities");
 using var srv=new StreamHostServer(0,()=>0,IPAddress.Loopback);var cam=new HostCameraControl();var cm=new CameraMap(4,164,148,82,74,8,2);var m=new ActiveHostMap(new object(),4,164,148);var access=new HashSet<int>{1,2};
 ViewChannel Channel(HostCameraSession c)=>(ViewChannel)typeof(HostCameraSession).GetField("channel",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(c)!;
 using var gate=new GapInputCoordinator(srv,cam,Channel,()=>m,p=>access.Contains(p.PeerId));gate.Enable(true);
 using var blocked=new ManualResetEventSlim();using var go=new ManualResetEventSlim();int hints=0;srv.PeerConnected+=i=>{if(i==3){blocked.Set();go.Wait(10000);}};srv.PeerReconciliationRequired+=s=>Interlocked.Increment(ref hints);
 using var a=Join(srv.Port);Wait(()=>srv.PeerCount==1);using var b=Join(srv.Port);Wait(()=>srv.PeerCount==2);cam.Pump(srv,cm);var p=srv.GetPeersSnapshot().OrderBy(z=>z.PeerId).ToArray();var old=new GapInputCoordinator.Grant[2];var fresh=new GapInputCoordinator.Grant[2];
 F Frame(int i,int fid){Assert(cam.TryInspect(p[i],out var c)&&c!=null,"camera");var ch=Channel(c!);int xpos=i==0?55:112;Assert(c!.TryAccept(CameraWire.Request(c.Offer.Epoch,new(4,fid,xpos,74,8,2)),out _),"camera request");
 var inv=new Matrix4x4(16,0,0,xpos,0,0,5,1,0,-8,0,74,0,0,0,1);Assert(Matrix4x4.Invert(inv,out var vp),"vp");Assert(ch.Issue(fid,vp,out var fr),"issue");var st=fr!.Stamp;
 var down=new PointerStart(fid,0,st,11,new(.25,.25));return new(st,down,new Gesture(1,fid,0,true,st,st,11,down.At,new(.75,.75),0){PressId=fid});}
 var held=new F[2];for(int i=0;i<2;i++){Assert(gate.Offer(p[i],out var q),"offer");old[i]=q!;held[i]=Frame(i,11+i);Assert(gate.Published(q!,held[i].Stamp,11,new Hit())&&gate.Start(q!,p[i],q!.Nonce,held[i].Start),"initial gesture");}
 using var third=Join(srv.Port);Assert(blocked.Wait(3000),"observer barrier");int high=0,churn=0;try{
 while(srv.GetPeerLifecycleStatus().GapEpoch==0 && churn<40){using(var c=Join(srv.Port)){Wait(()=>srv.PeerCount==4);high=Math.Max(high,srv.GetPeerLifecycleStatus().PendingDeltaCount);}Wait(()=>srv.PeerCount==3);high=Math.Max(high,srv.GetPeerLifecycleStatus().PendingDeltaCount);churn++;}
 var gs=srv.GetPeerLifecycleStatus();Assert(high==64&&gs.GapEpoch==1&&gs.ReconciliationPending&&hints==0,"explicit gap");
 var before=srv.GetPeerLifecycleSnapshot().Online.Select(z=>z.PeerId).Order().ToArray();Assert(before.SequenceEqual(new[]{1,2,3}),"online membership");
 // Deliberately let B access input first: no notification hint and no manual Reconcile before it.
 foreach(var i in new[]{1,0}){Assert(gate.Finish(old[i],p[i],old[i].Nonce,held[i].Up,out _)==HitCondition.Unavailable,"held gesture retired");
 Assert(gate.Offer(p[i],out var n)&&n!.Nonce!=old[i].Nonce&&n.GapEpoch==1,"fresh grant");fresh[i]=n!;Assert(!gate.Published(n!,held[i].Stamp,11,new Hit()),"old frame floor");Assert(p[i].TryEnqueue(PacketType.Pong,n!.Nonce.ToByteArray(),false),"nonce to real socket");}
 Echo(b);Echo(a);var echo=new Dictionary<int,Guid>();Wait(()=>{while(srv.TryDequeue(out var v))if(v!.Type==PacketType.Ping)echo.Add(v.PeerId,new Guid(v.Payload));return echo.Count==2;});
 var coordinates=new List<object>();foreach(var i in new[]{0,1}){var q=fresh[i];var x=Frame(i,40+i);var mine=echo[p[i].PeerId];var other=echo[p[1-i].PeerId];
 Assert(mine==q.Nonce&&mine!=other,"nonce scoped");Assert(!gate.Start(q,p[i],mine,x.Start),"unpublished frame");Assert(gate.Published(q,x.Stamp,11,new Hit()),"new signed frame");Assert(!gate.Start(q,p[i],old[i].Nonce,x.Start)&&!gate.Start(q,p[1-i],mine,x.Start)&&!gate.Start(q,p[i],other,x.Start),"wrong object or nonce");Assert(gate.Start(q,p[i],mine,x.Start),"postgap down");
 Assert(gate.Finish(q,p[i],mine,x.Up,out var g)==HitCondition.Resolved,"postgap up");Assert(g.Start==new MapCell((i==0?55:112)-8,78)&&g.End==new MapCell((i==0?55:112)+8,70),"correct independent camera target");
 Assert(gate.Finish(q,p[i],mine,x.Up,out _)!=HitCondition.Resolved,"duplicate");coordinates.Add(new{peer=p[i].PeerId,start=g.Start.ToString(),end=g.End.ToString()});}
 Assert(hints==0&&p.All(z=>z.IsConnected),"stable peers before observer release");go.Set();Wait(()=>Volatile.Read(ref hints)>0);Assert(gate.Reconcile(),"posthint reconcile");Assert(gate.Offer(p[1],out var bAgain)&&ReferenceEquals(bAgain,fresh[1]),"late hint must not double-revoke B");return new{trial,port=srv.Port,churn,high,gs.GapEpoch,gs.CoalescedTransitions,before,oldHoldsRejected=2,oldSignedFramesRejected=2,unpublishedFreshFramesRejected=2,crossOrStaleInputsRejected=6,freshActions=2,duplicatesRejected=2,coordinates,lateHintKeepsLiveB=true};}finally{go.Set();}
 }
 static int Main(){AssemblyLoadContext.Default.Resolving+=(c,n)=>{var f=Path.Combine(@"D:\Steam\steamapps\common\RimWorld",n.Name+".dll");return File.Exists(f)?c.LoadFromAssemblyPath(f):null;};var runs=Enumerable.Range(1,3).Select(Run).ToArray();Console.WriteLine(JsonSerializer.Serialize(new{utc=DateTime.UtcNow,product,component,runs,scope="QA-authored scenarios: actual local TCP grants/echo, real membership/notifications and T5 control over two signed T4 views; legal gestures/hit snapshot are constructed, no game frame/pixels/world command"},new JsonSerializerOptions{WriteIndented=true}));return 0;}
}
