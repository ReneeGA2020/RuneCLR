# Historical iOS Simulator permission probe

Read the [measured result](../../docs/experiments/iossim-r2r-permission-20261205.md) before reusing this fixture. This is a bounded, trusted experiment, not a product loader or an iphoneos delivery SDK.

The scripts deliberately pin paths to the preserved .95 ARM64 Mac inputs. `build.py` copies the historical app and replaces its native shell, directly invokes the matching historical SDK11 csc/crossgen2, and constructs independently signed package variants. It never builds or edits CoreCLR. `probe.m` performs actual HTTP download, pinned-public-key P-256 verification, file hash checks, process flags and self-thread PC sampling. `Business.cs` adds an observable volatile loop to the target method. `audit.py` checks final Mach-O identities and method-bound samples against negative classifications.

Use Cindy SSH alias `mac-172-26-202-95`; copy these files to a **new** task root and deliberately adjust the root constants. Verify ownership, baseline identities and an available Simulator runtime before starting. Never rerun into the completed directory or clean historical inputs. The expected preserved roots are documented in `build.py`. Compile uses real references from the historical crossgen response, not a relabelled target framework.

Representative phases, from the new remote task root:

```sh
python3 build.py
python3 run.py setup
python3 run.py lane cold-01 adhoc none
python3 run.py lane attached-02 adhoc attached
python3 run.py lane detached-03 adhoc detach
python3 run.py lane unsigned-04 unsigned none
python3 run.py lane unsigned-debug-05 unsigned attached
python3 run.py variant mac-gta-true
python3 run.py lane mac-true-06 adhoc none
python3 run.py variant mac-gta-false
python3 run.py lane mac-false-07 adhoc none
python3 run.py variant location
python3 run.py lane location-documents-08 adhoc none
python3 run.py lane location-bundle-09 adhoc none bundle
python3 run.py base
python3 run.py lane bad-signature-10 bad-package none
python3 run.py lane bad-file-11 bad-hash none
SIMCTL_CHILD_DOTNET_ReadyToRunExcludeList=TrustedUpdate.Update PERMISSION_RUN_TIMEOUT=180 python3 run.py lane excluded-12 adhoc none
python3 audit.py
python3 run.py cleanup
```

Commands are examples, not authorization to rerun. `audit.py` contains the actual campaign's lane-name and symbol-range assertions; update those deliberately for another campaign. Record the full installed app identity for each new lane. The original receipt's `appVariant` field is the supplied CLI selector, not proof of the installed app's identity; the measured campaign's `summary.json` resolves host identity from the actual install sequence and callback paths.

`variant gta-true/gta-false` preserves the iOS-key controls that AMFI rejected for this ad-hoc Simulator app. `variant bundle` preserves the failed installer control using the reserved name Payload; use `variant location` for the successful location pair. A variant command failure must stop dependent runs; retain its original logs and use a new lane after a fix.

Do not interpret `consoleExit` as application status. Review managed/native exit messages, LLDB status and same-PID RunningBoard/crash records. The sampler briefly suspends threads of its own process; it changes scheduling and cannot support timing claims. An observed sample still needs final-owner hash/path, the actual method range and PC-base arithmetic. A callback or an arbitrary PC in the owner does not suffice.

Completed campaign source snapshots remain in the remote raw (`run.attempt1.py` through `run.attempt3.py`, the generated runtime/main and `probe.location.m`). The final driver consolidates the small manual location and namespaced-entitlement steps without changing historical results. Keep runtime/framework binaries remote, archive inventories and small owners, and exclude all private keys. Cleanup only the recorded device, verified server and generated ephemeral signer; preserve evidence.
