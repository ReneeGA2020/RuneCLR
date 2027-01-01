# Roadmap

RuneCLR provides a **cross-platform embedded C# scripting, hot-update, and controlled UGC runtime** on CoreCLR (Windows, Linux, macOS, Android, and iOS). See [README.md](../README.md) for current architecture and capabilities, and [Host domain & policy guide](host-policy-guide.md) for embedding guidance.

## Current status (2027-01)

- **Production deployment:** RuneCLR has moved beyond early prototypes and has been deployed and tested in a real-world production project across both first-party hot updates and controlled UGC workflows, including iOS production deployment.
- **Execution policy baseline:** On JIT-capable non-iOS platforms (Windows, Linux, macOS, Android), restricted author contexts run with **Protected JIT (guarded JIT)** as the minimum execution baseline (paired with static IL admission, runtime reflection-origin enforcement, `Environment` guards, and the opt-in soft stack overflow guard)—the older interpreter-only UGC policy and separate JIT-certification flow are retired on non-iOS platforms. On JIT-restricted platforms such as **iOS**, execution switches automatically between precompiled R2R (AOT) and the CoreCLR IL interpreter with zero per-module configuration.
- **Companion runtime maintenance:** [`ReneeGA2020/runtime` (`runeclr/dev`)](https://github.com/ReneeGA2020/runtime/tree/runeclr/dev) tracks upstream `dotnet/runtime` on a regular biweekly sync cadence with automated CI and collectible-unload fixes contributed upstream.

## Completed & closed milestones

| Issue | Deliverable | Resolution |
| --- | --- | --- |
| [#1](https://github.com/ReneeGA2020/RuneCLR/issues/1) | Reproducible CoreCLR interpreter execution and lifecycle | Closed (completed) |
| [#4](https://github.com/ReneeGA2020/RuneCLR/issues/4) | Controlled UGC C# source/IL packaging & intake | Closed (completed; compiler/intake/validation shipped; approval/signing handled via `RuneCLR.TrustedUpdate` or host distribution) |
| [#5](https://github.com/ReneeGA2020/RuneCLR/issues/5) | Restricted UGC capability, dependency & execution boundary | Closed (completed via #18/#19/#20, PRs #21/#22/#28/#30/#31/#32/#33, static proofs, `Environment` guards & Protected JIT stack guard) |
| [#6](https://github.com/ReneeGA2020/RuneCLR/issues/6) | Cumulative interpreter instruction budget prototype | Closed (superseded by per-callback epoch deadlines #16 and Protected JIT baseline on non-iOS) |
| [#8](https://github.com/ReneeGA2020/RuneCLR/issues/8) | Host-pumped C# sessions & resource ownership | Closed (completed across `MapSession`, `HostContractSession`, `TrustedModuleSession<TContract>`, and `GroupedHostSession` in PR #30) |
| [#9](https://github.com/ReneeGA2020/RuneCLR/issues/9) | Real-game pilot for hot updates & controlled UGC | Closed (completed; deployed and tested in a real-world production project) |
| [#11](https://github.com/ReneeGA2020/RuneCLR/issues/11) | Legacy October 2026 roadmap tracker | Closed (superseded by `README.md`, this file, and focused open issues) |
| [#14](https://github.com/ReneeGA2020/RuneCLR/issues/14) | Direct host/script object interoperability & reference lifetimes | Closed (completed; covered by Runtime/TrustedUpdate/GroupedHost tests, PR #34 [serialization ownership](serialization-ownership.md), and `runeclr/dev` collectible-unload fixes) |
| [#16](https://github.com/ReneeGA2020/RuneCLR/issues/16) | Opt-in per-callback interpreter deadline | Closed (completed via PR #29 and `runeclr/dev` `b747ab4d`) |
| [#18](https://github.com/ReneeGA2020/RuneCLR/issues/18) | Unified UGC API target evaluator | Closed (completed via PR #21) |
| [#19](https://github.com/ReneeGA2020/RuneCLR/issues/19) | Runtime reflection target & managed loading enforcement | Closed (completed via PRs #21, #22, #28, and zero-alloc native origin bridge) |
| [#20](https://github.com/ReneeGA2020/RuneCLR/issues/20) | Composable include/exclude API access rules | Closed (completed via PR #31; see [API access rules](api-access-rules.md)) |

## Active open issues

### Standalone iOS samples & R2R/IL verification

| Issue | Focus | Remaining public repo scope |
| --- | --- | --- |
| [#2](https://github.com/ReneeGA2020/RuneCLR/issues/2) | Physical-iOS post-publication IL & collectible retirement | Reproducible physical-device A->B->A plain-IL switching, interpreter evidence, and collectible unload sample in this repo (iPad R2R PC witness already recorded in [iPad device R2R experiment](ios-device-r2r-experiment.md)) |
| [#12](https://github.com/ReneeGA2020/RuneCLR/issues/12) | Engine-independent turnkey iOS hot-update sample & guide | Physical-iOS acceptance of the repo's Step 2 delivery bridge (`eng/ipad-r2r-native/`) and clean standalone developer guide |
| [#13](https://github.com/ReneeGA2020/RuneCLR/issues/13) | Same-source IL/R2R composition & method-mode evidence | Method-level IL interpreter dispatch witness on the paired same-source sample ([same-source audit](experiments/same-source-method-identity-20261115.md)) and physical-iOS R2R ↔ IL fallback sample |

### Cross-platform runtime validation & known compatibility issues

| Issue | Focus | Remaining scope |
| --- | --- | --- |
| [#37](https://github.com/ReneeGA2020/RuneCLR/issues/37) | Cross-platform Protected JIT & non-Windows epoch deadline validation | macOS guarded JIT validation, Linux/Android Protected JIT parity, and non-Windows interpreter epoch deadline checks |
| [#36](https://github.com/ReneeGA2020/RuneCLR/issues/36) | `[Android]` Houdini translator signal-context register bug | Known compatibility issue on ARM64-via-Houdini emulators during compacting GC (`ThreadSuspendInjection`) |

### Performance, memory governance, documentation & public UGC readiness

| Issue | Focus | Remaining scope |
| --- | --- | --- |
| [#3](https://github.com/ReneeGA2020/RuneCLR/issues/3) | Physical mobile benchmarks, GC tails & refreshed `runeclr/dev` numbers | Physical iOS/Android measurements, game-like GC tail distributions, and post direct-dispatch / zero-alloc reflection benchmarks (previous desktop/simulator baselines in [performance-results-20261018.md](performance-results-20261018.md)) |
| [#7](https://github.com/ReneeGA2020/RuneCLR/issues/7) | Per-session allocation telemetry & UGC memory governance | Attribution telemetry and practical soft-limit / over-limit retirement design for multi-tenant hosts |
| [#15](https://github.com/ReneeGA2020/RuneCLR/issues/15) | Concise four-dimension compatibility matrix & PDB mapping evaluation | Refactor historical 76 KB `docs/compatibility-matrix.md` and evaluate optional Portable PDB source-line mapping for static admission diagnostics |
| [#10](https://github.com/ReneeGA2020/RuneCLR/issues/10) | Public hostile-UGC threat model, abuse suite & readiness gate | Structured threat model, adversarial abuse suite, and OS/process containment readiness decision (long-term `runeclr/dev` sync cadence already established) |

## Non-goals & boundaries

- Hot updates operate at **module and session boundaries**; active-stack replacement and automatic live-object-graph migration remain out of scope.
- Collectible R2R unloading is not pursued: resident first-party updates use R2R, while modules requiring collectible unloading use IL (with Protected JIT on non-iOS platforms and CoreCLR interpreter on iOS).
- RuneCLR provides defense-in-depth admission, reflection-origin enforcement, and crash containment (`RuneCLR.EnableProtectedJitStackGuard`), not an OS-level hostile-code sandbox or hard memory-isolation boundary. See [SECURITY.md](../SECURITY.md).
