# Kenshi: Crossroads C11 assignment 6: a problem report for the Crossroads team. GPL-3.0-or-later.
# Started by Report-Problem.cmd, or offered by Play-Crossroads.cmd after a failure. Works without the game starting. Collects only what helps
# diagnose a problem: the kit's build, this PC's readiness check (Windows, disk, Kenshi data, Smart App Control, graphics), the graphics driver,
# the latest game sessions' records and the latest host logs. Never: saves, screenshots, Kenshi's files or other files. Invitation codes, session
# identifiers, other secrets, your user name, PC name, personal folder paths and private network addresses are replaced before anything is
# saved. You see the list of files before the report is saved; nothing is ever sent anywhere: you decide whether to share the ZIP.
# Options: -Session <run folder> (the session to start with), -Sessions <n> (default 5), -Yes (save without asking), -NoOpen, -OutFolder.
# Release preparation (the game's Feedback & Support, ReplicaFeedback.cs): -Attach <folder> adds the player's report from the game (its text files
# with the same removals; a screenshot or a save only as the player ticked them in the game), -SkipProbe leaves out the graphics probe (the
# game is running and names its GPU itself), -ResultFile <file> writes what was saved (the ZIP, the shareable text, the files) for the game.
param([string]$Session, [int]$Sessions = 5, [switch]$Yes, [switch]$NoOpen, [string]$OutFolder, [switch]$NoPause, [string]$Kenshi, [string]$Attach,
    [switch]$SkipProbe, [string]$ResultFile)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Crossroads.Kit.psm1') -Force
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$code = 0
try {
    $kit = Get-KitInfo
    $Host.UI.RawUI.WindowTitle = 'Kenshi: Crossroads - problem report'
    Write-Host "Kenshi: Crossroads problem report   (kit $($kit.build))"
    Write-Note 'This makes a ZIP file for the Crossroads team. Nothing is sent anywhere: you decide whether to share it.'
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $reports = if ($OutFolder) { $OutFolder } else { Get-KitPath 'reports' }
    $stage = Join-Path $reports "crossroads-problem-report-$stamp"
    New-Item -ItemType Directory -Path $stage -Force | Out-Null

    # --- what is replaced, and with what (longest first, so a profile path goes before the user name inside it)
    $replace = New-Object System.Collections.Generic.List[object]
    function Add-Replacement([string]$Text, [string]$With) { if ($Text -and $Text.Length -ge 3) { $replace.Add(@($Text, $With)) } }
    $profilePath = [Environment]::GetFolderPath('UserProfile')
    Add-Replacement (Get-KitRoot) '<kit>'
    Add-Replacement $profilePath '%USERPROFILE%'
    Add-Replacement ([Environment]::GetFolderPath('LocalApplicationData')) '%LOCALAPPDATA%'
    Add-Replacement $env:USERNAME '<user>'
    Add-Replacement $env:COMPUTERNAME '<pc>'
    Add-Replacement $env:USERDOMAIN '<domain>'
    $pairs = @($replace | Sort-Object { $_[0].Length } -Descending)
    $script:addresses = @{}
    $script:counts = [ordered]@{ invitationCodes = 0; secrets = 0; sessions = 0; personal = 0; addresses = 0 }

    function Protect-Text([string]$Text) {
        if (!$Text) { return $Text }
        $t = $Text
        $n = ([regex]::Matches($t, 'CRX1\.[A-Za-z0-9_\-]{4,}')).Count
        if ($n) { $script:counts.invitationCodes += $n; $t = [regex]::Replace($t, 'CRX1\.[A-Za-z0-9_\-]{4,}', 'CRX1.<invitation-code-removed>') }
        # JSON or key=value secrets: invitation codes, join codes, tokens, passwords
        $keys = '(?:code|joinCode|join_code|invite|inviteB|invitation|token|accessToken|password|passwd|secret|apiKey|api_key)'
        $rx = '("' + $keys + '"\s*:\s*")[^"]*(")'
        $n = ([regex]::Matches($t, $rx, 'IgnoreCase')).Count
        if ($n) { $script:counts.secrets += $n; $t = [regex]::Replace($t, $rx, '$1<removed>$2', 'IgnoreCase') }
        $rx = '(\b' + $keys + '\s*[=:]\s*)(?!<removed>)[^\s;,"''&]+'
        $n = ([regex]::Matches($t, $rx, 'IgnoreCase')).Count
        if ($n) { $script:counts.secrets += $n; $t = [regex]::Replace($t, $rx, '$1<removed>', 'IgnoreCase') }
        # session identifiers (they let a connection read a world's live state)
        $g = '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}'
        # (each pattern in parentheses: in PowerShell the comma binds tighter than +)
        foreach ($rx in @(('("(?:session|sessionId)"\s*:\s*")' + $g), ('("session"\s*:\s*\{[^{}]*?"Id"\s*:\s*")' + $g), ('(--session\s+)' + $g), ('(\bsession[ =:]+)' + $g))) {
            $n = ([regex]::Matches($t, $rx, 'IgnoreCase')).Count
            if ($n) { $script:counts.sessions += $n; $t = [regex]::Replace($t, $rx, '$1<session-removed>', 'IgnoreCase') }
        }
        # your user name, PC name and personal folders (as written, JSON-escaped, or with forward slashes)
        foreach ($p in $pairs) {
            foreach ($form in @($p[0], $p[0].Replace('\', '\\'), $p[0].Replace('\', '/'))) {
                $rx = [regex]::Escape($form)
                if ($form -eq $env:USERNAME -or $form -eq $env:COMPUTERNAME -or $form -eq $env:USERDOMAIN) { $rx = '(?<![A-Za-z0-9])' + $rx + '(?![A-Za-z0-9])' }
                $n = ([regex]::Matches($t, $rx, 'IgnoreCase')).Count
                if ($n) { $script:counts.personal += $n; $t = [regex]::Replace($t, $rx, $p[1].Replace('$', '$$'), 'IgnoreCase') }
            }
        }
        # private network addresses: each replaced by a stable name (the same address is the same name across the report); loopback is kept
        $rx = '(?<![\d.])(10\.\d{1,3}\.\d{1,3}\.\d{1,3}|172\.(?:1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}|192\.168\.\d{1,3}\.\d{1,3}|169\.254\.\d{1,3}\.\d{1,3})(?![\d.])'
        $t = [regex]::Replace($t, $rx, {
            param($m)
            $script:counts.addresses++
            if (!$script:addresses.ContainsKey($m.Value)) { $script:addresses[$m.Value] = '<lan-address-' + ($script:addresses.Count + 1) + '>' }
            $script:addresses[$m.Value]
        })
        $t
    }

    $files = New-Object System.Collections.Generic.List[object]
    function Add-ReportText([string]$Name, [string]$Text, [string]$Note) {
        $target = Join-Path $stage $Name
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        [IO.File]::WriteAllText($target, (Protect-Text $Text), (New-Object Text.UTF8Encoding($false)))
        $files.Add([pscustomobject]@{ file = $Name; bytes = (Get-Item -LiteralPath $target).Length; what = $Note })
    }
    function Add-ReportFile([string]$Source, [string]$Name, [string]$Note, [int]$TailLines = 4000) {
        if (!(Test-Path -LiteralPath $Source -PathType Leaf)) { return }
        $info = Get-Item -LiteralPath $Source
        if ($info.Extension -match '^\.(png|jpe?g|bmp|tga|dds|save|platoon|zone|q3|q4|zip|exe|dll)$') { return }   # never images, saves, worlds or programs
        $lines = @()
        try { $s = [IO.File]::Open($Source, 'Open', 'Read', 'ReadWrite'); $r = New-Object IO.StreamReader($s); $all = $r.ReadToEnd(); $r.Dispose() } catch { return }
        $lines = $all -split "`r?`n"
        $cut = ''
        if ($lines.Count -gt $TailLines) { $cut = " (last $TailLines of $($lines.Count) lines)"; $lines = $lines[($lines.Count - $TailLines)..($lines.Count - 1)] }
        Add-ReportText $Name ($lines -join "`n") ($Note + $cut)
    }

    # --- 1. the kit and this PC
    Write-Step 'Collecting (read only)'
    $kitJson = Get-KitPath 'kit\kit.json'
    if (Test-Path -LiteralPath $kitJson) { Add-ReportText 'kit.json' (Get-Content -LiteralPath $kitJson -Raw) 'the kit''s build, engine pin and runtime' }
    else { Add-ReportText 'kit.json' (ConvertTo-Json $kit) 'a workspace (development) build: no kit' }
    $kenshiFolder = $null
    try {
        if ($Kenshi) { $kenshiFolder = $Kenshi } else { $found = @(Find-KenshiFolders); if ($found.Count) { $kenshiFolder = $found[0] } }
    } catch { }
    try {
        $pre = Invoke-Preflight $kenshiFolder $null -NoProbe:$SkipProbe
        Add-ReportText 'preflight.json' (ConvertTo-Json $pre -Depth 6) 'this PC''s readiness check, made now'
    } catch { Add-ReportText 'preflight-error.txt' ("The readiness check failed: " + $_.Exception.Message) 'the readiness check''s failure' }
    Add-ReportFile (Join-Path (Get-StateFolder) 'hardware-probe.json') 'hardware-probe.json' 'the game''s own graphics probe (GPU, video memory, memory, cores)'
    try {
        $gpus = @(Get-CimInstance Win32_VideoController | ForEach-Object { [ordered]@{ name = $_.Name; driver = $_.DriverVersion; driverDate = "$($_.DriverDate)"; videoMode = $_.VideoModeDescription } })
        $os = Get-CimInstance Win32_OperatingSystem
        $cpu = @(Get-CimInstance Win32_Processor | ForEach-Object { $_.Name.Trim() }) -join '; '
        $display = ''
        try { $display = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction Stop).DisplayVersion } catch { }
        $system = [ordered]@{ windows = "$($os.Caption) $display"; build = $os.BuildNumber; architecture = $os.OSArchitecture; memoryMb = [math]::Round($os.TotalVisibleMemorySize / 1024)
            cpu = $cpu; gpus = $gpus; smartAppControl = (Get-SmartAppControlState); kenshiVersion = $(if ($kenshiFolder) { try { (Get-Content -LiteralPath (Join-Path $kenshiFolder 'currentVersion.txt') -Raw).Trim() } catch { '' } } else { 'not found' }) }
        Add-ReportText 'system.json' (ConvertTo-Json $system -Depth 5) 'Windows, processor, memory, graphics drivers, Smart App Control, Kenshi version'
    } catch { }

    # --- 2. the latest game sessions (records only: never saves or screenshots)
    $runs = @()
    if ($Session -and (Test-Path -LiteralPath $Session)) { $runs += Get-Item -LiteralPath $Session }
    $runRoot = Get-KitPath 'runs'
    if (Test-Path -LiteralPath $runRoot) { $runs += @(Get-ChildItem -LiteralPath $runRoot -Directory | Sort-Object Name -Descending | Select-Object -First $Sessions) }
    $runs = @($runs | Sort-Object FullName -Unique | Sort-Object Name -Descending | Select-Object -First ([Math]::Max(1, $Sessions)))
    foreach ($r in $runs) {
        foreach ($f in 'summary.json', 'preflight.json', 'client.jsonl', 'game-output.log', 'client.err', 'code-integrity-events.json', 'join.log', 'host.log') {
            Add-ReportFile (Join-Path $r.FullName $f) ("sessions/$($r.Name)/$f") "game session $($r.Name)"
        }
    }

    # --- 3. hosted worlds: the latest host and genesis logs, the worlds' labels and configurations (their invitation codes removed)
    $logs = Get-KitPath 'data\logs'
    if (Test-Path -LiteralPath $logs) {
        foreach ($f in @(Get-ChildItem -LiteralPath $logs -File | Where-Object { $_.Extension -in '.log', '.err' } | Sort-Object LastWriteTime -Descending | Select-Object -First 12)) {
            Add-ReportFile $f.FullName ("host-logs/$($f.Name)") 'a host or world-creation log'
        }
    }
    $instances = Get-KitPath 'data\instances'
    if (Test-Path -LiteralPath $instances) {
        foreach ($f in @(Get-ChildItem -LiteralPath $instances -File -Filter '*.json' | Sort-Object LastWriteTime -Descending | Select-Object -First 12)) {
            Add-ReportFile $f.FullName ("worlds/$($f.Name)") 'a world''s label or configuration (invitation codes removed)'
        }
    }
    foreach ($f in 'install.json', 'last-preflight.json') { Add-ReportFile (Join-Path (Get-StateFolder) $f) ("kit-state/$f") 'the kit''s own records' }

    # --- 3b. the player's report from the game (Feedback & Support): its words and diagnostics with the same removals; a screenshot or a save
    # only when the player ticked them (copied as they are: they are what the player chose to show)
    $summaryText = ''
    $attached = @()
    if ($Attach -and (Test-Path -LiteralPath $Attach -PathType Container)) {
        foreach ($f in @(Get-ChildItem -LiteralPath $Attach -File | Sort-Object Name)) {
            if ($f.Extension -in '.md', '.json', '.txt', '.jsonl', '.log') {
                Add-ReportFile $f.FullName ("player/$($f.Name)") 'from the game''s Feedback & Support form' 6000
                if ($f.Name -eq 'report.md') { $summaryText = [IO.File]::ReadAllText((Join-Path $stage 'player/report.md')) }
            } elseif ($f.Name -eq 'screenshot.png') {
                $target = Join-Path $stage 'player/screenshot.png'
                New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
                Copy-Item -LiteralPath $f.FullName -Destination $target
                $files.Add([pscustomobject]@{ file = 'player/screenshot.png'; bytes = $f.Length; what = 'the screenshot the player chose to attach (the game without its menus)' })
            }
            $attached += $f.Name
        }
        $saveFolder = Join-Path $Attach 'save'
        if (Test-Path -LiteralPath $saveFolder -PathType Container) {
            foreach ($f in @(Get-ChildItem -LiteralPath $saveFolder -Recurse -File)) {
                $rel = $f.FullName.Substring($saveFolder.Length + 1).Replace('\', '/')
                $target = Join-Path $stage ("player/save/" + $rel)
                New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
                Copy-Item -LiteralPath $f.FullName -Destination $target
            }
            $saveBytes = (@(Get-ChildItem -LiteralPath (Join-Path $stage 'player/save') -Recurse -File) | Measure-Object Length -Sum).Sum
            $files.Add([pscustomobject]@{ file = 'player/save/'; bytes = [long]$saveBytes; what = 'a copy of the player''s singleplayer game, saved when the report was made (the player ticked it)' })
            $attached += 'save'
        }
    }

    # --- 4. the summary, then review
    $summary = [ordered]@{ report = 'Kenshi: Crossroads problem report'; kit = $kit.build; made = (Get-Date).ToUniversalTime().ToString('o'); sessions = @($runs | ForEach-Object { $_.Name })
        fromGame = [bool]$Attach; attached = $attached; removed = $script:counts; files = $files
        never = 'Kenshi''s own files and other files; saves and screenshots only when the player attached them in the game; nothing was sent anywhere' }
    Add-ReportText 'report.json' (ConvertTo-Json $summary -Depth 5) 'what this report holds and what was removed'

    Write-Step 'What the report holds'
    foreach ($f in $files) { Write-Host ("   {0,-58} {1,8} bytes  {2}" -f $f.file, $f.bytes, $f.what) }
    Write-Host ''
    Write-Note ("Removed: {0} invitation code(s), {1} other secret(s), {2} session identifier(s), {3} personal name(s) or folder path(s), {4} network address(es)." -f `
        $script:counts.invitationCodes, $script:counts.secrets, $script:counts.sessions, $script:counts.personal, $script:counts.addresses)
    Write-Note "You can open and read every file before saving: $stage"
    $save = $true
    if (!$Yes) {
        if (!$NoOpen) { try { Start-Process explorer.exe -ArgumentList (ConvertTo-Arg $stage) } catch { } }
        $answer = Read-Host '       Save this report as a ZIP file? (Y = yes, N = no, the files are deleted)'
        $save = ($answer -eq '' -or $answer -match '^[YyJj]')
    }
    if (!$save) { Remove-Item -LiteralPath $stage -Recurse -Force; Write-Note 'The report was not saved, and its files were deleted.'; exit 0 }
    $zip = "$stage.zip"
    # Entries named with forward slashes (Windows PowerShell's CreateFromDirectory writes backslashes, which other tools misread).
    $archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($f in Get-ChildItem -LiteralPath $stage -Recurse -File) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $f.FullName, $f.FullName.Substring($stage.Length + 1).Replace('\', '/'), [IO.Compression.CompressionLevel]::Optimal)
        }
    } finally { $archive.Dispose() }
    Remove-Item -LiteralPath $stage -Recurse -Force
    Write-Ok "Saved: $zip"
    Write-Note 'Send this file to the Crossroads team only if you want to. Nothing was sent anywhere.'
    if ($ResultFile) {
        $result = [ordered]@{ zip = $zip; summary = $summaryText; files = $files; removed = $script:counts }
        [IO.File]::WriteAllText($ResultFile, (ConvertTo-Json $result -Depth 5), (New-Object Text.UTF8Encoding($false)))
    }
    if (!$Yes -and !$NoOpen) { try { Start-Process explorer.exe -ArgumentList ('/select,' + (ConvertTo-Arg $zip)) } catch { } }
    [IO.File]::WriteAllText((Join-Path $reports 'last-report.txt'), $zip)
} catch {
    Write-Problem $_.Exception
    $code = 1
} finally {
    if (!$NoPause -and !$Yes) { Write-Host ''; Read-Host 'Press Enter to close this window' | Out-Null }
}
exit $code
