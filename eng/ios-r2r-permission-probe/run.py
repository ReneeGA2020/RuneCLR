import hashlib,json,os,plistlib,re,shutil,subprocess,sys,time
from pathlib import Path
ROOT=Path(__file__).resolve().parent
BUNDLE='org.runeclr.permission.20261205'
def write(p,v):Path(p).write_text(json.dumps(v,indent=2)+'\n')
def sha(p):return hashlib.sha256(Path(p).read_bytes()).hexdigest()
def run(argv,name,env=None,timeout=60,check=True):
    argv=list(map(str,argv));start=time.time();p=subprocess.run(argv,cwd=ROOT,env=env,capture_output=True,text=True,timeout=timeout)
    (ROOT/(name+'.log')).parent.mkdir(parents=True,exist_ok=True);(ROOT/(name+'.log')).write_text(p.stdout+p.stderr)
    with (ROOT/'commands.jsonl').open('a') as f:f.write(json.dumps(dict(argv=argv,cwd=str(ROOT),env={k:v for k,v in (env or {}).items() if k.startswith('SIMCTL_CHILD_')},start=start,end=time.time(),exit=p.returncode,log=name+'.log'))+'\n')
    if check and p.returncode:raise RuntimeError(name+': '+p.stderr[-2000:])
    return p
phase=sys.argv[1]
if phase=='setup':
    run(['hostname'],'hostname');run(['sw_vers'],'os');run(['xcodebuild','-version'],'xcode');run(['xcrun','simctl','list','runtimes','-j'],'sim-runtimes');run(['xcrun','simctl','list','devices','-j'],'devices-before')
    p=subprocess.Popen(['python3','-u',str(ROOT/'serve.py')],cwd=ROOT,stdout=(ROOT/'server.stdout.log').open('w'),stderr=(ROOT/'server.stderr.log').open('w'),start_new_session=True)
    for _ in range(30):
        if (ROOT/'server.json').exists():break
        time.sleep(.1)
    sim=run(['xcrun','simctl','create','RuneCLR-Permission-20261205','com.apple.CoreSimulator.SimDeviceType.iPhone-17','com.apple.CoreSimulator.SimRuntime.iOS-27-0'],'sim-create').stdout.strip()
    write(ROOT/'device.json',{'udid':sim,'bundle':BUNDLE,'created':time.time()});run(['xcrun','simctl','boot',sim],'sim-boot');run(['xcrun','simctl','bootstatus',sim,'-b'],'sim-bootstatus',timeout=180)
    run(['xcrun','simctl','install',sim,ROOT/'host/Permission.app'],'install-base')
    print('SETUP',sim,json.loads((ROOT/'server.json').read_text()))
elif phase=='lane':
    name=sys.argv[2];variant=sys.argv[3];debug=sys.argv[4] if len(sys.argv)>4 else 'none';appVariant=sys.argv[5] if len(sys.argv)>5 else 'base'
    sim=json.loads((ROOT/'device.json').read_text())['udid'];server=json.loads((ROOT/'server.json').read_text());lane=ROOT/'runs'/name;lane.mkdir(parents=True)
    if (lane/'receipt.json').exists():raise RuntimeError('preserve lane')
    env=dict(os.environ,SIMCTL_CHILD_PERMISSION_URL='http://127.0.0.1:'+str(server['port'])+'/'+variant,SIMCTL_CHILD_PERMISSION_LANE=name)
    if appVariant=='bundle':env['SIMCTL_CHILD_PERMISSION_BUNDLE']='1'
    args=['xcrun','simctl','launch']
    if debug!='none':args+=['--wait-for-debugger','--stdout='+str(lane/'app.stdout.log'),'--stderr='+str(lane/'app.stderr.log')]
    else:args+=['--console']
    args += [sim,BUNDLE]
    start=time.time();f=(lane/'console.log').open('w');p=subprocess.Popen(args,cwd=ROOT,env=env,stdout=f,stderr=subprocess.STDOUT)
    pid=None
    for _ in range(400):
        text=(lane/'console.log').read_text()
        m=re.search(re.escape(BUNDLE)+r': (\d+)',text) or re.search(r'PROCESS_FLAGS phase=startup pid=(\d+)',text)
        if m:pid=int(m.group(1));break
        if p.poll() is not None:break
        time.sleep(.05)
    timeline=[{'event':'simctl-start','time':start,'argv':args},{'event':'pid-found','pid':pid,'time':time.time()}]
    if debug!='none' and pid:
        commands=['process status','breakpoint set -n permission_prepare','continue','script print("LLDB_PREPARE_STOP")','register read pc','thread list','breakpoint disable 1']
        if debug=='detach':commands+=['process detach']
        else:commands+=['continue','process status']
        commands+=['quit'];(lane/'debug.lldb').write_text('\n'.join(commands)+'\n')
        timeline.append({'event':'lldb-attach-start','time':time.time()})
        r=run(['xcrun','lldb','--batch','-p',str(pid),'-s',lane/'debug.lldb'],'runs/'+name+'/lldb',timeout=50,check=False)
        timeline.append({'event':'lldb-return','time':time.time(),'exit':r.returncode})
    try:exitCode=p.wait(timeout=int(os.environ.get('PERMISSION_RUN_TIMEOUT','45')))
    except subprocess.TimeoutExpired:
        run(['xcrun','simctl','terminate',sim,BUNDLE],'runs/'+name+'/terminate-timeout',check=False);exitCode=p.wait(timeout=10);timeline.append({'event':'timeout-terminate','time':time.time()})
    f.close();timeline.append({'event':'simctl-exit','time':time.time(),'exit':exitCode})
    if debug!='none':
        for _ in range(100):
            try:os.kill(pid,0)
            except ProcessLookupError:break
            time.sleep(.1)
        launch=(lane/'console.log').read_text();(lane/'launch.log').write_text(launch)
        (lane/'console.log').write_text(launch+''.join(q.read_text() for q in [lane/'app.stdout.log',lane/'app.stderr.log'] if q.exists()))
    text=(lane/'console.log').read_text();container=run(['xcrun','simctl','get_app_container',sim,BUNDLE,'data'],'runs/'+name+'/container').stdout.strip();dest=Path(container)/'Documents'/('permission-'+name)
    files={str(x.relative_to(dest)):{'sha256':sha(x),'size':x.stat().st_size} for x in dest.rglob('*') if x.is_file()} if dest.exists() else {}
    write(lane/'receipt.json',{'name':name,'variant':variant,'debug':debug,'appVariant':appVariant,'pid':pid,'timeline':timeline,'env':{k:v for k,v in env.items() if k.startswith('SIMCTL_CHILD_')},'consoleExit':exitCode,'nativePCs':re.findall(r'^SELF_PC .*$',text,re.M),'flags':re.findall(r'^PROCESS_FLAGS .*$',text,re.M),'result':re.findall(r'TRUSTED_UPDATE_(?:SUCCESS|FAILURE)[^\n]*',text),'managedExit':re.findall(r'RUNECLR_EXIT=(-?\d+)',text),'downloadedFiles':files,'dataDirectory':str(dest)})
    print(json.dumps(json.loads((lane/'receipt.json').read_text()),indent=2))
