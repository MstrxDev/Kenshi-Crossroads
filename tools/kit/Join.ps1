# Kenshi: Crossroads C11 assignment 2: join the shared real-world session as Player A or B. GPL-3.0-or-later.
# Started by Join-Game.cmd (or by Host.ps1 for Player A on the host PC). Checks the invitation, this PC's Kenshi data and the host before the
# game starts, then runs the game, and afterwards says in plain words what happened. The game's own record, this PC's Kenshi preservation
# check and a summary are kept in runs\<time>-player-<seat> automatically. Nothing here changes firewall or security settings.
# Options: -Invitation <file> -Kenshi <folder> -Address <IPv4 of the host> -NoPause
param([string]$Invitation, [string]$Kenshi, [string]$Address, [switch]$NoPause)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Crossroads.Kit.psm1') -Force
$code = 0
try {
    $kit = Get-KitInfo
    $Host.UI.RawUI.WindowTitle = 'Crossroads - join the world'
    Write-Host "Kenshi: Crossroads - join the shared world   (kit $($kit.build))"
    Initialize-InstallRecord | Out-Null

    Write-Step 'Invitation'
    if (!$Invitation) {
        $found = @(Find-InvitationFiles)
        if ($found.Count -eq 1) { $Invitation = $found[0] }
        elseif ($found.Count -gt 1) {
            Write-Note 'Several invitation files were found:'
            for ($i = 0; $i -lt $found.Count; $i++) { Write-Note ("  {0}. {1}" -f ($i + 1), $found[$i]) }
            $answer = Read-Host '       Type the number of yours (Enter = 1)'
            $n = 0
            $Invitation = $found[0]
            if ($answer -and [int]::TryParse($answer, [ref]$n) -and $n -ge 1 -and $n -le $found.Count) { $Invitation = $found[$n - 1] }
        } else {
            Write-Note 'No invitation file was found in this folder, Downloads or the Desktop.'
            $Invitation = (Read-Host '       Paste the full path of your invitation file (Player-B.crossroads-invite.json)').Trim().Trim('"')
        }
    }
    $inv = Read-InvitationFile $Invitation
    $seat = "$($inv.seat)"
    Write-Ok "Player $seat ($Invitation)"

    Write-Step 'Kenshi on this PC'
    $kenshi = Select-KenshiFolder $Kenshi
    Write-Ok $kenshi
    $differences = @(Compare-KenshiFingerprint @($inv.kenshiData) @(Get-KenshiFingerprint $kenshi))
    if ($differences.Count -gt 0) {
        throw (New-Problem "This PC's Kenshi game data is not the same as the host's: $($differences -join '; ')." @(
            'Both PCs need the same Kenshi version with unmodified base game files.',
            'Update Kenshi to its latest version on both PCs (Steam or GOG), then make a new invitation on the host (run Host-World.cmd again).'))
    }
    Write-Ok 'same base game data as the host'

    Write-Step 'The host'
    $port = [int]$inv.port
    $targets = @($inv.hosts)
    if ($Address) { $targets = @($Address) }
    $reached = $null; $tried = @()
    while (!$reached) {
        foreach ($t in $targets) {
            $control = Test-HostPort $t $port
            $state = if ($control -eq 'open') { Test-HostPort $t ($port + 1) } else { 'not tried' }
            $tried += "${t}:$port $control"
            if ($control -eq 'open' -and $state -eq 'open') { $reached = $t; break }
        }
        if ($reached) { break }
        Write-Host ''
        Write-Host "PROBLEM: the host could not be reached ($($tried -join ', '))." -ForegroundColor Yellow
        Write-Note '- Is the host window ("Crossroads host") open on the desktop, saying the world is running?'
        Write-Note '- Are both PCs on the same home network (same router or Wi-Fi)?'
        Write-Note '- When the desktop first started the host, did Windows Defender Firewall ask about Crossroads.World? It must be allowed on'
        Write-Note '  Private networks. To check: on the desktop, Windows Security > Firewall & network protection > Allow an app through firewall.'
        $typed = Read-Host '       Press Enter to try again, type the address shown in the host window, or type S to stop'
        if ($typed -eq 'S' -or $typed -eq 's') { throw (New-Problem 'Stopped: the host was not reachable.' @('Fix the point above that applies, then open Join-Game.cmd again.')) }
        if ($typed) {
            if (!(Test-PrivateIPv4 $typed.Trim())) { Write-Note 'That is not a private network address (10.x, 172.16-31.x or 192.168.x).' } else { $targets = @($typed.Trim()) }
        }
        $tried = @()
    }
    Write-Ok "reachable at ${reached}:$port"
    $sac = Get-SmartAppControlState
    Write-Note "Smart App Control on this PC: $sac"

    Write-Step "Starting the game as Player $seat"
    $run = Get-KitPath ('runs\' + (Get-Date -Format 'yyyyMMdd-HHmmss') + "-player-$seat")
    $clientState = Get-KitPath 'state\client'
    $mods = Get-KitPath 'data\mods.cfg'
    New-Item -ItemType Directory -Path $run, $clientState, (Split-Path -Parent $mods) -Force | Out-Null
    if (!(Test-Path -LiteralPath $mods)) { [IO.File]::WriteAllText($mods, '') }   # base game only, as on the host
    Write-Note 'Checking the Kenshi installation before starting (read only)...'
    $before = Get-PreservationSnapshot $kenshi
    $env:KENSHI_PATH = $kenshi
    $env:CROSSROADS_HOST = "${reached}:$port"
    $env:CROSSROADS_INVITE = "$($inv.code)"
    $env:CROSSROADS_SEAT = $seat
    $env:CROSSROADS_CLIENT_DIR = $run
    # C11 A4: in the game, the main menu's REJOIN WORLD and JOIN WORLD use these: the invitation used now, the folders invitation files are looked
    # for in (as Find-InvitationFiles), and the profile folder where the game remembers the last world.
    $env:CROSSROADS_INVITATION_FILE = (Resolve-Path -LiteralPath $Invitation).Path
    $env:CROSSROADS_INVITATIONS = (@((Get-KitRoot), (Get-KitPath 'invitations'), (Join-Path $env:USERPROFILE 'Downloads'), [Environment]::GetFolderPath('Desktop')) -join ';')
    $env:CROSSROADS_PROFILE = $clientState
    $env:CROSSROADS_FORWARD = '1'
    $env:CROSSROADS_TRACE = '1'
    $started = Get-Date
    $p = Start-Process -FilePath (Get-KitPath 'client\MeitouClient.exe') -ArgumentList @('--windowed', '--load', (ConvertTo-Arg (Join-Path $run 'save')), '--mods-cfg', (ConvertTo-Arg $mods)) `
        -WorkingDirectory $clientState -PassThru -RedirectStandardOutput (Join-Path $run 'game-output.log') -RedirectStandardError (Join-Path $run 'client.err')
    $null = $p.Handle
    Write-Note 'The game window opens in a few seconds (Alt+Enter: full screen). Play, and close the game when you are done.'
    Write-Note 'In the game, Esc > LEAVE WORLD returns to the main menu; REJOIN WORLD there connects again without restarting the game.'
    Write-Note 'Leave this window open: afterwards it says what happened.'
    $p.WaitForExit()
    $after = Get-PreservationSnapshot $kenshi
    $preservation = Compare-PreservationSnapshot $before $after
    $outcome = Get-ClientOutcome $run $p.ExitCode $seat $reached $port
    $events = $null
    if ($outcome.Kind -eq 'smart-app-control') { $events = Save-CodeIntegrityEvents $run $started.AddMinutes(-1) }
    $joined = $null
    try { $joined = Get-Content -LiteralPath (Join-Path $run 'client.jsonl') | Where-Object { $_ -like '*"k":"joined"*' } | Select-Object -First 1 | ConvertFrom-Json } catch { }
    $summary = [ordered]@{ kit = $kit.build; seat = $seat; world = $inv.world; host = $reached; port = $port; started = $started.ToUniversalTime().ToString('o')
        ended = (Get-Date).ToUniversalTime().ToString('o'); exitCode = $p.ExitCode; outcome = $outcome.Kind; joinedRevision = $(if ($joined) { $joined.revision } else { $null })
        smartAppControl = $sac; codeIntegrityEvents = $events; preservation = $preservation }
    [IO.File]::WriteAllText((Join-Path $run 'summary.json'), (ConvertTo-Json $summary -Depth 6))

    Write-Step 'What happened'
    if ($outcome.Ok) { Write-Host "   $($outcome.What)" -ForegroundColor Green }
    else {
        Write-Host "PROBLEM: $($outcome.What)" -ForegroundColor Yellow
        foreach ($line in $outcome.Todo) { Write-Host "  - $line" }
        if ($events) { Write-Note $events }
        $code = 1
    }
    Write-Note ("Kenshi installation unchanged: {0} ({1} files checked); Kenshi save folders untouched: {2}" -f $(if ($preservation.InstallationUnchanged) { 'yes' } else { 'NO' }), $preservation.FilesChecked, $(if ($preservation.SaveFoldersUntouched) { 'yes' } else { 'NO' }))
    Write-Note "This session's record was kept automatically in $run"
    if ($outcome.Ok) { Write-Note 'To play again, open Join-Game.cmd again (or use REJOIN WORLD in the game''s main menu while it is open).' }
} catch {
    Write-Problem $_.Exception
    $code = 1
} finally {
    if (!$NoPause) { Write-Host ''; Read-Host 'Press Enter to close this window' | Out-Null }
}
exit $code
