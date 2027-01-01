# Host Domain Assignment & API Policy Guide

This guide brings together the key host-integration decisions for RuneCLR embedders:

1. **How to assign DLLs into the three `AssemblyLoadContext` domains**
2. **How to configure allowlists (default-deny) and denylists (default-allow)**
3. **What the default access & reflection direction is** (untrusted code reflecting on its own domain vs. trusted/BCL/third-party assemblies, hard gates, and reflection-origin tracking boundaries)

For detailed test receipts and edge-case specifications, see the reference documents linked at the end.

---

## 1. Assigning DLLs to Domains

RuneCLR separates **trust**, **collectible lifetime**, and **execution mode** into three `AssemblyLoadContext` (ALC) domains:

| Domain | Trust | Lifetime | Typical DLLs |
| --- | --- | --- | --- |
| **Trusted, Non-Collectible** (`Default` ALC & isolated startup ALC) | Trusted | Process-wide | Host engine/app, BCL, shared contract assemblies (`Default`); startup-selected first-party releases (`RuneCLR.TrustedUpdate`) |
| **Trusted, Collectible** (Framework / Hot-Update ALC) | Trusted | Session- or version-scoped; unloadable | First-party hot-update modules, per-session trusted gameplay frameworks, and their private dependencies |
| **Restricted / Untrusted, Collectible** (Author / UGC ALC) | Restricted (policy-admitted) | Session-scoped; unloadable | Player-authored UGC scripts, external plugins, and their private dependencies |

Hosts can assign DLLs to these domains in three standard ways:

### Option A: Built-in Grouped Session (`GroupedHostSession`)

Use `GroupedHostSession` when a host wants a **trusted collectible framework domain** paired with a **restricted collectible author domain** inside one coordinated session lifecycle (shared contracts live in `Default`):

```csharp
using RuneCLR.Packages;
using RuneCLR.Runtime;

var options = new GroupedHostOptions
{
    // 1. Default ALC (Trusted, Non-Collectible)
    Contract = typeof(IMyGameHost),
    SharedAssemblies = [typeof(MySharedDto).Assembly],

    // 2. Trusted, Collectible Framework ALC
    FrameworkDirectory = frameworkDir,
    FrameworkAssembly = "MyGame.Framework.dll",
    FrameworkEntryType = "MyGame.Framework.Bootstrap",
    FrameworkEntryMethod = "Initialize",

    // 3. Restricted, Collectible Author ALC
    AuthorDirectory = authorDir,
    AuthorAssembly = "AuthorMod.dll",
    AuthorEntryType = "AuthorMod.Entry",
    AuthorEntryMethod = "Run",
    AuthorApiPolicy = authorPolicy
};

using var session = GroupedHostSession.Open(options, hostInstance);
session.InvokeFramework();
int result = session.InvokeAuthor(42);
```

Before creating either collectible context, `GroupedHostSession.Open` reads and hashes every managed `.dll` in both role directories once (loading from the snapshotted bytes via `LoadFromStream`) and classifies each DLL deterministically in order:

1. **Matches `Contract` or `SharedAssemblies` full identity** -> treated as a reference copy and ignored for loading; the `Default`-context instance is shared.
2. **In `AuthorDirectory`, matches an approved framework DLL's full identity** -> bytes must hash identically to the framework copy (otherwise `Open` throws), and the framework ALC's instance is shared instead of duplicated into the author ALC.
3. **Any other managed `.dll` in the directory** -> admitted as a private assembly of that role's domain (duplicate simple names and unapproved BCL/framework impersonation names are rejected).
4. **File matching `FrameworkAssembly` / `AuthorAssembly`** -> becomes that role's primary entry assembly.

See [Grouped ALC host](grouped-alc-host.md) for full lifecycle teardown (`BeginCleanup` -> `AcknowledgeCleanup` -> `CompleteCleanup` -> `Close`).

### Option B: External / Custom Host Loader

