# Kenshi: Crossroads C11 assignment 2: private LAN kit, shared launcher functions. GPL-3.0-or-later.
# Windows PowerShell 5.1 (built into Windows 10/11). Used by Host.ps1, Run-Host.ps1, Join.ps1 and Uninstall.ps1 inside an extracted kit.
# Nothing here writes into a Kenshi installation or a Kenshi save folder, changes firewall or security settings, or opens a public port.
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

# The kit's folder (the one holding kit\, client\, host\). Release preparation: the game's Feedback & Support in a workspace (development) build has no
# kit around it and names its records folder in CROSSROADS_KIT_ROOT.
$script:KitRoot = if ($env:CROSSROADS_KIT_ROOT) { $env:CROSSROADS_KIT_ROOT } else { Split-Path -Parent $PSScriptRoot }
# The base game files the host loads (its content-loaded load order, base game only). A client must have the same bytes.
$script:DataFiles = @('gamedata.base', 'Newwworld.mod', 'Dialogue.mod', 'rebirth.mod')
$script:InvitationFormat = 'crossroads-lan-invitation-1'
$script:WorldName = 'lan'

function Get-KitRoot { $script:KitRoot }
function Get-KitPath([string]$Relative) { Join-Path $script:KitRoot $Relative }
function Get-KitInfo {
    $file = Get-KitPath 'kit\kit.json'
    if (Test-Path -LiteralPath $file) { return Get-Content -LiteralPath $file -Raw | ConvertFrom-Json }
    # A workspace (development) build: no kit, no kit.json.
    [pscustomobject]@{ build = 'dev'; name = 'workspace build'; crossroadsCommit = $null; release = $null }
}
function Get-DataFileNames { $script:DataFiles }
function Get-WorldName { $script:WorldName }

# Tests point the per-user folder at a disposable one; players never set this.
function Get-LocalAppData {
    if ($env:CROSSROADS_KIT_TEST_LOCALAPPDATA) { return $env:CROSSROADS_KIT_TEST_LOCALAPPDATA }
    [Environment]::GetFolderPath('LocalApplicationData')
}

function Write-Step([string]$Text) { Write-Host ''; Write-Host "== $Text" -ForegroundColor Cyan }
function Write-Ok([string]$Text) { Write-Host "   OK  $Text" -ForegroundColor Green }
function Write-Note([string]$Text) { Write-Host "       $Text" }

# A problem the player can act on: what happened, then what to do. Thrown so scripts stop at the first one.
function New-Problem([string]$What, [string[]]$Todo) {
    $e = New-Object System.Exception($What)
    $e.Data['Todo'] = $Todo
    $e
}
function Write-Problem([System.Exception]$Problem) {
    Write-Host ''
    Write-Host "PROBLEM: $($Problem.Message)" -ForegroundColor Yellow
    if ($Problem.Data.Contains('Todo')) { foreach ($line in $Problem.Data['Todo']) { Write-Host "  - $line" } }
}

function ConvertTo-Arg([string]$Value) { '"' + $Value.Replace('"', '\"') + '"' }

#region Install record and state

function Get-StateFolder {
    $state = Get-KitPath 'state'
    if (!(Test-Path -LiteralPath $state)) { New-Item -ItemType Directory -Path $state | Out-Null }
    $state
}

# Written once, before this kit first starts the game or the host: whether the per-user Meitou cache folder already existed (another Meitou
# install shares it), so Uninstall.ps1 removes it only if this kit created it.
function Initialize-InstallRecord {
    $record = Join-Path (Get-StateFolder) 'install.json'
    if (Test-Path -LiteralPath $record) { return (Get-Content -LiteralPath $record -Raw | ConvertFrom-Json) }
    $meitou = Join-Path (Get-LocalAppData) 'Meitou'
    $existed = Test-Path -LiteralPath $meitou
    $entries = @()
    if ($existed) { $entries = @(Get-ChildItem -LiteralPath $meitou -Force | ForEach-Object { $_.Name }) }
    $info = [ordered]@{ created = (Get-Date).ToUniversalTime().ToString('o'); kit = (Get-KitInfo).build; kitRoot = $script:KitRoot
        meitouCache = $meitou; meitouCacheExisted = $existed; meitouCacheEntriesBefore = $entries }
    [IO.File]::WriteAllText($record, (ConvertTo-Json $info -Depth 4))
    [pscustomobject]$info
}

#endregion

#region Kenshi installation

