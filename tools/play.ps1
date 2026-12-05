# FG1 slice launcher: real Kenshi world on a headless Crossroads host, real Meitou client.
# Everything generated goes under build/play. The Kenshi installation is read through KENSHI_PATH and never written.
$ErrorActionPreference = 'Stop'
$taskArgs = $args
$workspace = Split-Path -Parent $PSScriptRoot
$play = Join-Path $workspace 'build/play'
# The engine pin (tag, commit, checkout, SDK and stored diffs) lives in tools/meitou-pin.json alone.
$pinFile = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'meitou-pin.json') -Raw | ConvertFrom-Json
$pin = $pinFile.commit
$meitou = [IO.Path]::GetFullPath((Join-Path $workspace $pinFile.checkout))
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
New-Item -ItemType Directory -Path $play -Force | Out-Null
Set-Location -LiteralPath $workspace
if ($taskArgs.Count -eq 0) { throw 'Use build, kit [release], test, test-only, genesis, host or client. See docs/development/BUILDING.md and docs/development/TESTING.md.' }
$mode = $taskArgs[0]
$tail = @($taskArgs | Select-Object -Skip 1)
$artifacts = Join-Path $play 'artifacts'
$patched = Join-Path $play 'patched'

function Assert-Pin {
    if (!(Test-Path -LiteralPath (Join-Path $meitou '.git'))) { throw "Pinned Meitou checkout missing: $meitou" }
    $head = (& git -C $meitou rev-parse HEAD).Trim()
    if ($head -ne $pin) { throw "Meitou checkout is at $head, expected $pin" }
    $dirty = @(& git -C $meitou status --porcelain)
    if ($dirty.Count -ne 0) { throw "Meitou checkout has local changes: $($dirty -join '; ')" }
}

