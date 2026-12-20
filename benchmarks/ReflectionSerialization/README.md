# Restricted reflection serialization fixture

Build the standalone author with the stable repository SDK. Set DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0
and use a disposable DOTNET_CLI_HOME for all build processes. Run the following from the repository root.

    dotnet build benchmarks/ReflectionSerialization/Author -c Release

Link Measure.cs into a trusted test host. Load only ReflectionWorkload.dll as author
IL after normal admission. Keep its hash fixed across lanes. There are no UI,
private asset, native library or source-generator dependencies in the workload.
The host policy must already support ordinary JSON serialization. Record any
admission refusal instead of changing the rules for the benchmark.

1. Select a private runtime, matching CoreLib and framework libraries with the
   non-Emit System.Text.Json accessor. Enable RuneCLR.EnableReflectionPolicy and
   RuneCLR.EnableReflectionPolicyOriginScan before startup. Attach the actual
   policy and environment guard before loading the author. Confirm the active
   ReflectionMemberAccessor on builds that expose that diagnostic. For trimmed
   device builds verify the selected implementation through build and entry evidence.
2. On Apple mobile use the device-specific interpreter build with matching
   arm64 BCL and native dependencies. Retain the private policy and interpreter
   entry points, the JSON DTOs, their public constructors and accessors. Preserve
   Measure.Run and the named Entry.Run on trimmed builds. Use interpreter-required
   collectible contexts. A desktop protected JIT control belongs on supported
   desktop targets. Never transplant Windows precode checks onto Apple arm64.
3. Capture actual entry of ReflectionWorkload.Entry.Run using matching symbols,
   target module MVID and method token. The existing eng/ios-session-policy-entry.py
   and eng/ios-interpreter-entry-capture.py describe the native evidence workflow.
   An execution-policy value by itself does not prove interpreter dispatch.
4. Prepare Measure.Input() outside timing. In separate fresh processes call
   Measure.Run(admitted, input, depth, clone, 4, report) for depth 0 and 48.
   With clone false the workload reads 48 pages of eight widgets. With clone true
   it reads the same input and also performs a JSON round trip on each page.
   The latter timing includes the initial read. Report the cold round and warm
   median separately. Each report contains round, elapsed milliseconds, current
   thread allocated bytes and checksum. Expect 24192 + depth. Record platform,
   temperature, runtime and author hashes, active policy, denial counts and
   device frame timings independently of this synchronous batch.
5. Release all delegates and metadata, retire the policy, unload, leave the call
   stack and observe a weak reference. Force collection only outside timing and
   only for diagnosis. Repeat with a rule denying Widget.set_X, then restore the
   original rule in a fresh session. The middle invocation must be refused.

No physical-device result is implied by a matching desktop checksum.
