import hashlib,json,re,struct,subprocess,time,uuid
from pathlib import Path
ROOT=Path(__file__).resolve().parent
def sha(b):return hashlib.sha256(b).hexdigest()
def write(p,x):Path(p).write_text(json.dumps(x,indent=2)+'\n')
def macho(p):
    b=p.read_bytes();magic,cpu,sub,typ,ncmds,cmdsize,flags,res=struct.unpack_from('<8I',b);assert magic==0xfeedfacf
    at=32;sections=[];platforms=[];u=None
    for _ in range(ncmds):
        cmd,size=struct.unpack_from('<II',b,at)
        if cmd==0x1b:u=str(uuid.UUID(bytes=b[at+8:at+24]))
        if cmd==0x32:platforms.append(struct.unpack_from('<I',b,at+8)[0])
        if cmd==0x19:
            seg=b[at+8:at+24].split(b'\0')[0].decode();vm,vms,off,sz,maxp,initp,ns=struct.unpack_from('<QQQQIII',b,at+24)
            secat=at+72
            for i in range(ns):
                name=b[secat:secat+16].split(b'\0')[0].decode();addr,ss,fo=struct.unpack_from('<QQI',b,secat+32)
                sections.append(dict(segment=seg,name=name,address=addr,size=ss,fileoff=fo,sha256=sha(b[fo:fo+ss]),initprot=initp));secat+=80
        at+=size
    return dict(path=str(p),size=len(b),sha256=sha(b),uuid=u,platforms=platforms,sections=sections)
images={'owner-'+v:macho(ROOT/'serve'/v/'TrustedUpdate.Permission.r2r.dylib') for v in ['adhoc','unsigned']}
for p in (ROOT/'host').glob('*.app'):images[p.name]=macho(p/'TrustedUpdate')
assert images['owner-adhoc']['platforms']==[7]==images['owner-unsigned']['platforms']
def section(image,name):return next(x for x in image['sections'] if x['name']==name)
assert section(images['owner-adhoc'],'__managedcode')['sha256']==section(images['owner-unsigned'],'__managedcode')['sha256']
assert images['owner-adhoc']['uuid']==images['owner-unsigned']['uuid']
for app in ['Permission-gta-true.app','Permission-gta-false.app','Permission-mac-gta-true.app','Permission-mac-gta-false.app']:
    assert section(images['Permission.app'],'__text')['sha256']==section(images[app],'__text')['sha256']
write(ROOT/'macho-identities.json',images)
# Static method boundaries from the final nm output, independently matched to objdump.
symbols=[]
for line in (ROOT/'owner-nm.log').read_text().splitlines():
    m=re.match(r'([0-9a-f]+) ([sStT]) (.*)',line)
    if m:symbols.append((int(m[1],16),m[3]))
