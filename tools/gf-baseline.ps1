# C11 A6 A/B: the goal-face checks (tests/Crossroads.PlayEndToEnd/GoalFace.cs: GF on a synthetic zone, and with -Kenshi the four Stage 3
# walks of WNAV on the real zones) against the engine WITHOUT the goal-face correction: the pinned upstream files (tools/meitou-pin.json) with every
# stored diff applied except goal-face-*, exactly as tools/play.ps1 applies them, compiled into a small runner of its own. Expected result: GF1 and
# every WNAV check fail (the defect: no path to a goal off the mesh beside walkable ground), GF2-GF4 pass (the controls). Builds under
# build/play/gf-baseline, writes build/play/e2e/<run>-gf-baseline/output.txt; never touches build/play/patched or build/play/artifacts; reads the
# Kenshi installation only with -Kenshi (never writes to it); the pinned checkout is checked before and after and is never written.
param([string]$Kenshi)
$ErrorActionPreference = 'Stop'
$workspace = Split-Path -Parent $PSScriptRoot
$play = Join-Path $workspace 'build/play'
$pinFile = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'meitou-pin.json') -Raw | ConvertFrom-Json
$meitou = [IO.Path]::GetFullPath((Join-Path $workspace $pinFile.checkout))
$pin = $pinFile.commit
$scratch = Join-Path $play 'gf-baseline'
$patched = Join-Path $scratch 'patched'
$artifacts = Join-Path $scratch 'artifacts'
$runner = Join-Path $scratch 'runner'
if ($env:CROSSROADS_DOTNET) { $dotnet = $env:CROSSROADS_DOTNET } else { $dotnet = [IO.Path]::GetFullPath((Join-Path $workspace $pinFile.dotnet)) }
if (!(Test-Path -LiteralPath $dotnet)) { throw "The .NET $($pinFile.dotnetSdk) SDK named in tools/meitou-pin.json is missing. Set CROSSROADS_DOTNET." }
$env:DOTNET_ROOT = Split-Path -Parent $dotnet
$env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT
$env:DOTNET_CLI_HOME = Join-Path $play 'cli-home'
# With a trailing separator, as NuGet's default folder has: restore writes it as $(NuGetPackageRoot), which Meitou v0.24.0's API check
# (Directory.Build.targets) joins without one.
$env:NUGET_PACKAGES = (Join-Path $play 'packages') + [IO.Path]::DirectorySeparatorChar
$env:NUGET_HTTP_CACHE_PATH = Join-Path $play 'nuget-cache'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

function Assert-Pin {
    $head = (& git -C $meitou rev-parse HEAD).Trim()
    if ($head -ne $pin) { throw "Meitou checkout is at $head, expected $pin" }
    $dirty = @(& git -C $meitou status --porcelain)
    if ($dirty.Count -ne 0) { throw "Meitou checkout has local changes: $($dirty -join '; ')" }
}

Assert-Pin
if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
New-Item -ItemType Directory -Path $patched, $runner -Force | Out-Null

# Every stored diff names its files (the targets' list of replaced files stays whole); all but the goal-face one are applied.
$diffs = @($pinFile.diffs | ForEach-Object { Join-Path $workspace $_.path })
$applied = @($diffs | Where-Object { (Split-Path -Leaf $_) -notlike 'goal-face-*' })
if ($applied.Count -ne $diffs.Count - 1) { throw 'tools/meitou-pin.json must list exactly one goal-face diff' }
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
foreach ($d in $applied) {
    & git -c core.autocrlf=false -c core.safecrlf=false apply --whitespace=nowarn --directory=build/play/gf-baseline/patched $d
    if ($LASTEXITCODE -ne 0) { throw "$(Split-Path -Leaf $d) does not apply to the pinned upstream files" }
}
$hits = @(Get-ChildItem -LiteralPath (Join-Path $patched 'src') -Recurse -Filter *.cs | Select-String -Pattern @('TryFindGoalFace', 'PolygonsInBox') -SimpleMatch)
if ($hits.Count -ne 0) { throw "The baseline sources contain the correction: $($hits -join '; ')" }

@'
<Project Sdk="Microsoft.NET.Sdk">
  <!-- Written by tools/gf-baseline.ps1: the goal-face checks against the engine without the goal-face correction. -->
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>Crossroads.GoalFaceBaseline</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$(MeitouRoot)/src/Meitou.Simulation/Meitou.Simulation.csproj" />
    <Compile Include="$(CrossroadsRoot)/tests/Crossroads.PlayEndToEnd/GoalFace.cs" Link="GoalFace.cs" />
    <Compile Include="$(CrossroadsRoot)/tests/Crossroads.PlayEndToEnd/SyntheticZone.cs" Link="SyntheticZone.cs" />
  </ItemGroup>
</Project>
'@ | Set-Content -LiteralPath (Join-Path $runner 'Crossroads.GoalFaceBaseline.csproj') -Encoding utf8
@'
int failed = 0, count = 0;
void Check(string id, bool ok, string detail) { count++; if (!ok) failed++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {id}: {detail}"); }
Crossroads.Play.Tests.GoalFaceChecks.Run(Check);
if (args.Length == 2) Crossroads.Play.Tests.GoalFaceChecks.RunKenshi(Check, args[0], args[1]);
Console.WriteLine($"{count - failed}/{count} checks passed on the engine without the goal-face correction (pin PINCOMMIT, every other stored diff).");
return failed == 0 ? 0 : 1;
'@.Replace('PINCOMMIT', $pin) | Set-Content -LiteralPath (Join-Path $runner 'Program.cs') -Encoding utf8

& $dotnet build (Join-Path $runner 'Crossroads.GoalFaceBaseline.csproj') -c Release --artifacts-path $artifacts --disable-build-servers -p:NuGetAudit=false `
    "-p:MeitouRoot=$meitou" "-p:CrossroadsPlayPatched=$patched" "-p:CrossroadsRoot=$workspace" "-p:CrossroadsTargetFramework=$($pinFile.targetFramework)" `
    ('-p:CustomAfterMicrosoftCommonTargets=' + (Join-Path $PSScriptRoot 'Crossroads.Play.targets'))
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Assert-Pin

$run = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss') + '-gf-baseline'
$outDir = Join-Path $play "e2e/$run"
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$runArgs = if ($Kenshi) { @($Kenshi, (Join-Path $play 'data/mods.cfg')) } else { @() }
$lines = & $dotnet (Join-Path $artifacts 'bin/Crossroads.GoalFaceBaseline/release/Crossroads.GoalFaceBaseline.dll') @runArgs
$code = $LASTEXITCODE
$lines | Set-Content -LiteralPath (Join-Path $outDir 'output.txt') -Encoding utf8
$lines
Assert-Pin
"Output: $(Join-Path $outDir 'output.txt') (exit $code; the defect reproduces when GF1 and every WNAV check fail and GF2-GF4 pass)"
