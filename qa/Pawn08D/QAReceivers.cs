using System.Net;using System.Net.Sockets;using System.Text.Json;using System.Security.Cryptography;using RimStream.Net;using RimStream.Sync;using RimStream.Viewports;
class QAReceivers{
 static string H(byte[] b)=>Convert.ToHexString(SHA256.HashData(b));
 public static void Check(PawnWindow.Coverage left,PawnWindow.Coverage right,PawnWindow.Coverage unknown,PawnWindow.Coverage fog,byte[][] native,Action<bool,string> _){
 string view=H(File.ReadAllBytes(typeof(PawnWindow).Assembly.Location)),protocol=H(File.ReadAllBytes(typeof(StreamPeer).Assembly.Location));
 void C(bool c,string s){if(!c)throw new Exception(s);}
 C(view=="85E25BA5CBA60053DF5C63801028A4AD35FBAE67F31297C7850BF2277B2E098F"&&protocol=="E584E44C91C1422F8796546CC3E5DABE771298141994D53A7B37030490DD7722","subject");var nativeHash=native.Select(H).ToArray();C(nativeHash.Distinct().Count()==5,"expected distinct original textures");
 var all=new List<object>();using var ln=new TcpListener(IPAddress.Loopback,0);ln.Start();int port=((IPEndPoint)ln.LocalEndpoint).Port;
 void Trial(int id,PawnWindow.Coverage source,int[] indices,int x){
 using var cli=new TcpClient{ReceiveTimeout=2500};cli.Connect(IPAddress.Loopback,port);using var peer=new StreamPeer(id,ln.AcceptTcpClient(),z=>{},z=>{},new NetStats(),()=>0);var state=new PeerAssetState();
 using(var cap=state.BeginAssetFrame()){foreach(var l in source.Layers){HostAssetRegistry.EnsureMeshSynced(l.Mesh.EngineMesh,peer,state);HostAssetRegistry.EnsureMaterialSynced(l.Material.engineMaterial,peer,state);}}
 var ds=source.Layers.Select(l=>l.Draw).ToArray();C(ds.Length==indices.Length,"partial provider unexpectedly emitted layers");bool empty=indices.Length==0;var src=new RegionSource(8000+id,8,12,91,empty?RegionContentKind.Unavailable:RegionContentKind.PartialPawnLayersExperimental,(ushort)(empty?1:2),0,0,1);
 foreach(int d in new[]{0,2})C(peer.TryEnqueue(PacketType.FrameSnapshot,StreamSerializer.WriteFrame(new(){FrameNumber=91+d,Draws=ds,DeferredDraws=d,Region=src})),"wire");
 var tex=new Dictionary<int,string>();var mats=new Dictionary<int,int[]>();var geom=new HashSet<int>();var fSeen=new List<int>();List<string> ghs=new();List<float> xx=new();var ns=cli.GetStream();
 while(fSeen.Count<2){var hdr=new byte[6];ns.ReadExactly(hdr);int n=BitConverter.ToInt32(hdr);C(n>=0&&n<200000,"fixture size");var bytes=new byte[n];ns.ReadExactly(bytes);bytes=FrameCodec.DecodeBody(hdr[5],bytes);switch((PacketType)hdr[4]){
 case PacketType.TextureDefine:var t=StreamSerializer.ReadTexture(bytes);tex.Add(t.TextureId,H(t.Level0Bytes));break;
 case PacketType.MaterialDefine:var m=StreamSerializer.ReadMaterial(bytes);var ids=m.Properties.Where(v=>v.Kind==PropValueKind.Texture).Select(v=>v.TextureId).ToArray();C(ids.All(tex.ContainsKey),"definition order");mats.Add(m.MaterialId,ids);break;
 case PacketType.MeshDefine:geom.Add(StreamSerializer.ReadMesh(bytes).MeshId);break;
 case PacketType.FrameSnapshot:var frame=StreamSerializer.ReadFrame(bytes);C(frame.Region==src&&frame.Region!.Value.Interactive==false,"source status");C(frame.Draws.All(d=>geom.Contains(d.MeshId)&&mats.ContainsKey(d.MaterialId)),"mesh/material before frame");
 ghs=frame.Draws.SelectMany(d=>mats[d.MaterialId]).Select(i=>tex[i]).ToList();xx=frame.Draws.Select(d=>d.Matrix.M14).ToList();
 C(ghs.Order().SequenceEqual(indices.Select(i=>nativeHash[i]).Order())&&tex.Values.Order().SequenceEqual(ghs.Order())&&xx.All(p=>Math.Abs(p-x-.5f)<.01f),"wrong actual pixels/region");
 fSeen.Add(frame.DeferredDraws);break;default:throw new Exception("unexpected packet");}}
 C(fSeen.SequenceEqual(new[]{0,2}),"tag1 independently preserved");if(empty)C(geom.Count+mats.Count+tex.Count==0,"absent pawn transmitted definitions");
 all.Add(new{id,wire=src.Kind.ToString(),tag2Unsupported=src.Unsupported,tag2Interactive=src.Interactive,tag1=fSeen,x=xx,texturePixels=ghs,meshes=geom.Count,materials=mats.Count});}
 Trial(1,left,[0,1,2],10);Trial(2,right,[3,4],79);Trial(3,unknown,[],-1);Trial(4,fog,[],-1);
 File.WriteAllText(Environment.GetEnvironmentVariable("PAWN_QA_RESULT")!,JsonSerializer.Serialize(new{utc=DateTime.UtcNow,view,protocol,source="true frozen PawnWindow/PawnPoseSource + synthetic native pawn tree setup derived from author, independent four-loopback sender/reader, read original five installed pixel buffers; not game/GPU/production host",port,nativeHash,rows=all},new JsonSerializerOptions{WriteIndented=true}));}}

