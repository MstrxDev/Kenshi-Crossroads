# Kenshi: Crossroads release preparation (Package R): what a kit or a published repository must never carry from the owner's PCs.
# GPL-3.0-or-later. Dot-sourced by kit-check.ps1 (K21); also runs on its own:
#   .\tools\kit-privacy.ps1 -Zip <kit.zip>     every file of a kit, and every file inside the ZIPs it carries (the source archives)
#   .\tools\kit-privacy.ps1 -Repository        before publishing the repository: every file a push would publish (tracked, and new files
#                                              not ignored), every version of every file in the Git history, and the commits' e-mails
#
# Files are read as bytes: as ASCII/UTF-8 text, and program files also as UTF-16 (both alignments: .NET string literals and Windows
# resources are UTF-16). It looks for this PC's user name, PC name, domain and profile folder, the workspace's Git commit e-mail address,
# the names of the networks this PC is connected to and its private addresses, credentials of the kinds a release could leak (GitHub
# tokens, Discord webhooks, private keys, cloud access keys), and Kenshi save files. Every value comes from this PC when the check runs:
# none is written into the repository, and the result names only what kind of thing was found and where, never the value itself.
# -Also adds values that are not this PC's (another PC's name or address), one per line, from a file outside the repository.
param([string]$Zip, [switch]$Repository, [string]$Also, [string]$Workspace = (Split-Path -Parent $PSScriptRoot))

