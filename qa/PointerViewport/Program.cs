using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using RimStream.ClientInput;
using RimStream.Viewports;
using M=UnityEngine.Matrix4x4;using Q=UnityEngine.Quaternion;using V=UnityEngine.Vector3;
using UE=UnityEngine.Event;using ET=UnityEngine.EventType;

static class Entry {
    static string H(string p)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)));
    static int Main(string[] a){
        string root=Path.GetFullPath(a[0]), game=Path.GetFullPath(a[1]);
        string dll=Path.Combine(root,@"native-input\bin\Release\net10.0\Check.dll"),h=H(dll),l=H(Path.Combine(root,@"native-input\lineage.json")),v=H(Path.Combine(root,@"viewport\Viewport.cs"));
        if(h!="5432FF79A72B4C449F469F8A151D6D01D11C03974739245C00C26292E1D73DE3"||l!="66BAD8E94C2411EF3A1A9E3B3EA9B4E4B83FF71EA5798AC1806D0DCFF59A8E42"||v!="DE7C3C3579BD810104F69BF383662C3A8D14D11DD8944B82462A73C01924EE4A"){Console.Error.WriteLine("wrong frozen target");return 2;}
        AssemblyLoadContext.Default.Resolving+=(ctx,n)=>{string path=n.Name=="Check"?dll:Path.Combine(game,n.Name+".dll");return File.Exists(path)?ctx.LoadFromAssemblyPath(path):null;};
        return Verify.Run(h,l,v);
    }
}
static class Verify {
    sealed class Hit:IMapHitSnapshot{public bool Allows(int button,bool dragged,UiPoint p)=>button is 0 or 1 && p.U>=0 && p.U<1 && p.V>=0 && p.V<1;}
    sealed class View {
        internal readonly NativePointerBridge b=new();internal readonly ViewChannel ch;internal readonly HostPointerResolver host;internal readonly long epoch;
        internal long generation=1,frame,ui=1;internal ViewStamp stamp;internal GuiContent rect=new(37,53,270,180);internal readonly int cx,cz;
        readonly Hit hit=new();
        public View(long e,int x,int z){epoch=e;cx=x;cz=z;ch=new(e,9,200,200);host=new(ch);Ensure(b.Begin(generation,e),"begin");Ensure(ch.Accept(new(9,1,x,z,9,1.5f)),"view request");Present();}
        internal void Present(bool interactive=true) {
            var view=M.Scale(new V(1,1,-1))*M.Rotate(Q.Inverse(Q.Euler(90,0,0)))*M.Translate(new V(-cx,-40,-cz));
            var proj=M.Ortho(-13.5f,13.5f,-9f,9f,.3f,1000);var vp=M.ToNumerics(proj)*M.ToNumerics(view);
            Ensure(ch.Issue(++frame,vp,out var disp),"cannot issue");stamp=disp!.Stamp;
            Ensure(host.Remember(stamp,ui,interactive?hit:null),"remember");
            if(interactive)Ensure(b.Presented(generation,stamp,ui,rect),"presentation");else b.ClearPresentation();
        }
        internal bool Ev(ET type,float u,float v,out Gesture g,bool focused=true,bool eligible=true){
            var e=new UE{type=type,rawType=type,button=0,mousePosition=new UnityEngine.Vector2(rect.Left+u*rect.Width,rect.Top+v*rect.Height)};
            return NativePointerAdapter.Observe(b,e,focused,eligible,out g);
        }
        internal Gesture Drag(float u1=.2f,float v1=.2f,float u2=.8f,float v2=.8f) {
            Ensure(!Ev(ET.MouseDown,u1,v1,out _)&&b.IsCapturing,"could not start");Ev(ET.MouseDrag,u2,v2,out _);Ensure(Ev(ET.MouseUp,u2,v2,out var g),"release");return g;
        }
    }
    static void Ensure(bool y,string m){if(!y)throw new Exception(m);}
    static readonly List<object> records=new();static bool success=true;
    static void Test(string name,Func<string> f){try{records.Add(new{test=name,result="PASS",observation=f()});}catch(Exception e){success=false;records.Add(new{test=name,result="FAIL",error=e.GetBaseException().Message});}}
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run(string hash,string lineage,string viewport){
        Test("independent non-central world coordinates, identical GUI drag",()=>{
            var a=new View(671,48,77);var b=new View(672,139,131);var g=a.Drag();var h=b.Drag();Ensure(a.host.Resolve(g,out var ar)==HitCondition.Resolved&&ar.Start==new MapCell(39,82)&&ar.End==new MapCell(56,71),"A projection mismatch");
            Ensure(b.host.Resolve(h,out var br)==HitCondition.Resolved&&br.Start==new MapCell(130,136)&&br.End==new MapCell(147,125),"B projection mismatch");
            Ensure(!a.ch.Current!.Value.Cull.Intersects(b.ch.Current!.Value.Cull),"A/B regions intersect");return $"same GUI pixels A {ar.Start}->{ar.End} vs B {br.Start}->{br.End}; disjoint crops";});
        Test("each host context only resolves own presentation; one departure",()=>{
            var a=new View(721,48,77);var b=new View(722,139,131);var first=a.Drag();var other=b.Drag();
            Ensure(b.host.Resolve(first,out _)!=HitCondition.Resolved && !b.ch.TryMapCell(first.StartView,.2f,.2f,out _),"cross-peer receipt accepted");
            a.host.Close();a.ch.Close();a.b.End(a.generation);Ensure(a.host.Resolve(first,out _)!=HitCondition.Resolved && b.host.Resolve(other,out _)==HitCondition.Resolved,"departure corrupted the other peer");return "A receipt rejected on B; A close invalidates A only";});
        Test("focus, UI revision and consumed event cancel held input",()=>{
            var a=new View(731,48,77);a.Ev(ET.MouseDown,.31f,.23f,out _);a.Ev(ET.MouseDrag,.34f,.29f,out _,false);Ensure(!a.Ev(ET.MouseUp,.69f,.71f,out _)&&!a.b.IsCapturing,"late release after blur");
            a.Ev(ET.MouseDown,.31f,.23f,out _);a.ui++;a.Present();Ensure(!a.Ev(ET.MouseUp,.69f,.71f,out _),"late release after layout");a.Ev(ET.MouseDown,.31f,.23f,out _);a.Ev(ET.Used,.5f,.5f,out _);Ensure(!a.Ev(ET.MouseUp,.69f,.71f,out _),"late release after used");return "three stale releases produced no intents";});
        Test("new generation does not inherit stale gesture even if old close is delayed",()=>{
            var a=new View(741,48,77);a.Ev(ET.MouseDown,.31f,.23f,out _);long prev=a.generation;a.generation++;
            Ensure(a.b.Begin(a.generation,a.epoch+1),"begin new");a.b.End(prev);Ensure(!a.Ev(ET.MouseUp,.69f,.71f,out _),"stale release survived");Ensure(!a.b.Presented(a.generation,a.stamp,a.ui,a.rect),"old epoch receipt admitted");return "new epoch rejects prior presented stamp and release";});
        Test("v2 long drag beyond retained view history, not a successful action",()=>{
            var a=new View(751,48,77);a.Ev(ET.MouseDown,.2f,.2f,out _);for(int i=0;i<37;i++)a.Present();a.Ev(ET.MouseDrag,.77f,.77f,out _);Ensure(a.Ev(ET.MouseUp,.78f,.78f,out var g),"finish");var verdict=a.host.Resolve(g,out _);Ensure(verdict!=HitCondition.Resolved,"missing receipt accepted");return $"start expired, host result {verdict}; longer drag feature not supported or certified on this version";});
        Test("withdrawing interactive presentation cancels drag and invalidates old host hits",()=>{
            var a=new View(761,48,77);a.Ev(ET.MouseDown,.2f,.2f,out _);a.Present(false);Ensure(!a.Ev(ET.MouseUp,.8f,.8f,out _)&&!a.b.IsCapturing,"partial frame permitted old click");
            Ensure(!a.Ev(ET.MouseDown,.2f,.2f,out _)&&!a.b.IsCapturing,"noninteractive accepted new capture");a.Present();var g=a.Drag();Ensure(a.host.Resolve(g,out _)==HitCondition.Resolved,"could not resume after complete frame");return "caller explicitly withdrew presentation and cached hit mask; no integration to T2 implied";});
        Console.WriteLine(JsonSerializer.Serialize(new{utc=DateTime.UtcNow.ToString("o"),hash,lineage,viewport,scope="frozen Check.dll, real Unity numeric/event APIs; client UI render+hit scopes simulated; not a RimWorld process or T2 publication hook",results=records},new JsonSerializerOptions{WriteIndented=true}));return success?0:1;
    }
}