#!/usr/bin/env python3
import hashlib,json,os,plistlib,shutil,subprocess,time
from pathlib import Path
ROOT=Path('/Users/editor/RuneCLR-experiments/20261205-iossim-r2r-permission')
OLD=Path('/Users/editor/RuneCLR-experiments/RuneCLR-c268026/artifacts/ios-trusted-update/rerun-c268026-20261016-01')
RUNTIME=Path('/Users/editor/RuneCLR-experiments/20261012-iossim-coreclr/runtime')
ROOT.mkdir(exist_ok=True)
def sha(p):return hashlib.sha256(Path(p).read_bytes()).hexdigest()
def write(p,v):Path(p).write_text(json.dumps(v,indent=2)+'\n')
def run(args,name,check=True):
    args=list(map(str,args));start=time.time();r=subprocess.run(args,cwd=ROOT,capture_output=True,text=True)
    (ROOT/(name+'.log')).write_text(r.stdout+r.stderr)
    with (ROOT/'commands.jsonl').open('a') as f:f.write(json.dumps(dict(argv=args,cwd=str(ROOT),start=start,end=time.time(),exit=r.returncode,log=name+'.log'))+'\n')
    if check and r.returncode:raise RuntimeError(name+': '+r.stderr[-1500:])
    return r
app=ROOT/'host/Permission.app';app.parent.mkdir(exist_ok=True)
if app.exists():raise RuntimeError('existing build; preserve attempts')
shutil.copytree(OLD/'host/TrustedUpdate.app',app)
for name in ['main.m','runtime.m','coreclrhost.h','host_runtime_contract.h','util.h']:shutil.copy2(OLD/'host'/name,ROOT/name)
native=(ROOT/'runtime.m').read_text().replace('void\nmono_ios_runtime_init (void)','void permission_prepare(void);\nvoid permission_finish(void);\nvoid\nmono_ios_runtime_init (void)')
native=native.replace('#if INVARIANT_GLOBALIZATION','permission_prepare();\n#if INVARIANT_GLOBALIZATION',1)
native=native.replace('    exit (res);','    permission_finish();\n    exit (res);')
(ROOT/'runtime.m').write_text(native)
info=plistlib.loads((app/'Info.plist').read_bytes());info.update(CFBundleIdentifier='org.runeclr.permission.20261205',CFBundleName='RuneCLRPermission',NSAppTransportSecurity={'NSAllowsArbitraryLoads':True});(app/'Info.plist').write_bytes(plistlib.dumps(info))
run(['openssl','ecparam','-name','prime256v1','-genkey','-noout','-out',ROOT/'package-private.pem'],'package-key')
os.chmod(ROOT/'package-private.pem',0o600)
run(['openssl','ec','-in',ROOT/'package-private.pem','-pubout','-outform','DER','-out',ROOT/'package-public.der'],'package-public')
(app/'package-public.raw').write_bytes((ROOT/'package-public.der').read_bytes()[-65:])
run(['xcrun','--sdk','iphonesimulator','clang','-target','arm64-apple-ios15.3-simulator','-fobjc-arc','-DINVARIANT_GLOBALIZATION=1','-I'+str(ROOT),ROOT/'main.m',ROOT/'runtime.m',ROOT/'probe.m','-L'+str(app),'-lcoreclr','-framework','UIKit','-framework','Foundation','-framework','Security','-Wl,-rpath,@executable_path','-o',app/'TrustedUpdate'],'native-build')
run(['codesign','--force','--sign','-',app],'app-sign')
run(['codesign','--verify','--deep','--strict',app],'app-verify')
inp=ROOT/'owner-input';shutil.copytree(OLD/'prepared/A',inp,ignore=shutil.ignore_patterns('crossgen-out'))
refs=[x for x in (OLD/'prepared/A/crossgen-out/owner.crossgen.rsp').read_text().splitlines() if x.startswith('-r:')]
sdk=RUNTIME/'.dotnet/dotnet';ver=run([sdk,'--version'],'sdk-version').stdout.strip();csc=RUNTIME/('.dotnet/sdk/'+ver+'/Roslyn/bincore/csc.dll');cg=RUNTIME/'artifacts/bin/coreclr/iossimulator.arm64.Debug/arm64/crossgen2/crossgen2'
run([sdk,csc,'-nologo','-noconfig','-nostdlib+','-optimize+','-target:library','-out:'+str(inp/'TrustedUpdate.Update.dll')]+refs+['-r:'+str(inp/'TrustedUpdate.Contract.dll'),ROOT/'Business.cs',ROOT/'Update.cs'],'owner-compile')
out=ROOT/'owner-out';out.mkdir()
args=['--targetos:iossimulator','--targetarch:arm64','--obj-format:macho','--composite','--inputbubble','--parallelism:2','--resilient','--optimize','--out:'+str(out/'TrustedUpdate.Permission.r2r.obj')]+[str(inp/name) for name in ['TrustedUpdate.Update.dll','TrustedUpdate.Contract.dll','TrustedUpdate.AnchorHost.dll','TrustedUpdate.AnchorEntry.dll']]+refs
(ROOT/'owner.rsp').write_text('\n'.join(args)+'\n');run([cg,'@'+str(ROOT/'owner.rsp')],'owner-crossgen')
owner=out/'TrustedUpdate.Permission.r2r.dylib'
run(['xcrun','--sdk','iphonesimulator','clang','-target','arm64-apple-ios15.3-simulator','-dynamiclib',out/'TrustedUpdate.Permission.r2r.obj','-Wl,-install_name,@rpath/'+owner.name,'-o',owner],'owner-link')
run(['codesign','--force','--sign','-',owner],'owner-sign');run(['codesign','--verify','--strict',owner],'owner-verify');run(['nm','-n',owner],'owner-nm');run(['otool','-l',owner],'owner-loadcommands')
serve=ROOT/'serve';serve.mkdir()
for variant in ['adhoc','unsigned','bad-package','bad-hash']:
    pkg=serve/variant;pkg.mkdir()
    for name in ['TrustedUpdate.Update.dll','TrustedUpdate.Contract.dll','TrustedUpdate.AnchorHost.dll','TrustedUpdate.AnchorEntry.dll',owner.name]:shutil.copy2(out/name,pkg/name)
    for name in ['TrustedUpdate.Private.dll','TrustedUpdate.IlOnlyHelper.dll']:shutil.copy2(inp/name,pkg/name)
    if variant=='unsigned':run(['codesign','--remove-signature',pkg/owner.name],'owner-unsign')
    lines=''.join(p.name+' '+sha(p)+'\n' for p in sorted(pkg.iterdir()))
    (pkg/'payload-files.txt').write_text(lines)
    manifest={'target':'iossimulator-arm64','files':[{'name':p.name,'size':p.stat().st_size,'sha256':sha(p)} for p in sorted(pkg.iterdir())]}
    write(pkg/'manifest.json',manifest)
    run(['openssl','dgst','-sha256','-sign',ROOT/'package-private.pem','-out',pkg/'manifest.sig',pkg/'manifest.json'],'manifest-sign-'+variant)
    if variant=='bad-package':b=bytearray((pkg/'manifest.sig').read_bytes());b[-1]^=1;(pkg/'manifest.sig').write_bytes(b)
    if variant=='bad-hash':b=bytearray((pkg/owner.name).read_bytes());b[-1]^=1;(pkg/owner.name).write_bytes(b)
for variant in ['adhoc','unsigned']:
    p=serve/variant/owner.name;run(['codesign','-dvvv','--entitlements',':-',p],'owner-signature-'+variant,False)
    run(['codesign','--verify','--strict',p],'owner-verify-'+variant,False)
write(ROOT/'identities.json',{'historicalBaseline':json.loads((OLD/'inputs.json').read_text()),'runtimeCurrentHead':run(['git','-C',RUNTIME,'rev-parse','HEAD'],'runtime-head').stdout.strip(),'runtimeStatus':run(['git','-C',RUNTIME,'status','--short','--untracked-files=no'],'runtime-status').stdout,'sdk':ver,'crossgen':{'path':str(cg),'sha256':sha(cg)},'csc':{'path':str(csc),'sha256':sha(csc)},'oldApp':str(OLD/'host/TrustedUpdate.app'),'newApp':str(app),'hostFiles':{str(p.relative_to(app)):{'size':p.stat().st_size,'sha256':sha(p)} for p in app.rglob('*') if p.is_file()},'packages':{str(p.relative_to(serve)):{'size':p.stat().st_size,'sha256':sha(p)} for p in serve.rglob('*') if p.is_file()}})
print('BUILD_COMPLETE',ROOT)
