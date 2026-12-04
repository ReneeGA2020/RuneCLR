import hashlib,json,subprocess,tarfile,time
from pathlib import Path
r=Path(__file__).resolve().parent
allowed={'.py','.m','.h','.cs','.json','.jsonl','.log','.txt','.rsp','.plist','.der','.raw','.md','.lldb','.ips'}
files={p for p in r.iterdir() if p.is_file() and p.suffix in allowed}
for sub in ['runs','crash-reports','serve','owner-input','owner-out']:
    files.update(p for p in (r/sub).rglob('*') if p.is_file() and p.suffix not in {'.pem','.key'})
for app in (r/'host').glob('*.app'):
    inventory={str(p.relative_to(app)):{'size':p.stat().st_size,'sha256':hashlib.sha256(p.read_bytes()).hexdigest()} for p in app.rglob('*') if p.is_file()}
    out=r/('full-inventory-'+app.name+'.json');out.write_text(json.dumps(inventory,indent=2)+'\n');files.add(out)
    for name in ['TrustedUpdate','Info.plist','package-public.raw','TrustedUpdate.Contract.dll','TrustedUpdate.Host.dll','TrustedUpdate.Entry.dll','TrustedUpdate.host.dylib','_CodeSignature/CodeResources']:
        if (app/name).is_file():files.add(app/name)
index={str(p.relative_to(r)):{'size':p.stat().st_size,'sha256':hashlib.sha256(p.read_bytes()).hexdigest()} for p in sorted(files)}
idx=r/'RAW-INDEX.json';idx.write_text(json.dumps({'created':time.time(),'files':index,'excluded':'private keys and large runtime/framework/app binary copies; full inventories retained; originals remain remote'},indent=2)+'\n');files.add(idx)
archive=r/'iossim-r2r-permission-raw.tgz'
with tarfile.open(archive,'w:gz') as tar:
    for p in sorted(files):tar.add(p,arcname=str(p.relative_to(r)),recursive=False)
info={'path':str(archive),'size':archive.stat().st_size,'sha256':hashlib.sha256(archive.read_bytes()).hexdigest(),'files':len(files)}
(r/'archive.json').write_text(json.dumps(info,indent=2)+'\n');print(json.dumps(info))