If your host manages its own `AssemblyLoadContext` instances (for example, integrating into an existing game engine or server loader), keep your own domain layout and call RuneCLR's static admission entry points on host-owned byte snapshots before calling `LoadFromStream`:

- **`GameplayCapabilityPolicy.ValidateWithStandardManagedDelegates(...)`** — admits author IL with standard BCL delegates (`Action`, `Func`, `Predicate`, `Comparison`, `Converter`, `EventHandler`) under your `IApiAccessPolicy`.
- **`GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(...)`** — additionally accepts host-verified delegate definitions from trusted framework assemblies (`TrustedDelegateProvider`), and offers an opt-in server overload with `relaxStructuralProofs: true` (downgrading specific structural proofs to callbacks while keeping all API policy and unmanaged/PE gates enforced).

Always validate and load from the **same immutable byte buffer** so the file on disk cannot change between admission and `LoadFromStream`. See [External host admission](external-host-admission.md) and [Trusted framework delegates](trusted-framework-delegates.md).

### Option C: First-Party Startup Updates (`RuneCLR.TrustedUpdate`)

For first-party hot updates that should remain resident for the lifetime of the process without running inside `Default`, `RuneCLR.TrustedUpdate` verifies signed staged releases and loads the selected version into an isolated non-collectible ALC. See [Trusted update startup lifetime](trusted-update-startup-lifetime.md).

---

## 2. Configuring Allowlists & Denylists

Both static IL admission and runtime reflection checks evaluate against the same `IApiAccessPolicy` interface. RuneCLR ships **`RuleBasedApiAccessPolicy`** in `RuneCLR.Packages` for composable allowlist / denylist configuration:

```csharp
public enum ApiRuleEffect { Include, Exclude }
public enum ApiPolicyDefault { Allow, Deny }

public sealed record ApiRule(
    string Id,
    ApiRuleEffect Effect,
    string? AssemblyName = null,
    string? Namespace = null,
    bool IncludeChildNamespaces = true,
    string? TypeName = null,
    ApiTargetKind? MemberKind = null,
    string? MemberName = null,
    ApiMethodSignature? Signature = null);
```

### Choosing a Strategy: Denylist (`Allow`) vs. Allowlist (`Deny`)

- **Denylist mode (`ApiPolicyDefault.Allow`)**: Permit general managed APIs by default, `Exclude` dangerous namespaces/types/members (e.g., `System.IO`, `System.Net`, `System.Diagnostics.Process`, `System.Runtime.InteropServices`), and optionally reopen narrow exceptions with more specific `Include` rules.
- **Allowlist mode (`ApiPolicyDefault.Deny`)**: Deny external APIs by default and explicitly `Include` only the approved contract, framework, and BCL surface. Note that compiled C# images also reference compiler/BCL essentials (such as `System.Object`, attributes, and basic runtime types), which must be explicitly included under default-deny; passing a contract identity alone does not automatically grant permission under `RuleBasedApiAccessPolicy`.

### Examples

**Denylist (`ApiPolicyDefault.Allow`) with a narrow method exception:**

```csharp
using RuneCLR.Packages;

IApiAccessPolicy denylistPolicy = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
[
    new("deny-io", ApiRuleEffect.Exclude, Namespace: "System.IO"),
    new("deny-net", ApiRuleEffect.Exclude, Namespace: "System.Net"),
    new("deny-process", ApiRuleEffect.Exclude, TypeName: "System.Diagnostics.Process"),
    // Reopen one exact overload inside an excluded namespace:
    new("allow-file-exists", ApiRuleEffect.Include,
        TypeName: "System.IO.File",
        MemberKind: ApiTargetKind.Method,
        MemberName: "Exists",
        Signature: new("System.Boolean", ["System.String"], 0, false))
]);
```

**Allowlist (`ApiPolicyDefault.Deny`) with a member exclusion:**

