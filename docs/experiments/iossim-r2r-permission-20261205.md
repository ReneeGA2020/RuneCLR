# iOS Simulator：HTTP 下载独立 R2R 的执行许可配对

日期：2026-12-05（上海时间；原始 UTC 时间为 2026-12-04）。

结论：**在 .95 的 ARM64 iOS 27.0 Simulator 上，ad-hoc 签名的独立 R2R 从 HTTP 下载到 Documents 后，能在从未附加调试器、实采 CS_DEBUGGED=false 的新进程中执行目标原生方法。LLDB 不是这套 Simulator 配置的必要条件；移除 owner 签名后，附加 LLDB 也没有使其通过系统加载校验。**

这是历史 runtime 基线上的真实 Simulator App 实验。没有使用真机，没有验证 iphoneos 发行签名、真机 AMFI、App Store 许可或移动端产品迁移。

## 实际环境与固定身份

- Cindy SSH：`mac-172-26-202-95`，账号 editor；ARM64 Mac，macOS 27.0.1 / 26A434，Xcode 27.0 / 27A266a。没有使用备用 x64 Mac。
- 私有 iPhone 17 / iOS 27.0 Simulator，UDID `568D6709-C3F2-4F0E-994F-0D4CE7CE7569`。真实 UIKit App，bundle ID `org.runeclr.permission.20261205`，通过 `simctl install/launch` 运行 CoreCLR。
- 历史 runtime `0d73c1f21ea32da5ae2d5e1acc4dbb98d0f3e2de`，当前原检出仍是该 commit、tracked clean。复用历史 Debug runtime/CoreLib/framework/host composite，未重建 CoreCLR、BCL 或 SDK。
- 私有 SDK `11.0.100-rc.1.26420.103`；crossgen2 SHA256 `05d4646025e6b6982b9257bcf14fba0409bbf61d13bb3aeff20df7e0643ab608`。本轮直接 csc 引用历史真实程序集，不改 TFM/metadata，也不把 SDK 11 作为长期开发目标。
- 旧输入：`/Users/editor/RuneCLR-experiments/RuneCLR-c268026/artifacts/ios-trusted-update/rerun-c268026-20261016-01`。原 bundle 对历史 inventory 零漂移；新基础 App 的 219 个文件与旧输入字节相同。变更主要是 native 下载/采样外壳、Info.plist、公钥和新签名。`artifact-provenance.json`、`identities.json` 保存逐文件身份。
- 原检出、旧 app、旧 raw、原 runtime 均未写入。实验源基于 Windows 本地 `839ecf8bca0328aec5461265ba397269b4a7e20d` 的隔离 worktree。

目标 owner 为新生成的 `TrustedUpdate.Permission.r2r.dylib`，原 App 无该文件或同名缓存。crossgen2 使用 `--targetos:iossimulator --targetarch:arm64 --obj-format:macho --composite --inputbubble`，输入与输出分目录；clang 使用 `arm64-apple-ios15.3-simulator`。Mach-O 实查 platform **7**，没有将 platform 2 真机镜像改标签。

| owner 变体 | 字节数 | 完整文件 SHA256 |
| --- | ---: | --- |
| ad-hoc | 87488 | `5b217230c302762cfc7558096579bc2a283d193565226bc66d6108fd234fcb4c` |
| 移除签名 | 87040 | `47ebc177cfedfaa7baca1811828c0715292aa690601a0933b126d3edb946ca67` |

两者 UUID 同为 `6f32261c-1356-32c6-a23c-122f38f31233`；`__managedcode` SHA256 同为 `ca29c6478c8ce00e7e03dadb67b6daf7f5039dd51c0e092a7e1dffbbae88f9e5`，`__text` 也相同。完整签名字节不同，没有声称跨签名组完整 SHA 相同。宿主各签名变体的 `__text` 相同，签名后 SHA 分别固定在 `macho-identities.json`。

## 最小结果矩阵

成功行均返回业务 216、Private 100、Helper 307；`RUNECLR_EXIT=0`，RunningBoard 记录 voluntary exit。`consoleExit` 是 simctl 自身状态，不能当作 App 的退出码。

