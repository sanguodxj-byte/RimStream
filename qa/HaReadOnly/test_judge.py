"""Synthetic reader unit cases, kept strictly separate from raw game evidence. No networking / games / fake trace artifacts."""
import copy,hashlib,json,sys
from pathlib import Path
from unittest.mock import patch
from judge import read_bundle,ENGINE
ROOT=Path(__file__).resolve().parent
s='1'*64;run="UNIT_NOT_A_REAL_GAME"
m={"run":run,"schema":"rimstream.qa.ha/1","source":"native-process-trace","candidate":s,"roles":{role:{"pid":n,"candidate":s,"engine":ENGINE,"defaultOff":True,"enabledForThisRun":True,"diagnosticOnly":True,"drops":0}for role,n in (("H",91),("A",92))}}
pkt={"connection":"session-a","epoch":99,"map":17,"revision":4,"hostFrame":25,"packetSha":"A"*64}
wind={"window":"native-one","surfaceGeneration":2,"localRender":132}
v=dict(connection="session-a",epoch=99,map=17,revision=4,window="native-one",surfaceGeneration=2,focused=True,nativePhase="Playing")
def R(edge,**kwargs):return dict(edge=edge,**kwargs)
h=[R("Start"),R("HostNativePlayUpdate",nativePhase="Playing",actualMap=True,map=17),R("HostSentFrame",**pkt,wireComplete=True),R("Flush")]
a=[R("Start"),R("NativePlayWindow",**v),R("ClientReceivedFrame",**pkt,wireComplete=True,sourceVerifier="payload-sha256"),R("ActualReplayBuilt",**pkt,**wind,sameReplaySource=True,mapFeature=True,sourceStatus="Complete"),R("ActualQueuePresentReturn",**pkt,**wind,nativeSite="WindowRenderContext.PresentFrame/Queue.PresentKHR/normal-return",queueAccepted=True,skipped=False,focused=True),R("Flush")]
rows=[]
def case(name,mut=lambda a,h,m:None,expected="NO_CORRELATED_SUBMISSION"):
    ar,hr,mr=copy.deepcopy((a,h,m));mut(ar,hr,mr)
    for k,o in [("H",hr),("A",ar)]:
        for idx,r in enumerate(o):r.update(role=k,pid=mr["roles"][k]["pid"],run=run,seq=idx+1)
    try:
        with patch("judge.raw_rows",side_effect=lambda root,m,role:hr if role=="H" else ar): res=read_bundle(ROOT,mr,s)
        got=res["classification"];assert not res["readyForCommands"] and res["visualScanoutOrCorrectArt"]=="NOT_VERIFIED"
    except ValueError:got="REJECTED"
    assert got==expected,(name,got,expected)
    rows.append(dict(syntheticCase=name,expected=expected,actual=got))
case("positive pipeline structure, NOT a game",expected="QUEUE_SUBMISSION_CORRELATED")
for k in ("Entry","SurfaceRebuilt","WindowHidden","WindowChanged","FocusLost","Disconnected","ViewChanged","ScopeDropped"):case(k+" before native present",lambda a,h,m,k=k:a.insert(4,R(k)))
for k,x in [("localRender",133),("window","two"),("surfaceGeneration",10),("map",77),("revision",1),("epoch",19),("connection","new"),("packetSha","B"*64),("nativeSite","whole method returned"),("skipped",True),("queueAccepted",False),("focused",False)]:case("present mismatch "+k,lambda a,h,m,k=k,x=x:a[4].update({k:x}))
case("source frame absent",lambda a,h,m:a.pop(3))
case("received bytes absent",lambda a,h,m:a.pop(2))
case("host actual play absent",lambda a,h,m:h.pop(1))
case("host egress absent",lambda a,h,m:h.pop(2))
case("committed window is Entry",lambda a,h,m:a[1].update(nativePhase="Entry"))
case("source unavailable",lambda a,h,m:a[3].update(sourceStatus="Unavailable"))
case("render reads wrong feature",lambda a,h,m:a[3].update(mapFeature=False))
case("wrong buffered source",lambda a,h,m:a[3].update(sameReplaySource=False))
case("warm old frame after window invalidation",lambda a,h,m:a.__setitem__(slice(4,4),[R("WindowChanged"),copy.deepcopy(a[1]),copy.deepcopy(a[2]),copy.deepcopy(a[3])]))
case("unknown pass may not satisfy a queue predicate",lambda a,h,m:a[4].update(edge="PresentSucceeded"))
case("partial is a queue record only",lambda a,h,m:a[3].update(sourceStatus="Partial"),"QUEUE_SUBMISSION_CORRELATED")
for n,k,x in [("diagnostics not enabled","enabledForThisRun",False),("not default-off","defaultOff",False),("lost records","drops",1),("wrong engine","engine","C"*64),("wrong candidate","candidate","D"*64)]:case(n,lambda a,h,m,k=k,x=x:m["roles"]["A"].update({k:x}),"REJECTED")
case("same process as both roles",lambda a,h,m:m["roles"]["A"].update(pid=91),"REJECTED")
case("known gameplay mutation in trace",lambda a,h,m:h.insert(2,R("M1Apply")),"REJECTED")
case("missing final flush",lambda a,h,m:a.pop(),"REJECTED")
print(json.dumps(dict(runs=len(rows),scope="Offline in-memory unit cases for evidence reader; no real H+A, patching, gameplay or fake positive artifact",rows=rows),ensure_ascii=False,indent=2))

