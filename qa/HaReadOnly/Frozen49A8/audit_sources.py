import hashlib,json,re
from pathlib import Path
base=Path(r'D:\rimmod\RimStream')
def read(p): return p.read_text(encoding='utf-8-sig')
def sha(p): return hashlib.sha256(p.read_bytes()).hexdigest().upper()
run=base/'_Work/integration-m1/run-20261209T225556580Z-bb88ae2c'
prior=base/'_Work/integration-m1/run-20261209T225054841Z-1689538e'
want='49A80160BE899FF3CBACF616C92812907E28BA0E9FE687105142EA2B24DAE663'
members={i["File"]:i["Hash"] for i in json.loads(read(run/'inputs.json'))}
assert sha(run/'build/RimStream.dll')==want and len(members)==24
expected={i["File"]:i["Hash"] for i in json.loads(read(prior/'inputs.json'))}
changes=sorted(k.replace("\\","/") for k,v in members.items() if expected.get(k)!=v)
assert changes==['Diagnostics/HaPrivatePolicy.cs','Diagnostics/OptionalNativePresentLink.cs','Diagnostics/ReplayPayloadLink.cs','Render/ClientReplayPipeline.cs'],changes
assert all(sha(run/'Source'/name)==h for name,h in members.items())
src={p.relative_to(run/'Source').as_posix():re.sub(r'//[^\n]*','',read(p)) for p in (run/'Source').rglob('*.cs')}
replay=src['Diagnostics/ReplayPayloadLink.cs']
bound=src['Render/ClientReplayPipeline.cs']
native=src['Diagnostics/OptionalNativePresentLink.cs']
rules={
 'receiveCallbackAfterOriginalSelection':r'_latestFrame = received;[\s\S]{0,100}privatePayloadProbe\?\.AcceptedByOriginalReader\(conn,current,pkt,received\)' ,
 'buildCallbackBeforeSameReturn':r'BuiltByOriginalReplay\(_conn,_observedGeneration,snap,frame\);[\s\S]{0,30}return frame;',
}
out={k:bool(re.search(v,bound)) for k,v in rules.items()}
for name,token in {
 'sameActualConnection':'ReferenceEquals(same,actual)',
 'actualInnerBytes':'SHA256.HashData(original.Payload)',
 'currentAcceptedObject':'ReferenceEquals(exact,picked)',
 'actualMapFeature':'typeof(MapRenderFeature)',
 'matchBuildReference':'ReferenceEquals(exact,draw)',
 'requireUniqueSlot':'ReplayLinkStatus.MissingUniqueMapSlot',
 'recheckSameWindowPacket':'ReferenceEquals(token,actual)',
 'recheckBoundary':'claim.Accepted.SourceBoundary!=boundary',
 'recheckMeshBirth':'lastBirth.Id==claim.BuildId',
 'noInteractive':'public bool Interactive=>false',
 'noPresentAuthorityOnLink':'public bool CoversPresent=>false',
}.items(): out[name]=token in replay
out['requiresNativeExactLinkAtUse']='IsExactNativePacketStillLinked' in native and 'ReplayPayloadWithdrawn' in native
out['resultUnchanged']='return original;' in native
out['noLiveNativeInstallerCall']=not any(re.search(r'(?:OptionalNativePresentLink\s*\.\s*TryInstall|AccessTools\.(?:Method|DeclaredMethod)\(\s*typeof\(OptionalNativePresentLink\)[^;\n]*TryInstall)\s*\(',v) for v in src.values())
out['noPrivateExportAPI']=not any(re.search(r'File\.(?:Append|Write|Create)|JsonSerializer\.Serialize|StreamWriter\(',v) for k,v in src.items() if k.startswith('Diagnostics/'))
out['sourceTransportUnchanged']=not any(k.startswith('Net/') for k in changes)
assert all(out.values()),out
print(json.dumps(dict(sha=want,checkedSourceMemberCount=len(members),changes=changes,checks=out,realHostWrite='NOT_OBSERVABLE',nativePresent='NOT_RUN',export='NOT_WIRED',scope='source-only guard checks, raw actual loopback client receipts are separate; does not prove renderer execution, provenance of host write or absence of all defects'),indent=2))
