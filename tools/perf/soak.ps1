# Kenshi: Crossroads engine A/B soak (docs/c11-meitou-nightly-upgrade.md section 5.1). GPL-3.0-or-later.
# Zero-client host soak: genesis of a fresh stock Hub world, then the headless host with CROSSROADS_PLAY_PROFILE=1 for -Minutes, then a clean
# stop through the host's stop file. -Workspace picks the build (a checkout whose build/play/artifacts already holds a build); nothing is
# rebuilt. Writes <Out>\<Label>-genesis.log and <Out>\<Label>-host.log; summarize them with soak-summary.py. Needs the owner's Kenshi closed.
param([Parameter(Mandatory = $true)][string]$Workspace, [Parameter(Mandatory = $true)][string]$Label, [int]$Minutes = 10,
    [string]$Out = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'build\perf'))
$ErrorActionPreference = 'Stop'
(Get-Process -Id $PID).PriorityClass = 'BelowNormal'
New-Item -ItemType Directory -Path $Out -Force | Out-Null
$name = "perf-$Label-" + (Get-Date).ToUniversalTime().ToString('MMddHHmm')
$play = Join-Path $Workspace 'tools\play.ps1'
$env:CROSSROADS_PLAY_PROFILE = '1'
$genesisLog = Join-Path $Out "$Label-genesis.log"; $hostLog = Join-Path $Out "$Label-host.log"
$sw = [Diagnostics.Stopwatch]::StartNew()
& powershell -NoProfile -ExecutionPolicy Bypass -File $play genesis --name $name *> $genesisLog
if ($LASTEXITCODE -ne 0) { throw "genesis failed ($LASTEXITCODE), see $genesisLog" }
"genesis $name took $([int]$sw.Elapsed.TotalSeconds) s"
$p = Start-Process -FilePath 'powershell' -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $play, 'host', '--name', $name, '--port', '27851') `
    -RedirectStandardOutput $hostLog -RedirectStandardError "$hostLog.err" -PassThru -WindowStyle Hidden
$null = $p.Handle
Start-Sleep -Seconds ($Minutes * 60)
$stop = Join-Path $Workspace "build\play\data\instances\$name.stop"
[IO.File]::WriteAllText($stop, '')
if (!$p.WaitForExit(60000)) { $p.Kill(); "host did not stop in 60 s: killed" }
"host $name stopped (exit $($p.ExitCode)) after $([int]$sw.Elapsed.TotalSeconds) s; log $hostLog"
