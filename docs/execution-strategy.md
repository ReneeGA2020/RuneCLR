# Execution strategy

> **Policy update (2027-01):** On JIT-capable non-iOS platforms (Windows, Linux, macOS, Android), RuneCLR no longer uses an interpreter-only execution policy for UGC. **Protected JIT (guarded JIT)**—paired with static IL admission, runtime reflection-origin enforcement, `Environment` guards, and the opt-in soft stack overflow guard (`RuneCLR.EnableProtectedJitStackGuard`)—is now the minimum execution baseline, and the earlier JIT-certification ceremony is retired. The CoreCLR IL interpreter is used on JIT-restricted platforms such as **iOS** (automatically invoked when a method has no usable R2R body). See [README.md](../README.md), [Host domain & policy guide](host-policy-guide.md), and [Roadmap](roadmap.md). The October 2026 sections below are retained for historical context.

## Shared foundation and trusted hot updates - clarified 2026-10-15

RuneCLR first supports C# iOS hot-update scripting, then adds UGC management.
See [product direction](product-direction.md). The first-party direction is
downloading and loading independent R2R update modules alongside existing R2R
code, using direct CLR calls and managed objects. The interpreter supplements
methods without usable precompiled bodies. This is a mixed R2R/interpreter
direction; the restricted UGC profile separately chooses interpretation.

Same-source IL/R2R builds, independently built R2R module composition,
direct-object interoperability and an engine-independent trusted-update sample
are first-class milestones. They do not wait for a UGC pilot or equivalent
native UGC budget enforcement. Their language/API coverage, build inputs, object
identity and reference lifetimes need reproducible tests.
This does not introduce a finished trusted-update profile into the current
versioned gameplay loader.

Updateable and non-updateable trusted modules can each have independent R2R
builds and execute together; R2R is not restricted to the host. A first-party
game's update module is trusted and does not need to inherit UGC's
interpreter-only policy. Validate compatible runtime/framework/architecture
inputs, module composition and the platform's update packaging/signing route.
On iOS, downloaded R2R native execution remains a delivery acceptance target: it
needs packaging, signing/loading, actual R2R entry and physical-device evidence.
Current post-install IL experiments do not establish that native path or limit
the first-party goal to pure interpretation. The current interpreted-only UGC
choice keeps machine-code accounting, termination and capability complexity out
of the initial restricted profile; it is not a universal limitation on hot-update
code.

## Restricted UGC decision - accepted 2026-10-12

Start with interpreted UGC on every target platform, including desktop, Android
and iOS. Explore JIT for UGC after the restricted interpreter profile and a real
game pilot provide enough correctness and performance evidence. This records
the project owner's accepted direction; it is not a claim that the current host
enforces it on every supported configuration. Explicit required mode is now
available on matching private builds; ordinary SDK execution is a separate lane.

The scope is map code and its map-private managed dependencies. The trusted
host and approved framework libraries may use their platform's JIT, R2R or AOT
execution. The project does not require full-framework interpretation or a
JIT-free desktop process. Server-authoritative gameplay describes the initial
UGC examples; backend uniformity is not a cross-device determinism requirement.

UGC authors submit source or IL as build inputs. Final runnable packages are produced
by the project's controlled server-side validation/build pipeline, including any
future R2R route. Author-built runnable packages or native machine-code payloads
are not accepted for direct execution. Source/IL remains untrusted input; approval
and a trusted compiler do not automatically make gameplay behavior safe.
For a future JIT route, servers produce approved IL packages and the controlled
runtime normally generates machine code on the execution device.

For the wider future direction (controlled build plus a dedicated runtime epoch with compiled-code
checkpoints and reliable termination), see [future-ugc-native-epoch.md](future-ugc-native-epoch.md).
The current interpreter-only baseline described above is unchanged.

## Why this sequence

The first priority is reliable map retirement and recovery from ordinary author
mistakes. One UGC execution backend lets the initial budget/termination work
concentrate on interpreter control points. It simplifies the first enforcement
experiment without claiming that interpretation itself supplies a sandbox.

The [local Release comparison](performance-experiment.md) found the interpreter
near Lua 5.4 for the selected entity/state-machine workloads on Windows x64,
with a slower numeric recurrence and a substantial gap to C# JIT. This supports
continued evaluation as a script layer, not an assumption that existing JIT
gameplay can move unchanged at the same cost. Device, real-game, allocation and
budget-instrumentation measurements are still needed.

This choice adds runtime-build and regression responsibility, especially for
Android, whose interpreter is not enabled by default in the pinned source.
Desktop measurements do not establish Android or iOS support.

## Initial execution and R2R boundary

- The restricted UGC profile accepts IL and must execute map-owned methods
  through the selected interpreter path. Constructors, generic map methods,
  callbacks and private dependencies must be considered, not just OnTick.
- Map authors cannot opt themselves into unrestricted native execution or bypass
  policy enforcement. Unsupported execution paths must be rejected explicitly.
  (Historical note: the original #5/#6 work is now closed; current enforcement
  and Protected JIT policy are documented in [Host domain & policy guide](host-policy-guide.md).)
- Author-supplied R2R/native bodies are not an executable route in this profile.
  This remains true if JIT/R2R becomes available later. IL intake must establish
  whether to reject embedded native bodies or safely extract accepted IL, then
  produce an approved package; submitted native bodies must not be reused.
