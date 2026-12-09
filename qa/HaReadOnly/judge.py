"""Offline evidence reader only. No process launch, network, package authoring, or local game hooks."""
import argparse,hashlib,json,re,sys
from pathlib import Path
ENGINE="9B9F047F6597B072585A9C2D3198C4E6FEC7E547AE829958BEA6DA9FE05DCBB6"
HEX=re.compile(r"[A-F0-9a-f]{64}\Z")
BK=("connection","epoch","map","revision","hostFrame","packetSha")
WK=("localRender","window","surfaceGeneration")
BAD={"Entry","SurfaceRebuilt","WindowChanged","WindowHidden","FocusLost","Disconnected","ScopeDropped","ViewChanged","HostChanged"}
def digest(p): return hashlib.sha256(p.read_bytes()).hexdigest().upper()
def ok(test,why):
    if not test: raise ValueError(why)
def sane(row,keys):
    return all((type(row.get(k)) is int and row[k]>=0) or (type(row.get(k)) is str and bool(row[k].strip())) for k in keys)
def key(row,fields):
    return tuple(row.get(k) for k in fields)
def raw_rows(base,m,role):
    obj=m["roles"][role]; rel=obj["trace"]; p=(base/rel).resolve();ok(base.resolve() in p.parents,"trace path is not contained in evidence folder")
    ok(obj["sha256"].upper()==digest(p),role+" trace digest mismatch")
    return [json.loads(s) for s in p.read_text("utf-8-sig").splitlines() if s.strip()]
def read_bundle(base,m,expected):
    ok(m.get("schema")=="rimstream.qa.ha/1","wrong envelope schema")
    ok(m.get("source")=="native-process-trace","not a live dual-process trace")
    ok(HEX.fullmatch(expected or "") and m["candidate"].upper()==expected.upper(),"candidate SHA absent/mismatch")
    r=m["roles"];ok(set(r)=={"H","A"} and all(type(r[x].get("pid")) is int and r[x]["pid"]>0 for x in r) and r["H"]["pid"]!=r["A"]["pid"],"distinct native processes required")
    allrows={};metadata=[];pidset=set()
    for role in ("H","A"):
        meta=r[role];ok(meta.get("candidate","").upper()==expected.upper() and HEX.fullmatch(meta.get("engine","")) and meta["engine"].upper()==ENGINE,"engine/candidate mismatch")
        ok(meta.get("defaultOff") is True and meta.get("enabledForThisRun") is True and meta.get("drops")==0 and meta.get("diagnosticOnly") is True,"unbounded, disabled or unscoped trace")
        rows=raw_rows(base,m,role);ok(rows and all(v.get("role")==role and v.get("pid")==meta["pid"] and v.get("run")==m["run"] for v in rows),"mixed role/run/process")
        ok(rows[0].get("edge")=="Start" and rows[-1].get("edge")=="Flush" and all(type(v.get("seq")) is int for v in rows) and [v["seq"] for v in rows]==list(range(1,len(rows)+1)),"missing capture endpoints, gap, duplicate or shuffle")
        ok(all(v.get("edge") not in {"Move","M1Apply","SubmitOrder","GrantInput","AckOrder"} for v in rows),"non-read-only observation")
        allrows[role]=rows
    sent={};live=None
    for row in allrows["H"]:
        if row["edge"] in BAD:live=None
        if row["edge"]=="HostNativePlayUpdate":live=row if row.get("nativePhase")=="Playing" and row.get("actualMap") is True else None
        if row["edge"]=="HostSentFrame":
            if not live or row.get("map")!=live.get("map") or not sane(row,BK) or not HEX.fullmatch(row.get("packetSha","")) or row.get("wireComplete") is not True:continue
            k=key(row,BK);ok(k not in sent,"ambiguous host send identity");sent[k]=row
    active=None;received={};built={};present=[];rejections=[];observed={};scope=None
    for row in allrows["A"]:
        e=row["edge"]
        if e in BAD:active=None;scope=None;received.clear();built.clear();continue
        if e=="NativePlayWindow":
            if row.get("nativePhase")=="Playing" and row.get("focused") is True and sane(row,("connection","window","surfaceGeneration","epoch","map","revision")):
                nxt=key(row,("connection","window","surfaceGeneration"))
                newScope=key(row,("connection","epoch","map","revision"))
                if nxt!=active or newScope!=scope: received.clear();built.clear()
                scope=newScope
                active=nxt
            else: active=None;received.clear();built.clear()
            continue
        if e not in {"ClientReceivedFrame","ActualReplayBuilt","ActualQueuePresentReturn"}:continue
        k=key(row,BK); w=key(row,WK); valid=k in sent and active is not None and row.get("connection")==active[0] and key(row,("connection","epoch","map","revision"))==scope
        if e=="ClientReceivedFrame":
            if valid and row.get("wireComplete") is True and row.get("sourceVerifier")=="payload-sha256" and type(row.get("hostFrame")) is int and row["hostFrame"]>observed.get(scope,-1):
                received[k]=row["seq"];observed[scope]=row["hostFrame"]
            continue
        valid=valid and sane(row,WK) and (row.get("window"),row.get("surfaceGeneration"))==active[1:]
        if e=="ActualReplayBuilt":
            if valid and k in received and row.get("sameReplaySource") is True and row.get("mapFeature") is True and row.get("sourceStatus") in ("Complete","Partial","Legacy"):
                built[(k,w)]=(row["sourceStatus"],row["seq"])
            continue
        if valid and (k,w) in built and row.get("nativeSite")=="WindowRenderContext.PresentFrame/Queue.PresentKHR/normal-return" and row.get("queueAccepted") is True and row.get("skipped") is False and row.get("focused") is True:
            status,_=built.pop((k,w));present.append({"hostFrame":row["hostFrame"],"window":row["window"],"localRender":row["localRender"],"sourceStatus":status,"queueSeq":row["seq"]})
        else:rejections.append(row["seq"])
    return {"classification":"QUEUE_SUBMISSION_CORRELATED" if present else "NO_CORRELATED_SUBMISSION","independentHostSends":len(sent),"pairedQueueReturns":present,"rejectedQueueSeq":rejections,"visualScanoutOrCorrectArt":"NOT_VERIFIED","readyForCommands":False,"m1Gameplay":"NOT_RUN"}
