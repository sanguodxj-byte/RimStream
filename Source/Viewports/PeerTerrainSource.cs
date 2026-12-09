using System.Numerics;
using System.Reflection;
using Unity.Collections;
using Verse;
using Waylith.Rendering;
using RimStream.Sync;
using CoreMesh=Waylith.Graphics.Meshes.Mesh;
using CoreMat=Waylith.Rendering.Material;
namespace RimStream.Viewports;

public readonly record struct TargetTerrainDraw(int SectionX,int SectionZ,CoreMesh Mesh,CoreMat Material,DrawEntry Draw);
public sealed record TerrainRegionResult(bool Available,int Considered,int Hidden,int Pending,int Unsupported,IReadOnlyList<TargetTerrainDraw> Draws)
{ public bool Interactive=>false; } // This source does not enumerate pawns, buildings, overlays or custom renderers.
public static class PeerTerrainSource
{
    static readonly FieldInfo? Sections=typeof(MapDrawer).GetField("sections",BindingFlags.Instance|BindingFlags.NonPublic);
    static readonly Func<FogGrid,NativeBitArray>? Fog=typeof(FogGrid).GetProperty("FogGrid_Unsafe",BindingFlags.Instance|BindingFlags.NonPublic)?
        .GetMethod?.CreateDelegate<Func<FogGrid,NativeBitArray>>();
    // Exact vanilla SectionLayer_Terrain, same loaded authoritative map, after section mesh generation.
    // Read-only main thread. Nothing is rendered into the host camera or global submission queue.
    public static TerrainRegionResult Collect(Map? map,AppliedView view)
    {
        TerrainRegionResult None()=>new(false,0,0,0,0,Array.Empty<TargetTerrainDraw>());
        if(map==null || map.Disposed || map.uniqueID!=view.Request.MapId || map.mapDrawer==null||map.fogGrid==null||
           !AppliedView.TryBind(view.Request,map.uniqueID,map.Size.x,map.Size.z,out var expected)||expected!=view||
           Sections?.GetValue(map.mapDrawer) is not Section[,] sections||Fog==null)return None();
        var fog=Fog(map.fogGrid);
        if(!fog.IsCreated||fog.Length!=(long)map.Size.x*map.Size.z)return None();
        var r=view.Cull;
        int sx0=r.MinX/Section.Size,sx1=r.MaxX/Section.Size,sz0=r.MinZ/Section.Size,sz1=r.MaxZ/Section.Size;
        if(sx1>=sections.GetLength(0)||sz1>=sections.GetLength(1)||(sx1-sx0+1)*(sz1-sz0+1)>128)return None();
        int n=0,hidden=0,pending=0,unknown=0;
        var items=new List<TargetTerrainDraw>();
        for(int x=sx0;x<=sx1;x++)for(int z=sz0;z<=sz1;z++)
        {
            n++;
            var s=sections[x,z];
            if(s==null||s.map!=map||s.botLeft.x!=x*Section.Size||s.botLeft.z!=z*Section.Size){pending++;continue;}
            var layer=s.GetLayer(typeof(SectionLayer_Terrain));
            if(layer==null||layer.GetType()!=typeof(SectionLayer_Terrain)||!layer.Visible){unknown++;continue;}
            if(layer.Dirty||(s.dirtyFlags&layer.relevantChangeTypes)!=0){pending++;continue;}
            // The actual 1.7 base terrain builds section-local quads with an extra blend fringe.
            // Inspect the entire native section plus a conservative two-cell perimeter.
            var area=s.CellRect.ExpandedBy(2).ClipInsideMap(map);
            bool masked=false;
            for(int zz=area.minZ;zz<=area.maxZ&&!masked;zz++)for(int xx=area.minX;xx<=area.maxX;xx++)
               if(fog.IsSet(map.cellIndices.CellToIndex(xx,zz))){masked=true;break;}
            if(masked){hidden++;continue;} // Do not ship underlying geometry even if normal fog would cover it.
            var one=new List<TargetTerrainDraw>(); bool invalid=false;
            foreach(var sub in layer.subMeshes)
            {
                if(sub.disabled)continue;
                if(!sub.finalized||sub.mesh==null||sub.material==null||sub.material.IsDeferredMaterial||
                   sub.material.passCount!=1||sub.renderLayer is <0 or >31){invalid=true;break;}
                var mesh=sub.mesh.EngineMesh;var mat=sub.material.engineMaterial;
                if(mesh==null||mat==null||mesh.SubMeshCount==0||mesh.VertexCount==0||mesh.IndexCount==0){invalid=true;break;}
                // Same entry as UnityStubs Graphics.DrawMeshCore for no overrides, identity, single pass, submesh 0.
                var draw=new DrawEntry{MeshId=mesh.Id,MaterialId=mat.Id,Matrix=Matrix4x4.Identity,SubmeshIndex=0,
                    PassId=LayerPassRouter.Resolve(sub.renderLayer),Layer=sub.renderLayer,RenderQueueOverride=0};
                one.Add(new(x,z,mesh,mat,draw));
            }
            if(invalid||one.Count==0){pending++;continue;}
            items.AddRange(one);
            if(items.Count>4096)return None(); // Bound actual output; never silently truncate/claim complete.
        }
        return new(items.Count>0,n,hidden,pending,unknown,items);
    }
}
