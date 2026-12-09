using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Numerics;
using RimStream.Net;
using RimStream.Sync;
using Waylith.Rendering;

namespace RimStream.Viewports;

public readonly record struct CameraMap(int Id,int Width,int Height,float CenterX,float CenterZ,float HalfHeight,float Aspect)
{
    public bool Valid => Id>=0 && Width is >0 and <=32768 && Height is >0 and <=32768 &&
        float.IsFinite(CenterX)&&float.IsFinite(CenterZ)&&HalfHeight is >0 and <=10000 && Aspect is >=0.125f and <=8f;
    public static bool TryDescribe(int map,int w,int h,CameraView view,out CameraMap result)
    {
        result=default;
        if(!Matrix4x4.Invert(view.ViewProjection,out var inv) || MathF.Abs(inv.M44)<1e-6f)return false;
        float zHalf=-inv.M32/inv.M44, aspect=(inv.M11/inv.M44)/zHalf;
        result=new(map,w,h,(inv.M13+inv.M14)/inv.M44,(inv.M33+inv.M34)/inv.M44,zHalf,aspect);
        return result.Valid && AppliedView.TryBind(new(map,1,result.CenterX,result.CenterZ,zHalf,aspect),map,w,h,out var applied)
           && NativeCameraProjector.TryBuild(map,view,applied,out _);
    }
}
public readonly record struct CameraOffer(long Epoch,CameraMap Map);
public static class CameraWire
{
    const uint Magic=0x31435352; // RSC1; existing PacketType.ClientCamera=30 in both directions.
    const int Bytes=44;
    static byte[] Header(byte kind,long epoch,int map)
    {var b=new byte[Bytes];BinaryPrimitives.WriteUInt32LittleEndian(b,Magic);b[4]=1;b[5]=kind;BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(8),epoch);BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16),map);return b;}
    static bool Is(ReadOnlySpan<byte> b,byte kind)=>b.Length==Bytes && BinaryPrimitives.ReadUInt32LittleEndian(b)==Magic && b[4]==1 && b[5]==kind && b[6]==0&&b[7]==0;
    static int I(ReadOnlySpan<byte> b,int pos)=>BinaryPrimitives.ReadInt32LittleEndian(b[pos..]);
    static long L(ReadOnlySpan<byte> b,int pos)=>BinaryPrimitives.ReadInt64LittleEndian(b[pos..]);
    static float F(ReadOnlySpan<byte> b,int pos)=>BinaryPrimitives.ReadSingleLittleEndian(b[pos..]);
    static void W(byte[] b,int pos,float f)=>BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(pos),f);
    static void Floats(byte[] b,float x,float z,float h,float a){W(b,28,x);W(b,32,z);W(b,36,h);W(b,40,a);}
    public static byte[] Offer(CameraOffer o)
    {var m=o.Map;var b=Header(1,o.Epoch,m.Id);BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(20),m.Width);BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(24),m.Height);Floats(b,m.CenterX,m.CenterZ,m.HalfHeight,m.Aspect);return b;}
    public static byte[] Request(long epoch,ViewRequest r)
    {var b=Header(2,epoch,r.MapId);BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(20),r.Revision);Floats(b,r.X,r.Z,r.RootSize,r.Aspect);return b;}
    public static bool TryOffer(ReadOnlySpan<byte> b,out CameraOffer o)
    {o=default;if(!Is(b,1))return false;o=new(L(b,8),new(I(b,16),I(b,20),I(b,24),F(b,28),F(b,32),F(b,36),F(b,40)));return o.Epoch>0 && o.Map.Valid;}
    // S->C kind3 advertisement has a zero revision and all-zero reserved body.
    // C->S kind3 carries a nonzero revision and opts into PARTIAL TERRAIN only.
    public static byte[] Capabilities(CameraOffer offer)=>Header(3,offer.Epoch,offer.Map.Id);
    public static bool IsCapability(ReadOnlySpan<byte> b,CameraOffer o)=>
        Is(b,3)&&L(b,8)==o.Epoch&&I(b,16)==o.Map.Id&&b[20..].IndexOfAnyExcept((byte)0)<0;
    public static byte[] RegionRequest(long epoch,ViewRequest r){var b=Request(epoch,r);b[5]=3;return b;}
    public static bool TryRegionRequest(ReadOnlySpan<byte> b,out long epoch,out ViewRequest r)
    {epoch=0;r=default;if(!Is(b,3))return false;epoch=L(b,8);r=new(I(b,16),L(b,20),F(b,28),F(b,32),F(b,36),F(b,40));return epoch>0&&r.Revision>0;}
    public static bool TryRequest(ReadOnlySpan<byte> b,out long epoch,out ViewRequest r)
    {epoch=0;r=default;if(!Is(b,2))return false;epoch=L(b,8);r=new(I(b,16),L(b,20),F(b,28),F(b,32),F(b,36),F(b,40));return epoch>0 && r.Revision>0;}
}
public sealed class HostCameraSession
{
    public CameraOffer Offer {get;}
    public bool OfferQueued {get;internal set;}
    public bool CapabilityQueued {get;internal set;}
    public bool RegionRequested {get;private set;}
    private long latestContent;
    internal long NextContent()=>checked(++latestContent);
    readonly ViewChannel channel;
    public AppliedView? Current=>channel.Current;
    public long Rejected {get;private set;}
    public HostCameraSession(CameraOffer offer)
    {Offer=offer;channel=new(offer.Epoch,offer.Map.Id,offer.Map.Width,offer.Map.Height);}
    public bool TryAccept(ReadOnlySpan<byte> payload,out AppliedView applied)
    {
        applied=default;
        bool region=CameraWire.TryRegionRequest(payload,out long epoch,out var r);
        if(!OfferQueued || (region && !CapabilityQueued) ||
           (!region && !CameraWire.TryRequest(payload,out epoch,out r)) || epoch!=Offer.Epoch || !channel.Accept(r))
        {Rejected++;return false;}
        RegionRequested=region;applied=channel.Current!.Value;return true;
    }
}
// Actual socket identity is the StreamPeer object, not a user-supplied ID or a freshly reused numeric ID.
// All policy and consumption are main-thread only, peer objects are weak keys and have no route after disconnect.
public sealed class HostCameraControl
{
    readonly ConditionalWeakTable<StreamPeer,HostCameraSession> sessions=new();
    public bool TryInspect(StreamPeer peer,out HostCameraSession? state)=>sessions.TryGetValue(peer,out state);
    public void Pump(StreamHostServer server,CameraMap? map)
    {
        var peers=server.GetPeersSnapshot();
        var live=new Dictionary<int,HostCameraSession>();
        foreach(var peer in peers)
        {
            if(!peer.IsConnected)continue;
            if(map is not CameraMap m || !m.Valid){sessions.Remove(peer);continue;}
            if(!sessions.TryGetValue(peer,out var s)||s.Offer.Map.Id!=m.Id||s.Offer.Map.Width!=m.Width||s.Offer.Map.Height!=m.Height)
            {
                sessions.Remove(peer);
                long epoch=BinaryPrimitives.ReadInt64LittleEndian(RandomNumberGenerator.GetBytes(8)) & long.MaxValue;
                s=new(new(epoch==0 ? 1 : epoch,m));sessions.Add(peer,s);
            }
            live[peer.PeerId]=s;
            if(!s.OfferQueued)s.OfferQueued=peer.TryEnqueue(PacketType.ClientCamera,CameraWire.Offer(s.Offer),true);
            if(s.OfferQueued&&!s.CapabilityQueued)s.CapabilityQueued=peer.TryEnqueue(PacketType.ClientCamera,CameraWire.Capabilities(s.Offer),true);
        }
        // Preserve the existing single inbox consumer. Other packet types had no
        // handler in this baseline; future gameplay must be routed here, not dequeued twice.
        for(int i=0;i<512 && server.TryDequeue(out var p);i++)
            if(p is {Type:PacketType.ClientCamera} && live.TryGetValue(p.PeerId,out var s))s.TryAccept(p.Payload,out _);
    }
}
public sealed class ClientCameraControl
{
    CameraOffer? offer;long revision,lastAttempt,lastContent;ViewRequest? sent;
    bool canPreview,requestedPreview;
    public bool WantsRegion=>requestedPreview;
    public bool AcceptSource(RegionSource source)
    {
        if(!source.Valid||!canPreview||!requestedPreview||offer is not CameraOffer o||sent is not ViewRequest r||
           source.Epoch!=o.Epoch || source.MapId!=o.Map.Id || source.ViewRevision!=r.Revision || source.ContentFrame<=lastContent)return false;
        lastContent=source.ContentFrame;return true;
    }
    public bool Supported=>offer.HasValue;
    public void Reset(){offer=null;sent=null;revision=lastContent=0;canPreview=requestedPreview=false;lastAttempt=long.MinValue;}
    public bool ObserveOffer(ReadOnlySpan<byte> payload)
    {
        if(offer is CameraOffer bound && CameraWire.IsCapability(payload,bound)){canPreview=true;return true;}
        if(!CameraWire.TryOffer(payload,out var o))return false;
        if(offer is CameraOffer old && old.Epoch==o.Epoch)return old==o;
        Reset();offer=o;return true;
    }
    public bool TrySend(StreamClientConnection conn,int generation,float dx,float dz,float zoom,float aspect,long now)
    {
        if(generation<=0||conn.ActiveGeneration!=generation||offer is not CameraOffer o||!float.IsFinite(zoom)||zoom<=0)return false;
        var m=o.Map;
        // A bounded retry cadence; a rejected send does not consume a revision or lose the newest pose.
        if(lastAttempt!=long.MinValue && now>=lastAttempt && now-lastAttempt<100)return false;
        if(revision==long.MaxValue)return false;
        var r=new ViewRequest(m.Id,revision+1,m.CenterX+dx,m.CenterZ+dz,m.HalfHeight/zoom,aspect);
        if(!AppliedView.TryBind(r,m.Id,m.Width,m.Height,out var applied))return false;
        r=applied.Request;
        bool want=canPreview && (MathF.Abs(dx)>0.0001f||MathF.Abs(dz)>0.0001f||MathF.Abs(zoom-1)>0.0001f);
        if(sent is ViewRequest old && old with {Revision=r.Revision}==r && want==requestedPreview)return false;
        lastAttempt=now;
        var body=want?CameraWire.RegionRequest(o.Epoch,r):CameraWire.Request(o.Epoch,r);
        if(!conn.TrySend(PacketType.ClientCamera,body,true))return false;
        sent=r;revision=r.Revision;requestedPreview=want;return true;
    }
}
