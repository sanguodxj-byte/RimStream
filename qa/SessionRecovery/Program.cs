using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Runs the supplied real RimStream assembly as a client to an ephemeral, loopback-only
// QA peer. No product server, Steam, GABS, RimWorld process, profile or save is used.
static class Probe {
    static readonly List<object> Results = new();
    static readonly List<string> Events = new();
    static Assembly Mod = null!;
    static Type T(string s) => Mod.GetType(s, true)!;
    static object? Call(object o,string s,params object?[] args) => o.GetType().GetMethod(s,BindingFlags.Public|BindingFlags.Instance)!.Invoke(o,args);
    static V Get<V>(object o,string name) => (V)o.GetType().GetProperty(name)!.GetValue(o)!;
    static bool HasProperty(object o,string name) => o.GetType().GetProperty(name)!=null;
    static void Need(bool ok,string msg) { if(!ok)throw new Exception(msg); }
    static void Mark(string s){ Events.Add(s); }
    static void Wait(Func<bool> predicate,string expectation,int timeout=8500) {
        var watch=Stopwatch.StartNew();
        while(!predicate()) { if(watch.ElapsedMilliseconds>timeout)throw new TimeoutException(expectation); Thread.Sleep(10); }
    }
    static TcpClient Accept(TcpListener s){using var t=new CancellationTokenSource(8500); return s.AcceptTcpClientAsync(t.Token).GetAwaiter().GetResult();}
    static void StopPeer(TcpClient peer){peer.Client.Shutdown(SocketShutdown.Both);peer.Close();}
    static byte[] Bytes(Action<BinaryWriter> fn) {using var ms=new MemoryStream(); using var bw=new BinaryWriter(ms,Encoding.UTF8,true); fn(bw);bw.Flush();return ms.ToArray();}
    static byte[] Wire(byte type,byte[] payload) => Bytes(w=>{w.Write(payload.Length);w.Write(type);w.Write((byte)0);w.Write(payload);});
    static void Send(TcpClient c,byte type,byte[] payload)=>c.GetStream().Write(Wire(type,payload));
    static byte[] Tex(int id,int rgba32,bool first)=>Bytes(w=>{ w.Write(id); w.Write(1);w.Write(first?"warm":"cool");w.Write("");w.Write(1);w.Write(1);w.Write(rgba32);w.Write(false);w.Write(0);w.Write(0);w.Write(4);w.Write(first?new byte[]{255,0,0,255}:new byte[]{0,0,255,255}); });
    // Non-empty protocol snapshot, empty draw list: can prove host frame accepted,
    // not that GPU presentation, all dependencies or game content is correct.
    static byte[] Frame(int frameNumber,bool property=false)=>Bytes(w=>{w.Write(frameNumber);for(int m=0;m<3;m++)for(int i=0;i<16;i++)w.Write(i%5==0?1f:0f);w.Write(-1);for(int i=0;i<7;i++)w.Write(i==6?1f:0f);w.Write(property?1:0);if(property){w.Write("_QABarrier");w.Write((byte)1);w.Write(1f);}w.Write(0);});
    static TcpListener Local(){var s=new TcpListener(IPAddress.Loopback,0);s.Start(2);return s;}
    static string S(object? o)=>o?.ToString()??"null";
    static int Port(TcpListener s)=>((IPEndPoint)s.LocalEndpoint).Port;
    static void Transport() {
        using var listener=Local();using var obj=(IDisposable)Activator.CreateInstance(T("RimStream.Net.StreamClientConnection"),"127.0.0.1",Port(listener),(Func<int>)(()=>0))!;
        using var a=Accept(listener);Wait(()=>Get<bool>(obj,"IsConnected"),"A not connected");
        var stats=Get<object>(obj,"Stats");
        int ga=HasProperty(obj,"ActiveGeneration")?Get<int>(obj,"ActiveGeneration"):-1;
        Send(a,40,new byte[]{11});Send(a,20,Frame(111));
        Wait(()=>Get<int>(stats,"LastFrameRawBytes")==Frame(111).Length,"A barrier not received");
        Mark("A: public receive statistic observed after stale Ping was queued; old packets left unread");
        var tail=Wire(20,Frame(112));a.GetStream().Write(tail,0,tail.Length/2);StopPeer(a);
        using var b=Accept(listener);Wait(()=>Get<bool>(obj,"IsConnected"),"B not connected");
        Send(b,40,new byte[]{22}); var poll=new object?[]{null};
        Wait(()=> (bool)Call(obj,"TryDequeue",poll)!,"no packet after reconnect");
        var pkt=poll[0]!; var data=Get<byte[]>(pkt,"Payload"); int peer=Get<int>(pkt,"PeerId");
        Need(data.SequenceEqual(new byte[]{22}),"old/unexpected packet after reconnect, first="+string.Join(",",data.Take(8)));
        int gb=Get<int>(obj,"ActiveGeneration");Need(ga>0 && gb>ga && peer==gb,"packet generation mismatch");
        Mark($"B: only new Ping reached consumer, A={ga}, B={gb}, packetPeer={peer}");
        Send(b,40,new byte[]{33});byte[] boundary=Frame(119,true);Send(b,20,boundary);
        Wait(()=>Get<int>(stats,"LastFrameRawBytes")==boundary.Length,"B barrier not received");StopPeer(b);
        using var c=Accept(listener);Send(c,40,new byte[]{44});
        Wait(()=> (bool)Call(obj,"TryDequeue",poll)!,"C packet missing");var cp=poll[0]!;
        Need(Get<byte[]>(cp,"Payload").SequenceEqual(new byte[]{44}) && Get<int>(cp,"PeerId")==Get<int>(obj,"ActiveGeneration") && Get<int>(cp,"PeerId")>gb,"second reconnect stale/wrong generation");
        Mark("C: second automatic reconnect delivered only the new-generation marker");
    }
    static void Replay(string game) {
        using var listener=Local();using var obj=(IDisposable)Activator.CreateInstance(T("RimStream.Render.ClientReplayPipeline"))!;
        Call(obj,"Connect","127.0.0.1",Port(listener),(Func<int>)(()=>0));
        using var a=Accept(listener);
        var et=T("RimStream.Sync.TexturePacket").GetField("Format")!.FieldType;
        int rgba32=Convert.ToInt32(Enum.Parse(et,"Rgba32"));
        Send(a,11,Tex(7,rgba32,true));Send(a,11,Tex(8,rgba32,true));Send(a,20,Frame(111));
        void Pump()=>Call(obj,"PumpIncoming");
        Wait(()=>{Pump();return Get<bool>(obj,"HasFrame") && Get<int>(obj,"TextureCount")==2;},"A frame + two authored 1px textures failed to enter production replay");
        Mark("A: HasFrame true; TextureCount 2 (IDs 7,8)");StopPeer(a);
        using var b=Accept(listener);
        // B is silent. This must work even when main-thread Pump missed the disconnected interval
        // and no data on B ever arrived. EOF alone does not establish a new frame.
        Wait(()=>{Pump();return !Get<bool>(obj,"HasFrame") && Get<int>(obj,"TextureCount")==0;},"B silent after reconnect still exposes A frame/assets",2000);
        Mark("B/silent: old frame and both asset records cleared without new payload");
        Send(b,11,Tex(7,rgba32,false));Wait(()=>{Pump();return Get<int>(obj,"TextureCount")==1;},"reused texture ID not accepted");
        Need(!Get<bool>(obj,"HasFrame"),"texture alone resurrected old frame");
        Mark("B/asset-only: ID 7 accepted again, no frame retained");
        Send(b,20,Frame(1));Wait(()=>{Pump();return Get<bool>(obj,"HasFrame");},"B first fresh frame not accepted");
        Need(Get<int>(obj,"TextureCount")==1 && Get<int>(obj,"FallbackTextureCount")==0,"B texture not native/duplicate");
        Mark("B: new snapshot accepted; one definition, no fallback (pixel output not tested)");
        StopPeer(b);using var c=Accept(listener);Wait(()=>{Pump();return !Get<bool>(obj,"HasFrame") && Get<int>(obj,"TextureCount")==0;},"second reconnect not cleared",2000);
        Mark("C/silent: after another automatic reconnect state empty");
    }
    static object PublicMember(object o,string n) => o.GetType().GetProperty(n)?.GetValue(o) ?? o.GetType().GetField(n)!.GetValue(o)!;
    static byte[] TexPixels(object tex) => (byte[])((Array)PublicMember(PublicMember(tex,"CpuData"),"Levels")).GetValue(0)!;
    static void AssetData() {
        using var store=(IDisposable)Activator.CreateInstance(T("RimStream.Sync.ClientAssetStore"))!;
        var fmt=T("RimStream.Sync.TexturePacket").GetField("Format")!.FieldType;
        int f=Convert.ToInt32(Enum.Parse(fmt,"Rgba32"));
        object ApplyAndRead(bool first){
            var pkt=T("RimStream.Sync.StreamSerializer").GetMethod("ReadTexture")!.Invoke(null,new object[]{Tex(7,f,first)})!;
            Call(store,"ApplyTexture",pkt);
            object?[] a={7,null};Need((bool)Call(store,"TryGetTexture",a)!,"texture id absent");return a[1]!;
        }
        object before=ApplyAndRead(true);Need(TexPixels(before).Take(4).SequenceEqual(new byte[]{255,0,0,255}),"A pixels incorrect");
        Call(store,"Clear");object?[] q={7,null};Need(!(bool)Call(store,"TryGetTexture",q)!,"clear left old ID present");
        object after=ApplyAndRead(false);Need(!ReferenceEquals(before,after),"same CPU texture reused");
        Need(TexPixels(after).Take(4).SequenceEqual(new byte[]{0,0,255,255}),"B pixels incorrect");
        Mark("AssetStore: A CPU RGBA=(255,0,0,255); explicit Clear and same ID+revision; B CPU RGBA=(0,0,255,255). This is component evidence, not a GPU screenshot.");
    }
    static int Main(string[] args){
        if(args.Length!=2){Console.Error.WriteLine("Probe <built RimStream.dll> <local game assembly directory>");return 2;}
        var dll=Path.GetFullPath(args[0]); var game=Path.GetFullPath(args[1]);
        AssemblyLoadContext.Default.Resolving+=(ctx,n)=>{string path=Path.Combine(game,n.Name+".dll");return File.Exists(path)?ctx.LoadFromAssemblyPath(path):null;};
        Mod=AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
        var hash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll)));
        bool success=true;
        foreach(var c in new(string name,Action test)[]{("transport stale backlog and two reconnects",Transport),("production replay/cache and recycled numeric ID",()=>Replay(game)),("raw RGBA identity across asset-store reset",AssetData)}){
            Events.Clear();var sw=Stopwatch.StartNew();string? error=null;try{c.test();}catch(Exception e){success=false;while(e.InnerException!=null)e=e.InnerException;error=e.GetType().Name+": "+e.Message;}
            Results.Add(new{test=c.name,result=error==null?"PASS":"FAIL",ms=sw.ElapsedMilliseconds,observations=Events.ToArray(),error});
        }
        Console.WriteLine(JsonSerializer.Serialize(new{utc=DateTime.UtcNow.ToString("o"),scope="Windows in-process managed production client, transient loopback peer; no GPU or game process",dll,sha256=hash,results=Results},new JsonSerializerOptions{WriteIndented=true}));return success?0:1;
    }
}