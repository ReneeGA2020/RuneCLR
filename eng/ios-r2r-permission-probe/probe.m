#import <Foundation/Foundation.h>
#import <Security/Security.h>
#include <CommonCrypto/CommonDigest.h>
#include <mach/mach.h>
#include <mach/arm/thread_status.h>
#include <sys/sysctl.h>
#include <sys/proc.h>
#include <dlfcn.h>
#include <pthread.h>
#include <unistd.h>
#include <errno.h>
#include <stdatomic.h>

static _Atomic int sampling = 1;
static pthread_t sampler;
static void flags(const char *phase) {
    typedef int (*csops_t)(pid_t,unsigned int,void*,size_t);
    csops_t cs=(csops_t)dlsym(RTLD_DEFAULT,"csops");
    unsigned int f=0; errno=0; int rc=cs?cs(getpid(),0,&f,sizeof(f)):-999; int e=errno;
    struct kinfo_proc kp={0}; size_t len=sizeof(kp); int mib[]={CTL_KERN,KERN_PROC,KERN_PROC_PID,getpid()};
    int sr=sysctl(mib,4,&kp,&len,NULL,0);
    printf("PROCESS_FLAGS phase=%s pid=%d csops_rc=%d errno=%d raw=0x%08x cs_debugged=%s sysctl_rc=%d p_flag=0x%x p_traced=%d\n",phase,getpid(),rc,e,f,rc?"unknown":((f&0x10000000)?"true":"false"),sr,kp.kp_proc.p_flag,sr?-1:!!(kp.kp_proc.p_flag&P_TRACED)); fflush(stdout);
}
static NSString *hash(NSData *data) {
    unsigned char out[CC_SHA256_DIGEST_LENGTH]; CC_SHA256(data.bytes,(CC_LONG)data.length,out);
    NSMutableString *s=[NSMutableString new]; for(int i=0;i<sizeof(out);i++) [s appendFormat:@"%02x",out[i]]; return s;
}
static NSData *fetch(NSString *url) {
    dispatch_semaphore_t sem=dispatch_semaphore_create(0); __block NSData *body=nil; __block NSInteger status=0; __block NSError *failure=nil;
    NSURLSessionConfiguration *cfg=[NSURLSessionConfiguration ephemeralSessionConfiguration]; cfg.requestCachePolicy=NSURLRequestReloadIgnoringLocalCacheData; cfg.timeoutIntervalForRequest=15;
    NSURLSession *session=[NSURLSession sessionWithConfiguration:cfg];
    [[session dataTaskWithURL:[NSURL URLWithString:url] completionHandler:^(NSData *data,NSURLResponse *response,NSError *error){body=data;status=((NSHTTPURLResponse*)response).statusCode;failure=error;dispatch_semaphore_signal(sem);}] resume];
    long timeout=dispatch_semaphore_wait(sem,dispatch_time(DISPATCH_TIME_NOW,20*NSEC_PER_SEC));
    printf("HTTP_GET pid=%d url=%s status=%ld size=%lu timeout=%ld error=%s\n",getpid(),url.UTF8String,(long)status,(unsigned long)body.length,timeout,failure.description.UTF8String?:"none");fflush(stdout);[session invalidateAndCancel];
    if(timeout||status!=200||failure) exit(41); return body;
}
static void *sample(void *unused) {
    unsigned hits=0, snapshots=0, failures=0; mach_port_t me=mach_thread_self();
    while(atomic_load(&sampling)) {
        thread_act_array_t threads=NULL; mach_msg_type_number_t count=0;
        if(task_threads(mach_task_self(),&threads,&count)!=KERN_SUCCESS) break;
        for(unsigned i=0;i<count;i++) {
            if(threads[i]!=me) {
                arm_thread_state64_t state; mach_msg_type_number_t n=ARM_THREAD_STATE64_COUNT;
                kern_return_t kr=thread_suspend(threads[i]);
                if(kr==KERN_SUCCESS) {
                    kr=thread_get_state(threads[i],ARM_THREAD_STATE64,(thread_state_t)&state,&n);
                    thread_resume(threads[i]);
                    if(kr==KERN_SUCCESS) {
                        snapshots++; uintptr_t pc=arm_thread_state64_get_pc(state); Dl_info di={0};
                        if(dladdr((void*)pc,&di)&&di.dli_fname&&strstr(di.dli_fname,"TrustedUpdate.Permission.r2r.dylib")) {
                            if(hits++<12) { printf("SELF_PC pid=%d thread=%u pc=%p base=%p offset=0x%lx module=%s symbol=%s symboladdr=%p\n",getpid(),threads[i],(void*)pc,di.dli_fbase,(unsigned long)(pc-(uintptr_t)di.dli_fbase),di.dli_fname,di.dli_sname?:"unknown",di.dli_saddr);fflush(stdout); }
                        }
                    } else failures++;
                } else failures++;
            }
            mach_port_deallocate(mach_task_self(),threads[i]);
        }
        vm_deallocate(mach_task_self(),(vm_address_t)threads,count*sizeof(thread_t)); usleep(2000);
    }
    mach_port_deallocate(mach_task_self(),me);printf("SELF_PC_SUMMARY snapshots=%u owner_hits=%u failures=%u\n",snapshots,hits,failures);fflush(stdout);return NULL;
}
void permission_prepare(void) {
    flags("startup");
    NSString *url=[NSString stringWithUTF8String:getenv("PERMISSION_URL")?:""];
    NSString *lane=[NSString stringWithUTF8String:getenv("PERMISSION_LANE")?:"unknown"];
    NSString *dir=[NSSearchPathForDirectoriesInDomains(NSDocumentDirectory,NSUserDomainMask,YES)[0] stringByAppendingPathComponent:[@"permission-" stringByAppendingString:lane]];
    if([[NSFileManager defaultManager] fileExistsAtPath:dir]) {printf("DESTINATION_ALREADY_EXISTS\n");fflush(stdout);exit(42);}
    [[NSFileManager defaultManager] createDirectoryAtPath:dir withIntermediateDirectories:YES attributes:nil error:nil];
    NSData *manifest=fetch([url stringByAppendingString:@"/manifest.json"]), *sig=fetch([url stringByAppendingString:@"/manifest.sig"]);
    [manifest writeToFile:[dir stringByAppendingPathComponent:@"manifest.json"] atomically:YES];[sig writeToFile:[dir stringByAppendingPathComponent:@"manifest.sig"] atomically:YES];
    NSData *pub=[NSData dataWithContentsOfFile:[NSBundle.mainBundle.bundlePath stringByAppendingPathComponent:@"package-public.raw"]];
    NSDictionary *attrs=@{(__bridge id)kSecAttrKeyType:(__bridge id)kSecAttrKeyTypeECSECPrimeRandom,(__bridge id)kSecAttrKeyClass:(__bridge id)kSecAttrKeyClassPublic,(__bridge id)kSecAttrKeySizeInBits:@256};
    CFErrorRef err=NULL; SecKeyRef key=SecKeyCreateWithData((__bridge CFDataRef)pub,(__bridge CFDictionaryRef)attrs,&err);
    bool ok=key&&SecKeyVerifySignature(key,kSecKeyAlgorithmECDSASignatureMessageX962SHA256,(__bridge CFDataRef)manifest,(__bridge CFDataRef)sig,&err);
    printf("PACKAGE_SIGNATURE ok=%d manifest_sha=%s error=%s\n",ok,hash(manifest).UTF8String,err?((__bridge NSString*)CFErrorCopyDescription(err)).UTF8String:"none");fflush(stdout); if(key)CFRelease(key);if(err)CFRelease(err);if(!ok)exit(40);
    NSDictionary *doc=[NSJSONSerialization JSONObjectWithData:manifest options:0 error:nil];
    if(![doc[@"target"] isEqual:@"iossimulator-arm64"])exit(43);
    for(NSDictionary *f in doc[@"files"]) {
        NSString *name=f[@"name"];if(![name.lastPathComponent isEqual:name]||[name isEqual:@".."]||[name isEqual:@"."])exit(43);
        NSData *b=fetch([[url stringByAppendingString:@"/"] stringByAppendingString:name]); NSString *digest=hash(b);BOOL good=[digest isEqual:f[@"sha256"]]&&b.length==[f[@"size"] unsignedLongLongValue];
        printf("PAYLOAD_FILE pid=%d file=%s size=%lu sha=%s ok=%d dest=%s\n",getpid(),name.UTF8String,(unsigned long)b.length,digest.UTF8String,good,[dir stringByAppendingPathComponent:name].UTF8String);fflush(stdout);if(!good)exit(44);
        if(![b writeToFile:[dir stringByAppendingPathComponent:name] atomically:YES])exit(45);
    }
    if(getenv("PERMISSION_BUNDLE")) dir=[NSBundle.mainBundle.bundlePath stringByAppendingPathComponent:@"Payload"];
    setenv("RUNECLR_UPDATE_DIR",dir.UTF8String,1);setenv("RUNECLR_EXPECTED_VERSION","A",1);
    printf("PAYLOAD_SELECTED pid=%d path=%s\n",getpid(),dir.UTF8String);fflush(stdout);flags("before-coreclr");
    if(getenv("PERMISSION_DELAY"))sleep(2);
    pthread_create(&sampler,NULL,sample,NULL);
}
void permission_finish(void) {atomic_store(&sampling,0);pthread_join(sampler,NULL);flags("after-execute");}