def inspect_sample(p):
    z=json.loads(p.read_text("utf-8-sig"));rs=z["rows"];facts={}
    for row in rs:facts[row["Fact"]]=facts.get(row["Fact"],0)+1
    return {"classification":"STANDALONE_ONLY","sha256":digest(p),"sampleMode":z.get("mode"),"rows":len(rs),"facts":facts,"queueWitness":z.get("realQueuePresentObserved"),"gameUpdate":z.get("hostUpdateObserved"),"nativeAttached":z.get("nativeGameBusAttached"),"twoDistinctProcessTraces":False,"readyForCommands":False,"visualScanoutOrCorrectArt":"NOT_VERIFIED","m1Gameplay":"NOT_RUN"}
def main():
    ap=argparse.ArgumentParser();ap.add_argument("--sample",type=Path);ap.add_argument("--manifest",type=Path);ap.add_argument("--candidate");ap.add_argument("--out",type=Path);a=ap.parse_args()
    if bool(a.sample)==bool(a.manifest):ap.error("choose exactly one input")
    try:result=inspect_sample(a.sample) if a.sample else read_bundle(a.manifest.resolve().parent,json.loads(a.manifest.read_text("utf-8-sig")),a.candidate)
    except (KeyError,TypeError,ValueError,IndexError,OSError) as exc:result={"classification":"REJECTED","reason":str(exc),"readyForCommands":False,"m1Gameplay":"NOT_RUN"}
    txt=json.dumps(result,indent=2,ensure_ascii=False);print(txt)
    if a.out:a.out.write_text(txt+"\n",encoding="utf-8")
    return 0 if result["classification"]!="REJECTED" else 2
if __name__=="__main__":sys.exit(main())