```csharp
IApiAccessPolicy allowlistPolicy = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Deny,
[
    new("allow-score-type", ApiRuleEffect.Include,
        AssemblyName: "Game.Contracts",
        TypeName: "Game.Api.Score"),
    // Close one dangerous method on an otherwise allowed type:
    new("deny-score-delete", ApiRuleEffect.Exclude,
        AssemblyName: "Game.Contracts",
        TypeName: "Game.Api.Score",
        MemberKind: ApiTargetKind.Method,
        MemberName: "Delete")
    // Plus required BCL / compiler attribute Include rules for compiled images.
]);
```

### Matching & Precedence Rules

- **AND semantics**: All non-null selectors on a single `ApiRule` must match (`AssemblyName`, `Namespace`, `TypeName`, `MemberKind`, `MemberName`, `Signature`).
- **Order-independent specificity**: Matching rules are ranked by:
  1. Exact method `Signature` > `MemberName` > exact `TypeName` > `Namespace` > `AssemblyName`
  2. Deeper namespace (`A.B.C`) > shallower namespace (`A.B`)
  3. Full assembly identity > simple assembly name > no assembly qualifier
  4. Specified `MemberKind` > unspecified `MemberKind`
- **Tie-breaker**: At equal specificity, **`Exclude` always wins** over `Include`.
- **Structural container reachability**: Under `ApiPolicyDefault.Deny`, including a specific method automatically makes its containing assembly and type reachable for `ApiOperation.Reference` (so IL references and metadata lookup can resolve the container), without granting access to constructors or sibling members.
- **Immutability**: `RuleBasedApiAccessPolicy` snapshots scalar selector values at construction and retains no `Assembly`, `Type`, `MemberInfo`, or delegate references, so it never pins collectible contexts.

For full selector syntax (nested `+` types, `.ctor`, generic `!0`/`!!0` signature slots, assembly forwarding caveats), see [Composable API access rules](api-access-rules.md).

---

## 3. Default Rule Direction & Reflection Access Matrix

A core design question for embedders is: **when untrusted author code uses reflection, what is allowed by default on its own types versus trusted types?**

### Evaluation Order in `RuleBasedApiAccessPolicy`

1. **Hard runtime & admission gates run first** (cannot be disabled by `ApiPolicyDefault.Allow` or `Include` rules).
2. **Explicit `ApiRule` entries are evaluated next**, including against author-owned targets (so a host can still explicitly forbid a specific member even inside author code if desired).
3. **If no explicit rule matches:**
   - If the target is marked **`IsSessionCode`** by trusted IL admission or actual runtime ALC ownership (meaning the target lives in the active untrusted author domain), it is **allowed by default**. Authors can reflect on, construct, and invoke types defined in their own session assemblies without maintaining a name list.
   - Otherwise (the target belongs to a **trusted domain** — host, framework, BCL, or third-party library), the configured **`ApiPolicyDefault` (`Allow` or `Deny`)** applies.

> `IsSessionCode` is derived strictly from trusted admission or actual runtime `AssemblyLoadContext` ownership—**never** inferred from an assembly's simple name.

### Default Access & Reflection Matrix

| Caller Origin | Target Location | Default Behavior (no explicit rule match) | Notes |
| --- | --- | --- | --- |
| **Untrusted / Author ALC** | **Same Untrusted / Author ALC** (`IsSessionCode == true`) | **Allowed** | Author code can freely reflect on its own session types and members; explicit `Exclude` rules can still override specific targets. |
| **Untrusted / Author ALC** | **Trusted ALC** (Host, Framework, BCL, Third-party) (`IsSessionCode == false`) | **Restricted by `IApiAccessPolicy`** (`ApiPolicyDefault` + `Include`/`Exclude` rules) | Both static IL references and runtime reflection (`Invoke`, `Construct`, `ReadField`, `WriteField`, `CreateDelegate`, `ReadMetadata`) go through the same evaluator. |
| **Untrusted / Author ALC** -> calls **BCL or Third-party library** -> triggers reflection | **Any target** | **Still tracked & restricted by the author's `IApiAccessPolicy`** | BCL and third-party libraries live in trusted ALCs but are **not exempt** from reflection-origin tracking. CoreCLR's GC-safe stack walk inspects through those trusted frames back to the active author session(s) to prevent confused-deputy escalation. |
| **Untrusted / Author ALC** -> calls **Host / Official Framework API** -> triggers internal reflection | **Framework-internal reflection** | **Exempt only at explicit host/official boundaries** | Only explicitly registered host/official framework boundaries may exempt internal reflection they trigger directly. If an author callback frame sits above the framework frame, the check fails closed immediately back to the author's policy. |
| **Trusted Host / Framework** (no author session on stack) | **Any target** | **Normal CLR behavior** | Outside an active author session/origin, host and trusted code incur no author policy restrictions. |