function Get-PrivateIdentifiers([string]$Workspace, [string]$Also) {
    $ids = New-Object System.Collections.Generic.List[object]
    function Add-Id([string]$Label, [string]$Value, [bool]$Word) {
        if ([string]::IsNullOrWhiteSpace($Value) -or $Value.Trim().Length -lt 3) { return }
        $Value = $Value.Trim()
        if (@($ids | Where-Object { $_.Value -eq $Value }).Count) { return }
        $ids.Add([pscustomobject]@{ Label = $Label; Value = $Value; Word = $Word })
    }
    Add-Id 'the user name' $env:USERNAME $true
    Add-Id 'the PC name' $env:COMPUTERNAME $true
    Add-Id 'the user domain' $env:USERDOMAIN $true
    $profileDir = [Environment]::GetFolderPath('UserProfile')
    foreach ($form in @($profileDir, ($profileDir -replace '\\', '/'), ($profileDir -replace '\\', '\\'))) { Add-Id 'the profile folder' $form $false }
    $email = $null
    try { $email = (& git -C $Workspace config user.email 2>$null) } catch { }
    # A GitHub noreply address exists to be published (every public commit shows it); any other commit address is private.
    if ("$email" -notlike '*@users.noreply.github.com') { Add-Id 'the Git commit e-mail address' "$email" $false }
    # The owner's other private values (another PC's address, a personal e-mail address): one per line in build/privacy-also.txt, which
    # build/ keeps out of the repository and out of every kit, or the file given with -Also.
    if (!$Also) { $Also = Join-Path $Workspace 'build/privacy-also.txt'; if (!(Test-Path -LiteralPath $Also)) { $Also = $null } }
    try { foreach ($n in @(Get-NetConnectionProfile -ErrorAction Stop | ForEach-Object Name)) { Add-Id 'a network name of this PC' $n $true } } catch { }
    foreach ($a in @([Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() | ForEach-Object { $_.GetIPProperties().UnicastAddresses } |
            Where-Object { $_.Address.AddressFamily -eq 'InterNetwork' } | ForEach-Object { $_.Address.ToString() })) {
        $o = [Net.IPAddress]::Parse($a).GetAddressBytes()
        if ($o[0] -eq 10 -or ($o[0] -eq 172 -and $o[1] -ge 16 -and $o[1] -le 31) -or ($o[0] -eq 192 -and $o[1] -eq 168)) { Add-Id 'a private address of this PC' $a $true }
    }
    if ($Also) { foreach ($line in @(Get-Content -LiteralPath $Also)) { if ($line -match '^\s*#') { continue }; Add-Id 'a value from the -Also list' $line ($line -notmatch '[\\/@ ]') } }
    $ids
}

function New-PrivacyMatchers([object[]]$Identifiers) {
    $opts = [Text.RegularExpressions.RegexOptions]'IgnoreCase, CultureInvariant'
    $list = New-Object System.Collections.Generic.List[object]
    foreach ($id in $Identifiers) {
        $core = [regex]::Escape($id.Value)
        $p = if ($id.Value -match '^\d{1,3}(\.\d{1,3}){3}$') { '(?<![0-9.])' + $core + '(?![0-9])' }      # another digit or dot: another address
             elseif ($id.Word) { '(?<![A-Za-z0-9])' + $core + '(?![A-Za-z0-9])' } else { $core }
        $list.Add([pscustomobject]@{ Label = $id.Label; Rx = [regex]::new($p, $opts) })
    }
    foreach ($s in @(
            @{ Label = 'a GitHub token'; Rx = '\b(gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{40,})' },
            @{ Label = 'a Discord webhook'; Rx = 'discord(app)?\.com/api/webhooks/\d{5,}/[A-Za-z0-9_-]{20,}' },
            @{ Label = 'a private key'; Rx = '-----BEGIN (RSA |EC |DSA |OPENSSH |ENCRYPTED )?PRIVATE KEY-----' },
            @{ Label = 'a cloud access key'; Rx = '\b(AKIA|ASIA)[0-9A-Z]{16}\b' })) {
        $list.Add([pscustomobject]@{ Label = $s.Label; Rx = [regex]::new($s.Rx, [Text.RegularExpressions.RegexOptions]::CultureInvariant) })
    }
    $list
}

$script:PrivacyLatin1 = [Text.Encoding]::GetEncoding(28591)
$script:SaveFileRx = '(?i)(^|/)save/[^/]+/(quick\.save|[^/]+\.platoon)$|(?i)\.save$'

# The kinds of private data in a file's bytes (its name decides whether it is also read as UTF-16).
function Test-PrivacyBytes([object[]]$Matchers, [byte[]]$Bytes, [string]$Name) {
    $texts = @($script:PrivacyLatin1.GetString($Bytes))
    if ($Name -match '(?i)\.(dll|exe|sys|mui|bin|res|pdb)$') {
        $texts += [Text.Encoding]::Unicode.GetString($Bytes)
        if ($Bytes.Length -gt 1) { $texts += [Text.Encoding]::Unicode.GetString($Bytes, 1, $Bytes.Length - 1) }
    }
    @(foreach ($m in $Matchers) { foreach ($t in $texts) { if ($m.Rx.IsMatch($t)) { $m.Label; break } } })
}

function Find-KitPersonalData {
    param([Parameter(Mandatory)][string]$Zip, [Parameter(Mandatory)][object[]]$Identifiers)
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $matchers = New-PrivacyMatchers $Identifiers
    $found = New-Object System.Collections.Generic.List[string]
    $stats = @{ files = 0; bytes = [long]0 }
    function Test-Archive([IO.Compression.ZipArchive]$Archive, [string]$Prefix) {
        foreach ($e in $Archive.Entries) {
            if ($e.FullName.EndsWith('/')) { continue }
            $where = $Prefix + $e.FullName
            if ($e.FullName -match $script:SaveFileRx) { $found.Add("a Kenshi save file: $where") }
            $ms = New-Object IO.MemoryStream
            $s = $e.Open(); try { $s.CopyTo($ms) } finally { $s.Dispose() }
            $bytes = $ms.ToArray()
            if ($e.FullName -match '(?i)\.zip$') {
                $inner = New-Object IO.Compression.ZipArchive((New-Object IO.MemoryStream(, $bytes)), [IO.Compression.ZipArchiveMode]::Read)
                try { Test-Archive $inner ($where + '!/') } finally { $inner.Dispose() }
            } else {
                $stats.files++; $stats.bytes += $bytes.Length
                foreach ($label in (Test-PrivacyBytes $matchers $bytes $e.FullName)) { $found.Add("$label in $where") }
            }
        }
    }
    $archive = [IO.Compression.ZipFile]::OpenRead($Zip)
    try { Test-Archive $archive '' } finally { $archive.Dispose() }
    [pscustomobject]@{ Found = @($found | Select-Object -Unique); Files = $stats.files; Bytes = $stats.bytes; Identifiers = @($Identifiers | ForEach-Object Label) }
}

function Invoke-GitText([string]$Workspace, [string[]]$GitArgs) {
    $psi = New-Object Diagnostics.ProcessStartInfo 'git'
    $psi.Arguments = (@('-C', "`"$Workspace`"") + $GitArgs) -join ' '
    $psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $p = [Diagnostics.Process]::Start($psi)
    $err = $p.StandardError.ReadToEndAsync()
    $text = $p.StandardOutput.ReadToEnd(); $p.WaitForExit()
    if ($p.ExitCode -ne 0) { throw "git $($GitArgs -join ' ') failed: $($err.Result)" }
    $text
}

function Find-RepositoryPersonalData {
    param([Parameter(Mandatory)][string]$Workspace, [Parameter(Mandatory)][object[]]$Identifiers)
    $matchers = New-PrivacyMatchers $Identifiers
    # 1. What a push of the current tree would publish: tracked files and new files that are not ignored.
    $tree = New-Object System.Collections.Generic.List[string]
    $files = @((Invoke-GitText $Workspace @('ls-files', '--cached', '--others', '--exclude-standard', '-z')) -split "`0" | Where-Object { $_ })
    foreach ($f in $files) {
        $full = Join-Path $Workspace $f
        if (!(Test-Path -LiteralPath $full -PathType Leaf)) { continue }
        if ($f -match $script:SaveFileRx) { $tree.Add("a Kenshi save file: $f") }
        foreach ($label in (Test-PrivacyBytes $matchers ([IO.File]::ReadAllBytes($full)) $f)) { $tree.Add("$label in $f") }
    }
    # 2. Every version of every file in the history, and every commit message: the full patch of every commit on every branch, as text.
    $history = @{}
    $log = Invoke-GitText $Workspace @('log', '--all', '-p', '--text', '--no-ext-diff', '--no-color', '--format=format:@@CROSSROADS-COMMIT@@%h%n%B')
    foreach ($chunk in ($log -split '@@CROSSROADS-COMMIT@@' | Where-Object { $_ })) {
        $nl = $chunk.IndexOfAny([char[]]"`r`n")
        $commit = $(if ($nl -lt 0) { $chunk } else { $chunk.Substring(0, $nl) }).Trim()
        foreach ($m in $matchers) { if ($m.Rx.IsMatch($chunk)) { if (!$history.ContainsKey($m.Label)) { $history[$m.Label] = New-Object System.Collections.Generic.List[string] }; $history[$m.Label].Add($commit) } }
    }
    # 3. The commits themselves: author and committer e-mail addresses and names.
    $meta = @((Invoke-GitText $Workspace @('log', '--all', '--format=%ae%x09%ce')) -split "`n" | Where-Object { $_ })
    $other = @($meta | Where-Object { @($_ -split "`t" | Where-Object { $_ -and $_ -notlike '*@users.noreply.github.com' }).Count }).Count
    [pscustomobject]@{ Tree = @($tree | Select-Object -Unique); TreeFiles = $files.Count; History = $history; Commits = $meta.Count
        CommitsWithOtherEmail = $other; Identifiers = @($Identifiers | ForEach-Object Label) }
}

if ($Zip -or $Repository) {
    $ids = @(Get-PrivateIdentifiers $Workspace $Also)
    $watch = [Diagnostics.Stopwatch]::StartNew()
    "Looking for: $(($ids | ForEach-Object Label | Select-Object -Unique) -join ', '), credentials and Kenshi saves."
    if ($Zip) {
        $r = Find-KitPersonalData -Zip $Zip -Identifiers $ids
        "Kit: $($r.Files) files ($([math]::Round($r.Bytes / 1MB)) MB) read in $([math]::Round($watch.Elapsed.TotalSeconds)) s."
        if ($r.Found.Count) { "FOUND $($r.Found.Count):"; $r.Found } else { 'Nothing found.' }
        if ($r.Found.Count) { exit 1 }
    } else {
        $r = Find-RepositoryPersonalData -Workspace $Workspace -Identifiers $ids
        "Current files ($($r.TreeFiles), what a push would publish): $(if ($r.Tree.Count) { "FOUND $($r.Tree.Count):" } else { 'nothing found.' })"
        $r.Tree
        "History ($($r.Commits) commits, every version of every file): $(if ($r.History.Count) { 'FOUND:' } else { 'nothing found.' })"
        foreach ($k in $r.History.Keys) { "  $k in $($r.History[$k].Count) commits: $($r.History[$k] -join ' ')" }
        "Commit records: $($r.Commits - $r.CommitsWithOtherEmail) of $($r.Commits) commits use only GitHub noreply addresses; $($r.CommitsWithOtherEmail) carry another e-mail address."
        if ($r.Tree.Count -or $r.History.Count -or $r.CommitsWithOtherEmail) { exit 1 }
    }
}
