using System.Net;using System.Net.Sockets;using System.Collections;using System.Reflection;using System.Runtime.Loader;using System.Security.Cryptography;using System.Text;using System.Text.Json;
static class CameraProbe{
 static Assembly M=null!;static Type T(string n)=>M.GetType(n,true)!;
 static object? Call(object o,string n,params object?[] args)=>o.GetType().GetMethod(n)!.Invoke(o,args);
 static object? P(object o,string n)=>o.GetType().GetProperty(n)!.GetValue(o);
 static void Put(object o,string n,object v)=>o.GetType().GetProperty(n)!.SetValue(o,v);
 static int Port(TcpListener l)=>((IPEndPoint)l.LocalEndpoint).Port;
 static IDisposable Client(int port,int dx,int dz){var c=(IDisposable)Activator.CreateInstance(T("RimStream.Render.ClientReplayPipeline"))!;Call(c,"Connect","127.0.0.1",port,(Func<int>)(()=>0));Put(c,"PanX",(float)dx);Put(c,"PanZ",(float)dz);return c;}
 static byte[] Pack(Action<BinaryWriter> fn){using var ms=new MemoryStream();using var w=new BinaryWriter(ms,Encoding.UTF8,true);fn(w);w.Flush();return ms.ToArray();}
 static void Frame(TcpClient c,byte kind,byte[] payload){var bytes=Pack(w=>{w.Write(payload.Length);w.Write(kind);w.Write((byte)0);w.Write(payload);});c.GetStream().Write(bytes);}
 static byte[] ViewBody(bool offer,long epoch,int map,long rev,float x,float z,float h,float ratio) => Pack(w=>{w.Write(0x31435352u);w.Write((byte)1);w.Write((byte)(offer?1:2));w.Write((ushort)0);w.Write(epoch);w.Write(map);if(offer){w.Write(200);w.Write(200);}else w.Write(rev);w.Write(x);w.Write(z);w.Write(h);w.Write(ratio);});
 static (long epoch,int map,long rev,float x,float z) Read(TcpClient c,byte expectKind=2){var s=c.GetStream();c.ReceiveTimeout=3000;byte[] header=new byte[6];s.ReadExactly(header);C(BitConverter.ToInt32(header)==44&&header[4]==30&&header[5]==0,"unexpected outer camera wire");byte[] b=new byte[44];s.ReadExactly(b);C(BitConverter.ToUInt32(b)==0x31435352u && b[4]==1 && b[5]==expectKind,"unexpected camera version/kind");return(BitConverter.ToInt64(b,8),BitConverter.ToInt32(b,16),BitConverter.ToInt64(b,20),BitConverter.ToSingle(b,28),BitConverter.ToSingle(b,32));}
 static void C(bool ok,string why){if(!ok)throw new Exception(why);}
 static void Wait(Func<bool> predicate,string tag,int max=4500){var sw=System.Diagnostics.Stopwatch.StartNew();while(!predicate()){if(sw.ElapsedMilliseconds>=max)throw new TimeoutException(tag);Thread.Sleep(5);}}
 static readonly List<object> notes=new();
 static void Note(string label,string obs)=>notes.Add(new {test=label,result="PASS",observation=obs});
 static void ClientOnly(bool old){
  using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
  using var a=Client(Port(listener),-13,6);using var aWire=listener.AcceptTcpClient();
  using var b=Client(Port(listener),37,-27);using var bWire=listener.AcceptTcpClient();
  Frame(aWire,30,ViewBody(true,781,4,0,60,70,10,1.5f));Frame(bWire,30,ViewBody(true,952,4,0,60,70,10,1.5f));
  void Pump(){Call(a,"PumpIncoming");Call(b,"PumpIncoming");}
  if(old){var t=System.Diagnostics.Stopwatch.StartNew();while(t.ElapsedMilliseconds<800){Pump();Thread.Sleep(4);}C(aWire.Available==0&&bWire.Available==0,"old clients unexpectedly sent bytes");
   Note("legacy negative control","two real client pipelines replayed an offer each but sent 0 upstream bytes after 800 ms of pumping; not evidence of playable views");return;}
  Wait(()=>{Pump();return aWire.Available>=50&&bWire.Available>=50;},"no actual client uplinks");
  var ax=Read(aWire);var bx=Read(bWire);C(ax==(781,4,1,47,76)&&bx==(952,4,1,97,43),"wrong wire positions or epochs");
  C(!(bool)P(a,"HasFrame")!&&!(bool)P(b,"HasFrame")!,"offer alone created frame");
  Note("independent actual uplinks",$"A {ax}; B {bx}; no frame has been issued");
  Put(a,"PanX",-16f);Wait(()=>{Pump();return aWire.Available>=50;},"A revision 2 not observed");var a2=Read(aWire);C(a2==(781,4,2,44,76) && bWire.Available==0,"independent revision broken");Note("local movement","A only changed to (44,76) @2; B sent no redundant request");
 }
 static void Hosted() {
  var type=T("RimStream.Net.StreamHostServer");var c=type.GetConstructors().FirstOrDefault(x=>x.GetParameters().Length==3&&x.GetParameters().Any(y=>y.ParameterType==typeof(IPAddress)));
  C(c!=null,"missing explicit IPAddress bind overload; refusing wildcard listener");
  int port;using(var reservation=new TcpListener(IPAddress.Loopback,0)){reservation.Start();port=Port(reservation);}
  var ca=c!.GetParameters().Select(p=>p.ParameterType==typeof(IPAddress)?(object)IPAddress.Loopback:p.ParameterType==typeof(int)?port:(Func<int>)(()=>0)).ToArray();
  using var server=(IDisposable)c.Invoke(ca);
  var control=Activator.CreateInstance(T("RimStream.Viewports.HostCameraControl"))!;
  object MakeMap(int id)=>Activator.CreateInstance(T("RimStream.Viewports.CameraMap"),id,200,200,75f,68f,10f,1.5f)!;
  object map=MakeMap(4);void Pump()=>Call(control,"Pump",server,map);
  List<object> Rows(){var rows=new List<object>();foreach(var peer in (IEnumerable)Call(server,"GetPeersSnapshot")!){object?[] x={peer,null};if((bool)Call(control,"TryInspect",x)!&&x[1]!=null)rows.Add(x[1]!);}return rows;}
  object? By(long e)=>Rows().FirstOrDefault(row=>(long)P(P(row,"Offer")!,"Epoch")! ==e);
  bool At(long e,long rev,float x,float z){var row=By(e);if(row==null||P(row,"Current") is not object curr)return false;var req=P(curr,"Request")!;return (long)P(req,"Revision")! ==rev && (float)P(req,"X")! ==x && (float)P(req,"Z")! ==z;}
  using var a=new TcpClient();a.Connect(IPAddress.Loopback,port);using var b=new TcpClient();b.Connect(IPAddress.Loopback,port);Wait(()=>{Pump();return a.Available>=50&&b.Available>=50;},"2 host offers not delivered");
  var ax=Read(a,1);var bx=Read(b,1);C(ax.epoch>0&&bx.epoch>0&&ax.epoch!=bx.epoch&&ax.map==4&&bx.map==4,"host offers not distinct");
  Frame(a,30,ViewBody(false,ax.epoch,4,1,36,43,10,1.5f));Frame(b,30,ViewBody(false,bx.epoch,4,1,134,145,10,1.5f));
  Wait(()=>{Pump();return At(ax.epoch,1,36,43)&&At(bx.epoch,1,134,145);},"host did not independently admit both requests");Note("host production pump","2 concurrently connected sockets moved to distinct host-stored views: A (36,43), B (134,145)");
  Frame(a,30,ViewBody(false,ax.epoch,4,1,37,43,10,1.5f));Frame(b,30,ViewBody(false,bx.epoch,4,2,144,150,10,1.5f));Wait(()=>{Pump();return (long)P(By(ax.epoch)!,"Rejected")!>0 && At(bx.epoch,2,144,150);},"old A revision and independent B update");C(At(ax.epoch,1,36,43),"stale revision moved A");Note("superseded camera request","A's repeated revision did not move A; B advanced, same socket");
  a.Close();Wait(()=>{Pump();return By(ax.epoch)==null&&At(bx.epoch,2,144,150);},"departure invalidated wrong peer");
  using var anew=new TcpClient();anew.Connect(IPAddress.Loopback,port);Wait(()=>{Pump();return anew.Available>=50;},"A rejoin no offer");var next=Read(anew,1);C(next.epoch!=ax.epoch&& next.epoch!=bx.epoch,"rejoined A reused session");Frame(anew,30,ViewBody(false,ax.epoch,4,2,44,50,10,1.5f));Wait(()=>{Pump();return (long)P(By(next.epoch)!,"Rejected")!>0;},"stale pre-reconnect camera not rejected");C(P(By(next.epoch)!,"Current")==null&&At(bx.epoch,2,144,150),"new A altered others");Note("reconnect","A old ticket invalid, B state persisted; stale request did not establish a current view");
  map=MakeMap(7);Wait(()=>{Pump();return b.Available>=50&&anew.Available>=50;},"updated map no offers");var bnew=Read(b,1);var arenew=Read(anew,1);C(bnew.map==7&&arenew.map==7&&By(ax.epoch)==null&&By(bx.epoch)==null,"map change failed");Note("map transition","both receive fresh map 7 offers; old bindings absent; no frames/pixels/input permission tested");
 }
 static void EndToEnd(){
  var c=T("RimStream.Net.StreamHostServer").GetConstructors().Single(x=>x.GetParameters().Length==3&&x.GetParameters().Any(y=>y.ParameterType==typeof(IPAddress)));
  object[] args=c.GetParameters().Select(p=>p.ParameterType==typeof(IPAddress)?(object)IPAddress.Loopback:p.ParameterType==typeof(int)?0:(Func<int>)(()=>0)).ToArray();
  using var server=(IDisposable)c.Invoke(args);int port=(int)P(server,"Port")!;C(port>0,"zero port not mapped to bound endpoint");
  var ctl=Activator.CreateInstance(T("RimStream.Viewports.HostCameraControl"))!;var map=Activator.CreateInstance(T("RimStream.Viewports.CameraMap"),9,220,220,100f,105f,12f,1.5f)!;
  using var a=Client(port,-42,6);using var b=Client(port,31,-17);
  void Pump(){Call(ctl,"Pump",server,map);Call(a,"PumpIncoming");Call(b,"PumpIncoming");}
  Dictionary<long,(float x,float z,long rev)> Inspect(){var result=new Dictionary<long,(float,float,long)>();foreach(var peer in (IEnumerable)Call(server,"GetPeersSnapshot")!){
   object?[] q={peer,null};if(!(bool)Call(ctl,"TryInspect",q)!||q[1] is not object row||P(row,"Current") is not object current)continue;
   var req=P(current,"Request")!;long epoch=(long)P(P(row,"Offer")!,"Epoch")!;result.Add(epoch,((float)P(req,"X")!,(float)P(req,"Z")!,(long)P(req,"Revision")!));}return result;}
  Wait(()=>{Pump();var d=Inspect();return d.ContainsValue((58,111,1))&&d.ContainsValue((131,88,1));},"actual clients did not reach host two independent views");
  var d=Inspect();long eA=d.Single(x=>x.Value.x==58).Key,eB=d.Single(x=>x.Value.x==131).Key;C(eA!=eB,"same epoch");
  Put(a,"PanX",-29f);Wait(()=>{Pump();var accepted=Inspect();return accepted.TryGetValue(eA,out var A)&&A==(71,111,2)&&accepted.TryGetValue(eB,out var B)&&B==(131,88,1);},"own movement changed wrong host-visible state");
  C(!(bool)P(a,"HasFrame")!&&!(bool)P(b,"HasFrame")!,"fixture unexpectedly delivered frame");Note("actual production client-to-host on two peers","A (58,111) then (71,111) rev2; B (131,88) remains rev1; both client HasFrame false throughout final observation; this is real camera request reception, not presentation");
 }
 static int Main(string[] args){
  var dll=Path.GetFullPath(args[0]);var game=Path.GetFullPath(args[1]);var mode=args[2];string hash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll)));if(!string.Equals(hash,args[3],StringComparison.OrdinalIgnoreCase))return 2;
  AssemblyLoadContext.Default.Resolving+=(ctx,n)=>{var p=Path.Combine(game,n.Name+".dll");return File.Exists(p)?ctx.LoadFromAssemblyPath(p):null;};M=AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
  bool ok=true;try{if(mode=="legacy")ClientOnly(true);else if(mode=="uplink")ClientOnly(false);else if(mode=="host"){Hosted();EndToEnd();}else throw new Exception("unknown mode");}catch(Exception e){ok=false;notes.Add(new{test=mode,result="FAIL",error=e.GetBaseException().Message});}
  Console.WriteLine(JsonSerializer.Serialize(new{utc=DateTime.UtcNow.ToString("o"),dll,sha256=hash,mode,scope="Windows production assembly APIs, actual localhost TCP; host map descriptor is a fixture; no game frame or interactive permission",results=notes},new JsonSerializerOptions{WriteIndented=true}));return ok?0:1;
 }
}