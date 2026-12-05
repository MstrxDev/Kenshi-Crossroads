# C11 A7 engine A/B: one set of engine-free checks (and, with -Kenshi, their real-zone checks) against the engine WITHOUT one stored engine diff:
# the pinned upstream files (tools/meitou-pin.json) with every other stored diff applied exactly as tools/play.ps1 applies them, compiled into a small
# runner of its own. The same method as tools/gf-baseline.ps1 and tools/sc-baseline.ps1, for any check set listed below.
#   OL  overhead-layer (docs/c11-a7-upstream-integration.md section 4): expected OL1, OL2, OL4 fail (the defect), OL3 and OL5 pass (the controls);
#       with -Kenshi, OLW1 and OLW2 fail (person 208's own spot and step on the real zones).
#   GF  goal-face (docs/c11-a6-tester-readiness.md 13.1, A7 section 3): expected GF5 fail on v0.24.0 (upstream's fallback misses the box's corners),
#       GF1-GF4 pass.
#   BO  bed-occupants (upstream #1568, backported for v0.1.0-alpha.1; docs/release/v0.1.0-alpha.1-corrections.md): expected BO1 fail every time (the
#       forced interleaving), BO2 fail with high probability (a race on the engine's WorkerPool), BO3 pass (the controls). No real-zone checks.
# Builds under build/play/engine-ab/<set>, writes build/play/e2e/<run>-engine-ab-<set>/output.txt; never touches build/play/patched or
# build/play/artifacts; reads the Kenshi installation only with -Kenshi (never writes to it); the pinned checkout is checked before and after.
param([Parameter(Mandatory)][ValidateSet('OL', 'GF', 'BO')][string]$Checks, [string]$Kenshi)
$ErrorActionPreference = 'Stop'
$sets = @{
    OL = @{ Without = 'overhead-layer-*'; Sources = @('OverheadLayer.cs', 'SyntheticZone.cs'); Class = 'OverheadLayerChecks'; Marker = 'underSurface'; RealZones = $true }
    GF = @{ Without = 'goal-face-*'; Sources = @('GoalFace.cs', 'SyntheticZone.cs'); Class = 'GoalFaceChecks'; Marker = 'TryFindGoalFace'; RealZones = $true }
    BO = @{ Without = 'bed-occupants-*'; Sources = @('BedOccupants.cs'); Class = 'BedOccupantsChecks'; Marker = '_occupantsGate'; RealZones = $false }
}
$set = $sets[$Checks]
if ($Kenshi -and !$set.RealZones) { throw "The $Checks checks have no real-zone part: run them without -Kenshi" }
$workspace = Split-Path -Parent $PSScriptRoot
$play = Join-Path $workspace 'build/play'
$pinFile = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'meitou-pin.json') -Raw | ConvertFrom-Json
$meitou = [IO.Path]::GetFullPath((Join-Path $workspace $pinFile.checkout))
$pin = $pinFile.commit
$scratch = Join-Path $play "engine-ab/$($Checks.ToLowerInvariant())"
$patched = Join-Path $scratch 'patched'
$artifacts = Join-Path $scratch 'artifacts'
$runner = Join-Path $scratch 'runner'
if ($env:CROSSROADS_DOTNET) { $dotnet = $env:CROSSROADS_DOTNET } else { $dotnet = [IO.Path]::GetFullPath((Join-Path $workspace $pinFile.dotnet)) }
if (!(Test-Path -LiteralPath $dotnet)) { throw "The .NET $($pinFile.dotnetSdk) SDK named in tools/meitou-pin.json is missing. Set CROSSROADS_DOTNET." }
$env:DOTNET_ROOT = Split-Path -Parent $dotnet
$env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT
$env:DOTNET_CLI_HOME = Join-Path $play 'cli-home'
# With a trailing separator, as tools/play.ps1 sets it (Meitou v0.24.0's API check joins $(NuGetPackageRoot) without one).
$env:NUGET_PACKAGES = (Join-Path $play 'packages') + [IO.Path]::DirectorySeparatorChar
$env:NUGET_HTTP_CACHE_PATH = Join-Path $play 'nuget-cache'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
Set-Location -LiteralPath $workspace

function Assert-Pin {
    $head = (& git -C $meitou rev-parse HEAD).Trim()
    if ($head -ne $pin) { throw "Meitou checkout is at $head, expected $pin" }
    $dirty = @(& git -C $meitou status --porcelain)
    if ($dirty.Count -ne 0) { throw "Meitou checkout has local changes: $($dirty -join '; ')" }
}

Assert-Pin
if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
New-Item -ItemType Directory -Path $patched, $runner -Force | Out-Null

