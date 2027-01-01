# RuneCLR

**基于 CoreCLR（JIT / ReadyToRun + IL 解释器）的跨平台嵌入式 C# 脚本、热更新与受控 UGC 运行时系统。**

[English](README.md) | **简体中文**

RuneCLR 让桌面、服务端与移动端应用（**Windows、Linux、macOS、Android、iOS**）能够在宿主进程内直接加载、执行、更新并卸载 C# 模块，无需引入第二套脚本语言。核心工程不绑定特定游戏引擎（无 Unity 依赖），将 **CoreCLR 原生执行（JIT / ReadyToRun）** 与 **CoreCLR IL 解释器** 统一在同一个 CLR 类型系统、对象模型与 GC 之下。

在禁用运行期 JIT 的平台（尤其是 **iOS**）实现 C# 热更新，是 RuneCLR 深入投入 ReadyToRun（R2R）+ CoreCLR 解释器混合执行路线的重要动因；但整个系统从底层架构到上层工具链都是一套**跨平台运行时方案**，统一覆盖 Windows、Linux、macOS、Android 与 iOS 的客户端和服务端宿主。

## 为什么选择 RuneCLR

- **宿主与脚本统一使用 C#。** 宿主代码、可信热更模块与作者脚本全部使用标准现代 C#，直接共享 CLR 类型、托管对象与 GC，避免 Lua/JS 方案常见的跨语言绑定、对象桥接与双工具链维护成本。
- **跨平台混合执行，以及 R2R/AOT 与解释模式的无缝切换。** 在支持 JIT 的非 iOS 平台（Windows、Linux、macOS、Android）上，可信代码使用常规 JIT 或 R2R 原生执行，受限作者上下文以**受保护 JIT（Protected JIT）**作为最低执行基线（配合反射来源校验、`Environment` 读取守卫与可选软栈溢出兜底）；在禁用 JIT 的平台（如 **iOS**）上，原生执行与解释执行之间**无需预先划分模块或做特殊配置**，仅由是否包含可用 R2R 预编译体自动决定：**有 R2R 预编译体的自动走 AOT 原生执行，没有 R2R 预编译体的自动走 CoreCLR 解释执行。** 因此，原本随包 R2R 全速运行的 DLL 一旦需要紧急热更，可直接下发纯 IL DLL 即刻以解释模式生效止血，后续版本重新预编译 R2R 后又自动恢复原生性能，业务代码和调用方无需任何修改。
- **可控的会话生命周期与可回收卸载。** 脚本会话运行在可回收 `AssemblyLoadContext` 中，支持单进程内反复加载、版本切换、显式清理与 GC 卸载；提供分组多上下文宿主（`GroupedHostSession`），在同一会话组内将宿主共享契约、可信框架与作者脚本分层隔离。
- **静态 IL 准入证明 + 运行时策略。** 除第一方热更新外，RuneCLR 提供基于 Roslyn 的受控编译、可组合 API 白名单/黑名单规则、静态 IL 结构与内存安全证明（如受限栈 `Span`、内联数组、静态只读缓冲区、自有程序集元数据与嵌入资源证明）、运行时反射来源校验与可选的解释器回调超时边界。
- **紧贴上游 CoreCLR，而非独立维护第三方解释器。** 配套运行时分支 [`ReneeGA2020/runtime` (`runeclr/dev`)](https://github.com/ReneeGA2020/runtime/tree/runeclr/dev) 持续跟进微软上游 `dotnet/runtime` 主线，并将通用的 Collectible ALC 与移动端运行时修复回馈上游。

## 两大场景，一套底座

| 应用场景 | 适用对象 | 核心能力 |
| --- | --- | --- |
| **第一方可信 C# 热更新** | 开发团队自有的游戏客户端、在线运营模块与服务端玩法逻辑 | 签名发布、版本暂存（staging）、切换与回滚、直接共享宿主 CLR 对象、R2R/JIT 原生执行 + 解释器补齐 |
| **受控 C# UGC 与插件脚本** | 客户端与服务端开放给玩家或外部作者的地图/玩法/插件脚本 | 受控源码编译、静态 IL 准入证明与 API 策略、分组可回收会话、运行时反射来源校验、回调执行预算与退出回收 |

RuneCLR 中的“热更新”作用于**模块与会话边界**（在不重启进程的前提下加载新版本、切换会话并卸载旧上下文），不承诺替换正在执行的调用栈或自动迁移存活对象图。

## 域划分与信任分层

RuneCLR 将**信任等级**、**可回收生命周期**与**执行策略**拆分为三个独立维度，按职责把代码划分为三类 `AssemblyLoadContext` 域：

| 域（`AssemblyLoadContext`） | 信任等级 | 生命周期 | 执行模式 | 典型承载内容 |
| --- | --- | --- | --- | --- |
| **可信不可回收域**（Default ALC 与独立启动更新 ALC） | 可信 | 进程级常驻 | 全速原生执行（JIT / 预编译 R2R） | `Default` 中的宿主引擎桥接、BCL 与稳定共享契约；以及 `RuneCLR.TrustedUpdate` 启动期选定并隔离加载的第一方常驻更新模块 |
| **可信可回收域**（可信热更 / 框架 ALC） | 可信 | 会话级或版本级；可整体卸载并重置静态状态 | 支持全速原生执行（JIT / R2R；在 iOS 上有 R2R 自动原生执行，紧急纯 IL 热更自动切回解释执行） | 第一方热更业务模块、需随会话重置状态的可信框架（Framework）及其私有依赖 |
| **受限 / 不可信可回收域**（作者 / UGC ALC） | 受限（经静态准入与策略约束） | 会话级；可卸载并按边界退场 | 策略受控：在非 iOS 平台（Windows、Linux、macOS、Android）以**受保护 JIT（Protected JIT）**为最低基线（配合反射来源校验、`Environment` 守卫与可选软栈溢出兜底）；在禁用 JIT 的平台（如 iOS）走 **CoreCLR IL 解释器**（可选回调超时边界） | 玩家/外部作者编写的 UGC 脚本、自定义玩法/地图、外部插件及其私有依赖 |

**“可回收”不等于“只能慢速解释”**：可信可回收域同样享受常规 JIT / R2R 的原生性能，同时获得热更切换与每会话静态状态重置的能力；不可信域默认走强制解释和策略守卫，则是出于治理与退场控制需求。借助 `GroupedHostSession`，宿主还可以将一个**可信可回收框架域**与一个**受限可回收作者域**绑定在同一会话组内，协同初始化、清理并同步卸载（详见 [分组 ALC 宿主](docs/grouped-alc-host.md)）。

**同样是可信代码，反射来源追踪的豁免边界也并不相同**：微软 .NET BCL 与第三方库虽然位于可信域中，但**不享有反射追踪豁免**——当受限作者代码经由 BCL 或第三方库（例如序列化器、反射工具库等）间接触发反射操作时，RuneCLR 的 GC-safe 调用栈来源扫描会穿透这些可信中间帧，追踪到栈上的实际作者会话并继续执行其 API 策略校验，防止借助可信库实现“糊涂代理人（Confused Deputy）”提权。只有明确由宿主封装把关的**官方 / 宿主 API 边界**才可享有反射追踪豁免。

## 架构与核心组件

| 工程 | 职责 |
| --- | --- |
| `src/RuneCLR.Abstractions` | 宿主契约、会话句柄、回调接口与资源所有权抽象 |
| `src/RuneCLR.Runtime` | 可回收 `AssemblyLoadContext` 生命周期、逐帧泵驱动会话（`Start`/`Tick`/`Stop`）、`GroupedHostSession`（Default / 可信框架 / 作者脚本分层会话组）、反射策略桥接与回调 Epoch Deadline 集成 |
| `src/RuneCLR.Packages` | 受控 IL 准入与静态校验器：可组合 API 访问规则、拒绝非托管/不安全代码、值类型栈 `Span`/内联数组/静态只读数据边界证明、自有程序集元数据与资源证明，以及面向服务端的 `relaxStructuralProofs`（放宽结构性证明但保留 API 与非托管安全门禁） |
| `src/RuneCLR.Compiler` | 基于 Roslyn 的受控 C# 源码编译管线 |
| `src/RuneCLR.TrustedUpdate` | 第一方热更新签名校验、版本暂存、启动版本选择、故障恢复与回滚 |
| `tools/RuneCLR.PackageTool` | 用于构建、检查和校验 RuneCLR 包的命令行工具 |
| `samples/` | 可直接运行的示例宿主：基础可回收会话轮换（`RuneCLR.SampleHost`）、逐帧驱动示例（`ScoreGame.*`）以及签名可信更新示例（`TrustedGame.*`、`RuneCLR.TrustedUpdateHost`） |

## 配套 CoreCLR 运行时分支（`ReneeGA2020/runtime`）

本仓库的全部托管库、示例与常规测试套件均可直接使用**标准 .NET SDK** 构建和运行。

如需启用运行时级强约束能力（按上下文强制解释、运行时反射来源检查、环境变量读取守卫、解释器回调超时边界以及移动端嵌入修复），可配合配套的 CoreCLR 分支 **[ReneeGA2020/runtime](https://github.com/ReneeGA2020/runtime)** 的 **[`runeclr/dev`](https://github.com/ReneeGA2020/runtime/tree/runeclr/dev)**（定期合并上游 `dotnet/runtime` `main`）：

- **按上下文执行模式选择**：不可变的强制解释（Required Interpreter）可回收 `AssemblyLoadContext`，以及桌面 x64 与 Android ARM64 上的受保护作者 JIT 候选。
- **会话级反射与加载策略**：零分配固定参数原生策略桥接、GC-safe 调用栈来源检查与可选 `Environment` 读取守卫。
- **解释器回调 Epoch Deadline**：为解释执行回调提供可选时钟/epoch 预算及有界 `finally` 清理配额。
- **防炸堆栈软溢出兜底（Protected JIT Stack Guard）**：可选开关 `RuneCLR.EnableProtectedJitStackGuard` 在受保护 JIT 作者上下文的非叶子方法中插入零分配快速路径栈水位检查，在撞上操作系统栈保护页强杀宿主进程之前提前抛出可捕获的 `InsufficientExecutionStackException`，并在展开时跳过作者 `catch`/`filter`（以及嵌套溢出时的作者 `finally`）；在**平台自建服务端单进程混跑多个不同作者的不可信会话**时尤为关键，可避免一个脚本炸栈拖垮整个进程里所有无辜房间与会话（[详见指南](docs/host-policy-guide.md#4-process-crash-containment-soft-stack-overflow-guard)）。
- **跨平台原生嵌入与 Collectible 卸载修复**：Unix/Apple 宿主符号解析钩子（支持 iOS/macOS `strip` 后的静态链接宿主）、Android ARM64 `FEATURE_EMULATED_TLS` 与信号处理兼容性修复，以及 CoreLib / CoreCLR VM / `System.Text.Json` 中多项阻止可回收 ALC 卸载的泄漏修复（通用修复正持续向 `dotnet/runtime` 上游提交）。

构建方法与上游同步策略见 [CoreCLR 集成文档](docs/coreclr.md) 与 [`docs/runeclr-dev.md`](https://github.com/ReneeGA2020/runtime/blob/runeclr/dev/docs/runeclr-dev.md)。

## 平台支持与执行矩阵

| 平台 | 宿主与可信代码 | 动态 / 作者 IL | 说明 |
| --- | --- | --- | --- |
| **Windows (x64)** | JIT / R2R | 受保护 JIT（Protected JIT） | 完整桌面宿主、分组会话、签名 R2R 组合、软栈溢出兜底，CI 持续验证 |
| **Linux (x64 / arm64)** | JIT / R2R | 受保护 JIT（Protected JIT） | 服务端与桌面宿主、服务端 `relaxStructuralProofs` 准入模式、软栈溢出兜底，CI 持续验证 |
| **macOS (arm64 / x64)** | JIT / R2R | 受保护 JIT（完整验证跟踪于 [#37](https://github.com/ReneeGA2020/RuneCLR/issues/37)） | 桌面与 Apple 工具链宿主、已验证值类型栈 `Span` ABI，CI 持续验证 |
| **Android (arm64 / x64)** | JIT / R2R | 受保护 JIT（Protected JIT） | `runeclr/dev` 含 `API < 29` 模拟 TLS 与信号处理修复；Houdini 转译器问题跟踪于 [#36](https://github.com/ReneeGA2020/RuneCLR/issues/36) |
| **iOS (arm64)** | 预编译 R2R (AOT)，可随时用 IL 热更无缝接管 | CoreCLR 解释器（无 R2R 体时自动切换） | 零配置 R2R/AOT ↔ 解释自动切换（有 R2R 自动原生执行，无 R2R / 紧急下发纯 IL 自动解释执行）、支持静态宿主去符号解析；仓库内独立可复现 iOS 样例与验收持续在 [#2](https://github.com/ReneeGA2020/RuneCLR/issues/2)、[#12](https://github.com/ReneeGA2020/RuneCLR/issues/12) 与 [#13](https://github.com/ReneeGA2020/RuneCLR/issues/13) 跟踪 |

> **当前阶段说明：** RuneCLR 已从早期原型验证推进到跨平台运行时与实际引擎集成阶段（涵盖静态 IL 准入证明、分组可回收会话、运行时反射来源策略与多平台 CoreCLR 嵌入）；面向外部开箱即用的移动端发布版 SDK 以及完整的 iOS 真机下载 R2R 端到端验收仍在持续推进中。

## 安全与信任边界

RuneCLR 的静态 IL 准入、API 白名单、反射来源策略与执行超时边界为受控 UGC 和插件脚本提供**纵深治理与故障隔离能力**，但请明确以下边界：

- **RuneCLR 不是操作系统级的恶意代码硬安全沙箱，也不提供硬内存隔离边界。**
- 高风险不可信负载仍应结合进程/容器隔离与服务端权威校验。详见 [SECURITY.md](SECURITY.md)。

## 快速开始

安装 **.NET 11 SDK**（仓库未通过 `global.json` 锁定小版本，可通过 `dotnet --version` 确认当前版本），在仓库根目录执行：

```sh
dotnet build RuneCLR.slnx -c Release
dotnet run --project tests/RuneCLR.Runtime.Tests -c Release --no-build
dotnet run --project tests/RuneCLR.Packaging.Tests -c Release --no-build
dotnet run --project tests/RuneCLR.TrustedUpdate.Tests -c Release --no-build
dotnet run --project tests/RuneCLR.GroupedHost.Tests -c Release --no-build
dotnet run --project samples/RuneCLR.SampleHost -c Release --no-build -- --collect
```

`RuneCLR.SampleHost` 会在同一进程内依次运行 **Hello -> Arena -> Hello**，演示卸载后重新加载时 `Hello` 的静态状态自动重置。附加 `--pump` 可体验宿主逐帧驱动（`--collect` 仅用于验证回收的诊断模式，不建议作为逐帧 GC 策略）。

PowerShell 环境可运行 `./eng/verify.ps1` 执行完整的标准 SDK 验证；仓库的 Windows / Linux / macOS 三平台 CI 定义见 [GitHub Actions](.github/workflows/ci.yml)。

> 标准 SDK 下即可验证全部托管 API、静态准入、打包、可信更新与可回收卸载；按上下文强制解释、原生反射来源检查与解释器回调超时边界需要搭配对应的 `ReneeGA2020/runtime`（`runeclr/dev`）构建，详见 [执行策略](docs/execution-strategy.md)。

## 文档导航

- **入门与架构：** [入门指南](docs/getting-started.md) · [总体架构](docs/architecture.md) · [分组 ALC 宿主](docs/grouped-alc-host.md) · [序列化所有权](docs/serialization-ownership.md)
- **受控打包与 UGC 准入：** [宿主域划分与策略配置指南](docs/host-policy-guide.md) · [受控打包](docs/controlled-packaging.md) · [API 访问规则](docs/api-access-rules.md) · [外部宿主准入](docs/external-host-admission.md)
- **第一方可信更新：** [发布签名](docs/trusted-release-signing.md) · [版本暂存](docs/trusted-release-staging.md) · [失败恢复](docs/trusted-release-recovery.md)
- **CoreCLR 运行时与平台：** [CoreCLR 集成](docs/coreclr.md) · [执行策略](docs/execution-strategy.md) · [平台编译基线](docs/runtime-platform-baseline.md) · [运行时分支索引](docs/runtime-fork.md) · [上游缺陷档案](docs/upstream-bugs/README.md)
- **规划与协作：** [产品方向](docs/product-direction.md) · [路线图](docs/roadmap.md) · [安全说明](SECURITY.md) · [开发交接](docs/development.md) · [贡献约定](AGENTS.md)

## 许可证

MIT。RuneCLR 是独立开源项目，并非微软官方 .NET 组件。