### Hard Gates That `ApiPolicyDefault.Allow` Never Disables

Even under a permissive denylist (`ApiPolicyDefault.Allow`), the following boundaries remain enforced independently:

- **Native / unmanaged code & unsafe IL**: P/Invoke, `InternalCall`, mixed-mode/R2R author images, raw pointers, and unsupported IL shapes are rejected at intake and by the required-interpreter context.
- **Delegate construction restrictions**: Standard `Validate` / `ValidateWithApiPolicy` reject delegate native-int constructors unless the host explicitly opts into `ValidateWithStandardManagedDelegates` or `ValidateWithTrustedManagedDelegates`.
- **Policy & loader self-protection**: Reflective access to RuneCLR's own reflection policy or loader enforcement state, unchecked dynamic assembly emission, and attempts to upgrade loads out of the author ALC (`Assembly.Load*`, `LoadFrom`, `LoadFile`, `AssemblyLoadContext.Default`) are refused regardless of `IApiAccessPolicy`.

### Reflection-Origin Tracking: BCL / Third-Party vs. Official Host APIs

Because BCL and third-party libraries (e.g., serializers, expression/reflection helpers) are **not** globally exempt from reflection-origin tracking:

- An author script cannot bypass `Exclude` rules by asking a BCL or third-party helper to reflect on a forbidden API on its behalf.
- Official host/framework assemblies that intentionally perform internal reflection on behalf of verified APIs (for example, internal factory construction or framework diagnostics) are checked by inspecting the first non-BCL caller directly above the reflection guard and allowing exemption **only** when that caller belongs to the host's verified framework context or registered official module IDs—failing closed immediately if an author callback frame is encountered first.
- Narrow, audited runtime exceptions for pure internal BCL mechanics that do not expose references or escalate privilege (for example, `System.ValueType.Equals` internally reading struct fields to return a `bool`) are handled as explicit, tightly scoped method-level checks rather than broad assembly exemptions.

---

## 4. Process-Crash Containment: Soft Stack Overflow Guard

In stock CoreCLR, an unbounded recursion inside a script—whether an accidental author bug or a deliberate attack—exhausts the thread stack, hits the OS guard page, and triggers an uncatchable `StackOverflowException` that **immediately aborts the entire host process**.

**Why this is critical on operator-hosted servers:** On a client, a fatal stack overflow crashes one player's process. On a **server that you operate while executing untrusted code from multiple authors inside the same process** (for example, one game-server or plugin-host process concurrently running dozens or hundreds of rooms/sessions from different authors), a single uncatchable `StackOverflowException` creates an unacceptable **blast radius**: one faulty or malicious script kills the entire process and disconnects every innocent room and unrelated author's session sharing that process. Containing stack exhaustion into a catchable, session-scoped fault is essential so the host can terminate and unload only the offending session while all other co-hosted sessions keep running uninterrupted.

When paired with the companion runtime (`ReneeGA2020/runtime`, branch `runeclr/dev`), RuneCLR provides an opt-in **Protected JIT soft stack overflow guard** to contain runaway recursion at the session boundary instead of crashing the process:

