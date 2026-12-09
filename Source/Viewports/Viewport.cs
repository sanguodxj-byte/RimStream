using System;
using System.Numerics;
using System.Collections.Generic;

namespace RimStream.Viewports;

public readonly record struct ViewStamp(long SessionEpoch,int MapId,long ViewRevision,long FrameId);
public readonly record struct MapCell(int X,int Z);
public readonly record struct ViewRequest(int MapId,long Revision,float X,float Z,float RootSize,float Aspect);
public readonly record struct CellWindow(int MinX,int MinZ,int MaxX,int MaxZ)
{
    public bool Contains(int x,int z) => x>=MinX && x<=MaxX && z>=MinZ && z<=MaxZ;
    public bool Intersects(CellWindow b) => b.MinX<=MaxX && b.MaxX>=MinX && b.MinZ<=MaxZ && b.MaxZ>=MinZ;
}
public readonly record struct AppliedView(ViewRequest Request,int Width,int Height,CellWindow Cull)
{
    public static bool TryBind(ViewRequest wire,int map,int w,int h,out AppliedView result)
    {
        result=default;
        if(map<0 || wire.MapId!=map || wire.Revision<=0 || w<1 || h<1 || w>32768 || h>32768 ||
           !float.IsFinite(wire.X) || !float.IsFinite(wire.Z) || !float.IsFinite(wire.RootSize) || !float.IsFinite(wire.Aspect) ||
           wire.RootSize<=0 || wire.Aspect<0.125f || wire.Aspect>8f)return false;
        // Explicit policy envelope, not claimed as the vanilla camera config.
        float x=Math.Clamp(wire.X,0,w), z=Math.Clamp(wire.Z,0,h), size=Math.Clamp(wire.RootSize,1,160);
        // CameraDriver.CurrentViewRect; MapDrawer.ViewRect expands it by one then clips.
        int left=Math.Clamp((int)MathF.Floor(x-size*wire.Aspect-1)-1,0,w-1);
        int right=Math.Clamp((int)MathF.Ceiling(x+size*wire.Aspect)+1,0,w-1);
        int bottom=Math.Clamp((int)MathF.Floor(z-size-1)-1,0,h-1);
        int top=Math.Clamp((int)MathF.Ceiling(z+size)+1,0,h-1);
        result=new(wire with {X=x,Z=z,RootSize=size},w,h,new(left,bottom,right,top));return true;
    }
}
public sealed class DisplayedViewport
{
    public ViewStamp Stamp {get;}
    public AppliedView Applied {get;}
    private readonly Matrix4x4 inverse;
    private DisplayedViewport(ViewStamp stamp,AppliedView applied,Matrix4x4 inv){Stamp=stamp;Applied=applied;inverse=inv;}
    internal static bool TryCreate(ViewStamp stamp,AppliedView view,Matrix4x4 presentedVp,out DisplayedViewport? display)
    {
        display=null;
        if(!Matrix4x4.Invert(presentedVp,out var inv))return false;
        // Canonical, top-down orthographic maps only. Check all clip corners are finite;
        // bottom / top XZ may not vary with clip-depth (perspective/tilts unsupported).
        if(!float.IsFinite(inv.M44) || MathF.Abs(inv.M44)<1e-6f || MathF.Abs(inv.M41)>1e-6f ||
            MathF.Abs(inv.M42)>1e-6f || MathF.Abs(inv.M43)>1e-6f || MathF.Abs(inv.M13)>MathF.Max(1e-5f,MathF.Abs(inv.M23)*1e-5f) ||
            MathF.Abs(inv.M33)>MathF.Max(1e-5f,MathF.Abs(inv.M23)*1e-5f)) return false;
        var d=new DisplayedViewport(stamp,view,inv);
        foreach(var uv in new[]{(0f,0f),(1f,0f),(0f,1f),(1f,1f)})
        {if(!d.TryWorld(uv.Item1,uv.Item2,out var x,out var z))return false;
         // Do not publish a cull from one request with another camera's pixels.
         var q=view.Request;
         if(MathF.Abs(x-(q.X+(uv.Item1*2-1)*q.RootSize*q.Aspect))>.05f ||
            MathF.Abs(z-(q.Z+(1-uv.Item2*2)*q.RootSize))>.05f)return false;}
        display=d; return true;
    }
    private bool TryWorld(float u,float v,out float x,out float z)
    {
        // GUI v is top-down; native ScreenPointToRay takes bottom-up screen pixels. Waylith Ortho flips clip Y.
        float cx=2*u-1,cy=2*v-1;
        float w=cx*inverse.M41+cy*inverse.M42+inverse.M43+inverse.M44;
        x=(cx*inverse.M11+cy*inverse.M12+inverse.M13+inverse.M14)/w;
        z=(cx*inverse.M31+cy*inverse.M32+inverse.M33+inverse.M34)/w;
        return float.IsFinite(w)&&MathF.Abs(w)>1e-6f&&float.IsFinite(x)&&float.IsFinite(z);
    }
    public bool TryMapCell(float u,float v,out MapCell cell)
    {
        cell=default;
        if(!(u>=0 && u<1 && v>=0 && v<1) || !TryWorld(u,v,out float x,out float z) ||
           x<0 || z<0 || x>=Applied.Width || z>=Applied.Height)return false;
        cell=new((int)x,(int)z);return true;
    }
}
// Main-thread-only; the dispatcher owns a different instance for each authenticated
// peer generation. SessionEpoch must be host-issued and never reused across owners.
public sealed class ViewChannel
{
    public long Epoch {get;}
    public bool Closed {get;private set;}
    public AppliedView? Current {get;private set;}
    readonly int map,width,height;
    readonly Queue<DisplayedViewport> frames=new();
    long lastFrame;
    public ViewChannel(long epoch,int map,int width,int height)
    {
        if(epoch<=0 || map<0 || width<=0 || height<=0)throw new ArgumentOutOfRangeException();
        (Epoch,this.map,this.width,this.height)=(epoch,map,width,height);
    }
    public bool Accept(ViewRequest r)
    {
        if(Closed || (Current.HasValue && r.Revision<=Current.Value.Request.Revision) ||
           !AppliedView.TryBind(r,map,width,height,out var view))return false;
        Current=view;return true;
    }
    // Record a frame actually issued to this peer. Only an explicitly presented frame
    // is eligible for capture of a client gesture; received != presented.
    public bool Issue(long frame,Matrix4x4 vp,out DisplayedViewport? display)
    {
        display=null;if(Closed || Current is not AppliedView view || frame<=lastFrame)return false;
        if(!DisplayedViewport.TryCreate(new(Epoch,map,view.Request.Revision,frame),view,vp,out display))return false;
        if(frames.Count>=32)frames.Dequeue();
        frames.Enqueue(display!);lastFrame=frame;return true;
    }
    public bool TryMapCell(ViewStamp stamp,float u,float v,out MapCell cell)
    {
        cell=default;
        if(Closed || stamp.SessionEpoch!=Epoch || stamp.MapId!=map)return false;
        foreach(var record in frames)if(stamp==record.Stamp)return record.TryMapCell(u,v,out cell);
        return false;
    }
    public void Close(){Closed=true;Current=null;frames.Clear();}
}



