# RuneCLR

**A cross-platform embedded C# scripting, hot-update, and controlled UGC runtime built on CoreCLR (JIT / ReadyToRun + IL interpreter).**

**English** | [简体中文](README.zh-CN.md)

RuneCLR lets desktop, server, and mobile applications (**Windows, Linux, macOS, Android, and iOS**) load, execute, update, and unload C# modules inside a host process without introducing a second scripting language. It is engine-independent (no Unity dependency) and combines **CoreCLR's native execution (JIT / ReadyToRun)** with **CoreCLR's IL interpreter** under one shared CLR type system, object model, and GC.

Supporting hot updates on platforms that restrict runtime JIT—most notably **iOS**—is a major reason RuneCLR invests heavily in ReadyToRun (R2R) + CoreCLR interpreter hybrid execution. At the same time, the system is designed from the ground up as a **cross-platform runtime architecture** serving Windows, Linux, macOS, Android, and iOS hosts across both client and server workloads.

## Why RuneCLR

- **One language across the host and script boundary.** Host code, trusted update modules, and author scripts are all standard modern C# sharing CLR types, objects, and garbage collection—avoiding Lua/JS cross-language bindings, serialization proxies, and duplicate toolchains.
- **Hybrid execution and seamless R2R/AOT ↔ interpreter switching.** On JIT-capable platforms (Windows, Linux, macOS, Android), trusted code runs with regular JIT or R2R while controlled author contexts use **Protected JIT (guarded JIT)** as the minimum execution baseline (with reflection-origin checks, `Environment` guards, and opt-in soft stack overflow containment). On JIT-restricted platforms such as **iOS**, execution mode is determined automatically by the presence of precompiled code—no special per-module configuration or source split required: **methods with usable R2R bodies execute natively (AOT), and methods without R2R bodies automatically fall back to the CoreCLR interpreter.** A module that normally ships precompiled as R2R can be hot-patched in an emergency by downloading a plain IL DLL (running interpreted immediately), and seamlessly returns to full native speed once re-precompiled in a later release.
- **Deterministic lifecycle and collectible unloading.** Script sessions run in collectible `AssemblyLoadContext` instances, supporting repeated load, version switch, cleanup, and GC-driven unload within a single long-lived process—including grouped multi-context sessions (`GroupedHostSession`) that separate a trusted per-session framework from author code.
- **Static IL admission + runtime policy for controlled UGC.** Beyond first-party hot updates, RuneCLR provides Roslyn-based controlled compilation, composable API allow/deny rules, static IL structural and memory-safety proofs (such as bounded spans, inline arrays, static readonly buffers, and own-assembly metadata/resource access), runtime reflection-origin enforcement, and opt-in interpreter callback deadlines.
- **Built on upstream CoreCLR, not a fork-forever reimplementation.** Rather than maintaining a standalone third-party IL interpreter, RuneCLR tracks upstream `dotnet/runtime` on its companion [`runeclr/dev`](https://github.com/ReneeGA2020/runtime/tree/runeclr/dev) branch and actively contributes generic collectible-ALC and mobile runtime fixes upstream.

## Two Scenarios, One Foundation

| Scenario | Typical Use | Core Capabilities Used |
| --- | --- | --- |
| **First-Party C# Hot Updates** | Game clients, live-ops modules, and server gameplay logic owned by the development team | Signed releases, version staging, atomic switch & rollback, direct CLR object sharing, R2R/JIT native execution with interpreter fallback |
| **Controlled C# UGC & Plugins** | Player-authored maps/modes and external plugin scripts on clients and servers | Controlled compilation, static IL admission & API policy, grouped collectible sessions, runtime reflection/origin policy, callback execution deadlines, and deterministic retirement |

"Hot update" in RuneCLR operates at **module and session boundaries** (loading new versions, switching sessions, and retiring old contexts without restarting the process). In-place patching of active call stacks and automatic migration of live object graphs are intentionally out of scope.

## Context & Trust Layering

RuneCLR treats **trust level**, **collectible lifetime**, and **execution policy** as separate dimensions, organizing code into three distinct `AssemblyLoadContext` domains:

| Domain (`AssemblyLoadContext`) | Trust | Lifetime | Execution Mode | Typical Code |
| --- | --- | --- | --- | --- |
| **Trusted, Non-Collectible** (Default ALC & isolated startup update ALC) | Trusted | Process-wide (resident) | Full native speed (JIT / precompiled R2R) | Host bridge, BCL, and stable shared contracts in `Default`; startup-selected first-party releases in an isolated non-collectible ALC (`RuneCLR.TrustedUpdate`) |
| **Trusted, Collectible** (Trusted update / framework ALC) | Trusted | Session- or version-scoped; unloadable with fresh static state | Full native speed where supported (JIT / R2R; on iOS, R2R runs natively and emergency IL hot-patches fall back to the interpreter automatically) | First-party hot-update modules, per-session trusted gameplay frameworks, and their private dependencies |
| **Restricted / Untrusted, Collectible** (Author / UGC ALC) | Restricted (admitted by policy) | Session-scoped; unloadable with deterministic teardown | Policy-controlled: **Protected JIT** baseline on JIT-capable non-iOS platforms (Windows, Linux, macOS, Android) with reflection-origin checks, `Environment` guards, and opt-in soft stack overflow guard; **CoreCLR IL interpreter** (with optional callback epoch deadlines) on JIT-restricted platforms such as iOS | Player-authored UGC scripts, custom modes/maps, third-party plugins, and their private dependencies |

Being **collectible** does not force a module into interpretation: a **trusted collectible domain** runs at full native JIT/R2R speed while still allowing clean version switching and per-session static reset. Using `GroupedHostSession`, a host can also pair a trusted collectible framework domain with a restricted collectible author domain in one session group so both share clean startup, teardown, and GC collection boundaries (see [Grouped ALC host](docs/grouped-alc-host.md)).

**Not all trusted code shares the same reflection-tracking privilege:** even though .NET BCL (Microsoft) APIs and third-party libraries live in trusted contexts, they are **not exempt** from runtime reflection-origin tracking. When restricted author code calls into a BCL or third-party helper (such as a serializer or reflection utility), RuneCLR's GC-safe stack-origin walk inspects through those trusted frames back to the active author session(s) and enforces their API policy—preventing confused-deputy privilege escalation. Only explicit **host / official API boundaries** are granted reflection-tracking exemption, where the host itself enforces its own contract and capability checks.

## Architecture & Repository Components

| Project | Responsibility |
| --- | --- |
| `src/RuneCLR.Abstractions` | Shared host contracts, session handles, callback interfaces, and resource ownership abstractions |
| `src/RuneCLR.Runtime` | Collectible `AssemblyLoadContext` lifecycle, pumped host sessions (`Start`/`Tick`/`Stop`), `GroupedHostSession` (layered Default / Framework / Author contexts), reflection policy bridge, and callback epoch deadline integration |
| `src/RuneCLR.Packages` | Controlled IL intake and static admission verifier: composable API access rules, unmanaged/unsafe rejection, bounded value/stack-span/inline-array/readonly-data proofs, own-assembly resource & metadata proofs, and opt-in server `relaxStructuralProofs` mode (preserving API and unmanaged gates) |
| `src/RuneCLR.Compiler` | Controlled Roslyn-based C# source-to-package compilation pipeline |
| `src/RuneCLR.TrustedUpdate` | First-party signed release verification, staged rollout, startup version selection, and failure recovery/rollback |
| `tools/RuneCLR.PackageTool` | CLI tool for inspecting, validating, and building RuneCLR packages |
| `samples/` | Runnable hosts covering basic collectible session cycling (`RuneCLR.SampleHost`), host-pumped gameplay (`ScoreGame.*`), and signed trusted updates (`TrustedGame.*`, `RuneCLR.TrustedUpdateHost`) |

## Companion CoreCLR Runtime (`ReneeGA2020/runtime`)

All managed libraries, samples, and stock test suites in this repository build and run on a **standard .NET SDK**.

To enable runtime-enforced capabilities (required per-context interpretation, runtime reflection-origin enforcement, environment-read guards, interpreter callback epoch deadlines, and mobile embedding fixes), pair RuneCLR with the companion CoreCLR fork **[ReneeGA2020/runtime](https://github.com/ReneeGA2020/runtime)** on branch **[`runeclr/dev`](https://github.com/ReneeGA2020/runtime/tree/runeclr/dev)**, which periodically merges upstream `dotnet/runtime` `main`:

- **Per-context execution selection:** Immutable interpreter-required collectible `AssemblyLoadContext` creation and opt-in protected author JIT candidates on desktop x64 and Android ARM64.
- **Session-bound reflection & loading policy:** Zero-allocation fixed-argument native policy bridge, GC-safe caller-origin stack walks, and opt-in `Environment` read guards.
- **Interpreter callback epoch deadlines:** Opt-in clock/epoch budgets for interpreted callbacks with bounded `finally` cleanup allowances.
- **Protected JIT soft stack overflow guard:** Opt-in `RuneCLR.EnableProtectedJitStackGuard` emits zero-allocation fast-path stack headroom checks in non-leaf Protected JIT author methods, turning runaway recursion into a catchable `InsufficientExecutionStackException` (bypassing author `catch`/`filter` clauses and nested-overflow `finally` loops) instead of aborting the host process—critical on operator-hosted servers co-running untrusted sessions from multiple authors in one process so one faulty script cannot kill every other session ([details](docs/host-policy-guide.md#4-process-crash-containment-soft-stack-overflow-guard)).
- **Cross-platform embedding & collectible unload reliability:** Unix/Apple host symbol resolver hooks (supporting stripped static hosts on iOS/macOS), Android ARM64 emulated-TLS and signal-handling fixes, and collectible `AssemblyLoadContext` unload leak fixes across CoreLib, CoreCLR VM, and `System.Text.Json`. Generic fixes are tracked and submitted upstream to `dotnet/runtime`.

See [CoreCLR integration](docs/coreclr.md) and [`docs/runeclr-dev.md`](https://github.com/ReneeGA2020/runtime/blob/runeclr/dev/docs/runeclr-dev.md) for build instructions and upstream sync policy.

## Platform Matrix

| Platform | Host & Trusted Code | Dynamic / Author IL | Notes |
| --- | --- | --- | --- |
| **Windows (x64)** | JIT / R2R | Protected JIT | Full desktop host, grouped sessions, signed R2R composition, soft stack guard, CI verified |
| **Linux (x64 / arm64)** | JIT / R2R | Protected JIT | Server & desktop hosts, server `relaxStructuralProofs` intake mode, soft stack guard, CI verified |
| **macOS (arm64 / x64)** | JIT / R2R | Protected JIT (validation tracked in [#37](https://github.com/ReneeGA2020/RuneCLR/issues/37)) | Desktop & Apple toolchain host, verified value stack-span ABI, CI verified |
| **Android (arm64 / x64)** | JIT / R2R | Protected JIT | Emulated-TLS (`API < 29`) & signal handling fixes in `runeclr/dev`; Houdini translator issue tracked in [#36](https://github.com/ReneeGA2020/RuneCLR/issues/36) |
| **iOS (arm64)** | Precompiled R2R (AOT), seamlessly replaceable by IL hot-patch | CoreCLR interpreter (automatic when R2R body is absent) | Zero-config R2R/AOT ↔ interpreter fallback (R2R runs natively; downloaded IL runs interpreted immediately), host symbol resolver for stripped static apps; public standalone iOS sample & verification tracked in [#2](https://github.com/ReneeGA2020/RuneCLR/issues/2), [#12](https://github.com/ReneeGA2020/RuneCLR/issues/12) & [#13](https://github.com/ReneeGA2020/RuneCLR/issues/13) |

> **Current Maturity:** RuneCLR has progressed beyond early prototypes into active multi-platform runtime and engine integration (including static IL admission proofs, grouped collectible sessions, runtime reflection/origin policy, and cross-platform CoreCLR embedding). Packaging a turnkey general-purpose public mobile SDK and completing full physical-iOS downloaded-R2R acceptance remain ongoing work.

## Security & Trust Boundary

RuneCLR's static IL admission, API allowlists, reflection-origin policy, and execution deadlines provide **defense-in-depth management and fault containment** for controlled UGC and plugin scripts. However:

- **RuneCLR is not an OS-level hostile-code sandbox or a hard memory-isolation boundary.**
- High-risk untrusted workloads should still combine RuneCLR with process/container isolation and server-side authority as appropriate. See [SECURITY.md](SECURITY.md) for the trust model.

## Quick Start

Install a **.NET 11 SDK** (the repository does not pin an SDK via `global.json`; run `dotnet --version` to verify your installed version), then build and run from the repository root:

```sh
dotnet build RuneCLR.slnx -c Release
dotnet run --project tests/RuneCLR.Runtime.Tests -c Release --no-build
dotnet run --project tests/RuneCLR.Packaging.Tests -c Release --no-build
dotnet run --project tests/RuneCLR.TrustedUpdate.Tests -c Release --no-build
dotnet run --project tests/RuneCLR.GroupedHost.Tests -c Release --no-build
dotnet run --project samples/RuneCLR.SampleHost -c Release --no-build -- --collect
```

`RuneCLR.SampleHost` runs **Hello -> Arena -> Hello** inside one process, verifying that `Hello`'s static state resets on each reload. Add `--pump` for host-driven frame ticks (`--collect` is a diagnostic flag to verify unloading, not a recommended per-frame GC policy).

On PowerShell, `./eng/verify.ps1` runs the full stock-SDK verification suite. Cross-platform CI runs on Windows, Linux, and macOS via [GitHub Actions](.github/workflows/ci.yml).

> Stock SDK runs validate managed APIs, static admission, packaging, trusted update flows, and collectible unloading. Runtime-enforced interpreter selection, native reflection-origin hooks, and callback epoch deadlines require a matching build of `ReneeGA2020/runtime` (`runeclr/dev`); see [execution strategy](docs/execution-strategy.md).

## Documentation

- **Getting Started & Architecture:** [Getting started](docs/getting-started.md) · [Architecture](docs/architecture.md) · [Grouped ALC host](docs/grouped-alc-host.md) · [Serialization ownership](docs/serialization-ownership.md)
- **Controlled Packaging & UGC Admission:** [Host domain & policy guide](docs/host-policy-guide.md) · [Controlled packaging](docs/controlled-packaging.md) · [API access rules](docs/api-access-rules.md) · [External host admission](docs/external-host-admission.md)
- **Trusted Updates:** [Release signing](docs/trusted-release-signing.md) · [Release staging](docs/trusted-release-staging.md) · [Release recovery](docs/trusted-release-recovery.md)
- **CoreCLR Runtime & Platforms:** [CoreCLR integration](docs/coreclr.md) · [Execution strategy](docs/execution-strategy.md) · [Runtime platform baseline](docs/runtime-platform-baseline.md) · [Runtime fork index](docs/runtime-fork.md) · [Upstream bug register](docs/upstream-bugs/README.md)
- **Planning & Contributing:** [Product direction](docs/product-direction.md) · [Roadmap](docs/roadmap.md) · [Security](SECURITY.md) · [Development guide](docs/development.md) · [Contributor instructions](AGENTS.md)

## License

MIT. RuneCLR is an independent open-source project and is not an official Microsoft .NET component.
