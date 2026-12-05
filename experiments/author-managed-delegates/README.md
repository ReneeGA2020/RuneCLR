# Author managed delegate SDK candidate (2026-12-05)

The selected product SDK was EB076924A224C573FF9C405F7F8FC9F3FB0A16D8A25BE756344CEF114F6CB94D. The five original PDB source pins matched the selected snapshot. Import commit 499faab contains the isolated source; the enclosing historical repository HEAD is solely a Git carrier. Candidate DLL/PDB and all 18 PDB document hashes are in evidence/CANDIDATE-SDK-PINS.json.

The full ValidateWithTrustedManagedDelegates route now recognizes author delegate definitions from the inspected image, validates their runtime declaration and managed Invoke shape, and applies the existing construction and control-flow restrictions. Legacy strict and standard-only route scope is preserved. The author image does not become a provider. The native signature, reflection, P/Invoke and target policies are retained. Exact signatures, generic substitutions and bounded local reference variance are covered. Cross-private-assembly custom delegate references and external hierarchy variance remain outside this candidate. CLR BeginInvoke/EndInvoke declarations are recognized; asynchronous execution was not tested.

Verification:
- Full packaging harness: 422/423. One existing unsafe compiler diagnostic assertion failed identically on an unchanged copy of the selected source (baseline-compiler.log). Initial CLI path failures were fixed in the isolated tests. No compiler source change.
- Required native policy=1 with actual net9 reference assemblies, original product API policy (pinned), same owned author bytes admitted through the full public API and loaded into an independent required context. All 17 behavioral assertions passed, result 4242, collectible author context collected. Separate interpreter PGO run shows nonzero entry/handler/event block counts.
- All 200 runtime files checked against original lock; no runtime or BCL rebuilt. corerun launcher separately pinned. Existing BCL and synthetic trusted-provider cases pass, and actual selected GameCore.FuncTime/Events.TriggerEventHandle definitions revalidated. The prior signed snapshot component evidence remains a separate host result.
- Product integration and runtime placement validation remain the main task's responsibility. No live product files, provider state or product processes changed.

Reproduction from this folder (PowerShell). The product policy is a local test input, excluded from Git. Copy it from the indicated path only after checking the hash in EXECUTION-INPUTS.json. Set PATH/DOTNET_ROOT for the child package CLI tests.

    $sdk='D:/RuneCLR-master-integration-20261201/two-baseline-convergence-20261204/toolchain/sdk-12.0.100-alpha.1.26557.102'
    $policy='E:/NE/ServerNew/.cindy-worktrees/noble-lovelace/out/layout/WasiCore/RuneClrClient/AuthorFileAccessPolicy.cs'
    if ((Get-FileHash $policy).Hash.ToLowerInvariant() -ne '1ec1715bf3dd9a1d076b5d345a2f7c4999c8cd27e24f257700a92fb8e3529619') { throw 'Policy pin mismatch' }
    Copy-Item $policy sdk-source/tests/RuneCLR.Packaging.Tests/ProductAuthorFileAccessPolicy.cs
    $env:PATH="$sdk;$env:PATH"
    $env:DOTNET_ROOT=$sdk
    & "$sdk/dotnet.exe" build sdk-source/tests/RuneCLR.Packaging.Tests -c Release
    $test='sdk-source/tests/RuneCLR.Packaging.Tests/bin/Release/net12.0/RuneCLR.Packaging.Tests.dll'
    & "$sdk/dotnet.exe" $test
    & "$sdk/dotnet.exe" $test --providers 'E:/NE/ServerNew/.cindy-worktrees/noble-lovelace/out/client-view19/client-product09/Win/RuneCLR/app/providers'
    $refs='C:/Program Files/dotnet/packs/Microsoft.NETCore.App.Ref/9.0.23/ref/net9.0'
    & out/runtime/corerun.exe $test --required $refs (Join-Path $PWD 'out/repro-normal')
    $env:DOTNET_InterpPGO='1'
    $env:DOTNET_InterpPGOMethods='Entry:* Receiver:* Derived:* Container`1:* Events:*'
    $env:DOTNET_WritePGOData='1'
    $env:DOTNET_PGODataPath=Join-Path $PWD 'out/repro-pgo.txt'
    $env:DELEGATE_KEEP_PGO='1'
    & out/runtime/corerun.exe $test --required $refs (Join-Path $PWD 'out/repro-pgo')

The independent runtime directory was copied from D:/RuneCLR-master-tools-20261130/standalone-win-master/Update/e.master.sce.xd.com/Res/_m/maps/official_runeclr_runtime_package/2026120401/official_runeclr_runtime_package/runtime/win-x64 with corerun.exe from D:/runtime-dev-sync-20261130/artifacts/bin/coreclr/windows.x64.Release. Check every lock entry and launcher hash before using it.
