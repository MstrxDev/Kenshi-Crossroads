# Kenshi: Crossroads C11 assignment 2: the host window. GPL-3.0-or-later.
# Started by Host.ps1. Runs the host on this PC's private network address and keeps its record in the run folder. Q stops it cleanly through
# the host's own stop file (committed moves are kept; what happened after the last commit is not, as always). On exit it checks that the
# Kenshi installation and both Kenshi save folders were left untouched, and writes host-summary.json.
param([Parameter(Mandatory = $true)][string]$Run, [Parameter(Mandatory = $true)][string]$Address, [int]$Port = 27861, [Parameter(Mandatory = $true)][string]$Kenshi,
    [switch]$NoPause, [switch]$TestLifecycle)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Crossroads.Kit.psm1') -Force
$Host.UI.RawUI.WindowTitle = 'Crossroads host - press Q here to stop'
$env:KENSHI_PATH = $Kenshi
$data = Get-KitPath 'data'
$world = Get-WorldName
$stopFile = Join-Path $data "instances\$world.stop"
$log = Join-Path $run 'host.log'
$started = (Get-Date).ToUniversalTime()
Write-Host 'Kenshi: Crossroads host'
# Acceptance sessions only: the host reads the C11 test-only lifecycle command folder (kill / decay / spawn), which nothing else writes.
if ($TestLifecycle) { $env:CROSSROADS_TEST_LIFECYCLE = '1'; Write-Host 'TEST SESSION: NPC lifecycle test commands are enabled (kit\Test-NpcLifecycle.cmd).' -ForegroundColor Magenta }
else { Remove-Item Env:\CROSSROADS_TEST_LIFECYCLE -ErrorAction SilentlyContinue }
Write-Host 'Checking the Kenshi installation before starting (read only)...'
$before = Get-PreservationSnapshot $Kenshi
$p = Start-Process -FilePath (Get-KitPath 'host\Crossroads.World.exe') -ArgumentList @('host', '--name', $world, '--data', (ConvertTo-Arg $data), '--listen', $Address, '--port', "$Port") `
    -NoNewWindow -PassThru -RedirectStandardOutput $log -RedirectStandardError (Join-Path $Run 'host.err')
$null = $p.Handle
Write-Host "Loading the world (about 30 seconds). Keep this window open while you play. Press Q here to stop the host."
$listening = $false; $stopping = $false
while (!$p.HasExited) {
    if (!$listening -and (Test-Path -LiteralPath $log)) {
        try { $s = [IO.File]::Open($log, 'Open', 'Read', 'ReadWrite'); $r = New-Object IO.StreamReader($s); $text = $r.ReadToEnd(); $r.Dispose() } catch { $text = '' }
        if ($text -match '"kind":"listening"') { $listening = $true; Write-Host "The world is running at ${Address}:$Port. Players can join. Press Q here to stop." -ForegroundColor Green }
    }
    try {
        if (!$stopping -and [Console]::KeyAvailable) {
            $key = [Console]::ReadKey($true)
            if ($key.Key -eq 'Q') { $stopping = $true; Write-Host 'Stopping the host...'; New-Item -ItemType File -Path $stopFile -Force | Out-Null }
        }
    } catch { }
    Start-Sleep -Milliseconds 250
}
$p.WaitForExit()
$after = Get-PreservationSnapshot $Kenshi
$preservation = Compare-PreservationSnapshot $before $after
$stopped = $null
try {
    $stoppedLine = Get-Content -LiteralPath $log | Where-Object { $_ -like '*"kind":"stopped"*' } | Select-Object -Last 1
    if ($stoppedLine) { $stopped = $stoppedLine | ConvertFrom-Json }
} catch { }
$summary = [ordered]@{ kit = (Get-KitInfo).build; address = $Address; port = $Port; started = $started.ToString('o'); ended = (Get-Date).ToUniversalTime().ToString('o')
    exitCode = $p.ExitCode; listening = $listening; stoppedByQ = $stopping; stoppedRevision = $(if ($stopped) { $stopped.revision } else { $null })
    smartAppControl = Get-SmartAppControlState; preservation = $preservation }
[IO.File]::WriteAllText((Join-Path $Run 'host-summary.json'), (ConvertTo-Json $summary -Depth 6))
Write-Host ''
if ($p.ExitCode -eq 0) { Write-Host "The host stopped$(if ($stopped) { " at committed revision $($stopped.revision)" }). The world keeps every committed move for next time." -ForegroundColor Green }
else {
    Write-Host "The host stopped with an error (exit code $($p.ExitCode))." -ForegroundColor Yellow
    Get-Content -LiteralPath (Join-Path $Run 'host.err') -ErrorAction SilentlyContinue | Select-Object -First 3 | ForEach-Object { Write-Host "  $_" }
    Write-Host "  If you need help, send this folder to the Crossroads team: $Run"
}
Write-Host ("Kenshi installation unchanged: {0} ({1} files checked); Kenshi save folders untouched: {2}" -f $(if ($preservation.InstallationUnchanged) { 'yes' } else { 'NO' }), $preservation.FilesChecked, $(if ($preservation.SaveFoldersUntouched) { 'yes' } else { 'NO' }))
if (!$NoPause) { Read-Host 'Press Enter to close this window' | Out-Null }