- **Opt-in host switch (`RuneCLR.EnableProtectedJitStackGuard`, default off):** Enabled by the trusted host via `coreclr_initialize` / `runtimeconfig` properties or `AppContext.SetSwitch("RuneCLR.EnableProtectedJitStackGuard", true)`. Attempts to toggle this switch from guarded JIT or interpreter-required author frames are rejected with `UnauthorizedAccessException`.
- **Zero-allocation fast-path guard in non-leaf author methods:** After JIT inlining, non-leaf methods in Protected JIT author contexts (skipping pure leaf methods) emit a lightweight stack-guard check (`CORINFO_HELP_RUNECLR_STACK_GUARD`) backed by a `[ThreadStatic]` per-thread soft limit with `min(256 KiB, stackSize / 4)` headroom. The hot path performs a single unsigned comparison with zero heap allocation, zero locking, and zero FCall transitions.
- **Catchable exception before hitting the OS guard page:** Reaching the soft limit throws a normal, catchable **`InsufficientExecutionStackException`** before touching the OS guard page, allowing the trusted host boundary to catch the fault and retire only the offending author session.
- **Anti-escape unwind hardening (`catch` / `finally` containment):** While `InsufficientExecutionStackException` unwinds through Protected JIT author frames:
  - Author `catch` and exception `filter` clauses are bypassed so scripts cannot swallow the fault or re-recurse inside `catch` blocks.
  - Normal author `finally` / `fault` clauses still run on the initial unwind (preserving routine `lock` / `Monitor.Exit` and resource cleanup).
  - If an author `finally` / `fault` block itself triggers a nested stack overflow (e.g. `finally { Recurse(); }`), the nested unwind skips author `finally` / `fault` clauses and unwinds straight to the trusted host boundary in constant stack space.
- **Combined with static stack bounds & limits:** Static IL admission bounds author `stackalloc` usage so a single frame cannot jump past the soft headroom. This guard specifically hardens Protected JIT author frames; extreme native-stack exhaustion outside guarded frames still falls back to OS stack protection (and high-risk multi-tenant servers should continue pairing RuneCLR with process/container isolation).

---

## 5. Cold-Start Performance, Admission Caching & Collectible-ALC JIT Guidance

Production mobile and multi-assembly hosts face two distinct cold-start costs before gameplay reaches its first tick: **static admission/verification** and **initial JIT compilation** of collectible author assemblies. The following patterns are validated on ARM64 mobile and desktop hosts:

### Layered Static Admission Caching (`AdmissionResultCache` & `TrustedDelegateProvider`)

1. **Key admission decisions with scalar-only composite fingerprints (`AdmissionResultCache`):**
   - `RuneCLR.Packages.AdmissionResultCache` caches clean admission outcomes in a bounded LRU memory set with optional atomic, fail-closed disk persistence.
   - `AdmissionResultCache.ComputeKey(...)` hashes the scope, `GameplayCapabilityPolicy` module version ID (auto-invalidating on SDK updates), target assembly identity & SHA-256, sorted private assembly closure, contract identity, policy fingerprint, and sorted `ProviderEvidenceFingerprint` specs.
   - The cache stores **only 64-hex SHA-256 strings**—never `Assembly`, `Type`, `byte[]`, or `AssemblyLoadContext` references—so collectible contexts remain unloadable.
2. **Defer `TrustedDelegateProvider` construction until a cache miss:**
   - Compute cache keys from scalar `ProviderEvidenceFingerprint` metadata first. When every assembly in a session hits `AdmissionResultCache`, skip constructing `TrustedDelegateProvider` completely.
   - On a cold-process miss, reload persisted provider evidence via `TrustedDelegateProvider.TryDeserializeCache(...)` (backed by `SerializeCache()`) before falling back to live PE metadata scanning.
3. **Reuse `PreparedDelegateClosure` and understand concurrency boundaries:**
   - For multi-assembly author graphs, call `GameplayCapabilityPolicy.PrepareDelegateClosure(...)` once and validate each image with `ValidateWithPreparedDelegateClosure(...)` to avoid `O(N^2)` sibling rescans.
   - Inside a single assembly (`>= 256` methods), `GameplayCapabilityPolicy` automatically parallelizes fast-path method scanning across up to 4 cores without calling `IApiAccessPolicy.Evaluate(...)` from worker threads.
   - If your host **also parallelizes across multiple author assemblies concurrently**, ensure your `IApiAccessPolicy.Evaluate(...)` implementation is thread-safe (`RuleBasedApiAccessPolicy` and `GameplayCapabilityPolicy.CreateApiPolicy(...)` are immutable and thread-safe; custom stateful policies must synchronize or use `[ThreadStatic]` diagnostics).