function Test-KenshiFolder([string]$Path) {
    if (!$Path) { return 'no folder given' }
    if (!(Test-Path -LiteralPath $Path -PathType Container)) { return "the folder $Path does not exist" }
    if (!(Test-Path -LiteralPath (Join-Path $Path 'kenshi_x64.exe')) -and !(Test-Path -LiteralPath (Join-Path $Path 'kenshi_GOG_x64.exe'))) {
        return "$Path has no kenshi_x64.exe or kenshi_GOG_x64.exe"
    }
    foreach ($file in $script:DataFiles) {
        if (!(Test-Path -LiteralPath (Join-Path $Path ('data\' + $file)))) { return "$Path has no data\$file" }
    }
    $null
}

function Get-SteamKenshiFolders {
    $found = @()
    try {
        $steam = (Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam' -Name SteamPath -ErrorAction Stop).SteamPath
        if ($steam) {
            $libraries = @($steam.Replace('/', '\'))
            $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
            if (Test-Path -LiteralPath $vdf) {
                foreach ($m in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw), '"path"\s+"([^"]+)"')) { $libraries += $m.Groups[1].Value.Replace('\\', '\') }
            }
            foreach ($library in ($libraries | Select-Object -Unique)) { $found += Join-Path $library 'steamapps\common\Kenshi' }
        }
    } catch { }
    $found
}

function Get-GogKenshiFolders {
    $found = @()
    foreach ($root in @('HKLM:\SOFTWARE\WOW6432Node\GOG.com\Games', 'HKLM:\SOFTWARE\GOG.com\Games')) {
        try {
            foreach ($game in (Get-ChildItem -Path $root -ErrorAction Stop)) {
                $p = Get-ItemProperty -Path $game.PSPath -ErrorAction SilentlyContinue
                if ($p -and $p.PSObject.Properties['gameName'] -and $p.gameName -like 'Kenshi*' -and $p.PSObject.Properties['path']) { $found += $p.path }
            }
        } catch { }
    }
    $found
}

# Candidates in order: KENSHI_PATH, the folder chosen last time on this PC, GOG, Steam, the usual default folders. Only valid ones.
function Find-KenshiFolders {
    $candidates = @()
    if ($env:KENSHI_PATH) { $candidates += $env:KENSHI_PATH }
    $saved = Join-Path (Get-StateFolder) 'kenshi-folder.txt'
    if (Test-Path -LiteralPath $saved) { $candidates += (Get-Content -LiteralPath $saved -Raw).Trim() }
    $candidates += Get-GogKenshiFolders
    $candidates += Get-SteamKenshiFolders
    $candidates += @('C:\GOG Games\Kenshi', 'C:\Program Files (x86)\GOG Galaxy\Games\Kenshi', 'C:\Program Files (x86)\Steam\steamapps\common\Kenshi')
    $valid = @()
    foreach ($c in $candidates) {
        if (!$c) { continue }
        try { $full = [IO.Path]::GetFullPath($c.Trim().Trim('"')) } catch { continue }
        if (!(Test-KenshiFolder $full) -and ($valid -notcontains $full)) { $valid += $full }
    }
    $valid
}

# The Kenshi installation this PC uses, confirmed by the player when there is any doubt. It is only ever read.
function Select-KenshiFolder([string]$Given) {
    if ($Given) {
        $problem = Test-KenshiFolder $Given
        if ($problem) { throw (New-Problem "Kenshi was not found: $problem." @('Give the folder that holds kenshi_x64.exe (Steam) or kenshi_GOG_x64.exe (GOG).')) }
        $chosen = [IO.Path]::GetFullPath($Given)
    } else {
        $found = @(Find-KenshiFolders)
        if ($found.Count -ge 1) {
            $chosen = $found[0]
            if ($found.Count -gt 1) {
                Write-Note 'Several Kenshi installations were found:'
                for ($i = 0; $i -lt $found.Count; $i++) { Write-Note ("  {0}. {1}" -f ($i + 1), $found[$i]) }
                $answer = Read-Host '       Type the number of the one to use (Enter = 1)'
                $n = 0
                if ($answer -and [int]::TryParse($answer, [ref]$n) -and $n -ge 1 -and $n -le $found.Count) { $chosen = $found[$n - 1] }
            }
        } else {
            Write-Note 'Kenshi was not found automatically.'
            while ($true) {
                $typed = Read-Host '       Paste the Kenshi folder (the one with kenshi_x64.exe or kenshi_GOG_x64.exe), or press Enter to stop'
                if (!$typed) { throw (New-Problem 'No Kenshi installation was chosen.' @('Install Kenshi on this PC (Steam or GOG), then run this again.')) }
                $typed = $typed.Trim().Trim('"')
                $problem = Test-KenshiFolder $typed
                if (!$problem) { $chosen = [IO.Path]::GetFullPath($typed); break }
                Write-Note "That folder does not work: $problem."
            }
        }
    }
    [IO.File]::WriteAllText((Join-Path (Get-StateFolder) 'kenshi-folder.txt'), $chosen)
    $chosen
}

# Size and SHA-256 of each base game file the host loads.
function Get-KenshiFingerprint([string]$Kenshi) {
    foreach ($file in $script:DataFiles) {
        $path = Join-Path $Kenshi ('data\' + $file)
        [pscustomobject]@{ file = $file; bytes = (Get-Item -LiteralPath $path).Length; sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
    }
}

# Plain differences between the host's base game files (from the invitation) and this PC's.
function Compare-KenshiFingerprint($Expected, $Actual) {
    $differences = @()
    foreach ($e in $Expected) {
        $a = $Actual | Where-Object { $_.file -eq $e.file } | Select-Object -First 1
        if (!$a) { $differences += "$($e.file) is missing on this PC" }
        elseif ($a.sha256 -ne $e.sha256) { $differences += "$($e.file) differs (host: $($e.bytes) bytes, this PC: $($a.bytes) bytes)" }
    }
    $differences
}

#endregion

#region Network

function Test-PrivateIPv4([string]$Text) {
    $address = $null
    if (![Net.IPAddress]::TryParse($Text, [ref]$address) -or $address.AddressFamily -ne 'InterNetwork') { return $false }
    $b = $address.GetAddressBytes()
    ($b[0] -eq 10) -or ($b[0] -eq 172 -and $b[1] -ge 16 -and $b[1] -le 31) -or ($b[0] -eq 192 -and $b[1] -eq 168)
}

# This PC's private-network IPv4 addresses on connected adapters (no loopback, no link-local, no public address).
function Get-LanAddresses {
    $addresses = @()
    try {
        $up = @(Get-NetAdapter -ErrorAction Stop | Where-Object { $_.Status -eq 'Up' } | ForEach-Object { $_.ifIndex })
        foreach ($ip in (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction Stop)) {
            if ($up -contains $ip.InterfaceIndex -and (Test-PrivateIPv4 $ip.IPAddress)) {
                $addresses += [pscustomobject]@{ Address = $ip.IPAddress; Adapter = $ip.InterfaceAlias }
            }
        }
    } catch {
        foreach ($ip in [Net.Dns]::GetHostAddresses([Net.Dns]::GetHostName())) {
            if (Test-PrivateIPv4 $ip.ToString()) { $addresses += [pscustomobject]@{ Address = $ip.ToString(); Adapter = '' } }
        }
    }
    $addresses
}

# Whether a TCP connection to the address and port opens within the timeout (nothing is sent).
function Test-HostPort([string]$Address, [int]$Port, [int]$TimeoutMs = 3000) {
    $client = New-Object Net.Sockets.TcpClient
    try {
        $task = $client.ConnectAsync($Address, $Port)
        if (!$task.Wait($TimeoutMs)) { return 'timeout' }
        if ($client.Connected) { return 'open' }
        'refused'
    } catch {
        $inner = $_.Exception
        while ($inner.InnerException) { $inner = $inner.InnerException }
        if ($inner -is [Net.Sockets.SocketException] -and $inner.SocketErrorCode -eq 'ConnectionRefused') { return 'refused' }
        'unreachable'
    } finally { $client.Close() }
}

# Whether this PC can listen on the address and both ports now.
function Test-PortsFree([string]$Address, [int]$Port) {
    foreach ($p in @($Port, ($Port + 1))) {
        $listener = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Parse($Address), $p)
        try { $listener.Start() } catch { return $false } finally { try { $listener.Stop() } catch { } }
    }
    $true
}

#endregion

#region Invitations

function New-InvitationFile([string]$Path, [string]$Seat, [string]$Code, [string]$World, [string[]]$Addresses, [int]$Port, $Fingerprint) {
    $info = [ordered]@{ format = $script:InvitationFormat; kit = (Get-KitInfo).build; world = $World; seat = $Seat; code = $Code
        hosts = $Addresses; port = $Port; kenshiData = @($Fingerprint); created = (Get-Date).ToUniversalTime().ToString('o') }
    [IO.File]::WriteAllText($Path, (ConvertTo-Json $info -Depth 5))
}

# Reads and checks an invitation file. Every refusal names what to do.
function Read-InvitationFile([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw (New-Problem "The invitation file $Path does not exist." @('Copy the invitation file from the host PC again.')) }
    try { $i = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json } catch { $i = $null }
    $bad = New-Problem "$([IO.Path]::GetFileName($Path)) is not a Crossroads invitation (it may be damaged or edited)." @('Copy the invitation file from the host PC again.')
    if (!$i -or !$i.PSObject.Properties['format'] -or $i.format -ne $script:InvitationFormat) { throw $bad }
    foreach ($field in @('kit', 'world', 'seat', 'code', 'hosts', 'port', 'kenshiData')) { if (!$i.PSObject.Properties[$field]) { throw $bad } }
    if ($i.seat -notin @('A', 'B') -or "$($i.code)" -notmatch '^[0-9A-F]{32}$' -or [int]$i.port -lt 1024 -or [int]$i.port -gt 65534) { throw $bad }
    $guid = [guid]::Empty
    if (![guid]::TryParse("$($i.world)", [ref]$guid)) { throw $bad }
    foreach ($h in @($i.hosts)) { if (!(Test-PrivateIPv4 $h) -and $h -ne '127.0.0.1') { throw $bad } }
    $kit = (Get-KitInfo).build
    if ($i.kit -ne $kit) {
        throw (New-Problem "This invitation was made by Crossroads kit $($i.kit), but this folder holds kit $kit." @(
            'Both PCs must use the same kit ZIP. Copy the host PC''s kit ZIP to this PC, extract it, and use it with a new invitation.'))
    }
    $i
}

# Invitation files near the kit: the kit folder, its invitations folder, Downloads and the Desktop.
function Find-InvitationFiles {
    $folders = @($script:KitRoot, (Get-KitPath 'invitations'), (Join-Path $env:USERPROFILE 'Downloads'), [Environment]::GetFolderPath('Desktop'))
    $files = @()
    foreach ($f in $folders) {
        if ($f -and (Test-Path -LiteralPath $f)) { $files += @(Get-ChildItem -LiteralPath $f -Filter '*.crossroads-invite.json' -File -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName }) }
    }
    $files | Select-Object -Unique
}

#endregion

#region Client failures and Smart App Control

# Smart App Control's state, read only (HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy, VerifiedAndReputablePolicyState): Off, On, Evaluation.
function Get-SmartAppControlState {
    try {
        $v = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy' -Name VerifiedAndReputablePolicyState -ErrorAction Stop).VerifiedAndReputablePolicyState
        switch ($v) { 0 { 'Off' } 1 { 'On' } 2 { 'Evaluation' } default { "unknown ($v)" } }
    } catch { 'not reported (Windows without Smart App Control, or not readable)' }
}

# Code Integrity events since the given time, for a launch Windows blocked. Read only; may need administrator rights to read.
function Save-CodeIntegrityEvents([string]$Folder, [datetime]$Since) {
    $file = Join-Path $Folder 'code-integrity-events.json'
    try {
        $events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Microsoft-Windows-CodeIntegrity/Operational'; StartTime = $Since } -ErrorAction Stop |
            Select-Object -First 50 | ForEach-Object { [pscustomobject]@{ time = $_.TimeCreated.ToUniversalTime().ToString('o'); id = $_.Id; level = $_.LevelDisplayName; message = $_.Message } })
        [IO.File]::WriteAllText($file, (ConvertTo-Json @($events) -Depth 4))
        "$($events.Count) Code Integrity event(s) saved"
    } catch {
        [IO.File]::WriteAllText($file, (ConvertTo-Json @{ error = $_.Exception.Message } -Depth 3))
        'the Code Integrity log could not be read here (' + $_.Exception.Message + ')'
    }
}

# What the client's own record says about a refused join: reason and message.
function Get-ClientRefusal([string]$Run) {
    $log = Join-Path $Run 'client.jsonl'
    if (!(Test-Path -LiteralPath $log)) { return $null }
    $line = Get-Content -LiteralPath $log | Where-Object { $_ -like '*"k":"refused"*' } | Select-Object -Last 1
    if (!$line) { return $null }
    try { $line | ConvertFrom-Json } catch { $null }
}

# The plain explanation of a game that stopped: what happened and what to do.
function Get-ClientOutcome([string]$Run, [int]$ExitCode, [string]$Seat, [string]$Address, [int]$Port) {
    $err = Join-Path $Run 'client.err'
    $errText = ''
    if (Test-Path -LiteralPath $err) { $errText = Get-Content -LiteralPath $err -Raw }
    if (!$errText) { $errText = '' }
    if ($errText -match '0x800711C7|Application Control policy has blocked') {
        $blocked = ''
        if ($errText -match "(?m)(?:file or assembly|load file or assembly) '([^',]+)") { $blocked = $Matches[1] }
        elseif ($errText -match '([A-Za-z0-9_.\-]+\.(?:dll|exe))') { $blocked = $Matches[1] }
        return [pscustomobject]@{ Kind = 'smart-app-control'; Ok = $false; Blocked = $blocked
            What = "Windows blocked the game from starting (Smart App Control or another application control policy).$(if ($blocked) { " Blocked file: $blocked." })"
            Todo = @('Do not change any security setting to get past this. The details were saved for the Crossroads team.',
                'Tell the host player that the laptop hit the Smart App Control block, and send them this folder: ' + $Run) }
    }
    if ($ExitCode -eq 0) { return [pscustomobject]@{ Kind = 'closed'; Ok = $true; What = 'The game closed normally.'; Todo = @() } }
    $refusal = Get-ClientRefusal $Run
    if ($ExitCode -eq 70 -and $refusal) {
        $reason = 'other'
        if ($refusal.PSObject.Properties['reason']) { $reason = $refusal.reason }
        $message = ''
        if ($refusal.PSObject.Properties['message']) { $message = $refusal.message }
        switch ($reason) {
            'unreachable' { return [pscustomobject]@{ Kind = $reason; Ok = $false; What = "The game could not reach the host at ${Address}:$Port."
                Todo = @('Check that the host window on the desktop is open and says the world is running.', 'Check that both PCs are on the same home network.') } }
            'invitation' { return [pscustomobject]@{ Kind = $reason; Ok = $false; What = "The host did not accept this invitation for Player $Seat."
                Todo = @('The world on the host may have been made again since this invitation was written. Ask the host player for a new invitation file.') } }
            'seat-taken' { return [pscustomobject]@{ Kind = $reason; Ok = $false; What = "Player $Seat is already connected to the host."
                Todo = @('Close any other game window for this player.', 'If the last game ended suddenly (network lost), wait one minute and try again.') } }
            'version' { return [pscustomobject]@{ Kind = $reason; Ok = $false; What = "The game and the host are different Crossroads versions. $message"
                Todo = @('Use the same kit ZIP on both PCs, and a new invitation from the host made with it.') } }
            'kenshi-data' { return [pscustomobject]@{ Kind = $reason; Ok = $false; What = "This PC's Kenshi game data is not the host's. $message"
                Todo = @('Both PCs need the same Kenshi version with unmodified base game files (Crossroads worlds use the base game only, without mods).', 'Update or verify Kenshi on the PC whose files differ (Steam: Verify integrity; GOG: Verify / Repair), then try again.') } }
            'checkpoint' { return [pscustomobject]@{ Kind = $reason; Ok = $false; What = 'The world the host sent did not pass verification, so the game did not load it.'
                Todo = @('Try again. If it happens again, send this folder to the host player: ' + $Run) } }
            default { return [pscustomobject]@{ Kind = 'refused'; Ok = $false; What = "The game refused to join: $message"
                Todo = @('Send this folder to the host player: ' + $Run) } }
        }
    }
    [pscustomobject]@{ Kind = 'crash'; Ok = $false; What = "The game stopped unexpectedly (exit code $ExitCode)."
        Todo = @('Start it again. If it keeps happening, send this folder to the host player: ' + $Run) }
}

#endregion

#region Plain words for a program's error (C11 assignment 6)

# The first line of the host's error output in plain words, as the game's menu shows it (src/Crossroads.Replica/Shared/PlainError.cs): the
# host's own refusals as they are; an exception by what it means, never its type, a path or a parser position. The .err file keeps the text.
function ConvertTo-PlainHostError([string]$Line) {
    $t = "$Line".Trim()
    if (!$t) { return 'the host program stopped without saying why (its log is in the run folder)' }
    $type = ''; $message = $t
    $colon = $t.IndexOf(': ')
    if ($colon -gt 0 -and $t.Substring(0, $colon) -notmatch ' ' -and $t.Substring(0, $colon) -match '\.') { $type = $t.Substring(0, $colon); $message = $t.Substring($colon + 2) }
    if ($message.StartsWith('Lineage: ')) { return 'the world''s checkpoint is older than its witness or does not match it (rollback protection), so the host refused to load it' }
    if ($message -match 'already running world|already in use' -or $message.StartsWith('--listen')) { return $message }
    switch ($type) {
        'System.IO.DirectoryNotFoundException' { return 'a folder of the Kenshi installation was not found: check that the Kenshi folder is complete (verify the game files in GOG or Steam)' }
        'System.IO.FileNotFoundException' { return 'a file of the Kenshi installation was not found: check that the Kenshi folder is complete (verify the game files in GOG or Steam)' }
        'System.UnauthorizedAccessException' { return 'Windows did not allow the host to read or write a file (permissions): move the kit to a folder you own, such as C:\Games\Crossroads' }
        'System.Text.Json.JsonException' { return 'a world file is damaged or was edited' }
        'System.IO.InvalidDataException' { return 'a world file is damaged' }
        'System.OutOfMemoryException' { return 'the PC ran out of memory' }
        '' { return $message }
        default { return 'the host program stopped with an unexpected error (the details are in its log; a problem report includes them)' }
    }
}

#endregion

#region Preflight (C11 assignment 6): is this PC ready, in plain words

# The configuration the candidate was tested on and the requirements (kit\compatibility.json).
function Get-CompatibilityBaseline { Get-Content -LiteralPath (Get-KitPath 'kit\compatibility.json') -Raw | ConvertFrom-Json }

# One preflight check. Status: ok (meets the requirement, tested), untested (meets the requirements but this configuration was not tested),
# warning (it may not work well; the start goes on), problem (it cannot work; the start stops). What says what was found; Todo what to do.
function New-Check([string]$Id, [string]$Status, [string]$What, [string[]]$Todo = @(), $Data = $null) {
    [pscustomobject]@{ id = $Id; status = $Status; what = $What; todo = @($Todo); data = $Data }
}

# The kit's folder: extracted (not run from inside the ZIP), not in a cloud-synchronised folder, writable, and short enough for every file.
function Test-KitLocation([string]$Root = (Get-KitRoot), [hashtable]$Env = $null, [int]$LongestRelative = -1) {
    $checks = @()
    $full = [IO.Path]::GetFullPath($Root).TrimEnd('\')
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    if ($full -match '\\Temp\d*_[^\\]+\.zip(\\|$)' -or $full -match '\.zip\\' -or (!(Test-Path -LiteralPath (Join-Path $full 'client\MeitouClient.exe')) -and $full.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase))) {
        return @(New-Check 'kit-extracted' 'problem' "The kit is being run from inside its ZIP file ($full)." @(
            'Right-click the ZIP and choose "Extract All...", extract it to a folder such as C:\Games\Crossroads, then run Play-Crossroads.cmd from the extracted folder.'))
    }
    $checks += New-Check 'kit-extracted' 'ok' "The kit is extracted ($full)."
    $cloudRoots = @()
    foreach ($name in 'OneDrive', 'OneDriveConsumer', 'OneDriveCommercial') {
        $v = if ($Env) { $Env[$name] } else { [Environment]::GetEnvironmentVariable($name) }
        if ($v) { $cloudRoots += [IO.Path]::GetFullPath($v).TrimEnd('\') }
    }
    $cloud = $null
    foreach ($r in $cloudRoots) { if ($full.Equals($r, [StringComparison]::OrdinalIgnoreCase) -or $full.StartsWith($r + '\', [StringComparison]::OrdinalIgnoreCase)) { $cloud = 'OneDrive' } }
    if (!$cloud -and $full -match '\\(OneDrive[^\\]*|Dropbox|Google Drive|My Drive|iCloudDrive|iCloud Drive|Box|Box Sync|MEGA|pCloud Drive)(\\|$)') { $cloud = $Matches[1] }
    if ($cloud) {
        $checks += New-Check 'cloud-folder' 'problem' "The kit is in a folder that $cloud synchronises ($full). Crossroads writes worlds and saves there as you play; a sync program can lock or replace those files mid-write and damage a world." @(
            'Move the whole kit folder to a folder that is not synchronised, for example C:\Games\Crossroads, and start it from there.')
    } else { $checks += New-Check 'cloud-folder' 'ok' 'The kit is not in a cloud-synchronised folder.' }
    $probeDir = Join-Path $full 'state'
    $writable = $true
    try {
        New-Item -ItemType Directory -Path $probeDir -Force -ErrorAction Stop | Out-Null
        $probe = Join-Path $probeDir ('.write-check-' + [guid]::NewGuid().ToString('N'))
        [IO.File]::WriteAllText($probe, 'ok'); Remove-Item -LiteralPath $probe -Force
    } catch { $writable = $false }
    if (!$writable) {
        $checks += New-Check 'kit-writable' 'problem' "Crossroads cannot write in the kit folder ($full): worlds, saves and records are kept there." @(
            'Move the whole kit folder to a folder you own, for example C:\Games\Crossroads (not C:\Program Files), and start it from there.')
    } else { $checks += New-Check 'kit-writable' 'ok' 'The kit folder is writable.' }
    if ($LongestRelative -lt 0) {
        $LongestRelative = 0
        foreach ($f in Get-ChildItem -LiteralPath $full -Recurse -File -Force -ErrorAction SilentlyContinue) { $n = $f.FullName.Length - $full.Length; if ($n -gt $LongestRelative) { $LongestRelative = $n } }
    }
    $longest = $full.Length + $LongestRelative + 40   # room for the deepest folders the game creates as it plays
    $longPaths = $false
    try { $longPaths = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\FileSystem' -Name LongPathsEnabled -ErrorAction Stop).LongPathsEnabled -eq 1 } catch { }
    if ($longest -gt 259 -and !$longPaths) {
        $checks += New-Check 'path-length' 'problem' "The kit folder's path is too long ($($full.Length) characters): some of its files would pass Windows' 260-character limit." @(
            'Move the whole kit folder to a short path, for example C:\Games\Crossroads, and start it from there.')
    } elseif ($longest -gt 259) {
        $checks += New-Check 'path-length' 'ok' "The longest file path will be about $longest characters, over Windows' usual 260-character limit; long paths are enabled on this PC, so that is fine."
    } else { $checks += New-Check 'path-length' 'ok' "Every file path fits Windows' 260-character limit (about $longest characters at most)." }
    $checks
}

# Free space where the kit keeps worlds and saves, and where the game keeps its caches (shaders, navigation meshes).
function Test-DiskSpace([string]$Root = (Get-KitRoot), [long]$KitFreeMb = -1, [long]$CacheFreeMb = -1) {
    $need = (Get-CompatibilityBaseline).requirements.freeDiskMb
    $checks = @()
    foreach ($place in @(@('kit', $Root, $KitFreeMb, $need.kit, $need.kitMinimum), @('cache', (Get-LocalAppData), $CacheFreeMb, $need.cache, $need.cacheMinimum))) {
        $free = $place[2]
        if ($free -lt 0) {
            try { $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot([IO.Path]::GetFullPath($place[1]))); $free = [long]($drive.AvailableFreeSpace / 1MB) } catch { $free = -1 }
        }
        $where = if ($place[0] -eq 'kit') { 'the kit folder''s drive (worlds, saves, records)' } else { 'the drive of your user folder (the game''s caches)' }
        if ($free -lt 0) { $checks += New-Check "disk-$($place[0])" 'untested' "The free space on $where could not be read." }
        elseif ($free -lt $place[4]) { $checks += New-Check "disk-$($place[0])" 'problem' "Only $free MB is free on $where; Crossroads needs at least $($place[4]) MB." @('Free some disk space, then start again.') }
        elseif ($free -lt $place[3]) { $checks += New-Check "disk-$($place[0])" 'warning' "$free MB is free on $where; $($place[3]) MB or more is recommended." @('Free some disk space if you can.') }
        else { $checks += New-Check "disk-$($place[0])" 'ok' "$([math]::Round($free / 1024, 1)) GB free on $where." }
    }
    $checks
}

# Windows: 64-bit Windows 10 22H2 or Windows 11; the tested build is "tested", others "untested".
function Test-WindowsVersion([int]$Build = -1, [string]$Architecture = '', [string]$Name = '') {
    if ($Build -lt 0) {
        $os = Get-CimInstance Win32_OperatingSystem
        $Build = [int]$os.BuildNumber; $Architecture = "$($os.OSArchitecture)"; $Name = "$($os.Caption)"
        try { $Name += ' ' + (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction Stop).DisplayVersion } catch { }
    }
    $baseline = Get-CompatibilityBaseline
    $shown = "$Name (build $Build, $Architecture)"
    if ($Architecture -notmatch '64') { return New-Check 'windows' 'problem' "${shown}: Crossroads needs 64-bit Windows." @('Use a PC with 64-bit Windows 10 or 11.') @{ build = $Build } }
    if ($Build -lt [int]$baseline.requirements.minimumWindowsBuild) { return New-Check 'windows' 'problem' "${shown}: Crossroads needs Windows 10 version 22H2 or Windows 11." @('Update Windows, then start again.') @{ build = $Build } }
    if (@($baseline.tested.windows | Where-Object { $_.build -eq $Build }).Count) { return New-Check 'windows' 'ok' "$shown, the tested Windows build." -Data @{ build = $Build } }
    New-Check 'windows' 'untested' "${shown}: meets the requirements, but this Windows build was not tested with this candidate." -Data @{ build = $Build }
}

# The graphics: the game's own hardware probe (a headless Vulkan device, no window, no game files) also proves the bundled runtime starts.
function Test-Graphics([string]$ClientExe = (Get-KitPath 'client\MeitouClient.exe'), [string]$WorkFolder = (Get-StateFolder)) {
    $baseline = Get-CompatibilityBaseline
    $report = Join-Path $WorkFolder 'hardware-probe.json'
    Remove-Item -LiteralPath $report -ErrorAction SilentlyContinue
    $out = Join-Path $WorkFolder 'hardware-probe.log'
    try {
        $p = Start-Process -FilePath $ClientExe -ArgumentList @('--recommend-preset', (ConvertTo-Arg $report)) -WorkingDirectory $WorkFolder -PassThru -WindowStyle Hidden `
            -RedirectStandardOutput $out -RedirectStandardError ($out + '.err')
        $null = $p.Handle
        if (!$p.WaitForExit(60000)) { try { $p.Kill() } catch { }; throw 'the check did not finish within 60 seconds' }
        $code = $p.ExitCode
    } catch {
        $why = if ("$($_.Exception.Message)" -match 'Application Control|blocked') { 'Windows blocked it (Smart App Control or another application control policy)' }
            elseif ("$($_.Exception.Message)" -match 'cannot find the file|not find the file') { 'the game program was not found in the kit (is the kit complete?)' }
            else { 'Windows could not start it' }
        return New-Check 'graphics' 'problem' "The game program could not start for its graphics check: $why." @(
            'If Windows showed a message about blocking an app (Smart App Control or an antivirus), this PC cannot run this test build; do not change any security setting for it. Send a problem report (Report-Problem.cmd).')
    }
    $errText = (Get-Content -LiteralPath ($out + '.err') -Raw -ErrorAction SilentlyContinue)
    if (!(Test-Path -LiteralPath $report)) {
        $blocked = $errText -match '0x800711C7|Application Control policy has blocked'
        return New-Check 'graphics' 'problem' $(if ($blocked) { 'Windows blocked the game program from starting (Smart App Control or another application control policy).' } else { "The game program stopped during its graphics check (exit code $code)." }) @(
            'Do not change any security setting for this test build. Send a problem report (Report-Problem.cmd) so the Crossroads team can see what happened.')
    }
    $hw = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
    $data = @{ gpu = $hw.gpu; integrated = $hw.integrated; videoMemoryMb = $hw.videoMemoryMb; memoryMb = $hw.memoryMb; cores = $hw.cores; preset = $hw.preset; problem = $hw.problem }
    if ($hw.problem -or !$hw.gpu) {
        return New-Check 'graphics' 'problem' "No usable Vulkan graphics device: $(if ($hw.problem) { $hw.problem } else { 'none was found' })." @(
            'Install the newest driver for your graphics card from its maker (NVIDIA, AMD or Intel), restart the PC, then start again.',
            'Crossroads needs a graphics card with Vulkan support.') $data
    }
    $summary = "$($hw.gpu), $([math]::Round($hw.videoMemoryMb / 1024, 1)) GB video memory, $([math]::Round($hw.memoryMb / 1024, 1)) GB memory, $($hw.cores) threads"
    if ($hw.integrated -or $hw.videoMemoryMb -lt [int]$baseline.requirements.minimumVideoMemoryMb) {
        return New-Check 'graphics' 'warning' "${summary}: an integrated or small graphics device; the game may run slowly." @('Close other programs while playing; lower the graphics settings in the game if needed.') $data
    }
    if (@($baseline.tested.gpus | Where-Object { $_.name -eq $hw.gpu }).Count) { return New-Check 'graphics' 'ok' "$summary (the tested graphics card)." -Data $data }
    New-Check 'graphics' 'untested' "${summary}: Vulkan works; this graphics card was not tested with this candidate." -Data $data
}

# Kenshi's base game data against the tested baseline (multiplayer also needs the host's own data: checked when joining).
function Test-KenshiData([string]$Kenshi) {
    $baseline = Get-CompatibilityBaseline
    $version = ''
    try { $version = (Get-Content -LiteralPath (Join-Path $Kenshi 'currentVersion.txt') -Raw -ErrorAction Stop).Trim() } catch { }
    $mine = Get-KenshiFingerprint $Kenshi
    foreach ($tested in $baseline.tested.kenshi) {
        $diff = @()
        foreach ($name in Get-DataFileNames) {
            $expected = $tested.data.$name
            $actual = $mine | Where-Object { $_.file -eq $name } | Select-Object -First 1
            if (!$actual -or "$($actual.sha256)" -ne "$($expected.sha256)") { $diff += $name }
        }
        if ($diff.Count -eq 0) { return New-Check 'kenshi-data' 'ok' "$(if ($version) { $version } else { 'Kenshi' }): base game data identical to the tested $($tested.name)." -Data @{ version = $version } }
    }
    $named = @($mine | ForEach-Object { $_.file }) -join ', '
    New-Check 'kenshi-data' 'untested' "$(if ($version) { $version } else { 'This Kenshi' }): its base game data ($named) is not the tested Kenshi 1.0.65's. Singleplayer may work; for multiplayer the host and every player need identical data." @(
        'If Kenshi is not up to date, update it (Steam) or install the latest version (GOG), then start again.') @{ version = $version }
}

# Smart App Control, read only. Never changed, never bypassed; "evaluation" may still block an unsigned build.
function Test-SmartAppControl([string]$State = '') {
    if (!$State) { $State = Get-SmartAppControlState }
    switch -Regex ($State) {
        '^Off$' { return New-Check 'smart-app-control' 'ok' 'Smart App Control is off.' -Data @{ state = 'off' } }
        '^On$' { return New-Check 'smart-app-control' 'warning' 'Smart App Control is on. This test build is not code-signed, so Windows may block it from starting.' @(
            'If Windows blocks it, this PC cannot run this test build for now: tell the Crossroads team (Report-Problem.cmd). Do not turn Smart App Control off for it, and do not change any other security setting for this test build.') @{ state = 'on' } }
        '^Evaluation$' { return New-Check 'smart-app-control' 'warning' 'Smart App Control is in evaluation mode. It may decide to block this unsigned test build; that is not guaranteed either way.' @(
            'If Windows blocks it, tell the Crossroads team (Report-Problem.cmd). Do not change any security setting for this test build.') @{ state = 'evaluation' } }
        default { return New-Check 'smart-app-control' 'untested' "Smart App Control's state could not be read ($State)." -Data @{ state = 'unknown' } }
    }
}

# Every check, in order; writes preflight.json beside the session's records. A "problem" means the game cannot start here.
function Invoke-Preflight([string]$Kenshi, [string]$Folder, [switch]$NoProbe) {
    $checks = @()
    $checks += Test-KitLocation
    if (@($checks | Where-Object { $_.status -eq 'problem' }).Count -eq 0) {
        $checks += Test-WindowsVersion
        $checks += Test-DiskSpace
        if ($Kenshi) { $checks += Test-KenshiData $Kenshi }
        $checks += Test-SmartAppControl
        # From inside the running game (Feedback & Support) the graphics probe, which starts the game's client once more, is left out: the game's
        # own report names the GPU it renders with.
        if ($NoProbe) { $checks += New-Check 'graphics' 'untested' 'Not probed: the report was made from inside the running game, whose own diagnostics name the GPU it renders with.' }
        else { $checks += Test-Graphics }
    }
    $result = [ordered]@{ kit = (Get-KitInfo).build; checked = (Get-Date).ToUniversalTime().ToString('o'); checks = $checks
        ready = (@($checks | Where-Object { $_.status -eq 'problem' }).Count -eq 0) }
    if ($Folder) { [IO.File]::WriteAllText((Join-Path $Folder 'preflight.json'), (ConvertTo-Json $result -Depth 6)) }
    [IO.File]::WriteAllText((Join-Path (Get-StateFolder) 'last-preflight.json'), (ConvertTo-Json $result -Depth 6))
    $result
}

function Write-Preflight($Result) {
    foreach ($c in $Result.checks) {
        switch ($c.status) {
            'ok' { Write-Host "   OK        $($c.what)" -ForegroundColor Green }
            'untested' { Write-Host "   UNTESTED  $($c.what)" -ForegroundColor DarkYellow }
            'warning' { Write-Host "   WARNING   $($c.what)" -ForegroundColor Yellow }
            default { Write-Host "   PROBLEM   $($c.what)" -ForegroundColor Red }
        }
        if ($c.status -ne 'ok') { foreach ($t in $c.todo) { Write-Host "             - $t" } }
    }
}

#endregion

#region Preservation (P1/P2 on this PC)

# Every file of the Kenshi installation outside its save folder (path, size, modified time), and the modified times of both save folders.
function Get-PreservationSnapshot([string]$Kenshi) {
    $save = (Join-Path $Kenshi 'save') + '\'
    $files = @{}
    foreach ($f in (Get-ChildItem -LiteralPath $Kenshi -File -Recurse -Force -ErrorAction SilentlyContinue)) {
        if ($f.FullName.StartsWith($save, [StringComparison]::OrdinalIgnoreCase)) { continue }
        $files[$f.FullName.Substring($Kenshi.Length)] = "$($f.Length)|$($f.LastWriteTimeUtc.Ticks)"
    }
    $stamps = @{}
    foreach ($folder in @((Join-Path $Kenshi 'save'), (Join-Path (Get-LocalAppData) 'kenshi\save'))) {
        if (Test-Path -LiteralPath $folder) { $stamps[$folder] = (Get-Item -LiteralPath $folder).LastWriteTimeUtc.Ticks } else { $stamps[$folder] = 'absent' }
    }
    [pscustomobject]@{ Files = $files; Saves = $stamps; Running = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -like 'kenshi*' } | ForEach-Object { $_.ProcessName }) }
}

function Compare-PreservationSnapshot($Before, $After) {
    $changed = @()
    foreach ($k in $Before.Files.Keys) { if (!$After.Files.ContainsKey($k) -or $After.Files[$k] -ne $Before.Files[$k]) { $changed += $k } }
    foreach ($k in $After.Files.Keys) { if (!$Before.Files.ContainsKey($k)) { $changed += $k } }
    $saves = @()
    foreach ($k in $Before.Saves.Keys) { if ("$($After.Saves[$k])" -ne "$($Before.Saves[$k])") { $saves += $k } }
    [pscustomobject]@{ InstallationUnchanged = ($changed.Count -eq 0); FilesChecked = $Before.Files.Count; Changed = @($changed | Select-Object -First 20)
        SaveFoldersUntouched = ($saves.Count -eq 0); SaveFoldersChanged = $saves; OriginalKenshiRunning = @($Before.Running + $After.Running | Select-Object -Unique) }
}

#endregion

Export-ModuleMember -Function *