- Trusted host/framework R2R remains allowed. Calls into it must have an explicit
  accounting/restriction policy; interpreter checkpoints cannot interrupt every
  blocking native call.
- A future map R2R route must be built by the controlled server pipeline; map
  JIT uses approved IL and the project's controlled runtime. Both must retain
  equivalent restrictions before becoming part of the restricted profile.
  Trusted compiler provenance alone does not add missing budget checks.

These are restricted-profile requirements. ALC loading, environment switches and
cooperative Charge() alone do not enforce them. The explicit
[session policy](session-execution-policy.md) and
[host budget prototype](host-instruction-budget.md) have matching private-build
evidence; broad platform/interop coverage and public hostile-code readiness
remain separate acceptance gates.

## Preserve work for a later backend

Keep map packages, supported C# features, game APIs, capability rules, resource
ownership and session outcomes independent of interpreter implementation details.
Describe budget exhaustion and termination as session behavior: a terminated map
cannot resume game API use, the host regains control safely for supported paths,
resources are reclaimed and the next map can start. Do not promise identical
internal instruction counts across future backends.

Keep interpreter-specific accounting/unwinding changes small and switch-controlled
in the separate runtime repository. Do not introduce a speculative public backend
API ahead of the runtime experiment. Lifecycle regressions, compilation/package
tooling, capability tests and author tools should serve either backend. Native
execution accounting and terminal interruption will require additional work
for JIT; this part is not assumed to transfer automatically.

Retain JIT as a development baseline, using identical gameplay IL where supported.
The benchmark's opt-in method selection is diagnostic, not production policy
enforcement. A trusted development comparison must not enable authors to bypass
the default restricted execution route.

## When to explore restricted UGC JIT

These gates apply to adding native execution to the restricted UGC profile.
They do not postpone trusted R2R application builds or the same-source
hot-update build experiment described above.

1. The supported interpreter profile has demonstrated lifecycle recovery and
   terminal budget behavior, including catch-and-continue loops and declared
   framework/native-call limits.
2. A real game pilot identifies CPU bottlenecks and a concrete performance need,
   after measuring representative workloads and useful host batch APIs.
3. A separate JIT experiment can keep the same capability/resource/session
   contracts and pass the relevant restriction and recovery tests.

Initial JIT exploration may use trusted test maps. Making it a restricted UGC
backend requires equivalent enforcement; enabling ordinary JIT is not that
milestone. Comprehensive public hostile-code readiness remains #10, rather
than a prerequisite for every internal experiment.

## Collectible-ALC JIT & startup optimization notes - 2027-01-02

Real ARM64 mobile profiling of large collectible-ALC workloads confirmed an
important CoreCLR tiering constraint (`CodeVersionManager::IsMethodSupported`):
methods in collectible `AssemblyLoadContext`s do **not** support
`TieredCompilation` / `QuickJit` or Tier0-to-Tier1 promotion. Any method
compiled under a thread-scoped MinOpts setting stays in MinOpts for the rest of
the session.

- On JIT-capable platforms (Windows, Android, Linux, macOS), do **not** enable
  the interpreter as a general startup shortcut or apply broad thread-scoped
  MinOpts across gameplay code. True MinOpts outperforms the interpreter on
  metadata/initialization-heavy workloads with zero risk of interpretation
  leaking into hot loops.
- In the companion CoreCLR runtime (`ReneeGA2020/runtime`, branch `runeclr/dev`),
  collectible-ALC `.cctor` methods compile in MinOpts **by default** strictly
  per-method (never contaminating callees or non-collectible ALCs, respecting
  `[MethodImpl(MethodImplOptions.AggressiveOptimization)]`, and opt-out capable via
  `RuneCLR.EnableCollectibleCctorMinOpts` / `DOTNET_RuneCLR_CollectibleCctorMinOpts=0`).
  On Android ARM64 profiling of 633 real author `.cctor`s, this saved ~530–576 ms
  overall (29%–55%+ on large static-data `.cctor`s) while leaving all called
  gameplay helpers at Full-Opt.
- Restrict any additional unoptimized compilation (`[MethodImpl(MethodImplOptions.NoOptimization)]`
  or tightly scoped initialization MinOpts) strictly to one-shot registration
  methods, and combine it with parallel `RuntimeHelpers.PrepareMethod` pre-JIT
  for large generated data tables while keeping runtime gameplay methods fully
  optimized. See [Host domain & policy guide](host-policy-guide.md#5-cold-start-performance-admission-caching--collectible-alc-jit-guidance).

## Tracking

See [Roadmap](roadmap.md) for the current list of completed and active issues:

- [#2](https://github.com/ReneeGA2020/RuneCLR/issues/2): standalone physical-iOS IL loading/retirement sample.
- [#3](https://github.com/ReneeGA2020/RuneCLR/issues/3): physical mobile performance benchmarks & refreshed `runeclr/dev` measurements.
- [#10](https://github.com/ReneeGA2020/RuneCLR/issues/10): public hostile-UGC threat model, abuse suite, and readiness gate.
- [#37](https://github.com/ReneeGA2020/RuneCLR/issues/37): cross-platform Protected JIT validation (macOS/Linux/Android) and non-Windows epoch deadline verification.

Historical issues #5, #6, #9, and #11 are now closed (completed or superseded).