elif phase=='variant':
    kind=sys.argv[2];sim=json.loads((ROOT/'device.json').read_text())['udid'];app=ROOT/('host/Permission-'+kind+'.app')
    shutil.copytree(ROOT/'host/Permission.app',app)
    if kind=='bundle':shutil.copytree(ROOT/'serve/adhoc',app/'Payload') # Retained failed installer control: Payload is reserved by simctl.
    if kind=='location':
        probe=ROOT/'probe.location.m';probe.write_text((ROOT/'probe.m').read_text().replace('stringByAppendingPathComponent:@"Payload"','stringByAppendingPathComponent:@"BundledUpdate"'))
        run(['xcrun','--sdk','iphonesimulator','clang','-target','arm64-apple-ios15.3-simulator','-fobjc-arc','-DINVARIANT_GLOBALIZATION=1','-I'+str(ROOT),ROOT/'main.m',ROOT/'runtime.m',probe,'-L'+str(app),'-lcoreclr','-framework','UIKit','-framework','Foundation','-framework','Security','-Wl,-rpath,@executable_path','-o',app/'TrustedUpdate'],'location-build')
        shutil.copytree(ROOT/'serve/adhoc',app/'BundledUpdate')
    if kind in ['gta-true','gta-false','mac-gta-true','mac-gta-false']:
        key='com.apple.security.get-task-allow' if kind.startswith('mac-') else 'get-task-allow'
        ent=ROOT/(kind+'.plist');ent.write_bytes(plistlib.dumps({key:kind.endswith('-true')}));run(['codesign','--force','--sign','-','--entitlements',ent,app],'sign-'+kind)
    else:run(['codesign','--force','--sign','-',app],'sign-'+kind)
    run(['codesign','--verify','--deep','--strict',app],'verify-'+kind);run(['codesign','-dvvv','--entitlements',':-',app],'display-'+kind)
    write(ROOT/('inventory-'+kind+'.json'),{str(p.relative_to(app)):{'sha256':sha(p),'size':p.stat().st_size} for p in app.rglob('*') if p.is_file()})
    run(['xcrun','simctl','install',sim,app],'install-'+kind)
elif phase=='base':
    sim=json.loads((ROOT/'device.json').read_text())['udid'];run(['xcrun','simctl','install',sim,ROOT/'host/Permission.app'],'install-base-again')
elif phase=='cleanup':
    sim=json.loads((ROOT/'device.json').read_text())['udid'];run(['xcrun','simctl','terminate',sim,BUNDLE],'cleanup-terminate',check=False);run(['xcrun','simctl','shutdown',sim],'cleanup-shutdown',check=False);run(['xcrun','simctl','delete',sim],'cleanup-delete',check=False)
    srv=json.loads((ROOT/'server.json').read_text());proc=run(['ps','-p',str(srv['pid']),'-o','command='],'cleanup-server-owner',check=False).stdout
    if str(ROOT/'serve.py') in proc:os.kill(srv['pid'],15)
    run(['xcrun','simctl','list','devices','-j'],'devices-after')
    procs=subprocess.run(['ps','-axo','pid,ppid,command'],capture_output=True,text=True).stdout
    (ROOT/'processes-after.log').write_text('\n'.join(l for l in procs.splitlines() if any(v in l for v in [str(ROOT),'Permission.app/TrustedUpdate','Permission-location.app/TrustedUpdate','simctl launch','xcrun lldb']))+'\n')
    key=ROOT/'package-private.pem'
    if key.exists():key.unlink()
    write(ROOT/'cleanup.json',{'time':time.time(),'simulator':sim,'serverPid':srv['pid'],'serverOwnerMatched':str(ROOT/'serve.py') in proc,'ephemeralPackagePrivateKeyRemoved':not key.exists()})
