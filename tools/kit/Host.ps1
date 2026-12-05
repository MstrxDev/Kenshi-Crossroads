# Kenshi: Crossroads C11 assignment 2: host the shared real-world session on this PC (the desktop) and start Player A. GPL-3.0-or-later.
# Started by Host-World.cmd. Guided: finds Kenshi, picks this PC's private network address, makes the world the first time, writes the two
# invitation files, opens the host window (Run-Host.ps1) and Player A's game (Join.ps1). Never changes firewall or security settings.
# Options (for the test guide and the kit's own checks): -Address <IPv4> -Port <n> -Kenshi <folder> -NoPlayer -NoPause
# -TestLifecycle (acceptance test sessions only): the host reads the test-only NPC lifecycle commands of kit\Test-NpcLifecycle.ps1.
param([string]$Address, [int]$Port = 27861, [string]$Kenshi, [switch]$NoPlayer, [switch]$NoPause, [switch]$TestLifecycle)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Crossroads.Kit.psm1') -Force
$code = 0
try {
    $kit = Get-KitInfo
    $Host.UI.RawUI.WindowTitle = 'Crossroads - host the world'
    Write-Host "Kenshi: Crossroads - host the shared world on this PC   (kit $($kit.build))"
    Initialize-InstallRecord | Out-Null

    Write-Step 'Kenshi on this PC'
    $kenshi = Select-KenshiFolder $Kenshi
    Write-Ok $kenshi

    Write-Step 'This PC''s address on your home network'
    if (!$Address) {
        $lan = @(Get-LanAddresses)
        if ($lan.Count -eq 0) {
            throw (New-Problem 'This PC has no private network address (10.x, 172.16-31.x or 192.168.x).' @(
                'Connect this PC to your home network (cable or Wi-Fi), then run Host-World.cmd again.'))
        }
        $Address = $lan[0].Address
        if ($lan.Count -gt 1) {
            Write-Note 'This PC has several network addresses:'
            for ($i = 0; $i -lt $lan.Count; $i++) { Write-Note ("  {0}. {1}  ({2})" -f ($i + 1), $lan[$i].Address, $lan[$i].Adapter) }
            $answer = Read-Host '       Type the number of the one on the same network as the laptop (Enter = 1)'
            $n = 0
            if ($answer -and [int]::TryParse($answer, [ref]$n) -and $n -ge 1 -and $n -le $lan.Count) { $Address = $lan[$n - 1].Address }
        }
    } elseif (!(Test-PrivateIPv4 $Address) -and $Address -ne '127.0.0.1') {
        throw (New-Problem "$Address is not a private network address of this PC." @('Use the address the host window suggests (10.x, 172.16-31.x or 192.168.x).'))
    }
    if (!(Test-PortsFree $Address $Port)) {
        throw (New-Problem "Port $Port or $($Port + 1) on $Address is already in use." @(
            'A Crossroads host may already be running: find its window and press Q there, then run this again.', 'Otherwise restart the PC and try again.'))
    }
    Write-Ok "$Address (ports $Port and $($Port + 1))"

    $data = Get-KitPath 'data'
    $world = Get-WorldName
    $manifest = Join-Path $data "instances\$world.json"
    $run = Get-KitPath ('runs\host-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Path $data, $run -Force | Out-Null
    $hostExe = Get-KitPath 'host\Crossroads.World.exe'
    $env:KENSHI_PATH = $kenshi

    Write-Step 'The shared world'
    if (!(Test-Path -LiteralPath $manifest)) {
        Write-Note 'Making a new world: the stock start at The Hub (about 20 seconds)...'
        $p = Start-Process -FilePath $hostExe -ArgumentList @('genesis', '--name', $world, '--data', (ConvertTo-Arg $data)) -NoNewWindow -Wait -PassThru `
            -RedirectStandardOutput (Join-Path $run 'genesis.log') -RedirectStandardError (Join-Path $run 'genesis.err')
        if ($p.ExitCode -ne 0) {
            $why = ConvertTo-PlainHostError (Get-Content -LiteralPath (Join-Path $run 'genesis.err') -ErrorAction SilentlyContinue | Where-Object { "$_".Trim() -and "$_".Trim() -notlike 'at *' } | Select-Object -First 1)
            throw (New-Problem "The world could not be made: $why." @('If you need help, run Report-Problem.cmd and send the file it saves.'))
        }
        Write-Ok 'new world made'
    } else { Write-Ok 'using the world already in this folder (it keeps everything committed so far)' }
    $instance = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
    if (!$instance.PSObject.Properties['Seats'] -or @($instance.Seats).Count -ne 2) { throw (New-Problem 'This world has no seat for Player B.' @("Delete the folder $data and run Host-World.cmd again to make a new world.")) }
    $seatA = @($instance.Seats | Where-Object { $_.Player -eq 'A' })[0]; $seatB = @($instance.Seats | Where-Object { $_.Player -eq 'B' })[0]

    Write-Step 'Invitations'
    $fingerprint = @(Get-KenshiFingerprint $kenshi)
    $invitations = Get-KitPath 'invitations'
    New-Item -ItemType Directory -Path $invitations -Force | Out-Null
    $fileA = Join-Path $invitations 'Player-A.crossroads-invite.json'; $fileB = Join-Path $invitations 'Player-B.crossroads-invite.json'
    New-InvitationFile $fileA 'A' $seatA.Invite "$($instance.World)" @($Address) $Port $fingerprint
    New-InvitationFile $fileB 'B' $seatB.Invite "$($instance.World)" @($Address) $Port $fingerprint
    Write-Ok "Player B's invitation: $fileB"
    Write-Note 'It holds Player B''s private code: copy it only to the laptop (a USB stick is best), not to anyone else.'

    Write-Step 'Starting the host'
    $runner = Join-Path $PSScriptRoot 'Run-Host.ps1'
    $runnerArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (ConvertTo-Arg $runner), '-Run', (ConvertTo-Arg $run), '-Address', $Address, '-Port', "$Port", '-Kenshi', (ConvertTo-Arg $kenshi))
    if ($NoPause) { $runnerArgs += '-NoPause' }
    if ($TestLifecycle) { $runnerArgs += '-TestLifecycle' }
    Start-Process -FilePath 'powershell.exe' -ArgumentList $runnerArgs | Out-Null
    $log = Join-Path $run 'host.log'; $summary = Join-Path $run 'host-summary.json'
    $until = (Get-Date).AddMinutes(4); $listening = $false
    while ((Get-Date) -lt $until) {
        if (Test-Path -LiteralPath $log) {
            $text = ''
            try { $s = [IO.File]::Open($log, 'Open', 'Read', 'ReadWrite'); $r = New-Object IO.StreamReader($s); $text = $r.ReadToEnd(); $r.Dispose() } catch { }
            if ($text -match '"kind":"listening"') { $listening = $true; break }
        }
        if (Test-Path -LiteralPath $summary) { break }
        Start-Sleep -Milliseconds 500
    }
    if (!$listening) {
        $why = (Get-Content -LiteralPath (Join-Path $run 'host.err') -ErrorAction SilentlyContinue | Select-Object -First 1)
        throw (New-Problem "The host did not start.$(if ($why) { " $why" })" @('Look at the host window for its message.', "If you need help, send this folder to the Crossroads team: $run"))
    }
    Write-Ok "the world is running at ${Address}:$Port"
    Write-Note 'If Windows Defender Firewall asks whether Crossroads.World may communicate: allow it on Private networks only (not Public).'
    Write-Note 'Without that, the laptop cannot reach this PC. Crossroads never changes firewall settings itself.'

    if (!$NoPlayer) {
        Write-Step 'Starting Player A on this PC'
        Start-Process -FilePath 'powershell.exe' -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (ConvertTo-Arg (Join-Path $PSScriptRoot 'Join.ps1')),
            '-Invitation', (ConvertTo-Arg $fileA), '-Kenshi', (ConvertTo-Arg $kenshi)) | Out-Null
        Write-Ok 'Player A''s game is starting in its own window'
    }

    Write-Step 'Next, on the laptop (Player B)'
    Write-Note "1. Copy $fileB to the laptop, into its Crossroads folder."
    Write-Note '2. On the laptop, open Join-Game.cmd.'
    Write-Note '3. To stop the world: press Q in the window titled "Crossroads host". Committed moves are kept for next time.'
} catch {
    Write-Problem $_.Exception
    $code = 1
} finally {
    if (!$NoPause) { Write-Host ''; Read-Host 'Press Enter to close this window' | Out-Null }
}
exit $code
