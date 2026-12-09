using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using RimStream.Net;
using RimStream.Render;
using RimStream.Sync;
using RimStream.Viewports;
using Verse;
using Waylith.Rendering;
using Unity.Collections;
using M=UnityEngine.Matrix4x4;
using V=UnityEngine.Vector3;
using Q=UnityEngine.Quaternion;
using N=System.Numerics.Vector3;

static class IndependentRoute {
 static string Sha(byte[] b)=>Convert.ToHexString(SHA256.HashData(b));
 const BindingFlags All=BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Instance;
 const string Expected="60A415940A06503D4B4FEBB2468290E4F630A4E76DF3242971006DDCCF19D0CB";
 static void C(bool y,string m){if(!y)throw new InvalidOperationException(m);}
 record Row(int Frame,int Kind,int Draws,int Deferred,RegionSource? Region,float[] X,string[] Referenced,int TexDefinitions,int MeshDefinitions,int MatDefinitions);
 sealed class Viewer:IDisposable {
    public readonly StreamClientConnection link;
    public CameraOffer offer;
    public bool ad;
    readonly Dictionary<int,string> tex=new();
    readonly HashSet<int> meshes=new();
    readonly Dictionary<int,int[]> mats=new();
    public Row? Latest;
    public Viewer(int port){link=new("127.0.0.1",port,()=>0);}
    public void Read() {
      while(link.TryDequeue(out var q)) {
        if(q?.PeerId!=link.ActiveGeneration)continue;
        switch(q.Type) {
          case PacketType.ClientCamera:
            if(CameraWire.TryOffer(q.Payload,out var next))offer=next;
            else if(CameraWire.IsPawnCapability(q.Payload,offer))ad=true;break;
          case PacketType.TextureDefine:
            var pixels=StreamSerializer.ReadTexture(q.Payload);tex[pixels.TextureId]=Sha(pixels.Level0Bytes);break;
          case PacketType.MaterialDefine:
            var m=StreamSerializer.ReadMaterial(q.Payload);var ids=m.Properties.Where(p=>p.Kind==PropValueKind.Texture).Select(p=>p.TextureId).Distinct().ToArray();
            C(ids.All(tex.ContainsKey),"asset FIFO: material before texture");mats[m.MaterialId]=ids;break;
          case PacketType.MeshDefine:
            meshes.Add(StreamSerializer.ReadMesh(q.Payload).MeshId);break;
          case PacketType.FrameSnapshot:
            var f=StreamSerializer.ReadFrame(q.Payload);C(f.Draws.All(d=>meshes.Contains(d.MeshId)&&mats.ContainsKey(d.MaterialId)),"asset FIFO: frame before definition");
            Latest=new(f.FrameNumber,(int?)f.Region?.Kind??0,f.Draws.Length,f.DeferredDraws,f.Region,
                       f.Draws.Select(d=>d.Matrix.M14).ToArray(),f.Draws.SelectMany(d=>mats[d.MaterialId]).Select(id=>tex[id]).Order().ToArray(),tex.Count,meshes.Count,mats.Count);
            break;
        }
      }
    }
    public void Ask(int kind,long rev,int x) {
       var r=new ViewRequest(offer.Map.Id,rev,x,12,4,1);
       C(link.TrySend(PacketType.ClientCamera,kind==4?CameraWire.PawnRequest(offer.Epoch,r):kind==3?CameraWire.RegionRequest(offer.Epoch,r):CameraWire.Request(offer.Epoch,r)),"test request not enqueued");
    }
    public void Dispose()=>link.Dispose();
 }
 public static void Run(Map map,PawnRenderNode root,byte[][] native) {
    string sha=Sha(File.ReadAllBytes(typeof(HostCapturePipeline).Assembly.Location));
    string[] hashes=native.Select(Sha).ToArray();
    C(sha==Expected&&hashes.Distinct().Count()==5&&hashes[2]=="394942946B11C98F69956C22D8264639DE248DA2391EAB8EACB550C3550CDDEE","unexpected real fixture image/target identity");
    string[] left=hashes[..3].Order().ToArray();string[] right=hashes[3..].Order().ToArray();
    using var listener=new StreamHostServer(0,()=>0,IPAddress.Loopback);using var host=new HostCapturePipeline();
    typeof(HostCapturePipeline).GetField("_server",All)!.SetValue(host,listener);
    using var a=new Viewer(listener.Port);using var b=new Viewer(listener.Port);using var legacy=new Viewer(listener.Port);
    var all=new List<Viewer>{a,b,legacy};var rows=new List<object>();int serial=0;
    var dv=M.ToNumerics(M.Scale(new V(1,1,-1))*M.Rotate(Q.Inverse(Q.Euler(90,0,0)))*M.Translate(new V(-44,-35,-12)));
    var dp=M.ToNumerics(M.Ortho(-4,4,-4,4,.3f,1000));var cam=new CameraView(dv,dp,dp*dv,-1);
    void Tick(){using var f=MeshDrawFrame.Rent(++serial,cam,MeshDrawFrame.RentList(),MeshDrawFrame.RentList(),N.UnitY);host.OnMapFrameCaptured(f,200);foreach(var x in all)x.Read();Thread.Sleep(9);}
    void Wait(Func<bool> b,string s){var time=Stopwatch.StartNew();while(!b()){if(time.ElapsedMilliseconds>6500)throw new TimeoutException(s+": "+string.Join(" / ",all.Select(v=>v.Latest?.ToString())));Tick();}}
    bool Is(Viewer v,int k,int count,long rev=1)=>v.Latest is {} f&&f.Kind==k&&f.Draws==count&&
       (k==0?f.Region==null:f.Region is {Interactive:false} s&&s.ViewRevision==rev&&s.Epoch==v.offer.Epoch&&s.MapId==v.offer.Map.Id);
    bool Exact(Viewer v,string[] expected,float x)=>v.Latest!.Referenced.SequenceEqual(expected)&&v.Latest.X.All(z=>Math.Abs(z-x)<.01f);
    void NoDefinitions(Viewer q,string detail){var r=q.Latest!;C(r.TexDefinitions+r.MeshDefinitions+r.MatDefinitions==0&&r.Referenced.Length==0,detail);}
    Wait(()=>all.All(n=>n.ad&&n.Latest!=null),"initial ready");
    C(all.All(n=>Is(n,0,0)),"unsolicited regional layer before explicit request");
    a.Ask(4,1,10);b.Ask(4,1,79);legacy.Ask(3,1,79);
    Wait(()=>Is(a,3,3)&&Is(b,3,2)&&Is(legacy,2,0),"distinct native preview");
    C(Exact(a,left,10.5f)&&Exact(b,right,79.5f)&&a.offer.Epoch!=b.offer.Epoch&&a.Latest!.TexDefinitions==3&&b.Latest!.TexDefinitions==2,"different people/real texture refs, no peer cross-talk");
    C(a.Latest!.Region!.Value.Unsupported==1&&b.Latest!.Region!.Value.Unsupported==1&&a.Latest.Deferred==0&&b.Latest.Deferred==0,"tag 1 draw assets distinct from tag 2 coverage");
    NoDefinitions(legacy,"terrain request incorrectly enrolled in pawn producer");
    rows.Add(new{stage="mixed opted-in regional viewers / ordinary terrain viewer",a=a.Latest,b=b.Latest,legacy=legacy.Latest});
    var kept=root.children;root.children=kept.Append((PawnRenderNode)RuntimeHelpers.GetUninitializedObject(typeof(PawnRenderNode))).ToArray();
    int fence=serial;
    RegionSource? unknownStamp=null;
    using(var unknown=new Viewer(listener.Port)) {
      all.Add(unknown);Wait(()=>unknown.ad,"new unknown client offer");unknown.Ask(4,1,10);
      Wait(()=>Is(unknown,2,0)&&Is(a,2,0)&&Is(b,3,2)&&b.Latest!.Frame>fence,"unsupported decline with another active peer");
      NoDefinitions(unknown,"grew definitions for a cold client on unsupported pawn");unknownStamp=unknown.Latest!.Region;
      C(a.Latest!.Referenced.Length==0&&a.Latest.TexDefinitions==3&&Exact(b,right,79.5f),"warm refs were not withdrawn or unaffected peer lost bytes");
      rows.Add(new{stage="unknown complete pawn withheld: cold 0 assets, warm cached but 0 executed references",cold=unknown.Latest,warm=a.Latest,other=b.Latest});
      all.Remove(unknown);
    }
    root.children=kept;
    var fog=(NativeBitArray)typeof(FogGrid).GetField("fogGrid",All)!.GetValue(map.fogGrid)!;
    fog.Set(map.cellIndices.CellToIndex(10,12),true);
    using(var unseen=new Viewer(listener.Port)) {
       all.Add(unseen);Wait(()=>unseen.ad,"new fog client offer");unseen.Ask(4,1,10);
       Wait(()=>Is(unseen,2,0)&&Is(a,2,0)&&Is(b,3,2),"unseen area");
       NoDefinitions(unseen,"cold fog region received pawn definitions");var u=unseen.Latest!.Region!.Value; C(unknownStamp is {} us && (u.Kind,u.Considered,u.Hidden,u.Pending,u.Unsupported)==(us.Kind,us.Considered,us.Hidden,us.Pending,us.Unsupported)&&u.Hidden==0,"public receipt exposed concealed population or why the sources are absent");
       rows.Add(new{stage="fresh fog viewer 0 definitions; B still original region",cold=unseen.Latest,warm=a.Latest,other=b.Latest});
       fog.Set(map.cellIndices.CellToIndex(10,12),false);
       Wait(()=>Is(unseen,3,3)&&Is(a,3,3),"fog lifted");
       C(Exact(unseen,left,10.5f)&&unseen.Latest!.TexDefinitions==3,"normal fog removal did not restore exact native pixels");
       all.Remove(unseen);
    }
    a.Ask(4,2,79);Wait(()=>Is(a,3,2,2)&&Is(b,3,2),"non-overlapping remote pan");
    C(Exact(a,right,79.5f)&&a.Latest!.TexDefinitions==5&&Exact(b,right,79.5f),"warming assets mixed stale intent with current regional refs");
    rows.Add(new{stage="after pan: sent only target references although old assets warm",a=a.Latest,b=b.Latest});
    a.Ask(2,3,44);Wait(()=>Is(a,0,0)&&Is(b,3,2),"return normal mirror");
    C(a.Latest!.Referenced.Length==0&&Exact(b,right,79.5f),"leaving one camera source disturbed the other");
    rows.Add(new{stage="return to mirror on only one viewer",a=a.Latest,b=b.Latest});
    string output=Environment.GetEnvironmentVariable("RIMSTREAM_08I_QA_RESULT")??throw new InvalidOperationException("no QA result path");
    File.WriteAllText(output,JsonSerializer.Serialize(new{sha,driverSha=Sha(File.ReadAllBytes(typeof(IndependentRoute).Assembly.Location)),utc=DateTime.UtcNow,hashes,rows,scope="real host OnMapFrameCaptured and four concurrent localhost product links, actual game-pack RGBA/body/head/native dynamic shirt, synthetic CPU native Verse pawn graphs, no production deployment/normal saves/game executable/GPU/inputs",interactive=false},new JsonSerializerOptions{WriteIndented=true}));
 }
}
