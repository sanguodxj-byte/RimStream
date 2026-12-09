using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using RimStream.Render;
using RimStream.Net;
using RimStream.Sync;

// Driven from a loopback wire peer. The serializer supplies ONLY the legacy core.
// Metadata tail is written independently of product writer/reader.
static class FrameClientProbe {
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run(string dll) {
        var cases=new List<object>();using var l=new TcpListener(IPAddress.Loopback,0);l.Start();
        using var client=new ClientReplayPipeline();client.Connect("127.0.0.1",((IPEndPoint)l.LocalEndpoint).Port,()=>0);
        using var wait=new CancellationTokenSource(5000);using var upstream=l.AcceptTcpClientAsync(wait.Token).GetAwaiter().GetResult();bool ok=true;
        var readyProperty=client.GetType().GetProperty("SenderDeferredDraws");
        foreach(var x in new (string name,int? deferred,int count,bool expected)[]{("legacy draw, readiness unknown",null,1,true),("new all deferred",2,0,false),("some available",3,1,true),("all deferred again",1,0,false),("resumed complete",0,1,true)}) {
            string? error=null;string? stat=null;int? seen=null;bool? has=null;
            try {
                if(readyProperty==null)throw new InvalidOperationException("public SenderDeferredDraws unavailable in this DLL");
                var packet=new FrameSnapshotPacket{FrameNumber=cases.Count+1,Draws=Enumerable.Range(0,x.count).Select(i=>new DrawEntry{MeshId=10+i,MaterialId=100+i}).ToArray()};
                byte[] core=StreamSerializer.WriteFrame(packet);
                using var body=new MemoryStream();body.Write(core);using var wr=new BinaryWriter(body,System.Text.Encoding.UTF8,true);
                if(x.deferred.HasValue){wr.Write(0x31585352u);wr.Write((byte)1);wr.Write((ushort)7);wr.Write((byte)1);wr.Write((ushort)4);wr.Write(x.deferred.Value);}
                byte[] data=body.ToArray();var stream=upstream.GetStream();using(var w=new BinaryWriter(stream,System.Text.Encoding.UTF8,true)){w.Write(data.Length);w.Write((byte)PacketType.FrameSnapshot);w.Write((byte)0);w.Write(data);w.Flush();}
                var timer=System.Diagnostics.Stopwatch.StartNew();bool reached=false;
                while(timer.ElapsedMilliseconds<3500){client.PumpIncoming();seen=(int)readyProperty.GetValue(client)!;has=client.HasFrame;stat=client.StatusText;if(seen==(x.deferred??-1)&&has==x.expected){reached=true;break;}Thread.Sleep(5);}
                if(!reached)throw new Exception("client did not expose expected metadata/availability");
            }catch(Exception e){ok=false;error=e.GetBaseException().Message;}
            cases.Add(new {test=x.name,wire=x.deferred,draws=x.count,seen,hasFrame=has,status=stat,result=error==null?"PASS":"FAIL",error});
        }
        Console.WriteLine(JsonSerializer.Serialize(new{utc=DateTime.UtcNow.ToString("o"),dll,sha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll))),scope="actual managed client receiving independent readiness tail; no GPU, pixels, gameplay, host capture, or game process",results=cases},new JsonSerializerOptions{WriteIndented=true}));return ok?0:1;
    }
}