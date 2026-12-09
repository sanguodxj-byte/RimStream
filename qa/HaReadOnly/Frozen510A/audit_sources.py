from pathlib import Path
import json,hashlib,re
base=Path(r'D:\rimmod\RimStream')
target=base/'_Work/native-input/ha-approved-local-export'
before=base/'_Work/integration-m1/run-20261209T225556580Z-bb88ae2c'
def sh(p):return hashlib.sha256(p.read_bytes()).hexdigest().upper()
def js(p):return json.loads(p.read_text('utf-8-sig'))
sha='510A667A7E810CAA4527711FD21BF009DE362ED28CE4C46D27E7CD160523AD5F'
assert sh(target/'lineage.json')=='F60C8ED486AB17BADBB5ADE1A442F25756AB83C778EA17CA56AFFB8298B918B5'
line=js(target/'lineage.json')
assert sh(target/'build/RimStream.dll')==sha and line['hashes']['build/RimStream.dll']==sha
baseInputs={row['File']:row['Hash'] for row in js(before/'inputs.json')}
assert {row['File']:row['Hash'] for row in line['inputs']}==baseInputs and len(baseInputs)==24
assert all(sh(target/'Source'/r['File'])==r['After'] for r in line['inputs'])
file='Diagnostics/HaApprovedLocalExport.cs'
assert sh(target/'Source'/file)==line['hashes']['Source/'+file]
changes=sorted(r['File'].replace('\\','/') for r in line['inputs'] if r['Hash']!=r['After'])
assert changes==['Diagnostics/OptionalNativePresentLink.cs','Render/ClientReplayPipeline.cs','Render/HostCapturePipeline.cs','Render/MapRenderHooks.cs']
allcs={}
for p in (target/'Source').rglob('*.cs'):
    name=p.relative_to(target/'Source').as_posix()
    if name.startswith('obj/'):continue
    allcs[name]=re.sub(r'//[^\r\n]*','',p.read_text('utf-8-sig'))
hooks=allcs['Render/MapRenderHooks.cs'];export=allcs[file]
assert sum('.OnOriginalRootPass(' in c for c in allcs.values())==1
assert [k for k,c in allcs.items() if 'OptionalNativePresentLink.TryInstall()' in c]==[file]
flow=[
 'if(!HaPrivatePolicy.TraceSelected||!UnityData.IsInMainThread)return;',
 'if(attempted||!ActiveRole(out var role,out int port))return;',
 'if(!TryResolve(role,port,out var where)||where==null)return;',
 'Directory.EnumerateFileSystemEntries(where.Receipts).Any()',
 'FileMode.CreateNew',
 '!SingleLink(file.SafeFileHandle)',
 'role=="A"&&newSession.Payload!=null&&OptionalNativePresentLink.TryInstall()',
 '_=Task.Run(',
]
n=[export.index(t) for t in flow]
assert n==sorted(n)
rules={
 "rootCallerDoubleFlag":bool(re.search(r'if \(RimStream.DiagnosticDraft.HaPrivatePolicy.TraceSelected\)\s+try \{ RimStream.DiagnosticDraft.HaApprovedLocalExport.OnOriginalRootPass\(\); \}',hooks)),
 "gateOrderAndAOnlyHook":n==sorted(n),
 "cachedNativePathNotGetter": 'GetField("saveDataPath"' in export and not re.search(r'\bGenFilePaths\.SaveDataFolderPath\b',export),
 "requireExistingUniqueLinkAnchors":"!NoLinkedDirectories(absolute)" in export and "f.Links==1" in export and 'f.Length is <=0 or >4096' in export,
 "strictPermitSchema" : all(s in export for s in ('obj.EnumerateObject().Count()!=6','candidateSha256','approved-ha-run.json','GetProperty("case")','GetProperty("role")','GetProperty("endpoint")')),
 "noDirectoryCreatedByExport":'Directory.CreateDirectory' not in export,
 "privateSchemaSeparate":'schema="rimstream.qa.ha-local/1"' in export and 'schema="rimstream.qa.ha/1"' not in export,
 "resourceCapsAndNoNativeInput":'MaxRows=256,MaxBytes=256*1024' in export and 'TimeSpan.FromSeconds(20)' in export and not re.search(r'\bEvent\.|ExecuteIntent|ColonyOrderSession',export),
 "endpointsOldBusySlotsExcluded": 'port is not (27480 or 8095 or 8096 or 8097 or 8098)' in export,
 "endToEndNotClaimed":'HostSendProof="NOT_WIRED"' in export and 'PlayInputProof="NOT_WIRED"' in export and 'scanoutVerified=false' in export,
 "receiveProtocolSourceUnchanged":not any(k.startswith('Net/') or k.startswith('Sync/') for k in changes),
}
assert all(rules.values()),rules
print(json.dumps(dict(sha=sha,parent=line['baseline'],lineageSha=sh(target/'lineage.json'),verifiedSources=len(baseInputs)+1,added=[file],changed=changes,checks=rules,readyForCommands=False,actualGame='NOT_RUN'),indent=2))