start=next(a for a,n in symbols if n=='_TrustedUpdate_Update_TrustedUpdate_Business__Execute');end=min(a for a,n in symbols if a>start)
assert (start,end)==(0x22e0,0x26f0)
dis=(ROOT/'owner-all-disassembly.log').read_text();assert '2338: 88dffc03' in dis and '233c: 1b0b0463' in dis
def is_target(offset,symbol,module):return start<=offset<end and symbol=='TrustedUpdate_Update_TrustedUpdate_Business__Execute' and module.endswith('/TrustedUpdate.Permission.r2r.dylib')
negatives=[dict(label='owner import helper',offset=0x400,symbol='DelayLoadHelper',module='/Documents/TrustedUpdate.Permission.r2r.dylib'),dict(label='other owner method Update.Run',offset=end,symbol='TrustedUpdate_Update_TrustedUpdate_Update__Run',module='/Documents/TrustedUpdate.Permission.r2r.dylib'),dict(label='InterpreterStub',offset=start,symbol='InterpreterStubRetI8',module='/app/libcoreclr.dylib'),dict(label='native callback',offset=start,symbol='get_native_code_data',module='/app/TrustedUpdate')]
assert not any(is_target(x['offset'],x['symbol'],x['module']) for x in negatives)
rows=[];sim=json.loads((ROOT/'device.json').read_text())['udid']
for p in sorted((ROOT/'runs').glob('*/receipt.json')):
    rec=json.loads(p.read_text());name=rec['name'];pid=rec['pid'];console=(p.parent/'console.log').read_text();unified=''
    if pid:
        args=['xcrun','simctl','spawn',sim,'log','show','--last','30m','--style','compact','--predicate','processIdentifier == '+str(pid)+' OR (process == "runningboardd" AND eventMessage CONTAINS "'+str(pid)+'")']
        t=time.time();s=subprocess.run(args,capture_output=True,text=True,timeout=25);unified=s.stdout+s.stderr;(p.parent/'unified.log').write_text(unified)
        with (ROOT/'commands.jsonl').open('a') as f:f.write(json.dumps(dict(argv=args,cwd=str(ROOT),start=t,end=time.time(),exit=s.returncode,log=str(p.parent.relative_to(ROOT)/'unified.log')))+'\n')
    valid=[]
    for line in rec['nativePCs']:
        m=re.search(r'pid=(\d+) .*?pc=(0x\w+) base=(0x\w+) offset=(0x\w+) module=(\S+) symbol=(\S+)',line);assert m
        proc,pc,base,off,mod,sym=m.groups();off=int(off,16);assert int(pc,16)-int(base,16)==off and int(proc)==pid
        if is_target(off,sym,mod):valid.append({'pc':pc,'base':base,'offset':hex(off),'symbol':sym,'module':mod})
    host='Permission.app'
    if 'location-' in name:host='Permission-location.app'
    elif 'mac-gta-true' in name:host='Permission-mac-gta-true.app'
    elif 'mac-gta-false' in name:host='Permission-mac-gta-false.app'
    elif 'gta-true' in name:host='Permission-gta-true.app'
    elif 'gta-false' in name:host='Permission-gta-false.app'
    results=re.findall(r'TRUSTED_UPDATE_(?:SUCCESS|FAILURE)[^\n]*',console+'\n'+unified)
    exits=[l for l in unified.splitlines() if 'RBSProcessExitContext|' in l]
    row=dict(name=name,pid=pid,host=host,hostSha256=images[host]['sha256'],ownerVariant=rec['variant'],debug=rec['debug'],flags=rec['flags'],packageSignature=('pass' if 'PACKAGE_SIGNATURE ok=1' in console else 'reject' if 'PACKAGE_SIGNATURE ok=0' in console else 'not reached'),downloadedCount=len(rec['downloadedFiles']),callback=next((l for l in console.splitlines() if 'RUNECLR_NATIVE_CALLBACK owner=TrustedUpdate.Permission' in l),None),nativeMethodProof=bool(valid),nativePC=valid[:2],managedExit=rec['managedExit'],results=list(dict.fromkeys(results)),osExitContext=exits,consoleExit=rec['consoleExit'],r2rDlopenFailure=next((l for l in console.splitlines() if 'R2R_DLOPEN_FAIL=' in l),None))
    if rec['variant']=='adhoc' and row['managedExit']==['0'] and name!='cold-r2r-excluded-17':assert valid
    if valid:
        expected=images['owner-adhoc']['sha256'];assert rec['downloadedFiles']['TrustedUpdate.Permission.r2r.dylib']['sha256']==expected
        if name!='cold-location-bundle-14':assert all('/Documents/permission-'+name+'/' in e['module'] for e in valid)
        else:assert all('/BundledUpdate/' in e['module'] for e in valid)
    rows.append(row)
write(ROOT/'summary.json',{'scope':'iOS Simulator only; historical SDK/runtime baseline; no physical device','methodRange':{'start':hex(start),'end':hex(end),'loopPCs':['0x2338','0x233c','0x2340']},'classifierNegativeCases':negatives,'rows':rows})
for row in rows:print(row['name'],row['pid'],row['packageSignature'],'native='+str(row['nativeMethodProof']),'exit='+str(row['managedExit']))
