using RimStream.Net;using RimStream.Sync;using System.Security.Cryptography;using System.Text.Json;
static partial class Cases {
 static int Threshold(string dll){
  var rows=new List<object>();bool ok=true;
  try{
   using var paced=new Pipe();using var healthy=new Pipe();var pre=typeof(StreamPeer).GetMethod("CanEnqueue");
   var planned=new Dictionary<Pipe,List<int>>{{paced,new()},{healthy,new()}};var read=new Dictionary<Pipe,List<int>>{{paced,new()},{healthy,new()}};
   var offered=new Dictionary<Pipe,int>{{paced,0},{healthy,0}};
   bool Offer(Pipe p,int id){offered[p]++;bool accepted=p.Peer.TryEnqueue(PacketType.FrameSnapshot,StreamSerializer.WriteFrame(new FrameSnapshotPacket{FrameNumber=id}),dropIfFull:true);if(accepted)planned[p].Add(id);return accepted;}
   void Flush(Pipe p){foreach(var x in p.Drain())if(x.kind==PacketType.FrameSnapshot)read[p].Add(StreamSerializer.ReadFrame(x.data).FrameNumber);}
   void Evidence(string scope,Pipe p){Check(planned[p].SequenceEqual(read[p]),"wire order/content mismatch");Check(p.WireFrames==planned[p].Count&&p.DecodedFrames==read[p].Count,"write/decode mismatch");rows.Add(new{scope,offered=offered[p],accepted=planned[p].Count,wireComplete=p.WireFrames,decoded=p.DecodedFrames,acceptedIds=planned[p].ToArray(),decodedIds=read[p].ToArray()});}
   for(int i=0;i<24;i++){Check(Offer(paced,10+i)&&Offer(healthy,110+i),"unpressured reject");Flush(paced);Flush(healthy);}
   Evidence("normal A",paced);Evidence("normal B",healthy);
   int yesThenNo=0,noThenYes=0,denied=0,recovery=0;
   for(int i=0;i<12;i++) {
    int id=300+i*10;bool atThree=i%2==0;paced.ParkWith(atThree?3:4);
    if(atThree){
     var before=pre==null?(bool?)null:(bool)pre.Invoke(paced.Peer,new object[]{true})!;Check(before!=false,"3 should have room");
     // Another legitimate writer consumes last low-latency slot before the offer.
     Check(paced.Peer.TryEnqueue(PacketType.Ping,new byte[]{17}),"competing reliable item");Check(!Offer(paced,id),"admitted after fourth item");denied++;if(before==true)yesThenNo++;
     Check(Offer(healthy,2000+i),"other peer stalled");Flush(healthy);Flush(paced);
     Check(Offer(paced,id+1),"next frame failed after drain");recovery++;Flush(paced);
    }else{
     var before=pre==null?(bool?)null:(bool)pre.Invoke(paced.Peer,new object[]{true})!;Check(before!=true,"4 should not have room");
     Check(!Offer(paced,id),"admitted at full frame threshold");denied++;
     Check(Offer(healthy,2000+i),"other peer stalled");Flush(healthy);Flush(paced);
     // The prior negative precheck cannot persist once the queue genuinely frees.
     Check(Offer(paced,id+1),"recovery after negative");recovery++;if(before==false)noThenYes++;Flush(paced);
    }
   }
   Evidence("normal+threshold paced peer",paced);Evidence("normal+threshold unaffected peer",healthy);
   rows.Add(new{scope="competing writer / recovery transitions",preflightAvailable=pre!=null,yesThenNo,noThenYes,denied,recovery});
  }catch(Exception e){ok=false;rows.Add(new{scope="failure",error=e.GetBaseException().Message});}
  Console.WriteLine(JsonSerializer.Serialize(new{utc=DateTime.UtcNow.ToString("o"),dll,sha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll))),scope="production StreamPeer, two transient loopback streams, wireComplete=count of complete header+body actually read (not a sender timing callback); lower-level snapshot admission and per-frame IDs, not GPU or game FPS",result=ok?"PASS":"FAIL",rows},new JsonSerializerOptions{WriteIndented=true}));return ok?0:1;
 }
}