| 车道 / PID | 唯一变化或条件 | 下载 / 包验签 | 映射与目标原生 PC | 结果 / 实际进程状态 |
| --- | --- | --- | --- | --- |
| cold-adhoc-01 / 5884 | 基础 App；普通冷启动，从未 LLDB | 10 个 HTTP 200，文件 hash 全通过 | Documents owner；命中 Execute 循环 | 成功；csops `0x22000201`，debugged=false，traced=0 |
| attached-adhoc-03 / 6177 | 同一已安装 host/owner 字节；冷启动等待 LLDB | 同包通过 | 同方法原生 PC | 成功；`0x32000221`，debugged=true，traced=1；LLDB 实录 exit 0 |
| detached-adhoc-04 / 6357 | 新进程，附加后在业务开始前 detach | 同包通过 | 同方法原生 PC | 成功；`0x32000221`，debugged=true，traced=0 |
| cold-unsigned-05 / 6381 | 仅移除 owner 签名，重新生成合法包签名/hash | 通过 | `dlopen` 拒绝 unsigned library；无目标 PC | CoreCLR native-image fail-fast，OS SIGABRT(6) |
| attached-unsigned-06 / 6425 | 与上一行同 host/unsigned owner；附 LLDB | 通过 | 相同系统拒绝；无目标 PC | LLDB 停在 SIGABRT；RunningBoard/IPS 均记 SIGABRT |
| cold-base-restored-09 / 6710 | 恢复基础 App；新冷进程 | 通过 | Documents 目标 PC | 成功；debugged=false |
| cold-location-documents-13 / 7029 | 位置配对组；同一新位置版 App 和 owner | 通过 | Documents 目标 PC | 成功；debugged=false |
| cold-location-bundle-14 / 7079 | 与上一行精确相同 host/owner，仅切到包内 BundledUpdate | 仍下载并验签同包 | 包内目标 PC | 成功；debugged=false |
| cold-mac-gta-true-15 / 7129 | `com.apple.security.get-task-allow=true` | 通过 | Documents 目标 PC | 成功；`0x22000205`，GET_TASK_ALLOW 位已置；debugged=false |
| cold-mac-gta-false-16 / 7162 | 上一组同代码，仅该键 false、重新签名 | 通过 | Documents 目标 PC | 成功；`0x22000201`，GET_TASK_ALLOW 位未置；debugged=false |
| cold-gta-true-07 / 无 App PID | iOS `get-task-allow=true` | 未到达下载 | 宿主启动被拒绝 | AMFI -424：ad-hoc 含 restricted entitlements；launch POSIX 3 / underlying 163 |
| cold-gta-false-08 / 无 App PID | iOS 同键 false | 未到达下载 | 相同宿主拒绝 | 此 ad-hoc Simulator 配置不支持该配对；不冒充发行签名 |
| cold-bad-package-11 / 6800 | 损坏包 ECDSA 签名 | 仅 manifest/signature 两个 200，验签拒绝 | 未初始化 CoreCLR | SecKey -67808；voluntary exit；源码分支 exit(40)，未独立取得 OS 数字 wait status |
| cold-bad-hash-12 / 6823 | manifest 签名有效，HTTP owner 内容损坏 | ECDSA 通过，owner SHA 拒绝 | 未初始化 CoreCLR | voluntary exit；源码分支 exit(44)，未独立取得 OS 数字 wait status |
| cold-r2r-excluded-17 / 7335 | 同 host/owner；仅 `DOTNET_ReadyToRunExcludeList=TrustedUpdate.Update` | 通过 | 0 owner PC；目标解释器编译日志 | 业务成功、退出0；44175 次线程快照、1 次采样 API 失败 |

基础宿主可执行文件 SHA256 为 `2778a249facae0075a0b1d7bef89de33cbe8aab1f3b8583acdc96be9c0cf5a14`。位置配对组使用 `2bbedb5f55b831d58c34d27be464c3a95ecd7c7c177b901251b4c062cae46a88`；两组之间不混借相同 host 的结论。该位置组为使用安装器允许的目录名而小改 native 外壳，然后在同一个已安装 App 内完成两条位置车道；两个冷进程首次加载的都是回调所示绝对路径。

所有包文件均在 App 内由 NSURLSession 真实下载到全新 `Documents/permission-<lane>`；已有同名目的目录直接拒绝。包由本轮临时 P-256 公钥固定的 native harness 验签，逐文件核对签名 manifest 中的 size/SHA，旧 managed loader 还检查 `payload-files.txt`。这是实验外壳的来源/完整性门禁，不宣称已验收完整产品兼容协议。Apple `codesign` 和原生 `dlopen` 校验独立保留，没有关闭任何 OS 校验。

## 原生方法证据及限制

