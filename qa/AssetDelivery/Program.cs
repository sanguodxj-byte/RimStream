using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using RimStream.Net;
using RimStream.Sync;
using Waylith.Graphics.Textures;
using Waylith.Rendering;

static class Entry {
    static int Main(string[] args) {
        bool frames=args.Length==3 && args[2]=="--frame-client", scope=args.Length==3 && args[2]=="--scope",threshold=args.Length==3 && args[2]=="--threshold";if(args.Length!=2 && !frames && !scope && !threshold)return 2;
        string dll=Path.GetFullPath(args[0]),root=Path.GetFullPath(args[1]);
        AssemblyLoadContext.Default.Resolving+=(c,n)=>{string p=n.Name=="RimStream"?dll:Path.Combine(root,n.Name+".dll");return File.Exists(p)?c.LoadFromAssemblyPath(p):null;};
        return frames?FrameClientProbe.Run(dll):Cases.Run(dll,root,scope,threshold);
    }
}
static partial class Cases {
    static readonly List<string> observations=new();
    static void Check(bool yes,string problem){if(!yes)throw new Exception(problem);}
    static void Note(string message)=>observations.Add(message);
    sealed class Pipe:IDisposable {
        readonly TcpListener listener = new(IPAddress.Loopback,0);
        readonly TcpClient reader=new();
        public StreamPeer Peer {get;}
        public PeerAssetState State=new();
        int pause; readonly ManualResetEventSlim parked=new(false),release=new(false); const byte Sentinel=242;
        public Pipe(){
            listener.Start();reader.Connect("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port);
            var tx=listener.AcceptTcpClient();listener.Stop();
            reader.ReceiveTimeout=5000;
            Peer=new StreamPeer(1,tx,_=>{},_=>{},new NetStats(),()=>{ if(Volatile.Read(ref pause)!=0){parked.Set();release.Wait(7500);}return 0; });
        }
        public int WireFrames,DecodedFrames;
        public void ParkWith(int fillers){
            release.Reset();parked.Reset();Volatile.Write(ref pause,1);
            Check(Peer.TryEnqueue(PacketType.Ping,new byte[]{17})&&parked.Wait(5000),"sender gate");
            for(int i=0;i<fillers;i++)Check(Peer.TryEnqueue(PacketType.Ping,new byte[]{17}),"filler not accepted");
        }
        public void PauseAndFill(int free=0) {
            release.Reset();parked.Reset();Volatile.Write(ref pause,1); Check(Peer.TryEnqueue(PacketType.Ping,new byte[]{17}),"could not prime sender gate"); Check(parked.Wait(5000),"sender did not reach controlled gate");
            int count=0;byte[] heartbeat={17};
            while(count<(free==1?255:300) && Peer.TryEnqueue(PacketType.Ping,heartbeat))count++;
            Check(free==1?count==255:count==256,"known queue size changed: "+count);
            Note($"bounded local FIFO temporarily occupied: {count} one-byte heartbeats admitted, available slots={free}");
        }
        public List<(PacketType kind,byte[] data)> Drain() {
            Volatile.Write(ref pause,0);release.Set();
            var sw=System.Diagnostics.Stopwatch.StartNew();
            while(!Peer.TryEnqueue(PacketType.Ping,new byte[]{Sentinel})){
                if(sw.ElapsedMilliseconds>5000)throw new Exception("no queue progress");Thread.Sleep(5);
            }
            var l=new List<(PacketType,byte[])>();var stream=reader.GetStream();
            while(true){
                byte[] h=new byte[6];stream.ReadExactly(h);int size=BitConverter.ToInt32(h);
                Check(size>=0&&size<65536,"unexpected QA frame length");
                var payload=new byte[size];stream.ReadExactly(payload);
                var kind=(PacketType)h[4];if(kind==PacketType.FrameSnapshot)WireFrames++;var data=FrameCodec.DecodeBody(h[5],payload);if(kind==PacketType.FrameSnapshot){StreamSerializer.ReadFrame(data);DecodedFrames++;}
                if(kind==PacketType.Ping && data.SequenceEqual(new byte[]{Sentinel}))return l;
                if(kind!=PacketType.Ping)l.Add((kind,data));
            }
        }
        public void Dispose(){Volatile.Write(ref pause,0);release.Set();Peer.Dispose();reader.Dispose();listener.Stop();}
    }
    static Texture2D Texture() {
        var t=new Texture2D(1,1,LoadedTextureFormat.Rgba32,false,1,createUninitialized:false){Name="qa-white-1px"};
        var px=t.CpuData!.Levels[0]; px[0]=11;px[1]=73;px[2]=178;px[3]=255;t.CpuData.MarkDirty();return t;
    }
    static Material Mat(Texture tex){
        
        var materialShader=ShaderRegistry.Default;
        var mat=new Material(materialShader,"QA-material");
        mat.SetTexture(ShaderPropertyId.GetOrCreate("_MainTex"),tex);return mat;
    }
    static void RawRetry(){
        var t=Texture();using var pipe=new Pipe();
        pipe.PauseAndFill();int id=HostAssetRegistry.EnsureTextureSynced(t,pipe.Peer,pipe.State);
        Check(id==0,"refused texture yielded usable ID "+id);Check(pipe.State.SentTextures.Count==0,"refused texture marked as sent");
        Check(pipe.Drain().Count==0,"refused texture unexpectedly transmitted");id=HostAssetRegistry.EnsureTextureSynced(t,pipe.Peer,pipe.State);
        var a=pipe.Drain();Check(id>0&&a.Count==1&&a[0].kind==PacketType.TextureDefine,"missing retried TextureDefine");
        var tex=StreamSerializer.ReadTexture(a[0].data);
        Check(tex.TextureId==id&&tex.Level0Bytes.SequenceEqual(new byte[]{11,73,178,255}),"wire has wrong texture ID/bytes");
        Note($"refused=0, accepted id={id}, exact (11,73,178,255) received after retry");
    }
    static void DependencyRetry(){
        var t=Texture();var m=Mat(t);using var pipe=new Pipe();
        pipe.PauseAndFill();HostAssetRegistry.EnsureMaterialSynced(m,pipe.Peer,pipe.State);
        Check(pipe.State.SentTextures.Count==0&&pipe.State.SentMaterials.Count==0,"deferred dependency marked admitted");
        Check(pipe.Drain().Count==0,"definition arrived despite refusal");
        HostAssetRegistry.EnsureMaterialSynced(m,pipe.Peer,pipe.State);var a=pipe.Drain();
        Check(a.Count==2 && a[0].kind==PacketType.TextureDefine && a[1].kind==PacketType.MaterialDefine,"retry must produce exactly TextureDefine->MaterialDefine");
        var tp=StreamSerializer.ReadTexture(a[0].data);var mp=StreamSerializer.ReadMaterial(a[1].data);
        Check(mp.MaterialId==m.Id && mp.Properties.Any(p=>p.Kind==PropValueKind.Texture&&p.TextureId==tp.TextureId&&p.Name=="_MainTex"),"wire material references a different/missing texture");
        HostAssetRegistry.EnsureMaterialSynced(m,pipe.Peer,pipe.State);Check(pipe.Drain().Count==0,"unchanged material repeated definitions");
        Note($"wire TextureDefine ID {tp.TextureId} then MaterialDefine ID {mp.MaterialId} referencing it; unchanged revisit silent");
    }
    static void MaterialOnlyRetry(){
        var t=Texture();var m=Mat(t);using var pipe=new Pipe();
        int id=HostAssetRegistry.EnsureTextureSynced(t,pipe.Peer,pipe.State);Check(id>0 && pipe.Drain().Single().kind==PacketType.TextureDefine,"prime texture not delivered");
        pipe.PauseAndFill();HostAssetRegistry.EnsureMaterialSynced(m,pipe.Peer,pipe.State);
        Check(!pipe.State.SentMaterials.ContainsKey(m.Id),"rejected material marked admitted");
        Check(pipe.Drain().Count==0,"failed material unexpectedly arrived");
        HostAssetRegistry.EnsureMaterialSynced(m,pipe.Peer,pipe.State);var a=pipe.Drain();
        Check(a.Count==1&&a[0].kind==PacketType.MaterialDefine&&StreamSerializer.ReadMaterial(a[0].data).Properties.Any(p=>p.TextureId==id),"only material should retry with prior texture");
        Note("material-only rejection recovered without resending an unchanged texture");
    }
    static void OneSlotAndShared() {
        var t=Texture();var m=Mat(t);var shared=Mat(t);using var p=new Pipe();
        p.PauseAndFill(1);HostAssetRegistry.EnsureMaterialSynced(m,p.Peer,p.State);Check(p.State.SentTextures.Count==1 && p.State.SentMaterials.Count==0,"single slot must admit only the dependency");
        var a=p.Drain();Check(a.Count==1 && a[0].kind==PacketType.TextureDefine,"only texture should cross in first wave");int id=StreamSerializer.ReadTexture(a[0].data).TextureId;
        HostAssetRegistry.EnsureMaterialSynced(m,p.Peer,p.State);HostAssetRegistry.EnsureMaterialSynced(shared,p.Peer,p.State);a=p.Drain();
        Check(a.Count==2 && a.All(x=>x.kind==PacketType.MaterialDefine),"sibling material retransmitted already admitted texture");
        var mats=a.Select(x=>StreamSerializer.ReadMaterial(x.data)).ToArray();Check(mats[0].MaterialId==m.Id && mats[1].MaterialId==shared.Id && mats.All(mp=>mp.Properties.Any(x=>x.Kind==PropValueKind.Texture && x.TextureId==id)),"both materials must bind same real texture");
        Note("only one slot: texture admitted, material legitimately rejected; later both materials bind it with zero duplicate TextureDefine");
    }
    static int ScopeCheck(string dll) {
        bool ok=true;string? error=null;observations.Clear();
        try{
            var t=Texture();using var slow=new Pipe();using var fast=new Pipe();var begin=typeof(PeerAssetState).GetMethod("BeginAssetFrame")??throw new Exception("missing capture scope");
            using((IDisposable)begin.Invoke(slow.State,null)!){
                slow.PauseAndFill();int first=HostAssetRegistry.EnsureTextureSynced(t,slow.Peer,slow.State);
                Check(first==0 && slow.State.SentTextures.Count==0,"rejected slow peer falsely sent");
                using((IDisposable)begin.Invoke(fast.State,null)!){int id=HostAssetRegistry.EnsureTextureSynced(t,fast.Peer,fast.State);var seen=fast.Drain();Check(id>0&&seen.Count==1&&seen[0].kind==PacketType.TextureDefine&&StreamSerializer.ReadTexture(seen[0].data).Level0Bytes.SequenceEqual(new byte[]{11,73,178,255}),"same asset on healthy peer was suppressed");}
                Check(slow.Drain().Count==0,"slow refusal unexpectedly delivered");for(int i=0;i<63;i++)Check(HostAssetRegistry.EnsureTextureSynced(t,slow.Peer,slow.State)==0,"another same-capture retry was performed");
                Check(slow.Drain().Count==0&&slow.State.SentTextures.Count==0,"same capture enqueued asset on late queue capacity");Note("healthy peer got exact pixels while slow peer was blocked; same capture stayed unqueued even after capacity became available");
            }
            using((IDisposable)begin.Invoke(slow.State,null)!){int id=HostAssetRegistry.EnsureTextureSynced(t,slow.Peer,slow.State);var got=slow.Drain();Check(id>0&&got.Count==1&&got[0].kind==PacketType.TextureDefine&&StreamSerializer.ReadTexture(got[0].data).TextureId==id,"new capture failed to retry");}
            Note("next slow-peer capture admitted the same ID once, actually received through local TCP; no peer reset");
        }catch(Exception e){ok=false;error=e.GetBaseException().Message;}
        Console.WriteLine(JsonSerializer.Serialize(new{utc=DateTime.UtcNow.ToString("o"),dll,sha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll))),scope="QA-authored independent two-peer one-pixel frame-scope regression; public production methods and actual TCP",result=ok?"PASS":"FAIL",observations,error},new JsonSerializerOptions{WriteIndented=true}));return ok?0:1;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run(string dll,string game,bool scope,bool threshold){
        using var assetPack=Waylith.Assets.AssetPack.TryOpen(Path.Combine(game,"Assets.zip"))??throw new InvalidOperationException("installed shader package not available"); ShaderSourceLoader.UseAssetPack(assetPack); if(scope)return ScopeCheck(dll); if(threshold)return Threshold(dll);
        if(Environment.GetEnvironmentVariable("RIMSTREAM_QA_TYPES")=="1"){foreach(var type in new[]{typeof(Shader),typeof(ShaderProgramDefinition),typeof(MaterialLayout),typeof(Material)}){Console.WriteLine(type.FullName);foreach(var c in type.GetConstructors()){Console.WriteLine(string.Join(", ",c.GetParameters().Select(p=>p.ParameterType.Name+" "+p.Name+"="+(p.IsOptional?p.DefaultValue:"<required>"))));}foreach(var p in type.GetProperties(BindingFlags.Public|BindingFlags.Static)){Console.WriteLine("STATIC "+p.Name);} }return 0;} var results=new List<object>();bool ok=true;
        foreach(var c in new(string name,Action work)[]{("texture rejection/retry on same connection",RawRetry),("texture then material FIFO and quiet revisit",DependencyRetry),("material-only retry",MaterialOnlyRetry),("single slot and two material consumers",OneSlotAndShared)}) {
            observations.Clear();string? error=null;var sw=System.Diagnostics.Stopwatch.StartNew();try{c.work();}catch(Exception e){ok=false;while(e.InnerException!=null)e=e.InnerException;error=e.GetType().Name+": "+e.Message;}
            results.Add(new{test=c.name,result=error==null?"PASS":"FAIL",ms=sw.ElapsedMilliseconds,observations=observations.ToArray(),error});
        }
        Console.WriteLine(JsonSerializer.Serialize(new{utc=DateTime.UtcNow.ToString("o"),dll,sha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll))),scope="real host asset/peer APIs, bounded local loopback FIFO; no game, GPU, external network or deployment",results},new JsonSerializerOptions{WriteIndented=true}));
        return ok?0:1;
    }
}