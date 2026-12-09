import hashlib,json
from pathlib import Path
p=Path(r'D:\rimmod\RimStream')
w=p/'_Work'/'integration-m1'
author=p/'_Work/native-input/ha-approved-local-export'
frozen=w/'t4-only/ha-native-payload-audit-export-202612092303579382031-768f74/local-export-source.json'
def read(path):return json.loads(path.read_text(encoding='utf-8-sig'))
def sha(path):return hashlib.sha256(path.read_bytes()).hexdigest().upper()
def file(source,key):return source/'Source'/key
want="43722F3F7AA7C6D433F8E7C4374146BAB369C691857825F9BE7B20BE25FA1C9F"
spec={r['File']:r['After'] for r in read(frozen)['Manifest']}
assert len(spec)==25 and all(sha(file(author,f))==key for f,key in spec.items())
receipts=[]
for rel in ('run-20261209T230358088Z-214bc67a','run-20261209T230402875Z-3fcfca5f'):
    r=w/rel
    assert sha(r/'build/RimStream.dll')==want
    listed={q['File']:q['Hash'] for q in read(r/'inputs.json')}
    assert listed==spec and all(sha(file(r,f))==h for f,h in listed.items())
    receipts.append({'run':rel,'sha':want,'inputs':sha(r/'inputs.json'),'members':len(listed)})
print(json.dumps(dict(sha=want,template=sha(frozen),receipts=receipts,nativePresent='NOT_RUN',marker='NOT_CREATED',approval='NOT_ESTABLISHED',compiledContentsMatchAuthorSource=True),indent=2))