function Build-Patched {
    # Copies of the touched upstream files, then the stored diffs in the order tools/meitou-pin.json lists them (the identity diff, the FG4
    # provisional blocked-retry correction, the FG5 multi-seat coverage extension, the C11 NL7 corpse-removal correction; each names its file
    # count). A diff that does not apply fails the build.
    $diffs = @($pinFile.diffs | ForEach-Object { @{ Path = Join-Path $workspace $_.path; Files = [int]$_.files } })
    if (Test-Path -LiteralPath $patched) { Remove-Item -LiteralPath $patched -Recurse -Force }
    $files = @()
    foreach ($d in $diffs) {
        $named = @(Select-String -LiteralPath $d.Path -Pattern '^\+\+\+ b/(.+)$' | ForEach-Object { $_.Matches[0].Groups[1].Value })
        if ($named.Count -ne $d.Files) { throw "$(Split-Path -Leaf $d.Path) names $($named.Count) files, expected $($d.Files)" }
        $files += $named
    }
    $files = @($files | Sort-Object -Unique)
    if ($files.Count -ne [int]$pinFile.patchedFiles) { throw "The stored diffs name $($files.Count) files in all, expected $($pinFile.patchedFiles)" }
    foreach ($file in $files) {
        $target = Join-Path $patched $file
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        & git -C $meitou show "${pin}:$file" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Upstream file missing at the pin: $file" }
        # Bytes straight from the pinned commit, not from the working tree.
        $psi = [Diagnostics.ProcessStartInfo]::new('git', "-C `"$meitou`" cat-file blob ${pin}:$file")
        $psi.RedirectStandardOutput = $true; $psi.UseShellExecute = $false
        $p = [Diagnostics.Process]::Start($psi)
        $out = [IO.File]::Create($target)
        try { $p.StandardOutput.BaseStream.CopyTo($out) } finally { $out.Dispose() }
        $p.WaitForExit()
        if ($p.ExitCode -ne 0) { throw "Could not read $file at the pin" }
    }
    foreach ($d in $diffs) {
        & git -c core.autocrlf=false -c core.safecrlf=false apply --whitespace=nowarn --directory=build/play/patched $d.Path
        if ($LASTEXITCODE -ne 0) { throw "$(Split-Path -Leaf $d.Path) does not apply to the pinned upstream files" }
    }
    # Release preparation: whole upstream files Crossroads replaces with its own (tools/meitou-pin.json "replacements"), copied in after the
    # diffs. The replaced file must exist at the pin, and no diff may touch it (a diff and a replacement of one file would hide each other).
    foreach ($r in @($pinFile.replacements)) {
        if (!$r) { continue }
        if ($files -contains $r.replaces) { throw "$($r.replaces) is both patched by a diff and replaced by $($r.path)" }
        & git -C $meitou cat-file -e "${pin}:$($r.replaces)" 2>$null
        if ($LASTEXITCODE -ne 0) { throw "The replaced upstream file is missing at the pin: $($r.replaces)" }
        $source = Join-Path $workspace $r.path
        if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw "Replacement missing: $($r.path)" }
        $target = Join-Path $patched $r.replaces
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        Copy-Item -LiteralPath $source -Destination $target -Force
    }
}

function Invoke-Build {
    Assert-Pin
    Build-Patched
    $common = @('-c', 'Release', '--artifacts-path', $artifacts, '--disable-build-servers', '-p:NuGetAudit=false',
        "-p:MeitouRoot=$meitou", "-p:CrossroadsPlayPatched=$patched", "-p:CrossroadsTargetFramework=$($pinFile.targetFramework)",
        ('-p:CustomAfterMicrosoftCommonTargets=' + (Join-Path $PSScriptRoot 'Crossroads.Play.targets')))
    foreach ($project in @('tests/Crossroads.PlayEndToEnd/Crossroads.PlayEndToEnd.csproj', (Join-Path $meitou 'src/Meitou.Game/Meitou.Game.csproj'))) {
        & $dotnet build $project @common
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    # C11 A6: the client's FreeType, OpenAL Soft and GLFW are the ones Crossroads builds from pinned sources (tools/native), as in every kit, so
    # the tests run the same native code testers get. CROSSROADS_NATIVE=package keeps the NuGet binaries (a development escape only; never a kit).
    if ($env:CROSSROADS_NATIVE -ne 'package') {
        & (Join-Path $PSScriptRoot 'native/Install-NativeLibraries.ps1') -ClientFolder (Join-Path $artifacts 'bin/Meitou.Game/release') | Out-Null
    }
    Assert-Pin
}

$world = Join-Path $artifacts 'bin/Crossroads.World/release/Crossroads.World.dll'
$test = Join-Path $artifacts 'bin/Crossroads.PlayEndToEnd/release/Crossroads.PlayEndToEnd.dll'
if (!$env:KENSHI_PATH) { $env:KENSHI_PATH = 'C:\GOG Games\Kenshi' }
switch ($mode) {
    'build' { Invoke-Build; exit 0 }
    # C11 assignment 2: the private LAN kit (tools/lan-play-kit.ps1), from fresh patched copies of the pinned files; the pin is checked before and after.
    # Release preparation: `kit release` makes a release kit (tools/release.json's identity; a clean, committed tree only).
    'kit' {
        Assert-Pin
        Build-Patched
        & (Join-Path $PSScriptRoot 'lan-play-kit.ps1') -Dotnet $dotnet -Workspace $workspace -Meitou $meitou -Patched $patched -Pin $pin -PlayRoot $play -Release:($tail -contains 'release')
        Assert-Pin
        exit 0
    }
    'test' { Invoke-Build; & $dotnet $test @tail; exit $LASTEXITCODE }
    'test-only' { & $dotnet $test @tail; exit $LASTEXITCODE }
    { $_ -in @('genesis', 'host') } { & $dotnet $world $mode @tail; exit $LASTEXITCODE }
    'client' {
        $exe = Join-Path $artifacts 'bin/Meitou.Game/release/MeitouClient.exe'
        & $exe @tail; exit $LASTEXITCODE
    }
    default { throw "Unknown mode: $mode" }
}
