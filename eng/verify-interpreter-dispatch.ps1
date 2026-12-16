#requires -Version 7.0
param([Parameter(Mandatory)][string] $RuntimeLayout)
$ErrorActionPreference = 'Stop'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
$hostExe = (Resolve-Path "$RuntimeLayout/dotnet.exe").Path
$core = (Resolve-Path "$RuntimeLayout/shared/Microsoft.NETCore.App/12.0.0/coreclr.dll").Path
Write-Host "CoreCLR SHA256 $((Get-FileHash $core).Hash)"
$project = "$PSScriptRoot/interpreter-dispatch"
dotnet build "$project/DispatchProbe.csproj" -c Release
if ($LASTEXITCODE) { throw 'Dispatch probe build failed' }

$failed = @()
foreach ($lane in 'control','required','late-filter','explicit','refusal','fallback') {
    $start = [Diagnostics.ProcessStartInfo]::new($hostExe)
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    foreach ($key in @($start.Environment.Keys)) {
        if ($key -match '^(COMPlus|DOTNET)_') { [void]$start.Environment.Remove($key) }
    }
    $start.Environment['DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'] = '0'
    $start.Environment['DOTNET_ROLL_FORWARD'] = 'LatestMajor'
    $start.Environment['DOTNET_TieredCompilation'] = '0'
    $start.Environment['DOTNET_JitDisasm'] = 'Probe:*Isa'
    if ($lane -eq 'late-filter') { $start.Environment['DOTNET_DisableConfigCache'] = '1' }
    if ($lane -eq 'explicit') { $start.Environment['DOTNET_Interpreter'] = 'Probe:WarmIsa' }
    if ($lane -eq 'fallback') { $start.Environment['DOTNET_InterpMode'] = '1' }
    if ($lane -in 'refusal','fallback') {
        $start.Environment['DOTNET_RuneCLRInterpreterRefuseMethods'] = 'SelectionUGC.Refusal.Entry:Reject'
    }
    $start.ArgumentList.Add("$project/bin/Release/net11.0/DispatchProbe.dll")
    $start.ArgumentList.Add($lane)
    $start.ArgumentList.Add($core)
    $process = [Diagnostics.Process]::Start($start)
    $output = $process.StandardOutput.ReadToEnd()
    $process.WaitForExit()
    Write-Host $output
    $ok = $process.ExitCode -eq 0 -and $output -notmatch 'Assembly listing for method Probe:AuthorIsa'
    if ($lane -notin 'explicit','fallback') {
        $ok = $ok -and $output -match 'Assembly listing for method Probe:WarmIsa' -and
            $output -match 'Assembly listing for method Probe:ColdIsa'
    }
    if ($lane -in 'refusal','fallback') {
        $ok = $ok -and $output.Contains('SelectionUGC.Refusal.Entry:Reject CORJIT_SKIPPED')
    }
    $process.Dispose()
    if (!$ok) { $failed += $lane }
}
if ($failed.Count) { throw "Dispatch failures: $failed" }
Write-Host 'PASS interpreter dispatch'
