# Kenshi: Crossroads C11 assignment 2: acceptance-test tool, not for normal play. GPL-3.0-or-later.
# With the host started by `Host-World.cmd -TestLifecycle`, shows one NPC death and one permanent corpse removal on both players' screens:
# the nearest living NPC to Player A is killed with the engine's own kill command (DebugKill), and after -WaitSeconds its corpse is removed
# with the engine's corpse rule (the C11 test-only `decay`). Both go through the host's test command folder, which only a -TestLifecycle host
# reads. The host classifies both events and streams them like any other; each client logs what it did (npc-killed, npc-removed).
param([int]$WaitSeconds = 20, [switch]$NoPause)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Crossroads.Kit.psm1') -Force
$code = 0
function Read-Shared([string]$Path) { try { $s = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite'); $r = New-Object IO.StreamReader($s); $t = $r.ReadToEnd(); $r.Dispose(); $t } catch { '' } }
function Wait-Result([string]$Log, [string]$Id, [int]$Seconds) {
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $until) {
        foreach ($line in ((Read-Shared $Log) -split "`n")) { if ($line -like '*"kind":"test-lifecycle"*' -and $line -like "*`"id`":`"$Id`"*") { return ($line | ConvertFrom-Json) } }
        Start-Sleep -Milliseconds 300
    }
    $null
}
try {
    Write-Host 'Kenshi: Crossroads - NPC lifecycle test (acceptance sessions only)'
    $hostRun = Get-ChildItem -LiteralPath (Get-KitPath 'runs') -Directory -Filter 'host-*' -ErrorAction SilentlyContinue | Sort-Object Name | Select-Object -Last 1
    if (!$hostRun -or !(Test-Path -LiteralPath (Join-Path $hostRun.FullName 'host.log'))) { throw (New-Problem 'No host has run from this kit folder.' @('Start the world with Host-World.cmd -TestLifecycle first.')) }
    $log = Join-Path $hostRun.FullName 'host.log'
    $lines = (Read-Shared $log) -split "`n"
    $loaded = $lines | Where-Object { $_ -like '*"kind":"world-loaded"*' } | Select-Object -Last 1 | ConvertFrom-Json
    if (!$loaded -or !$loaded.lifecycle.testControl) { throw (New-Problem 'The running host does not accept test commands.' @('Stop it (Q in the host window), then start it with: Host-World.cmd -TestLifecycle')) }
    $withSeats = $lines | Where-Object { ($_ -like '*"kind":"committed"*' -or $_ -like '*"kind":"world-loaded"*') -and $_ -like '*"seats":*' } | Select-Object -Last 1 | ConvertFrom-Json
    $seatA = @($withSeats.seats | Where-Object { $_.seat -eq 'A' })[0]
    if (!$seatA -or @($seatA.at).Count -lt 3) { throw (New-Problem 'Player A''s character was not found in the host''s record.' @('Make sure Player A has joined, then run this again.')) }
    $folder = Join-Path (Get-KitPath 'data') ("instances\$(Get-WorldName).lifecycle")
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
    $stamp = Get-Date -Format 'HHmmss'
    $killId = "kill-$stamp"
    $kill = [ordered]@{ Id = $killId; Action = 'kill'; X = [double]$seatA.at[0]; Y = [double]$seatA.at[1]; Z = [double]$seatA.at[2] }
    [IO.File]::WriteAllText((Join-Path $folder "$killId.cmd"), (ConvertTo-Json $kill))
    Write-Host 'Killing the nearest NPC to Player A (the engine''s own kill command)...'
    $killed = Wait-Result $log $killId 30
    if (!$killed -or $killed.status -ne 'Done') { throw (New-Problem "The host did not kill an NPC: $(if ($killed) { "$($killed.status) $($killed.detail)" } else { 'no answer' })." @('Move Player A next to some townspeople, then run this again.')) }
    Write-Host "  $($killed.detail) (person $($killed.person)) was killed. Both players should see it fall." -ForegroundColor Green
    Write-Host "Waiting $WaitSeconds seconds before its body is removed..."
    Start-Sleep -Seconds $WaitSeconds
    $decayId = "decay-$stamp"
    [IO.File]::WriteAllText((Join-Path $folder "$decayId.cmd"), (ConvertTo-Json ([ordered]@{ Id = $decayId; Action = 'decay'; Person = [uint64]$killed.person })))
    $decayed = Wait-Result $log $decayId 30
    if (!$decayed -or $decayed.status -ne 'Done') { throw (New-Problem "The host did not remove the body: $(if ($decayed) { "$($decayed.status) $($decayed.detail)" } else { 'no answer' })." @('Note what happened and continue the test guide.')) }
    Write-Host "  Its body was removed for good (host tick $($decayed.tick)). Both players should see it disappear." -ForegroundColor Green
    $summary = [ordered]@{ killed = $killed; removed = $decayed; seatA = $seatA.at; time = (Get-Date).ToUniversalTime().ToString('o') }
    [IO.File]::WriteAllText((Join-Path $hostRun.FullName ("lifecycle-test-$stamp.json")), (ConvertTo-Json $summary -Depth 5))
} catch {
    Write-Problem $_.Exception
    $code = 1
} finally {
    if (!$NoPause) { Write-Host ''; Read-Host 'Press Enter to close this window' | Out-Null }
}
exit $code