### Collectible-ALC JIT Compilation & One-Shot Initialization

- **Collectible ALCs have no TieredCompilation / QuickJit promotion:** In CoreCLR (`CodeVersionManager::IsMethodSupported`), methods loaded in collectible `AssemblyLoadContext`s cannot use QuickJit or promote from Tier0 to Tier1. Consequently, enabling thread-scoped MinOpts broadly around author loading or gameplay callbacks **permanently pins every compiled method to unoptimized MinOpts for the entire session**.
- **Per-method collectible-ALC `.cctor` MinOpts (default ON in `ReneeGA2020/runtime` `runeclr/dev`):**
  - Static constructors (`.cctor`) run at most once per collectible `AssemblyLoadContext` and frequently contain large static data-table/catalog initializers. In the companion CoreCLR runtime, `.cctor` methods belonging to collectible ALCs (`LoaderAllocator::IsCollectible()` && `Module::IsCollectible()` && `MethodDesc::IsClassConstructor()`) compile with RyuJIT MinOpts **by default**, strictly scoped to the `.cctor` method itself:
    - **Zero callee contamination:** regular helper or gameplay methods called by a `.cctor` remain Full-Opt.
    - **Default/non-collectible ALCs untouched:** framework, host, and non-collectible `.cctor`s keep normal compilation/tiering.
    - **Per-method opt-out:** annotating a collectible `.cctor` with `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` overrides MinOpts and keeps Full-Opt.
    - **Host/env switches (default ON):** hosts can disable or re-enable via `coreclr_initialize` / `runtimeconfig` property `RuneCLR.EnableCollectibleCctorMinOpts` (`"false"` / `"true"`), trusted `AppContext.SetSwitch("RuneCLR.EnableCollectibleCctorMinOpts", ...)` (rejected with `UnauthorizedAccessException` from guarded JIT or interpreter-required author frames), or `DOTNET_RuneCLR_CollectibleCctorMinOpts=0`.
- **Scope any additional unoptimized compilation strictly to one-shot initialization:**
  - Prefer annotating generated or hand-written one-shot startup registration methods (such as large static data-table initializers) with `[MethodImpl(MethodImplOptions.NoOptimization)]`, keeping inner lambdas, formulas, and gameplay hot methods fully optimized.
  - If a host uses a runtime thread-scoped MinOpts hook, confine it strictly to a dedicated one-shot data-initialization phase and warn authors not to call hot gameplay helpers from that phase (or mark shared helpers `[MethodImpl(MethodImplOptions.AggressiveOptimization)]`).
- **Parallel Pre-JIT for side-effect-free initialization tables:** Hosts with thousands of generated one-shot registration methods can pre-compile those methods in parallel across worker threads via `RuntimeHelpers.PrepareMethod(...)` immediately before invoking them sequentially on the gameplay thread—substantially reducing cold-start JIT wall time on multi-core ARM64 devices while preserving exact sequential registration order.

---

## 6. Related Reference Documents

- [Grouped ALC host (`GroupedHostSession`)](grouped-alc-host.md)
- [Composable API access rules (`RuleBasedApiAccessPolicy`)](api-access-rules.md)
- [External host admission (`ValidateWithStandardManagedDelegates`)](external-host-admission.md)
- [Trusted framework delegates (`ValidateWithTrustedManagedDelegates`)](trusted-framework-delegates.md)
- [Automatic UGC session policy & managed loading](ugc-session-policy.md)
- [Trusted update startup lifetime (`RuneCLR.TrustedUpdate`)](trusted-update-startup-lifetime.md)
- [Initial gameplay capability policy (`managed-il-gameplay-v1`)](capability-policy.md)