# Every stored diff names its files (the targets' list of replaced files stays whole); all but the one under test are applied.
$diffs = @($pinFile.diffs | ForEach-Object { Join-Path $workspace $_.path })
$applied = @($diffs | Where-Object { (Split-Path -Leaf $_) -notlike $set.Without })
if ($applied.Count -ne $diffs.Count - 1) { throw "tools/meitou-pin.json must list exactly one $($set.Without) diff" }
$files = @($diffs | ForEach-Object { Select-String -LiteralPath $_ -Pattern '^\+\+\+ b/(.+)$' | ForEach-Object { $_.Matches[0].Groups[1].Value } } | Sort-Object -Unique)
if ($files.Count -ne [int]$pinFile.patchedFiles) { throw "The stored diffs name $($files.Count) files in all, expected $($pinFile.patchedFiles)" }
foreach ($file in $files) {
    $target = Join-Path $patched $file
    New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
    $psi = [Diagnostics.ProcessStartInfo]::new('git', "-C `"$meitou`" cat-file blob ${pin}:$file")
    $psi.RedirectStandardOutput = $true; $psi.UseShellExecute = $false
    $p = [Diagnostics.Process]::Start($psi)
    $out = [IO.File]::Create($target)
    try { $p.StandardOutput.BaseStream.CopyTo($out) } finally { $out.Dispose() }
    $p.WaitForExit()
    if ($p.ExitCode -ne 0) { throw "Could not read $file at the pin" }
}
$relative = "build/play/engine-ab/$($Checks.ToLowerInvariant())/patched"   # PowerShell 5.1 has no Path.GetRelativePath
foreach ($d in $applied) {
    & git -c core.autocrlf=false -c core.safecrlf=false apply --whitespace=nowarn "--directory=$relative" $d
    if ($LASTEXITCODE -ne 0) { throw "$(Split-Path -Leaf $d) does not apply to the pinned upstream files" }
}
$hits = @(Get-ChildItem -LiteralPath (Join-Path $patched 'src') -Recurse -Filter *.cs | Select-String -Pattern $set.Marker -SimpleMatch)
if ($hits.Count -ne 0) { throw "The baseline sources contain the correction: $($hits -join '; ')" }

$compiles = ($set.Sources | ForEach-Object { "    <Compile Include=`"`$(CrossroadsRoot)/tests/Crossroads.PlayEndToEnd/$_`" Link=`"$_`" />" }) -join "`n"
@"
<Project Sdk="Microsoft.NET.Sdk">
  <!-- Written by tools/engine-ab.ps1: the $Checks checks against the engine without the $($set.Without) diff. -->
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>Crossroads.EngineAb</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="`$(MeitouRoot)/src/Meitou.Simulation/Meitou.Simulation.csproj" />
$compiles
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath (Join-Path $runner 'Crossroads.EngineAb.csproj') -Encoding utf8
@'
int failed = 0, count = 0;
void Check(string id, bool ok, string detail) { count++; if (!ok) failed++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {id}: {detail}"); }
Crossroads.Play.Tests.CLASS.Run(Check);
REALZONES
Console.WriteLine($"{count - failed}/{count} checks passed on the engine without the WITHOUT diff (pin PINCOMMIT, every other stored diff).");
return failed == 0 ? 0 : 1;
'@.Replace('REALZONES', $(if ($set.RealZones) { 'if (args.Length == 2) Crossroads.Play.Tests.CLASS.RunKenshi(Check, args[0], args[1]);' } else { '' })).Replace('CLASS', $set.Class).Replace('WITHOUT', $set.Without).Replace('PINCOMMIT', $pin) | Set-Content -LiteralPath (Join-Path $runner 'Program.cs') -Encoding utf8

# The runner's assembly name must see Meitou.Simulation's internals as the test assembly does (Crossroads.Play.targets names it).
& $dotnet build (Join-Path $runner 'Crossroads.EngineAb.csproj') -c Release --artifacts-path $artifacts --disable-build-servers -p:NuGetAudit=false `
    "-p:MeitouRoot=$meitou" "-p:CrossroadsPlayPatched=$patched" "-p:CrossroadsRoot=$workspace" "-p:CrossroadsTargetFramework=$($pinFile.targetFramework)" `
    ('-p:CustomAfterMicrosoftCommonTargets=' + (Join-Path $PSScriptRoot 'Crossroads.Play.targets'))
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Assert-Pin

$run = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss') + "-engine-ab-$($Checks.ToLowerInvariant())"
$outDir = Join-Path $play "e2e/$run"
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$runArgs = if ($Kenshi) { @($Kenshi, (Join-Path $play 'data/mods.cfg')) } else { @() }
$lines = & $dotnet (Join-Path $artifacts 'bin/Crossroads.EngineAb/release/Crossroads.EngineAb.dll') @runArgs
$code = $LASTEXITCODE
$lines | Set-Content -LiteralPath (Join-Path $outDir 'output.txt') -Encoding utf8
$lines
Assert-Pin
"Output: $(Join-Path $outDir 'output.txt') (exit $code)"
