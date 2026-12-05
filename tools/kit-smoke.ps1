# Kenshi: Crossroads C11 assignment 2: the private LAN kit on one PC (Stage A, before the two-PC session). GPL-3.0-or-later.
# Needs the owner's Kenshi closed: it reads the installation, opens a host window and two real game windows, and loads the CPU and GPU.
# Extracts the latest kit ZIP and runs its own programs and launchers on this PC: Host.ps1 (test session, loopback unless -Lan), two kit clients
# driven through the game's agent channel (the same client binary Join.ps1 starts, plus --control-dir), one move per player, an NPC death and
# removal with kit\Test-NpcLifecycle.ps1, refused joins (wrong invitation, seat taken, another build), Player B leaving and rejoining, and a host
# stop and restart with both players rejoining. Checks that the Kenshi installation and save folders stay untouched.
# C11 assignment 5 (KS11-KS14): the kit's ordinary entry point, Play-Crossroads.cmd, run as a player runs it (plus the agent channel): the game on
# its main menu with the kit's artwork, a world created and hosted from the menu with the kit's host program, the game quit with the host left
# running, the launcher's own summary, and the host's clean stop.
# Writes build/play/e2e/<run>-kit-smoke/report.json.
param([string]$Zip, [switch]$Lan)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$workspace = Split-Path -Parent $PSScriptRoot
$play = Join-Path $workspace 'build/play'
if (!$Zip) { $Zip = (Get-Content -LiteralPath (Join-Path $play 'kits/latest.txt') -Raw).Trim() }
$kenshi = if ($env:KENSHI_PATH) { $env:KENSHI_PATH } else { 'C:\GOG Games\Kenshi' }
$run = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss') + '-kit-smoke'
$out = Join-Path $play "e2e/$run"
$scratch = Join-Path $play "kit-smoke/$run"
New-Item -ItemType Directory -Path $out, $scratch -Force | Out-Null
$checks = New-Object System.Collections.ArrayList; $failed = 0
function Check([string]$Id, [bool]$Ok, [string]$Detail) {
    if (!$Ok) { $script:failed++ }
    [void]$script:checks.Add([ordered]@{ id = $Id; ok = $Ok; detail = $Detail })
    Write-Host ("{0} {1}: {2}" -f $(if ($Ok) { 'PASS' } else { 'FAIL' }), $Id, $Detail)
}
function Read-Shared([string]$Path) { try { $s = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite'); $r = New-Object IO.StreamReader($s); $t = $r.ReadToEnd(); $r.Dispose(); $t } catch { '' } }
function Lines([string]$Path, [string]$Kind, [string]$Key = 'k') {
    @((Read-Shared $Path) -split "`n" | Where-Object { $_ -like "*`"${Key}`":`"$Kind`"*" } | ForEach-Object { try { $_ | ConvertFrom-Json } catch { } })
}
function Wait-Line([string]$Path, [string]$Kind, [int]$Seconds, [string]$Key = 'k', [scriptblock]$Where = { $true }) {
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $until) { $hit = @(Lines $Path $Kind $Key | Where-Object $Where); if ($hit.Count -gt 0) { return $hit[-1] }; Start-Sleep -Milliseconds 300 }
    $null
}
function Invoke-Script([string]$Script, [string[]]$Arguments) {
    $o = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $Script @Arguments 2>&1 | Out-String
    [pscustomobject]@{ Code = $LASTEXITCODE; Text = $o }
}

$kitParent = Join-Path $scratch 'kit'; New-Item -ItemType Directory -Path $kitParent | Out-Null
[IO.Compression.ZipFile]::ExtractToDirectory($Zip, $kitParent)
$kit = (Get-ChildItem -LiteralPath $kitParent -Directory | Select-Object -First 1).FullName
Import-Module (Join-Path $kit 'kit\Crossroads.Kit.psm1') -Force
$address = '127.0.0.1'
if ($Lan) { $address = @(Get-LanAddresses)[0].Address }
$probe = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0); $probe.Start(); $port = $probe.LocalEndpoint.Port; $probe.Stop()
if ($port -gt 65000) { $port = 28411 }
$clients = New-Object System.Collections.ArrayList
$devClient = Join-Path $play 'artifacts/bin/Meitou.Game/release/MeitouClient.exe'
$nextId = 1000

# A game started as Join.ps1 starts it, plus the agent channel for this check. Returns its process, record folder and control folder.
function Start-Game([string]$Name, [string]$Seat, [string]$Code, [string]$Exe = (Join-Path $kit 'client\MeitouClient.exe')) {
    $dir = Join-Path $kit "runs\smoke-$Name"; $control = Join-Path $dir 'control'; $state = Join-Path $kit "state\client-$Name"
    New-Item -ItemType Directory -Path $control, $state -Force | Out-Null
    $mods = Join-Path $kit 'data\mods.cfg'; if (!(Test-Path -LiteralPath $mods)) { [IO.File]::WriteAllText($mods, '') }
    $env:KENSHI_PATH = $kenshi; $env:CROSSROADS_HOST = "${address}:$port"; $env:CROSSROADS_INVITE = $Code; $env:CROSSROADS_SEAT = $Seat
    $env:CROSSROADS_CLIENT_DIR = $dir; $env:CROSSROADS_FORWARD = '1'; $env:CROSSROADS_TRACE = '1'
    # The workspace client is framework-dependent: it runs on the pinned SDK's runtime (tools/meitou-pin.json), as tools/play.ps1 client runs it.
    # Kit clients are self-contained.
    if ($Exe -eq $script:devClient) { $env:DOTNET_ROOT = Split-Path -Parent ([IO.Path]::GetFullPath((Join-Path $workspace ((Get-Content -LiteralPath (Join-Path $workspace 'tools/meitou-pin.json') -Raw | ConvertFrom-Json).dotnet)))) }
    $p = Start-Process -FilePath $Exe -ArgumentList @('--windowed', '--load', (ConvertTo-Arg (Join-Path $dir 'save')), '--mods-cfg', (ConvertTo-Arg $mods), '--control-dir', (ConvertTo-Arg $control)) `
        -WorkingDirectory $state -PassThru -RedirectStandardOutput (Join-Path $dir 'game-output.log') -RedirectStandardError (Join-Path $dir 'client.err')
    $null = $p.Handle
    $g = [pscustomobject]@{ Name = $Name; Seat = $Seat; Process = $p; Dir = $dir; Log = (Join-Path $dir 'client.jsonl'); Control = $control }
    [void]$script:clients.Add($g); $g
}
# The game's agent channel, as the test harness uses it: write "id command" beside cmd, rename it to cmd, read the reply line from out.
function Send-Agent($Game, [string]$Command, [int]$Seconds = 10) {
    $id = $script:nextId++; $cmd = Join-Path $Game.Control 'cmd'; $temp = Join-Path $Game.Control ".t$id"; $reply = Join-Path $Game.Control 'out'
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Test-Path -LiteralPath $cmd) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 50 }
    [IO.File]::WriteAllText($temp, "$id $Command`n"); Move-Item -LiteralPath $temp -Destination $cmd
    while ((Get-Date) -lt $until -and !$Game.Process.HasExited) {
        foreach ($line in ((Read-Shared $reply) -split "`n")) { if ($line.StartsWith("{`"id`":$id,")) { return ($line | ConvertFrom-Json) } }
        Start-Sleep -Milliseconds 100
    }
    $null
}
# Waits for the world screen, as the test harness's GameClient.Boot does: orders sent before it are refused by the agent channel.
function Wait-World($Game, [int]$Seconds = 300) {
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $until -and !$Game.Process.HasExited) {
        $s = Send-Agent $Game 'state' 5
        if ($s -and $s.ok -and $s.data.screen -eq 'world') { return $true }
        Start-Sleep -Seconds 1
    }
    $false
}
function Quit-Game($Game) { if (!$Game.Process.HasExited) { Send-Agent $Game 'quit' 5 | Out-Null; if (!$Game.Process.WaitForExit(20000)) { $Game.Process.Kill() } } }
function Own($Game) { Lines $Game.Log 'own' | Select-Object -Last 1 }
function Applied($Game) { Lines $Game.Log 'applied' | Select-Object -Last 1 }
# Selects this seat's own body and orders a move by the given offset; returns the final result line from the host (null when none came).
function Send-Move($Game, [double]$Dx, [double]$Dz) {
    $own = Own $Game; $at = Applied $Game
    $body = @($own.squad | Where-Object { [uint64]$_[0] -eq [uint64]$own.n })[0]
    $before = @(Lines $Game.Log 'host' | Where-Object { $_.kind -eq 'result' }).Count
    Send-Agent $Game "select c:$($body[1]).$($body[2])" | Out-Null; Start-Sleep -Milliseconds 300
    $x = [string]::Format([Globalization.CultureInfo]::InvariantCulture, '{0:0.0}', [double]$at.x + $Dx); $z = [string]::Format([Globalization.CultureInfo]::InvariantCulture, '{0:0.0}', [double]$at.z + $Dz)
    Send-Agent $Game "order move $x $z" | Out-Null
    [pscustomobject]@{ Game = $Game; Before = $before; From = $at }
}
function Result($Pending, [int]$Seconds = 180) {
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $until) { $r = @(Lines $Pending.Game.Log 'host' | Where-Object { $_.kind -eq 'result' }); if ($r.Count -gt $Pending.Before) { return $r[$Pending.Before] }; Start-Sleep -Milliseconds 500 }
    $null
}
function Wait-Refusal($Game, [int]$Seconds = 90) { if (!$Game.Process.WaitForExit($Seconds * 1000)) { $Game.Process.Kill(); return $null }; Lines $Game.Log 'refused' | Select-Object -Last 1 }

$before = Get-PreservationSnapshot $kenshi
$hostLog = $null; $kitWorld = $null
try {
    # ---- the host, through the kit's own launcher ----
    $h = Invoke-Script (Join-Path $kit 'kit\Host.ps1') @('-Address', $address, '-Port', "$port", '-Kenshi', $kenshi, '-NoPlayer', '-NoPause', '-TestLifecycle')
    $hostRun = (Get-ChildItem -LiteralPath (Join-Path $kit 'runs') -Directory -Filter 'host-*' | Sort-Object Name | Select-Object -Last 1).FullName
    $hostLog = Join-Path $hostRun 'host.log'
    $listening = Lines $hostLog 'listening' 'kind' | Select-Object -Last 1
    $invA = Get-Content -LiteralPath (Join-Path $kit 'invitations\Player-A.crossroads-invite.json') -Raw | ConvertFrom-Json
    $invB = Get-Content -LiteralPath (Join-Path $kit 'invitations\Player-B.crossroads-invite.json') -Raw | ConvertFrom-Json
    Check 'KS1 Host-World makes the world, writes both invitations and starts the kit host' ($h.Code -eq 0 -and $listening -and $listening.build -eq (Get-KitInfo).build -and $invB.seat -eq 'B' -and $invB.kit -eq (Get-KitInfo).build) `
        "Host.ps1 exit $($h.Code); host listening on $($listening.address):$($listening.port) ($($listening.trust)), build $($listening.build); invitations for A and B, $(@($invB.kenshiData).Count) data files fingerprinted"

    # ---- two kit clients join ----
    $A = Start-Game 'A1' 'A' $invA.code; $B = Start-Game 'B1' 'B' $invB.code
    $jA = Wait-Line $A.Log 'joined' 180; $jB = Wait-Line $B.Log 'joined' 180
    $oA = Wait-Line $A.Log 'own' 240; $oB = Wait-Line $B.Log 'own' 240
    $hostJoins = @(Lines $hostLog 'player-joined' 'kind')
    Check 'KS2 two kit clients join one authoritative world as their own persons' ($jA -and $jB -and $oA -and $oB -and $jA.world -eq $jB.world -and $jA.person -ne $jB.person -and $hostJoins.Count -ge 2) `
        "A joined as person $($jA.person) at revision $($jA.revision), B as person $($jB.person); same world $($jA.world); the host recorded $($hostJoins.Count) joins"

    # ---- one move each, walking apart (once both games show the world) ----
    $worldA = Wait-World $A; $worldB = Wait-World $B
    Start-Sleep -Seconds 3
    $mA = Send-Move $A 120 0; $mB = Send-Move $B (-120) 0
    $rA = Result $mA; $rB = Result $mB
    $commits = @(Lines $hostLog 'committed' 'kind')
    Check 'KS3 each player moves its own character; both moves are committed with receipts' ($rA -and $rB -and $rA.status -in @('Accepted', 'RecoveredAccepted') -and $rB.status -in @('Accepted', 'RecoveredAccepted') -and $commits.Count -ge 1) `
        "world screen A: $worldA, B: $worldB; A: $($rA.status) at revision $($rA.receiptRevision); B: $($rB.status) at revision $($rB.receiptRevision); host commits: $($commits.Count)"
    $notOwn = $null
    if ($oA) {
        $peer = @($oA.squad | Where-Object { [uint64]$_[0] -ne [uint64]$oA.n })[0]
        if ($peer) { Send-Agent $A "select c:$($peer[1]).$($peer[2])" | Out-Null; Start-Sleep -Milliseconds 300; Send-Agent $A 'order move 0 0' | Out-Null; $notOwn = Wait-Line $A.Log 'order-not-own' 10 }
    }
    Check 'KS4 a player cannot order the other player''s character' ($null -ne $notOwn) "client A dropped an order for B's character: $(if ($notOwn) { 'yes (order-not-own)' } else { 'no record' })"

    # ---- an NPC death and a permanent removal, seen on both clients ----
    $lc = Invoke-Script (Join-Path $kit 'kit\Test-NpcLifecycle.ps1') @('-WaitSeconds', '10', '-NoPause')
    $killed = Lines $hostLog 'test-lifecycle' 'kind' | Where-Object { $_.action -eq 'kill' -and $_.status -eq 'Done' } | Select-Object -Last 1
    $person = if ($killed) { [uint64]$killed.person } else { 0 }
    $kA = Wait-Line $A.Log 'npc-killed' 30 'k' { [uint64]$_.person -eq $person }; $kB = Wait-Line $B.Log 'npc-killed' 30 'k' { [uint64]$_.person -eq $person }
    $xA = Wait-Line $A.Log 'npc-removed' 40 'k' { [uint64]$_.person -eq $person }; $xB = Wait-Line $B.Log 'npc-removed' 40 'k' { [uint64]$_.person -eq $person }
    Check 'KS5 an NPC death and its permanent removal appear on both kit clients' ($lc.Code -eq 0 -and $person -gt 0 -and $kA -and $kB -and $xA -and $xB -and $xA.cause -eq 'removed' -and $xB.cause -eq 'removed') `
        "Test-NpcLifecycle exit $($lc.Code); person $person ($(if ($killed) { $killed.detail })): killed on A at host tick $($kA.ht), on B at $($kB.ht); removed on A at $($xA.ht) ('$($xA.cause)'), on B at $($xB.ht) ('$($xB.cause)')"

    # ---- refused joins against the running kit host ----
    $wrong = Start-Game 'wrong-invitation' 'B' ('0' * 32); $wr = Wait-Refusal $wrong
    $taken = Start-Game 'seat-taken' 'A' $invA.code; $tr = Wait-Refusal $taken
    Check 'KS6 a wrong invitation and a seat already in use are refused with their reasons' ($wr -and $wr.reason -eq 'invitation' -and $tr -and $tr.reason -eq 'seat-taken') `
        "wrong code: exit $($wrong.Process.ExitCode), reason '$($wr.reason)'; seat A again: exit $($taken.Process.ExitCode), reason '$($tr.reason)'"

    # ---- Player B leaves; a client of another build is refused; B rejoins as the same person ----
    Quit-Game $B
    $left = Wait-Line $hostLog 'player-left' 30 'kind'
    $dev = Start-Game 'other-build' 'B' $invB.code $devClient; $dr = Wait-Refusal $dev
    Check 'KS7 a client of another build is refused in plain words (version)' ($dr -and $dr.reason -eq 'version' -and $dr.message -like '*build*') "workspace build client: exit $($dev.Process.ExitCode), reason '$($dr.reason)': $($dr.message)"
    $B2 = Start-Game 'B2' 'B' $invB.code
    $jB2 = Wait-Line $B2.Log 'joined' 180; $oB2 = Wait-Line $B2.Log 'own' 240
    Check 'KS8 Player B leaves and rejoins as the same person with a new session' ($left -and $jB2 -and $jB2.person -eq $jB.person -and $jB2.session -ne $jB.session) `
        "host recorded B leaving: $([bool]$left); rejoined as person $($jB2.person) (before: $($jB.person)), new session: $($jB2.session -ne $jB.session), revision $($jB2.revision)"

    # ---- the host stops (Q's stop file) and starts again; both rejoin at the committed revision ----
    Quit-Game $A; Quit-Game $B2
    $lastCommit = Lines $hostLog 'committed' 'kind' | Select-Object -Last 1
    New-Item -ItemType File -Path (Join-Path $kit "data\instances\$(Get-WorldName).stop") -Force | Out-Null
    $summaryFile = Join-Path $hostRun 'host-summary.json'
    $until = (Get-Date).AddSeconds(90); while (!(Test-Path -LiteralPath $summaryFile) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 500 }
    $first = if (Test-Path -LiteralPath $summaryFile) { Get-Content -LiteralPath $summaryFile -Raw | ConvertFrom-Json } else { $null }
    $h2 = Invoke-Script (Join-Path $kit 'kit\Host.ps1') @('-Address', $address, '-Port', "$port", '-Kenshi', $kenshi, '-NoPlayer', '-NoPause', '-TestLifecycle')
    $hostRun2 = (Get-ChildItem -LiteralPath (Join-Path $kit 'runs') -Directory -Filter 'host-*' | Sort-Object Name | Select-Object -Last 1).FullName
    $hostLog = Join-Path $hostRun2 'host.log'
    $loaded = Lines $hostLog 'world-loaded' 'kind' | Select-Object -Last 1
    $A3 = Start-Game 'A3' 'A' $invA.code; $B3 = Start-Game 'B3' 'B' $invB.code
    $jA3 = Wait-Line $A3.Log 'joined' 180; $jB3 = Wait-Line $B3.Log 'joined' 180
    $seatsSame = $true
    foreach ($s in @('A', 'B')) {
        $c = @($lastCommit.seats | Where-Object { $_.seat -eq $s })[0]; $l = @($loaded.seats | Where-Object { $_.seat -eq $s })[0]
        if (!$c -or !$l -or [Math]::Abs([double]$c.at[0] - [double]$l.at[0]) -gt 0.05 -or [Math]::Abs([double]$c.at[2] - [double]$l.at[2]) -gt 0.05) { $seatsSame = $false }
    }
    Check 'KS9 the host stops cleanly and starts again from the committed world; both players rejoin there' (
        $first -and $first.exitCode -eq 0 -and $h2.Code -eq 0 -and $loaded -and $loaded.revision -eq $lastCommit.revision -and $seatsSame -and $jA3 -and $jB3 -and $jA3.revision -eq $lastCommit.revision -and $jB3.revision -eq $lastCommit.revision) `
        "first host: exit $($first.exitCode), stopped at revision $($first.stoppedRevision); restarted at revision $($loaded.revision) (last commit $($lastCommit.revision)), both characters where committed: $seatsSame; A and B rejoined at revision $($jA3.revision) / $($jB3.revision)"
    Quit-Game $A3; Quit-Game $B3
    New-Item -ItemType File -Path (Join-Path $kit "data\instances\$(Get-WorldName).stop") -Force | Out-Null
    $summaryFile2 = Join-Path $hostRun2 'host-summary.json'
    $until = (Get-Date).AddSeconds(90); while (!(Test-Path -LiteralPath $summaryFile2) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 500 }
    $second = if (Test-Path -LiteralPath $summaryFile2) { Get-Content -LiteralPath $summaryFile2 -Raw | ConvertFrom-Json } else { $null }
    $halts = @($clients | ForEach-Object { Lines $_.Log 'halted' } | Where-Object { $_ })
    $violations = @($clients | ForEach-Object { Lines $_.Log 'authority' | Select-Object -Last 1 } | Where-Object { $_ -and $_.violations -gt 0 })
    Check 'KS10 no client halted or saw an authority violation; the second host stopped cleanly' ($halts.Count -eq 0 -and $violations.Count -eq 0 -and $second -and $second.exitCode -eq 0) `
        "halted clients: $($halts.Count); clients with authority violations: $($violations.Count); second host exit $($second.exitCode) at revision $($second.stoppedRevision)"

    # ---- C11 assignment 5: the kit's ordinary entry point, Play-Crossroads.cmd: the game on its main menu; a world created and hosted there ----
    $menuControl = Join-Path $scratch 'play-control'
    $menuPort = $port + 10
    foreach ($name in @('CROSSROADS_HOST', 'CROSSROADS_INVITE', 'CROSSROADS_SEAT', 'DOTNET_ROOT')) { Remove-Item "Env:\$name" -ErrorAction SilentlyContinue }
    $env:CROSSROADS_TEST_CLIPBOARD = '1'; $env:CROSSROADS_DEFAULT_LISTEN = '127.0.0.1'; $env:CROSSROADS_DEFAULT_PORT = "$menuPort"
    $launcherStarted = Get-Date
    # (cmd /s /c "<line>": the outer quotes go, the inner ones stay; plain /c would strip the first and last quote of a line holding several.)
    $line = '"' + (ConvertTo-Arg (Join-Path $kit 'Play-Crossroads.cmd')) + ' -Kenshi ' + (ConvertTo-Arg $kenshi) + ' -NoPause -ControlDir ' + (ConvertTo-Arg $menuControl) + '"'
    $launcher = Start-Process -FilePath 'cmd.exe' -ArgumentList @('/s', '/c', $line) -PassThru -WindowStyle Minimized
    $null = $launcher.Handle
    # C11 A6: the launcher's preflight first runs the game's hardware probe (MeitouClient.exe --recommend-preset, a few seconds): the game is the
    # kit's MeitouClient started after the launcher that is not the probe.
    $gameProcess = $null; $until = (Get-Date).AddSeconds(120)
    while (!$gameProcess -and (Get-Date) -lt $until) {
        $game = Get-CimInstance Win32_Process -Filter "Name = 'MeitouClient.exe'" -ErrorAction SilentlyContinue | Where-Object {
            $_.ExecutablePath -like (Join-Path $kit 'client\*') -and $_.CreationDate -gt $launcherStarted -and $_.CommandLine -notlike '*--recommend-preset*' } | Select-Object -First 1
        if ($game) { $gameProcess = Get-Process -Id $game.ProcessId -ErrorAction SilentlyContinue }
        Start-Sleep -Milliseconds 500
    }
    $gameRun = (Get-ChildItem -LiteralPath (Join-Path $kit 'runs') -Directory -Filter '*-game' | Sort-Object Name | Select-Object -Last 1).FullName
    if (!$gameProcess -or !$gameRun) { throw "Play-Crossroads.cmd did not start the kit's game (game process: $([bool]$gameProcess), run folder: $([bool]$gameRun))" }
    $M = [pscustomobject]@{ Name = 'menu'; Seat = 'A'; Process = $gameProcess; Dir = $gameRun; Log = (Join-Path $gameRun 'client.jsonl'); Control = $menuControl }
    if ($gameProcess) { [void]$clients.Add($M) }
    function Menu-State { $r = Send-Agent $M 'crossroads-menu' 8; if ($r -and $r.ok) { $r.data.text | ConvertFrom-Json } else { $null } }
    function Menu-Click([string]$Row) { Send-Agent $M "ui-click --id title/Crossroads.Row.$Row" | Out-Null; Start-Sleep -Milliseconds 500 }
    $title = $false; $until = (Get-Date).AddSeconds(240)
    while ($gameProcess -and !$title -and (Get-Date) -lt $until -and !$gameProcess.HasExited) { $s = Send-Agent $M 'state' 5; $title = $s -and $s.ok -and $s.data.screen -eq 'title'; if (!$title) { Start-Sleep -Seconds 1 } }
    Start-Sleep -Seconds 3
    $menu = Menu-State
    $frontend = Lines $M.Log 'frontend' | Select-Object -Last 1
    Check 'KS11 Play-Crossroads.cmd opens the kit''s game on the Kenshi: Crossroads main menu, with no invitation; its artwork and typeface load from the kit; saves and worlds are the kit''s own folders' (
        $title -and $menu -and $menu.page -eq 'Main' -and $menu.art.background -and $menu.art.logo -and $menu.art.selection -and @($menu.art.missing).Count -eq 0 -and $menu.font `
            -and $menu.saves -eq (Get-KitPath 'saves') -and $menu.build -like "*$((Get-KitInfo).build)*" -and $frontend) `
        "main menu reached: $title; rows $(@($menu.rows | ForEach-Object { $_.id }) -join ', '); art background/logo/selection $($menu.art.background)/$($menu.art.logo)/$($menu.art.selection), font $($menu.font); saves '$($menu.saves)'; '$($menu.build)'"

    Menu-Click 'Multiplayer'; Menu-Click 'Create'
    Send-Agent $M 'crossroads-key Tab' | Out-Null; Send-Agent $M 'crossroads-type Kit World' | Out-Null; Send-Agent $M 'crossroads-key Enter' | Out-Null
    $until = (Get-Date).AddSeconds(180); $menu = $null
    while ((Get-Date) -lt $until) { $menu = Menu-State; if ($menu -and $menu.page -eq 'World' -and $menu.world) { break }; Start-Sleep -Seconds 1 }
    $kitWorld = if ($menu) { $menu.world } else { $null }
    Menu-Click 'HostPlay'
    $live = $false; $until = (Get-Date).AddSeconds(240)
    # Live is the session's word; the game takes keys and orders once its world is on screen (the checkpoint is loaded under the loading screen).
    while (!$live -and (Get-Date) -lt $until) { $st = Send-Agent $M 'crossroads-status' 5; if ($st -and $st.ok) { $j = $st.data.text | ConvertFrom-Json; $live = $j.link -eq 'Connected' -and $j.phase -eq 'Live' }; if (!$live) { Start-Sleep -Seconds 1 } }
    $live = $live -and (Wait-World $M 120)
    $menu = Menu-State
    $hosted = @($menu.hosting | Where-Object { $_.world -eq $kitWorld })[0]
    $hostExe = $null; if ($hosted -and $hosted.pid -gt 0) { try { $hostExe = (Get-Process -Id $hosted.pid).Path } catch { } }
    Check 'KS12 in the kit''s game a world is created from the menu (in the kit''s data folder) and hosted with the kit''s own host program; the player joins it, live' (
        $kitWorld -and (Test-Path -LiteralPath (Join-Path $kit "data\instances\$kitWorld.json")) -and $live -and $hostExe -eq (Get-KitPath 'host\Crossroads.World.exe')) `
        "world $kitWorld made in the kit's data folder: $(Test-Path -LiteralPath (Join-Path $kit "data\instances\$kitWorld.json")); host process $($hosted.pid): $hostExe; live: $live"

    Send-Agent $M 'crossroads-esc' | Out-Null; Start-Sleep -Milliseconds 600; Send-Agent $M 'ui-click --id menu/ExitGameButton' | Out-Null; Start-Sleep -Milliseconds 600
    Send-Agent $M 'ui-click --id message/ButtonB' | Out-Null   # QUIT
    $gameEnded = $gameProcess -and $gameProcess.WaitForExit(60000); $launcherEnded = $launcher.WaitForExit(90000)
    $hostAfter = $hosted -and $hosted.pid -gt 0 -and (Get-Process -Id $hosted.pid -ErrorAction SilentlyContinue)
    $summary = if (Test-Path -LiteralPath (Join-Path $gameRun 'summary.json')) { Get-Content -LiteralPath (Join-Path $gameRun 'summary.json') -Raw | ConvertFrom-Json } else { $null }
    Check 'KS13 quitting the kit''s game ends the launcher cleanly (its summary: closed, Kenshi untouched) while the world''s host keeps running' (
        $gameEnded -and $launcherEnded -and $launcher.ExitCode -eq 0 -and $summary -and $summary.outcome -eq 'closed' -and $summary.preservation.InstallationUnchanged -and $summary.preservation.SaveFoldersUntouched -and $hostAfter) `
        "game ended: $gameEnded; launcher ended: $launcherEnded (exit $(if ($launcherEnded) { $launcher.ExitCode })); summary $($summary.outcome), installation unchanged $($summary.preservation.InstallationUnchanged), save folders untouched $($summary.preservation.SaveFoldersUntouched); host still running: $([bool]$hostAfter)"

    $menuHostLog = if ($hosted) { $hosted.log } else { $null }
    if ($kitWorld) { New-Item -ItemType File -Path (Join-Path $kit "data\instances\$kitWorld.stop") -Force | Out-Null }
    $until = (Get-Date).AddSeconds(60); while ($hosted -and (Get-Process -Id $hosted.pid -ErrorAction SilentlyContinue) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 500 }
    $stoppedLine = if ($menuHostLog) { Lines $menuHostLog 'stopped' 'kind' | Select-Object -Last 1 } else { $null }
    Check 'KS14 the world hosted from the kit''s menu stops cleanly on its stop request' ($stoppedLine -and !(Get-Process -Id $hosted.pid -ErrorAction SilentlyContinue)) `
        "stopped at revision $($stoppedLine.revision); host process gone: $(!(Get-Process -Id $hosted.pid -ErrorAction SilentlyContinue))"
    Remove-Item Env:\CROSSROADS_TEST_CLIPBOARD, Env:\CROSSROADS_DEFAULT_LISTEN, Env:\CROSSROADS_DEFAULT_PORT -ErrorAction SilentlyContinue
} catch {
    Check 'harness' $false $_.Exception.ToString()
} finally {
    foreach ($g in $clients) { if (!$g.Process.HasExited) { try { $g.Process.Kill() } catch { } } }
    New-Item -ItemType File -Path (Join-Path $kit "data\instances\$(Get-WorldName).stop") -Force -ErrorAction SilentlyContinue | Out-Null
    if ($kitWorld) { New-Item -ItemType File -Path (Join-Path $kit "data\instances\$kitWorld.stop") -Force -ErrorAction SilentlyContinue | Out-Null }
    Start-Sleep -Seconds 3
    # C11 A6: nothing of this kit may outlive the run (a world the game hosted after a failed check has no stop file; a stray host holds its port).
    # Every world of the kit is asked to stop, then any host or game still running from the kit folder is ended.
    Get-ChildItem -LiteralPath (Join-Path $kit 'data\instances') -Filter '*.json' -ErrorAction SilentlyContinue | ForEach-Object {
        New-Item -ItemType File -Path ([IO.Path]::ChangeExtension($_.FullName, '.stop')) -Force -ErrorAction SilentlyContinue | Out-Null }
    $until = (Get-Date).AddSeconds(30)
    do {
        $left = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object { $_.Name -in @('Crossroads.World.exe', 'MeitouClient.exe') -and $_.ExecutablePath -like (Join-Path $kit '*') })
        if ($left.Count -gt 0) { Start-Sleep -Seconds 1 }
    } while ($left.Count -gt 0 -and (Get-Date) -lt $until)
    foreach ($p in $left) { Write-Host "ending a process the run left: $($p.Name) $($p.ProcessId)"; Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue }
}
$after = Get-PreservationSnapshot $kenshi
$p = Compare-PreservationSnapshot $before $after
Check 'P1 Kenshi installation unchanged' $p.InstallationUnchanged "$($p.FilesChecked) files outside the save folder: path, size and modified time identical before and after$(if ($p.Changed) { '; changed: ' + ($p.Changed -join ', ') })$(if ($p.OriginalKenshiRunning) { '; the original game was running: ' + ($p.OriginalKenshiRunning -join ', ') })"
Check 'P2 Kenshi save folders untouched' $p.SaveFoldersUntouched "modified times of the installation's save folder and %LOCALAPPDATA%\kenshi\save unchanged"
Copy-Item -LiteralPath (Join-Path $kit 'runs') -Destination (Join-Path $out 'runs') -Recurse -ErrorAction SilentlyContinue
$report = [ordered]@{ slice = 'C11-A2'; run = $run; utc = (Get-Date).ToUniversalTime().ToString('o'); zip = $Zip; address = $address; port = $port; passed = $checks.Count - $failed; failed = $failed; checks = $checks }
[IO.File]::WriteAllText((Join-Path $out 'report.json'), (ConvertTo-Json $report -Depth 6))
Write-Host "$($checks.Count - $failed)/$($checks.Count) kit smoke checks passed. Report: $(Join-Path $out 'report.json')"
if ($failed -gt 0) { exit 1 } else { exit 0 }
