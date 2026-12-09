import hashlib,json,re
from pathlib import Path
root=Path(r"D:\rimmod\RimStream")
def sh(p):return hashlib.sha256(p.read_bytes()).hexdigest().upper()
for name,runid,want,n in [("Frozen1CD0","run-20261209T224655993Z-230ebff0","1CD0864CE2288E1F5A1B7228ACF102E1CF16F4CC060F6D5A90280AD284D06A19",22),("Frozen4D5C","run-20261209T225054841Z-1689538e","4D5C0CA4DD3093429CB0509AE1BCEBF1D4C23C63B8F60B27479FCA620EC53202",23)]:
    run=root/"_Work/integration-m1"/runid;src=run/"Source";target=run/"build/RimStream.dll";inputs=json.loads((run/"inputs.json").read_text("utf-8-sig"));assert len(inputs)==n and sh(target)==want
    for rec in inputs:assert sh(src/rec["File"])==rec["Hash"]
    texts={p.relative_to(src).as_posix():re.sub(r'//[^\n]*','',p.read_text("utf-8-sig")) for p in src.rglob("*.cs")}
    calls={}
    for t in ("ObserveNewWindowScope","RecordExactPacket","ObserveNativePlayUpdate","ObserveNativePointer","AfterAuditedQueue"):
        calls[t]=[file for file,txt in texts.items() if re.search(r"\."+t+r"\s*\(",txt)]
    assert all(not v for v in calls.values()),calls
    preds={}
    if n==23:
        x=texts["Diagnostics/OptionalNativePresentLink.cs"]
        preds={label:token in x for label,token in {"differentGraphicsDeviceRejected":"!ReferenceEquals(__instance,s.Window.GraphicsDevice)","deviceMismatchPreserved":"s.WrongDevice?NativeOutcome.DeviceMismatch","wrongSubmitWindow":"if(!submitInScope)s.Ambiguous=true","delegateIsExactWindowAndMethod":"ReferenceEquals(actual.Target,s.Window)&&Equals(actual.Method,presentMethod)","queueMustBelongToSameWindow":"ReferenceEquals(actual,s.Window)","noQueueIsNotSuccess":"s.Calls==0?NativeOutcome.QueueWasNotObserved","multipleIsAmbiguous":"s.Calls!=1?NativeOutcome.WindowChangedOrAmbiguous","ambiguousWindowIsNotSuccess":"s.Ambiguous?NativeOutcome.WindowChangedOrAmbiguous","resultPassesThrough":"return original;","noHostTrust":"TrustedHostFrame=>false"}.items()};assert all(preds.values()),preds
    z=dict(sha=want,filesVerified=n,callSitesInFrozenSources=calls,negativeBranchesPresent=preds,boundary="Static source predicates tied to exact source hashes, not an observation of a real wrong GPU/window. Dynamic negative CLI tests are separate. A private method name appearing in a Harmony registration as a string is not counted as a call to the external binder.")
    q=root/"qa/HaReadOnly"/name/"static.json";q.write_text(json.dumps(z,indent=2),encoding="utf-8")

