using System;
using System.Numerics;
using Waylith.Rendering;

namespace RimStream.Viewports;

// Constructs a value-only camera from an actual same-map capture. No CurrentMap,
// CameraDriver, Unity camera transform, shader globals or game update is mutated.
public static class NativeCameraProjector
{
    public static bool TryBuild(int capturedMap,CameraView source,AppliedView target,out CameraView view)
    {
        view=default;
        if(capturedMap!=target.Request.MapId ||
           !AppliedView.TryBind(target.Request,capturedMap,target.Width,target.Height,out var check) || check!=target)return false;
        var product=source.Projection*source.View;
        if(product!=source.ViewProjection || !Matrix4x4.Invert(product,out var inv) || !float.IsFinite(inv.M44) || MathF.Abs(inv.M44)<1e-6f)return false;
        float centerX=(inv.M13+inv.M14)/inv.M44,centerZ=(inv.M33+inv.M34)/inv.M44;
        // Downward-looking map camera, Vulkan ortho flip; recovering both extents also
        // handles host and remote monitors of different aspect without global resolution changes.
        float hostHalfX=inv.M11/inv.M44,hostHalfZ=-inv.M32/inv.M44;
        if(!(hostHalfX>0 && hostHalfZ>0) || !float.IsFinite(hostHalfX)||!float.IsFinite(hostHalfZ))return false;
        // Reject unsupported input families rather than correcting tilt or perspective by guesswork.
        if(MathF.Abs(inv.M41)>1e-6f||MathF.Abs(inv.M42)>1e-6f||MathF.Abs(inv.M43)>1e-6f ||
           MathF.Abs(inv.M12)>1e-4f||MathF.Abs(inv.M31)>1e-4f ||
           MathF.Abs(inv.M13)>MathF.Max(1e-5f,MathF.Abs(inv.M23)*1e-5f) ||
           MathF.Abs(inv.M33)>MathF.Max(1e-5f,MathF.Abs(inv.M23)*1e-5f))return false;
        var q=target.Request;
        var pan=Matrix4x4.Identity;pan.M14=centerX-q.X;pan.M34=centerZ-q.Z;
        var remoteView=source.View*pan;
        var scale=Matrix4x4.Identity;scale.M11=hostHalfX/(q.RootSize*q.Aspect);scale.M22=hostHalfZ/q.RootSize;
        var projection=scale*source.Projection;
        var vp=projection*remoteView;
        // Use exactly the input mapping gate; no second camera mapping definition.
        if(!DisplayedViewport.TryCreate(new(1,capturedMap,q.Revision,1),target,vp,out _))return false;
        view=new CameraView(remoteView,projection,vp,source.CullingMask);return true;
    }
}