见证来自 **App 自身的 pthread**：`task_threads(mach_task_self())` 枚举本进程线程，短暂 suspend/read ARM_THREAD_STATE64/resume，随后 `dladdr` 解析实际 PC。没有向无调试车道附加 LLDB、申请其他进程 task port、写线程状态或改变全局权限。它会扰动线程调度，不能用于性能测试；三个时点 csops/sysctl 原值同时保留，用于确认未获得调试进程标志。

`nm` 和最终 Mach-O 反汇编将 Execute 限定在 `[0x22e0, 0x26f0)`；采样偏移 `0x2338/0x233c/0x2340` 对应 `ldar / madd / stlr` 循环本体。源代码特意加入 volatile 计算，使目标方法可被采样，业务返回公式保持不变。实际样本含本次 PID、线程、PC、module base、绝对路径和方法符号。审计重新计算 PC-base、验证方法范围与该次下载 SHA，没有只凭 header、GetFunctionPointer 或 native callback 判定执行。

分类负控拒绝 owner import helper、Update.Run、InterpreterStub、native callback。额外的 R2R 排除车道在同字节输入上功能成功、目标解释器编译日志出现、采样 owner 命中为 0；它支持采样器没有把普通功能完成当成目标 R2R 命中。没有另声称捕获到该车道的目标解释器 PC。

普通与 LLDB 车道的启动参数分别为 `simctl launch --console` 和 `simctl launch --wait-for-debugger --stdout=... --stderr=...`，这是启动观测方式的已知混杂。LLDB 在 `permission_prepare` 入口停一次后继续或 detach。基础冷进程在任何附加车道之前完成，且所有有效车道均为不同 PID。曾调试进程不能恢复为“从未调试”。

## 保留的失败原件

- attached-adhoc-02 / PID5961：首版 runner 在 `--console --wait-for-debugger` 下等待被缓冲的 PID 输出，SSH 调用超时；未进入下载/业务、未附 LLDB，OS 日志记录 SIGTERM。后续改用可立即返回 PID 的 stdout/stderr 启动方式，以新车道03完成配对。未把02计成 R2R 失败。
- bundle 初版：`Payload` 被 simctl 当成 IPA 外层目录，安装 IXErrorDomain 10；紧随的 cold-bundle-10 / PID6767 实际仍是基础 App，选择不存在的 Payload，明确报 Update DLL missing、退出17。该行不是 OS 阻止包内 R2R；新位置组13/14修正为 BundledUpdate后成功，旧原件不改。
- iOS entitlement 两条启动失败保留签名显示、verify成功、AMFI -424 和 Simulator launch 原件。没有通过改 trust root、provision、安全策略或导出私钥来修复。

## 交付与清理

本机交付：`E:/RuneCLR/artifacts/ios-r2r-simulator-permission-20261205/`，含本报告、source、压缩 raw 原件和传输 SHA 校验。

远端完整任务根：`/Users/editor/RuneCLR-experiments/20261205-iossim-r2r-permission/`。核心入口为 `summary.json`、`macho-identities.json`、`artifact-provenance.json`、`commands.jsonl`、`http-requests.jsonl`、`runs/*/{receipt.json,console.log,unified.log}`、LLDB 日志、签名日志和 crash-reports。源码及复现说明在 [实验外壳](../../eng/ios-r2r-permission-probe/README.md)。大体积 runtime/framework/App 副本留在远端，交付 inventory 和 hash；原件包不包含私钥。

本轮 App 均已退出；只 shutdown/delete 了本轮创建的 UDID，未执行 shutdown all/erase all。HTTP server PID5566 经命令路径核 owner 后停止。本轮临时包签名私钥已删除，公钥、签名和 manifest 保留可验。未修改用户原检出或使用真机；未启动监控、调度、服务器产品部署或星火迁移。

## 尚待真机的最小问题

在用户之后能安排的**确切合法 iphoneos 签名/分发配置**中，固定 host/runtime/Contract 和独立 owner，冷新进程从未调试，实际 HTTP 下载到数据容器后，系统是否允许映射并执行目标 R2R 方法？需同一 PID 的无附加方法见证及实际许可状态；与相同开发配置的附加/未附加组分别比较。

本轮只能排除该 Simulator 配置下“必须先有 LLDB/CS_DEBUGGED”“必须启用 Simulator 的 GET_TASK_ALLOW 位”“必须从 App 包内加载”三项必要条件；同时证明这一配置仍拒绝完全 unsigned owner。它不能决定真机签名/AMFI、发行安装或 App Store 政策，也没有覆盖 Apple Development owner 与发行 owner 的真机比较、同进程版本切换或 native 卸载。
