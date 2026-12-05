# Kenshi: Crossroads C11 assignment 5: the kit's ordinary way to play. GPL-3.0-or-later.
# Started by Play-Crossroads.cmd. Finds Kenshi, then opens the game on the Kenshi: Crossroads main menu: singleplayer, or multiplayer (create,
# host, join, rejoin and manage worlds) from inside the game, with no invitation chosen beforehand and no other script. Everything the game keeps
# stays in this kit's folder: worlds (data), singleplayer saves (saves), invitations, the game's own settings and records (state\client, runs).
# Afterwards it checks that the Kenshi installation and both Kenshi save folders were left untouched, and keeps a summary in runs\<time>-game.
# C11 assignment 6: before the game, a readiness check of this PC in plain words (Crossroads.Kit.psm1 "Preflight": the kit's folder, Windows,
# disk space, Kenshi data against kit\compatibility.json, Smart App Control, the graphics through the game's own probe); a problem stops the
# start with what to do. After a failure it offers a problem report (Report-Problem.ps1; nothing is sent anywhere).
# Nothing here changes firewall or security settings, or writes into Kenshi. Options: -Kenshi <folder> -NoPause -PreflightOnly; for the kit's
# own checks only: -ControlDir <folder> (the game's agent channel).
param([string]$Kenshi, [switch]$NoPause, [string]$ControlDir, [switch]$PreflightOnly)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Crossroads.Kit.psm1') -Force
$code = 0
$run = $null
try {
    $kit = Get-KitInfo
    $Host.UI.RawUI.WindowTitle = 'Kenshi: Crossroads (this window closes when the game ends)'
    # Release preparation: a release kit names its version (kit.json release); a development kit says it is not a release.
    if ($kit.PSObject.Properties['release'] -and $kit.release) { Write-Host "Kenshi: Crossroads $($kit.release.version)   ($($kit.release.classification), build $($kit.build); an independent, unofficial project, not affiliated with Lo-Fi Games Ltd.)" }
    else { Write-Host "Kenshi: Crossroads   (development build $($kit.build); not a release)" }
    Initialize-InstallRecord | Out-Null

    Write-Step 'Kenshi on this PC'
    $kenshiFolder = Select-KenshiFolder $Kenshi
    Write-Ok $kenshiFolder

    # C11 A6: this PC's readiness, in plain words (kit\compatibility.json); a problem stops here with what to do.
    $run = Get-KitPath ('runs\' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-game')
    New-Item -ItemType Directory -Path $run -Force | Out-Null
    Write-Step 'Checking this PC'
    $preflight = Invoke-Preflight $kenshiFolder $run
    Write-Preflight $preflight
    if (!$preflight.ready) {
        throw (New-Problem 'This PC is not ready to run Kenshi: Crossroads (see the PROBLEM lines above).' @(
            'Do what the PROBLEM lines say, then start Play-Crossroads.cmd again.', 'If you need help, run Report-Problem.cmd and send the file it saves.'))
    }
    if ($PreflightOnly) { Write-Host ''; Write-Host 'This PC is ready (the game was not started: -PreflightOnly).'; exit 0 }

    Write-Step 'Starting the game'
    $clientState = Get-KitPath 'state\client'
    $data = Get-KitPath 'data'
    $mods = Join-Path $data 'mods.cfg'
    New-Item -ItemType Directory -Path $run, $clientState, $data, (Get-KitPath 'saves'), (Get-KitPath 'invitations') -Force | Out-Null
    if (!(Test-Path -LiteralPath $mods)) { [IO.File]::WriteAllText($mods, '') }   # base game only, as every Crossroads host
    Write-Note 'Checking the Kenshi installation before starting (read only)...'
    $before = Get-PreservationSnapshot $kenshiFolder
    # The main menu, with no world to join at once (the game joins, hosts and rejoins from its own menus).
    foreach ($name in @('CROSSROADS_HOST', 'CROSSROADS_INVITE', 'CROSSROADS_SEAT', 'CROSSROADS_INVITATION_FILE')) { Remove-Item "Env:\$name" -ErrorAction SilentlyContinue }
    $env:KENSHI_PATH = $kenshiFolder
    $env:CROSSROADS_FRONTEND = '1'
    $env:CROSSROADS_CLIENT_DIR = $run
    $env:CROSSROADS_PROFILE = $clientState
    $env:CROSSROADS_DATA = $data
    $env:CROSSROADS_HOST_EXE = Get-KitPath 'host\Crossroads.World.exe'
    $env:CROSSROADS_SAVES = Get-KitPath 'saves'
    $env:CROSSROADS_INVITATION_DIR = Get-KitPath 'invitations'
    $env:CROSSROADS_INVITATIONS = (@((Get-KitRoot), (Get-KitPath 'invitations'), (Join-Path $env:USERPROFILE 'Downloads'), [Environment]::GetFolderPath('Desktop')) -join ';')
    $env:CROSSROADS_FORWARD = '1'
    $env:CROSSROADS_TRACE = '1'
    $arguments = @('--windowed', '--mods-cfg', (ConvertTo-Arg $mods))
    if ($ControlDir) { New-Item -ItemType Directory -Path $ControlDir -Force | Out-Null; $arguments += @('--control-dir', (ConvertTo-Arg $ControlDir)) }
    $started = Get-Date
    $p = Start-Process -FilePath (Get-KitPath 'client\MeitouClient.exe') -ArgumentList $arguments -WorkingDirectory $clientState -PassThru `
        -RedirectStandardOutput (Join-Path $run 'game-output.log') -RedirectStandardError (Join-Path $run 'client.err')
    $null = $p.Handle
    Write-Note 'The game opens on the Crossroads main menu in a few seconds (Alt+Enter: full screen).'
    Write-Note 'Leave this window open; it closes by itself when the game ends. A world you host keeps running in its own window.'
    $p.WaitForExit()
    $after = Get-PreservationSnapshot $kenshiFolder
    $preservation = Compare-PreservationSnapshot $before $after
    $sac = Get-SmartAppControlState
    $outcome = if ($p.ExitCode -eq 0) { 'closed' } else { 'error' }
    $events = $null
    if ($p.ExitCode -ne 0 -and $sac -ne 'Off') { $events = Save-CodeIntegrityEvents $run $started.AddMinutes(-1) }
    $summary = [ordered]@{ kit = $kit.build; entry = 'Play-Crossroads.cmd'; started = $started.ToUniversalTime().ToString('o'); ended = (Get-Date).ToUniversalTime().ToString('o')
        exitCode = $p.ExitCode; outcome = $outcome; smartAppControl = $sac; codeIntegrityEvents = $events; preservation = $preservation }
    [IO.File]::WriteAllText((Join-Path $run 'summary.json'), (ConvertTo-Json $summary -Depth 6))
    if ($p.ExitCode -ne 0) {
        Write-Host ''
        Write-Host "PROBLEM: the game ended with an error (exit code $($p.ExitCode))." -ForegroundColor Yellow
        Get-Content -LiteralPath (Join-Path $run 'client.err') -ErrorAction SilentlyContinue | Select-Object -First 3 | ForEach-Object { Write-Host "  $_" }
        if ($events) { Write-Note $events }
        $code = 1
    }
    if (!$preservation.InstallationUnchanged -or !$preservation.SaveFoldersUntouched) {
        Write-Host ("PROBLEM: Kenshi installation unchanged: {0}; Kenshi save folders untouched: {1}." -f $preservation.InstallationUnchanged, $preservation.SaveFoldersUntouched) -ForegroundColor Yellow
        $code = 1
    }
} catch {
    Write-Problem $_.Exception
    $code = 1
} finally {
    # C11 A6: after a failure, offer a problem report (Report-Problem.ps1: nothing is sent; the player sees the files before saving).
    if ($code -ne 0 -and !$NoPause) {
        Write-Host ''
        $answer = Read-Host 'Make a problem report for the Crossroads team now? (Y = yes, Enter = no)'
        if ($answer -match '^[YyJj]') {
            $reportArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot 'Report-Problem.ps1'))
            if ($run -and (Test-Path -LiteralPath $run)) { $reportArgs += @('-Session', $run) }
            & powershell.exe @reportArgs
        } else { Write-Note 'You can make one later with Report-Problem.cmd in the kit folder.' }
    }
}
exit $code
