# Kenshi: Crossroads C11 assignment 2: offline checks of the private LAN kit (Stage A). GPL-3.0-or-later.
# Extracts the latest kit ZIP (or -Zip) into disposable folders under build/play/kit-check and checks it without Kenshi, a host or a game:
# contents and notices, the launcher's checks (Kenshi folder, data fingerprint, invitations, network failures, plain outcome messages), the
# host and join scripts' failure paths, and install/uninstall against a disposable per-user folder. It never opens the Kenshi installation:
# a small fake one is made for it. Writes build/play/e2e/<run>-kit-check/report.json.
param([string]$Zip)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$workspace = Split-Path -Parent $PSScriptRoot
$pinFile = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'meitou-pin.json') -Raw | ConvertFrom-Json   # the engine pin the kit must carry
$play = Join-Path $workspace 'build/play'
if (!$Zip) { $Zip = (Get-Content -LiteralPath (Join-Path $play 'kits/latest.txt') -Raw).Trim() }
$run = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss') + '-kit-check'
$out = Join-Path $play "e2e/$run"
$scratch = Join-Path $play "kit-check/$run"
New-Item -ItemType Directory -Path $out, $scratch -Force | Out-Null
$checks = New-Object System.Collections.ArrayList
$failed = 0
function Check([string]$Id, [bool]$Ok, [string]$Detail) {
    if (!$Ok) { $script:failed++ }
    [void]$script:checks.Add([ordered]@{ id = $Id; ok = $Ok; detail = $Detail })
    Write-Host ("{0} {1}: {2}" -f $(if ($Ok) { 'PASS' } else { 'FAIL' }), $Id, $Detail)
}
function Extract([string]$Into) {
    New-Item -ItemType Directory -Path $Into -Force | Out-Null
    [IO.Compression.ZipFile]::ExtractToDirectory($Zip, $Into)
    (Get-ChildItem -LiteralPath $Into -Directory | Select-Object -First 1).FullName
}
# A small stand-in for a Kenshi installation: the executable name and the four base game files (made-up bytes), and a save folder.
function New-FakeKenshi([string]$Path, [string]$Rebirth = 'rebirth') {
    New-Item -ItemType Directory -Path (Join-Path $Path 'data'), (Join-Path $Path 'save') -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $Path 'kenshi_GOG_x64.exe'), 'not a program')
    foreach ($f in @('gamedata.base', 'Newwworld.mod', 'Dialogue.mod')) { [IO.File]::WriteAllText((Join-Path $Path "data\$f"), "fake $f") }
    [IO.File]::WriteAllText((Join-Path $Path 'data\rebirth.mod'), "fake $Rebirth")
    $Path
}
function Invoke-Script([string]$Script, [string[]]$Arguments) {
    $o = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $Script @Arguments 2>&1 | Out-String
    [pscustomobject]@{ Code = $LASTEXITCODE; Text = $o }
}

try {
    # ---- K1: the ZIP and its contents ----
    $recorded = ((Get-Content -LiteralPath "$Zip.sha256" -Raw).Trim() -split '\s+')[0]
    $actual = (Get-FileHash -LiteralPath $Zip -Algorithm SHA256).Hash
    $kit = Extract (Join-Path $scratch 'a')
    $info = Get-Content -LiteralPath (Join-Path $kit 'kit\kit.json') -Raw | ConvertFrom-Json
    $required = @('Host-World.cmd', 'Join-Game.cmd', 'Uninstall.cmd', 'START-HERE.md', 'LICENSE', 'MEITOU-LICENSE-EXCEPTION.md', 'MEITOU-MODIFICATIONS.md', 'licenses\ARTWORK-LICENSE.md',
        'host\Crossroads.World.exe', 'host\LICENSE.TXT', 'host\THIRD-PARTY-NOTICES.TXT', 'client\MeitouClient.exe', 'client\LICENSE.TXT', 'client\THIRD-PARTY-NOTICES.TXT',
        'licenses\README.md', 'licenses\packages.json', 'licenses\binaries.json', 'licenses\native\GLFW-LICENSE.md', 'licenses\native\OPENAL-COPYING.txt',
        "licenses\MEITOU-$($pinFile.tag)-THIRD_PARTY_NOTICES.md", 'source\crossroads-source.zip', 'source\README.md',
        # C11 assignment 5: the ordinary entry point, the main menu's artwork and typeface with its licence
        'Play-Crossroads.cmd', 'kit\Play.ps1', 'client\crossroads\menu\crossroads-background.png', 'client\crossroads\menu\crossroads-background-native.png',
        'client\crossroads\menu\crossroads-logo.png', 'client\crossroads\menu\crossroads-selection.png', 'client\crossroads\fonts\Cinzel-VariableFont_wght.ttf',
        'client\crossroads\fonts\OFL.txt', 'licenses\fonts\Cinzel-OFL.txt',
        # C11 assignment 6: the problem report, the compatibility baseline, the native libraries' source
        'Report-Problem.cmd', 'kit\Report-Problem.ps1', 'kit\compatibility.json', 'source\native-sources.zip', 'client\freetype.dll', 'client\soft_oal.dll', 'client\glfw3.dll', 'client\shaderc_shared.dll')
    $missing = @($required | Where-Object { !(Test-Path -LiteralPath (Join-Path $kit $_)) })
    Check 'K1 the ZIP matches its recorded hash and holds the programs, launchers, guide and notices' ($recorded -eq $actual -and $missing.Count -eq 0 -and $info.meitou.commit -eq $pinFile.commit) `
        "SHA-256 $actual ($(if ($recorded -eq $actual) { 'matches' } else { 'DIFFERS from ' + $recorded })); build $($info.build), Meitou $($info.meitou.tag) $($info.meitou.commit); missing: $(if ($missing) { $missing -join ', ' } else { 'none' })"

    $kenshiLike = @(Get-ChildItem -LiteralPath $kit -Recurse -File | Where-Object { $_.Extension -in @('.mod', '.base', '.mesh', '.skeleton', '.anim', '.wem', '.bnk', '.pck', '.fcs', '.layout', '.imageset', '.dds') })
    $binaries = Get-Content -LiteralPath (Join-Path $kit 'licenses\binaries.json') -Raw | ConvertFrom-Json
    $unknown = @($binaries | Where-Object { -not $_.Managed -and -not $_.NativeOrigin })
    $unsigned = @($binaries | Where-Object { $_.Authenticode -ne 'Valid' })
    # C11 A6 (shaderc since release preparation): the four native libraries Crossroads builds from pinned source are exactly the verified ones, and recorded as such.
    $nativePins = Get-Content -LiteralPath (Join-Path $workspace 'tools\native\native-pins.json') -Raw | ConvertFrom-Json
    $builtOk = @(foreach ($n in 'freetype.dll', 'soft_oal.dll', 'glfw3.dll', 'shaderc_shared.dll') {
        $b = $binaries | Where-Object { $_.File -eq "client/$n" } | Select-Object -First 1
        if ($b -and $b.SHA256 -eq $nativePins.outputs.$n.sha256 -and "$($b.NativeOrigin)" -like 'built from source*') { $n } })
    Check 'K2 no Kenshi game file in the kit; every native binary traced to a package, the .NET apphost, or Crossroads'' own build from pinned source (FreeType, OpenAL Soft, GLFW, shaderc: the verified hashes)' ($kenshiLike.Count -eq 0 -and $unknown.Count -eq 0 -and $builtOk.Count -eq 4) `
        "$($binaries.Count) EXE/DLL files; Kenshi-type files: $($kenshiLike.Count); native files of unknown origin: $($unknown.Count); built from pinned source with the verified hash: $($builtOk -join ', '); without a valid Authenticode signature: $($unsigned.Count) ($(($unsigned | Where-Object { $_.File -like 'client/*' }).Count) in client/)"

    # C11 A6: what each native binary needs from Windows, read from its own import table: nothing from the Visual C++ redistributable.
    function Get-PeImports([string]$Path) {
        $b = [IO.File]::ReadAllBytes($Path)
        $pe = [BitConverter]::ToInt32($b, 0x3C)
        if ([BitConverter]::ToUInt32($b, $pe) -ne 0x4550) { return @() }
        $sections = [BitConverter]::ToUInt16($b, $pe + 6); $optSize = [BitConverter]::ToUInt16($b, $pe + 20); $opt = $pe + 24
        $magic = [BitConverter]::ToUInt16($b, $opt); $dirs = if ($magic -eq 0x20B) { $opt + 112 } else { $opt + 96 }
        $importRva = [BitConverter]::ToUInt32($b, $dirs + 8)
        if ($importRva -eq 0) { return @() }
        $table = $opt + $optSize
        $toOffset = { param($rva) for ($s = 0; $s -lt $sections; $s++) { $h = $table + 40 * $s; $va = [BitConverter]::ToUInt32($b, $h + 12); $size = [Math]::Max([BitConverter]::ToUInt32($b, $h + 8), [BitConverter]::ToUInt32($b, $h + 16)); if ($rva -ge $va -and $rva -lt $va + $size) { return $rva - $va + [BitConverter]::ToUInt32($b, $h + 20) } }; -1 }
        $names = @(); $d = & $toOffset $importRva
        while ($d -ge 0 -and $d + 20 -le $b.Length) {
            $nameRva = [BitConverter]::ToUInt32($b, $d + 12)
            if ($nameRva -eq 0) { break }
            $o = & $toOffset $nameRva; $e = $o; while ($e -lt $b.Length -and $b[$e] -ne 0) { $e++ }
            $names += [Text.Encoding]::ASCII.GetString($b, $o, $e - $o); $d += 20
        }
        $names
    }
    $vcrt = @(); $readCount = 0
    foreach ($b in @($binaries | Where-Object { -not $_.Managed })) {
        $imports = @(Get-PeImports (Join-Path $kit $b.File)); $readCount++
        foreach ($i in $imports) { if ($i -match '^(VCRUNTIME|MSVCP|MSVCR|CONCRT|VCOMP)\d') { $vcrt += "$($b.File) -> $i" } }
    }
    Check 'K2b no binary of the kit needs the Visual C++ redistributable (every native binary''s import table read: only Windows'' own DLLs and the Universal CRT)' ($vcrt.Count -eq 0 -and $readCount -gt 10) `
        "$readCount native binaries read; imports of a Visual C++ runtime: $(if ($vcrt) { $vcrt -join '; ' } else { 'none' })"

    $srcZip = [IO.Compression.ZipFile]::OpenRead((Join-Path $kit 'source\crossroads-source.zip'))
    $srcNames = @($srcZip.Entries | ForEach-Object { $_.FullName }); $srcZip.Dispose()
    $meitouZipFile = @(Get-ChildItem -LiteralPath (Join-Path $kit 'source') -Filter "MeitouClient-$($pinFile.tag)-*.zip")[0]
    $mz = [IO.Compression.ZipFile]::OpenRead($meitouZipFile.FullName)
    $meitouNames = @($mz.Entries | ForEach-Object { $_.FullName }); $mz.Dispose()
    $diffsIn = @($info.diffs | Where-Object { $srcNames -contains ('Crossroads/' + $_.file) })
    Check 'K3 the corresponding source: Crossroads with its stored diffs, and the pinned MeitouClient tree' ($diffsIn.Count -eq $pinFile.diffs.Count -and $info.diffs.Count -eq $pinFile.diffs.Count -and ($meitouNames -contains "MeitouClient-$($pinFile.tag)/src/Meitou.Game/Meitou.Game.csproj") -and ($srcNames -contains 'Crossroads/tools/play.ps1') -and !($meitouNames | Where-Object { $_ -like "MeitouClient-$($pinFile.tag)/site/*" })) `
        "crossroads-source.zip: $($srcNames.Count) files, $($diffsIn.Count) of $($pinFile.diffs.Count) diffs; $($meitouZipFile.Name): $($meitouNames.Count) entries, Meitou.Game.csproj present, site/ left out"

    # C11 A6: the native libraries' exact source: one archive per pinned library, with the build script and its pins.
    $nz = [IO.Compression.ZipFile]::OpenRead((Join-Path $kit 'source\native-sources.zip'))
    $nativeNames = @($nz.Entries | ForEach-Object { $_.FullName }); $nz.Dispose()
    $expectedArchives = @($nativePins.sources | ForEach-Object { "$($_.name)-$($_.tag).zip" }) + @($nativePins.shaderc.sources | ForEach-Object { "shaderc/$($_.name)-$($_.commit.Substring(0, 7)).zip" }) + @('build-native.ps1', 'native-pins.json')
    $absent = @($expectedArchives | Where-Object { $nativeNames -notcontains $_ })
    $nzHash = (Get-FileHash -LiteralPath (Join-Path $kit 'source\native-sources.zip') -Algorithm SHA256).Hash
    Check 'K3b the native libraries'' corresponding source: an archive of each pinned library Crossroads builds (zlib, libpng, FreeType, OpenAL Soft, GLFW, and shaderc with its pinned glslang, SPIRV-Tools and SPIRV-Headers), the build script and its pins, the verified archive' ($absent.Count -eq 0 -and $nzHash -eq $nativePins.sourceArchive.sha256 -and $info.nativeSourceArchive.sha256 -eq $nzHash) `
        "native-sources.zip: $($nativeNames -join ', '); SHA-256 $nzHash ($(if ($nzHash -eq $nativePins.sourceArchive.sha256) { 'the verified archive' } else { 'NOT the verified archive' })); missing: $(if ($absent) { $absent -join ', ' } else { 'none' })"

    # ---- launcher functions ----
    Import-Module (Join-Path $kit 'kit\Crossroads.Kit.psm1') -Force
    $fakeA = New-FakeKenshi (Join-Path $scratch 'kenshi-a')
    $fakeB = New-FakeKenshi (Join-Path $scratch 'kenshi-b') 'rebirth, another version'
    $noExe = Join-Path $scratch 'kenshi-noexe'; New-FakeKenshi $noExe | Out-Null; Remove-Item -LiteralPath (Join-Path $noExe 'kenshi_GOG_x64.exe')
    $noData = Join-Path $scratch 'kenshi-nodata'; New-FakeKenshi $noData | Out-Null; Remove-Item -LiteralPath (Join-Path $noData 'data\Dialogue.mod')
    $okA = Test-KenshiFolder $fakeA; $e1 = Test-KenshiFolder $noExe; $e2 = Test-KenshiFolder $noData; $e3 = Test-KenshiFolder (Join-Path $scratch 'nowhere')
    Check 'K4 a Kenshi folder is accepted only with its executable and the four base game files' ($null -eq $okA -and $e1 -like '*kenshi_x64.exe*' -and $e2 -like '*Dialogue.mod*' -and $e3 -like '*does not exist*') `
        "complete: accepted; without the executable: '$e1'; without Dialogue.mod: '$e2'; missing folder: '$e3'"

    $fpA = @(Get-KenshiFingerprint $fakeA); $fpB = @(Get-KenshiFingerprint $fakeB)
    $same = @(Compare-KenshiFingerprint $fpA $fpA); $diff = @(Compare-KenshiFingerprint $fpA $fpB)
    Check 'K5 data compatibility: identical base game files pass, a different file is named' ($same.Count -eq 0 -and $diff.Count -eq 1 -and $diff[0] -like 'rebirth.mod differs*') "same: $($same.Count) differences; other version: '$($diff -join '; ')'"

    $invDir = Join-Path $scratch 'invitations'; New-Item -ItemType Directory -Path $invDir | Out-Null
    $good = Join-Path $invDir 'good.crossroads-invite.json'
    New-InvitationFile $good 'B' '0123456789ABCDEF0123456789ABCDEF' ([guid]::NewGuid().ToString()) @('192.168.1.20') 27861 $fpA
    $read = Read-InvitationFile $good
    # The problem's message and what it tells the player to do.
    function Expect-Problem([string]$Path) {
        try { Read-InvitationFile $Path | Out-Null; 'accepted' }
        catch { $_.Exception.Message + $(if ($_.Exception.Data.Contains('Todo')) { ' | ' + ($_.Exception.Data['Todo'] -join ' | ') } else { '' }) }
    }
    function Variant([string]$Name, [scriptblock]$Change) {
        $j = Get-Content -LiteralPath $good -Raw | ConvertFrom-Json; & $Change $j
        $p = Join-Path $invDir "$Name.crossroads-invite.json"; [IO.File]::WriteAllText($p, (ConvertTo-Json $j -Depth 5)); Expect-Problem $p
    }
    $badCode = Variant 'badcode' { param($j) $j.code = 'XYZ' }
    $publicHost = Variant 'public' { param($j) $j.hosts = @('8.8.8.8') }
    $otherKit = Variant 'otherkit' { param($j) $j.kit = 'c11lan-0000000' }
    $badSeat = Variant 'badseat' { param($j) $j.seat = 'C' }
    [IO.File]::WriteAllText((Join-Path $invDir 'garbage.crossroads-invite.json'), '{ not json')
    $garbage = Expect-Problem (Join-Path $invDir 'garbage.crossroads-invite.json')
    $absent = Expect-Problem (Join-Path $invDir 'absent.crossroads-invite.json')
    Check 'K6 invitations: a valid one is read; a damaged, edited, foreign-kit or missing one is refused in plain words' (
        $read.seat -eq 'B' -and $badCode -like '*not a Crossroads invitation*' -and $publicHost -like '*not a Crossroads invitation*' -and $badSeat -like '*not a Crossroads invitation*' -and
        $garbage -like '*not a Crossroads invitation*' -and $otherKit -like '*made by Crossroads kit c11lan-0000000*same kit ZIP*' -and $absent -like '*does not exist*') `
        "valid: seat $($read.seat); bad code / public host / seat C / not JSON: refused as not an invitation; other kit: '$otherKit'; missing: '$absent'"

    $listener = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0); $listener.Start(); $openPort = $listener.LocalEndpoint.Port
    $closedProbe = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0); $closedProbe.Start(); $closedPort = $closedProbe.LocalEndpoint.Port; $closedProbe.Stop()
    $open = Test-HostPort '127.0.0.1' $openPort 2000; $refused = Test-HostPort '127.0.0.1' $closedPort 2000
    $watch = [Diagnostics.Stopwatch]::StartNew(); $silent = Test-HostPort '192.0.2.1' 27861 1500; $silentMs = $watch.ElapsedMilliseconds
    $busy = Test-PortsFree '127.0.0.1' $openPort
    $listener.Stop()
    # Windows retries a refused local connection for about 2 s, so within the 2 s limit a closed port can read as a timeout: both mean "not reachable".
    Check 'K7 network: a listening port reads open; a closed port and an unroutable address read not reachable within seconds; a port in use is detected' ($open -eq 'open' -and $refused -in @('refused', 'timeout') -and $silent -in @('timeout', 'unreachable') -and $silentMs -lt 5000 -and -not $busy) `
        "listening port: $open; closed port: $refused; 192.0.2.1 (unroutable test address): $silent after $silentMs ms; port in use free: $busy"

    # Outcomes from the game's own records (the client writes the refusal reason; Windows writes the policy block to stderr).
    function Outcome([string]$Name, [int]$Code, [string]$Jsonl, [string]$Err) {
        $d = Join-Path $scratch "outcome-$Name"; New-Item -ItemType Directory -Path $d -Force | Out-Null
        if ($Jsonl) { [IO.File]::WriteAllText((Join-Path $d 'client.jsonl'), $Jsonl + "`n") }
        if ($Err) { [IO.File]::WriteAllText((Join-Path $d 'client.err'), $Err) }
        Get-ClientOutcome $d $Code 'B' '192.168.1.20' 27861
    }
    $o = [ordered]@{
        invitation = Outcome 'inv' 70 '{"k":"refused","reason":"invitation","message":"Join refused: JoinDenied"}' ''
        seat = Outcome 'seat' 70 '{"k":"refused","reason":"seat-taken","message":"Join refused: PlayerAlreadyConnected"}' ''
        version = Outcome 'ver' 70 '{"k":"refused","reason":"version","message":"This game is Crossroads build X, the host runs build Y"}' ''
        unreachable = Outcome 'unr' 70 '{"k":"refused","reason":"unreachable","message":"No connection could be made"}' ''
        checkpoint = Outcome 'chk' 70 '{"k":"refused","reason":"checkpoint","message":"The checkpoint does not match"}' ''
        sac = Outcome 'sac' -532462766 '' "Unhandled exception. System.IO.FileLoadException: Could not load file or assembly 'MeitouClient, Version=1.0.0.0'. An Application Control policy has blocked this file. (0x800711C7)"
        closed = Outcome 'ok' 0 '{"k":"joined"}' ''
        crash = Outcome 'crash' -1 '{"k":"joined"}' 'boom' }
    $kinds = ($o.Keys | ForEach-Object { "$_ -> $($o[$_].Kind)" }) -join ', '
    Check 'K8 how a game ended is told in plain words: each refusal reason, a Smart App Control block (with the blocked file), a normal close, a crash' (
        $o.invitation.Kind -eq 'invitation' -and $o.seat.Kind -eq 'seat-taken' -and $o.version.Kind -eq 'version' -and $o.unreachable.Kind -eq 'unreachable' -and $o.checkpoint.Kind -eq 'checkpoint' -and
        $o.sac.Kind -eq 'smart-app-control' -and $o.sac.Blocked -like 'MeitouClient*' -and $o.closed.Ok -and $o.crash.Kind -eq 'crash' -and ($o.Values | Where-Object { -not $_.Ok } | Where-Object { @($_.Todo).Count -eq 0 }).Count -eq 0) `
        "$kinds; Smart App Control message: '$($o.sac.What)'"

    $before = Get-PreservationSnapshot $fakeA; $untouched = Compare-PreservationSnapshot $before (Get-PreservationSnapshot $fakeA)
    Start-Sleep -Milliseconds 50; [IO.File]::AppendAllText((Join-Path $fakeA 'data\Dialogue.mod'), 'x')
    $changedFile = Compare-PreservationSnapshot $before (Get-PreservationSnapshot $fakeA)
    $before2 = Get-PreservationSnapshot $fakeA; Start-Sleep -Milliseconds 50; [IO.File]::WriteAllText((Join-Path $fakeA 'save\new.sav'), 'x')
    $changedSave = Compare-PreservationSnapshot $before2 (Get-PreservationSnapshot $fakeA)
    New-FakeKenshi $fakeA | Out-Null
    Check 'K9 the preservation check (P1/P2 on each PC) sees a changed installation file and a written save folder, and nothing else' (
        $untouched.InstallationUnchanged -and $untouched.SaveFoldersUntouched -and -not $changedFile.InstallationUnchanged -and $changedFile.Changed -contains '\data\Dialogue.mod' -and $changedSave.InstallationUnchanged -and -not $changedSave.SaveFoldersUntouched) `
        "unchanged: installation $($untouched.InstallationUnchanged), saves $($untouched.SaveFoldersUntouched); a changed file: $($changedFile.Changed -join ','); a new save: saves untouched $($changedSave.SaveFoldersUntouched)"

    # ---- the scripts' own failure paths, run as the player would (no host, no game, fake Kenshi, disposable per-user folder) ----
    $fakeLocal = Join-Path $scratch 'localappdata-1'; New-Item -ItemType Directory -Path (Join-Path $fakeLocal 'Other'), (Join-Path $fakeLocal 'kenshi\save') -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $fakeLocal 'Other\keep.txt'), 'not the kit''s'); [IO.File]::WriteAllText((Join-Path $fakeLocal 'kenshi\save\keep.sav'), 'a save')
    $env:CROSSROADS_KIT_TEST_LOCALAPPDATA = $fakeLocal
    $kitInv = Join-Path $kit 'Player-B.crossroads-invite.json'
    New-InvitationFile $kitInv 'B' '0123456789ABCDEF0123456789ABCDEF' ([guid]::NewGuid().ToString()) @('127.0.0.1') $closedPort $fpA
    $unreach = Invoke-Script (Join-Path $kit 'kit\Join.ps1') @('-Invitation', $kitInv, '-Kenshi', $fakeA, '-NoPause')
    $wrongData = Invoke-Script (Join-Path $kit 'kit\Join.ps1') @('-Invitation', $kitInv, '-Kenshi', $fakeB, '-NoPause')
    $foreignInv = Join-Path $invDir 'otherkit.crossroads-invite.json'
    $wrongKit = Invoke-Script (Join-Path $kit 'kit\Join.ps1') @('-Invitation', $foreignInv, '-Kenshi', $fakeA, '-NoPause')
    Check 'K10 Join stops before starting the game, in plain words: host unreachable, different Kenshi data, invitation of another kit' (
        $unreach.Code -eq 1 -and $unreach.Text -match 'the host could not be reached' -and $unreach.Text -match 'Firewall' -and
        $wrongData.Code -eq 1 -and $wrongData.Text -match 'Kenshi game data is not the same as the host' -and $wrongData.Text -match 'rebirth.mod' -and
        $wrongKit.Code -eq 1 -and $wrongKit.Text -match 'same kit ZIP' -and !(Test-Path -LiteralPath (Join-Path $kit 'runs'))) `
        "unreachable: exit $($unreach.Code); other data: exit $($wrongData.Code); other kit: exit $($wrongKit.Code); no game was started (no runs folder)"

    $hold = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0); $hold.Start(); $heldPort = $hold.LocalEndpoint.Port
    $busyHost = Invoke-Script (Join-Path $kit 'kit\Host.ps1') @('-Address', '127.0.0.1', '-Port', "$heldPort", '-Kenshi', $fakeA, '-NoPlayer', '-NoPause')
    $hold.Stop()
    $publicHost2 = Invoke-Script (Join-Path $kit 'kit\Host.ps1') @('-Address', '8.8.8.8', '-Kenshi', $fakeA, '-NoPlayer', '-NoPause')
    $freePort = $closedPort
    $badWorld = Invoke-Script (Join-Path $kit 'kit\Host.ps1') @('-Address', '127.0.0.1', '-Port', "$freePort", '-Kenshi', $fakeA, '-NoPlayer', '-NoPause')
    Check 'K11 Host refuses a port in use and a public address, and reports a world it cannot make, in plain words' (
        $busyHost.Code -eq 1 -and $busyHost.Text -match 'already in use' -and $publicHost2.Code -eq 1 -and $publicHost2.Text -match 'not a private network address' -and
        $badWorld.Code -eq 1 -and $badWorld.Text -match 'The world could not be made' -and $badWorld.Text -match 'Kenshi folder is complete' -and $badWorld.Text -notmatch 'System\.[A-Za-z.]+(Exception|Error)') `
        "port in use: exit $($busyHost.Code); public address: exit $($publicHost2.Code); fake Kenshi data: exit $($badWorld.Code) ('$((($badWorld.Text -split "`n") | Where-Object { $_ -match 'PROBLEM' } | Select-Object -First 1).Trim())')"

    # The host program itself refuses any listen address but loopback or a private one, before it reads anything (no Kenshi needed).
    $hostExe = Join-Path $kit 'host\Crossroads.World.exe'
    $listenResults = foreach ($bad in @('0.0.0.0', '8.8.8.8', '::1', 'not-an-address')) {
        # Windows PowerShell 5.1 turns a native program's stderr into an error record: collect it as text here.
        $ErrorActionPreference = 'Continue'
        $o = & $hostExe host --name lan --data (Join-Path $scratch 'no-data') --listen $bad 2>&1 | Out-String
        $code = $LASTEXITCODE
        $ErrorActionPreference = 'Stop'
        [pscustomobject]@{ Address = $bad; Code = $code; Refused = ($o -match '--listen') }
    }
    Check 'K14 the kit host refuses to serve on every interface, a public address or IPv6' (@($listenResults | Where-Object { $_.Code -ne 1 -or -not $_.Refused }).Count -eq 0 -and !(Test-Path -LiteralPath (Join-Path $scratch 'no-data'))) `
        (($listenResults | ForEach-Object { "$($_.Address): exit $($_.Code)$(if ($_.Refused) { ', refused' })" }) -join '; ')

    # ---- C11 A6: the launcher's preflight, each fault in plain words (made-up places and values; the real client only for its graphics probe) ----
    $status = { param($checks, $id) (@($checks) | Where-Object { $_.id -eq $id } | Select-Object -First 1).status }
    $inZip = Test-KitLocation -Root (Join-Path ([IO.Path]::GetTempPath()) 'Temp1_Crossroads-LAN.zip\Crossroads-LAN') -Env @{} -LongestRelative 10
    $oneDrive = Test-KitLocation -Root $kit -Env @{ OneDrive = (Split-Path -Parent $kit) } -LongestRelative 10
    $dropbox = Join-Path $scratch 'Dropbox\Crossroads'; New-Item -ItemType Directory -Path $dropbox -Force | Out-Null
    $dropboxChecks = Test-KitLocation -Root $dropbox -Env @{} -LongestRelative 10
    $unwritable = Join-Path $scratch 'unwritable'; New-Item -ItemType Directory -Path $unwritable -Force | Out-Null; [IO.File]::WriteAllText((Join-Path $unwritable 'state'), 'a file where the state folder goes')
    $unwritableChecks = Test-KitLocation -Root $unwritable -Env @{} -LongestRelative 10
    $longPathsOn = $false; try { $longPathsOn = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\FileSystem' -Name LongPathsEnabled -ErrorAction Stop).LongPathsEnabled -eq 1 } catch { }
    $longChecks = Test-KitLocation -Root $kit -Env @{} -LongestRelative 400
    $fine = Test-KitLocation -Root $kit -Env @{} -LongestRelative 60
    $locationOk = (& $status $inZip 'kit-extracted') -eq 'problem' -and (& $status $oneDrive 'cloud-folder') -eq 'problem' -and (& $status $dropboxChecks 'cloud-folder') -eq 'problem' `
        -and (& $status $unwritableChecks 'kit-writable') -eq 'problem' -and (& $status $longChecks 'path-length') -eq $(if ($longPathsOn) { 'ok' } else { 'problem' }) `
        -and @($fine | Where-Object { $_.status -ne 'ok' }).Count -eq 0
    $disk = @((Test-DiskSpace -Root $kit -KitFreeMb 500 -CacheFreeMb 5000), (Test-DiskSpace -Root $kit -KitFreeMb 1500 -CacheFreeMb 5000), (Test-DiskSpace -Root $kit -KitFreeMb 5000 -CacheFreeMb 900))
    $diskOk = (& $status $disk[0] 'disk-kit') -eq 'problem' -and (& $status $disk[1] 'disk-kit') -eq 'warning' -and (& $status $disk[2] 'disk-kit') -eq 'ok' -and (& $status $disk[2] 'disk-cache') -eq 'problem'
    $win = @((Test-WindowsVersion -Build 26300 -Architecture '64-bit' -Name 'Windows 11 Pro'), (Test-WindowsVersion -Build 22631 -Architecture '64-bit' -Name 'Windows 11 Home'),
        (Test-WindowsVersion -Build 19045 -Architecture '64-bit' -Name 'Windows 10 Home'), (Test-WindowsVersion -Build 17763 -Architecture '64-bit' -Name 'Windows 10'),
        (Test-WindowsVersion -Build 26300 -Architecture '32-bit' -Name 'Windows 11'))
    $winOk = (($win | ForEach-Object { $_.status }) -join ',') -eq 'ok,untested,untested,problem,problem'
    $fakeProbe = { param($name, $json) $p = Join-Path $scratch "$name.cmd"; [IO.File]::WriteAllText($p, "@echo off`r`n>%2 echo $json`r`n"); $p }
    $probeDir = Join-Path $scratch 'probe'; New-Item -ItemType Directory -Path $probeDir -Force | Out-Null
    $gNoVulkan = Test-Graphics -ClientExe (& $fakeProbe 'novulkan' '{"gpu":null,"problem":"vkCreateInstance failed: ErrorIncompatibleDriver","videoMemoryMb":0,"memoryMb":16000,"cores":8,"integrated":false,"preset":"Low"}') -WorkFolder $probeDir
    $gIntegrated = Test-Graphics -ClientExe (& $fakeProbe 'integrated' '{"gpu":"Intel(R) Iris(R) Xe Graphics","problem":null,"videoMemoryMb":2048,"memoryMb":16000,"cores":8,"integrated":true,"preset":"Low"}') -WorkFolder $probeDir
    $gOther = Test-Graphics -ClientExe (& $fakeProbe 'othergpu' '{"gpu":"AMD Radeon RX 7800 XT","problem":null,"videoMemoryMb":16368,"memoryMb":32000,"cores":16,"integrated":false,"preset":"Ultra"}') -WorkFolder $probeDir
    $gMissing = Test-Graphics -ClientExe (Join-Path $scratch 'no-such-client.exe') -WorkFolder $probeDir
    $gReal = Test-Graphics -WorkFolder $probeDir   # the kit's own client: its bundled .NET runtime starts and its graphics probe answers
    $gfxOk = $gNoVulkan.status -eq 'problem' -and $gNoVulkan.what -like '*ErrorIncompatibleDriver*' -and $gIntegrated.status -eq 'warning' -and $gOther.status -eq 'untested' `
        -and $gMissing.status -eq 'problem' -and $gReal.status -in @('ok', 'untested') -and $gReal.data.gpu
    $sac = @('Off', 'On', 'Evaluation', 'unknown (9)' | ForEach-Object { Test-SmartAppControl $_ })
    $sacOk = (($sac | ForEach-Object { $_.status }) -join ',') -eq 'ok,warning,warning,untested' -and !(@($sac | ForEach-Object { $_.todo }) | Where-Object { $_ -match '(?i)\bturn (it|smart app control) off\b' -and $_ -notmatch '(?i)do not' })
    $kd = Test-KenshiData $fakeA
    $pre = Invoke-Script (Join-Path $kit 'kit\Play.ps1') @('-PreflightOnly', '-NoPause', '-Kenshi', $fakeA)
    $preRun = @(Get-ChildItem -LiteralPath (Join-Path $kit 'runs') -Directory -ErrorAction SilentlyContinue | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'preflight.json') })
    Check 'K15 the preflight explains each fault in plain words: the kit run from its ZIP, a OneDrive or Dropbox folder, an unwritable folder, a too-long path, low disk space, old or 32-bit Windows, no Vulkan, an integrated GPU, Smart App Control states (never telling to turn it off), untested Kenshi data; the kit''s own client answers the graphics probe with its bundled runtime; Play.ps1 -PreflightOnly' (
        $locationOk -and $diskOk -and $winOk -and $gfxOk -and $sacOk -and $kd.status -eq 'untested' -and $pre.Code -eq 0 -and $pre.Text -match 'This PC is ready' -and $preRun.Count -ge 1) `
        ("location: zip $(& $status $inZip 'kit-extracted'), OneDrive $(& $status $oneDrive 'cloud-folder'), Dropbox $(& $status $dropboxChecks 'cloud-folder'), unwritable $(& $status $unwritableChecks 'kit-writable'), 400-char path $(& $status $longChecks 'path-length') (long paths on: $longPathsOn), normal: all ok $(@($fine | Where-Object { $_.status -ne 'ok' }).Count -eq 0); " +
         "disk 500/1500/5000 MB: $(& $status $disk[0] 'disk-kit')/$(& $status $disk[1] 'disk-kit')/$(& $status $disk[2] 'disk-kit'), cache 900 MB: $(& $status $disk[2] 'disk-cache'); windows 26300/22631/19045/17763/32-bit: $(($win | ForEach-Object { $_.status }) -join '/'); " +
         "graphics: no Vulkan $($gNoVulkan.status), integrated $($gIntegrated.status), other GPU $($gOther.status), no client $($gMissing.status), this kit's client $($gReal.status) ($($gReal.data.gpu)); " +
         "Smart App Control off/on/evaluation/unknown: $(($sac | ForEach-Object { $_.status }) -join '/'); fake Kenshi data: $($kd.status); -PreflightOnly exit $($pre.Code)")

    # ---- C11 A6: the problem report: synthetic secrets in nested logs, exceptions and records are removed; saves and screenshots never taken ----
    $guid1 = [guid]::NewGuid().ToString(); $guid2 = [guid]::NewGuid().ToString()
    $profileDir = [Environment]::GetFolderPath('UserProfile')
    $markers = @('MARKERCODE1x7', 'MARKERINVITE2x7', $guid1, $guid2, 'MARKERCODE3x7', 'MARKERINVITE4x7', 'MARKERINVITE5x7', 'SAVEMARKER6x7', 'MARKERTOKEN7x7', '192.168.77.77', '10.1.2.3')
    $runDir = Join-Path $kit 'runs\20991231-235959-game'; New-Item -ItemType Directory -Path $runDir -Force | Out-Null
    $escapedProfile = $profileDir.Replace('\', '\\')
    [IO.File]::WriteAllText((Join-Path $runDir 'summary.json'), "{`"kit`":`"x`",`"session`":{`"Id`":`"$guid1`",`"Player`":`"A`"},`"invitation`":{`"code`":`"MARKERCODE1x7`",`"hosts`":[`"192.168.77.77`"]},`"pasted`":`"CRX1.MARKERINVITE2x7abcdef`",`"file`":`"$escapedProfile\\Downloads\\x.crossroads-invite.json`",`"pc`":`"$($env:COMPUTERNAME)`"}")
    [IO.File]::WriteAllText((Join-Path $runDir 'client.jsonl'), "{`"k`":`"join-refused`",`"message`":`"System.IO.IOException: JoinCode=MARKERCODE3x7 rejected at 10.1.2.3:27861 for user $($env:USERNAME)`"}`n{`"k`":`"x`",`"args`":`"--session $guid2 --control-dir $escapedProfile\\AppData\\Local\\Temp`",`"token`":`"MARKERTOKEN7x7`"}`n")
    [IO.File]::WriteAllText((Join-Path $runDir 'client.err'), "Unhandled exception. System.Exception: failed`r`n   at Crossroads.Play.Join() in $profileDir\source\Join.cs:line 12`r`n")
    [IO.File]::WriteAllText((Join-Path $runDir 'shot.png'), 'not really a picture')
    $logDir = Join-Path $kit 'data\logs'; New-Item -ItemType Directory -Path $logDir -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $logDir 'host-wtest.log'), "{`"kind`":`"listening`",`"address`":`"192.168.77.77`",`"seats`":[{`"seat`":`"A`",`"invite`":`"MARKERINVITE4x7`"}]}`n")
    $instDir = Join-Path $kit 'data\instances'; New-Item -ItemType Directory -Path $instDir -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $instDir 'wtest.json'), "{`"Version`":2,`"World`":`"$([guid]::NewGuid())`",`"Seats`":[{`"Player`":`"A`",`"Invite`":`"MARKERINVITE5x7`",`"Person`":null}]}")
    $saveDir = Join-Path $kit 'saves\mysave'; New-Item -ItemType Directory -Path $saveDir -Force | Out-Null; [IO.File]::WriteAllText((Join-Path $saveDir 'quick.save'), 'SAVEMARKER6x7')
    $shotDir = Join-Path $kit 'state\client\screenshots'; New-Item -ItemType Directory -Path $shotDir -Force | Out-Null; [IO.File]::WriteAllText((Join-Path $shotDir 'shot.txt'), 'SAVEMARKER6x7')
    $reportsDir = Join-Path $scratch 'reports'
    $rep = Invoke-Script (Join-Path $kit 'kit\Report-Problem.ps1') @('-Yes', '-NoOpen', '-NoPause', '-OutFolder', $reportsDir, '-Kenshi', $fakeA)
    $repZip = @(Get-ChildItem -LiteralPath $reportsDir -Filter 'crossroads-problem-report-*.zip' -ErrorAction SilentlyContinue)[0]
    $leaks = @(); $entryNames = @(); $reportJson = $null
    if ($repZip) {
        $rz = [IO.Compression.ZipFile]::OpenRead($repZip.FullName)
        foreach ($e in $rz.Entries) {
            $entryNames += $e.FullName
            $sr = New-Object IO.StreamReader($e.Open()); $text = $sr.ReadToEnd(); $sr.Dispose()
            foreach ($m in $markers + @($profileDir, $escapedProfile)) { if ($text.IndexOf($m, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $leaks += "$m in $($e.FullName)" } }
            foreach ($word in @($env:USERNAME, $env:COMPUTERNAME)) { if ($word -and $word.Length -ge 3 -and $text -match ('(?i)(?<![A-Za-z0-9])' + [regex]::Escape($word) + '(?![A-Za-z0-9])')) { $leaks += "a personal name in $($e.FullName)" } }
            if ($e.FullName -eq 'report.json') { $reportJson = $text | ConvertFrom-Json }
        }
        $rz.Dispose()
    }
    $expectedEntries = @('report.json', 'kit.json', 'preflight.json', 'system.json', 'sessions/20991231-235959-game/summary.json', 'sessions/20991231-235959-game/client.jsonl',
        'sessions/20991231-235959-game/client.err', 'host-logs/host-wtest.log', 'worlds/wtest.json')
    $absentEntries = @($expectedEntries | Where-Object { $entryNames -notcontains $_ })
    $forbidden = @($entryNames | Where-Object { $_ -match '(?i)\.(png|jpe?g|save)$|saves/|screenshots/' })
    $networkCalls = @(Select-String -LiteralPath (Join-Path $kit 'kit\Report-Problem.ps1'), (Join-Path $kit 'kit\Crossroads.Kit.psm1') -Pattern 'Invoke-WebRequest|Invoke-RestMethod|Net\.WebClient|HttpClient|Start-BitsTransfer|UploadFile|curl\b|wget\b')
    Check 'K16 the problem report works without the game, removes planted secrets everywhere (invitation codes in JSON and pasted text, join codes in exception messages, session identifiers, tokens, the user name, PC name and profile paths, private addresses), never takes saves or screenshots, and makes no network call' (
        $rep.Code -eq 0 -and $repZip -and $leaks.Count -eq 0 -and $absentEntries.Count -eq 0 -and $forbidden.Count -eq 0 -and $networkCalls.Count -eq 0 `
            -and $reportJson -and $reportJson.removed.invitationCodes -ge 1 -and $reportJson.removed.secrets -ge 4 -and $reportJson.removed.sessions -ge 2 -and $reportJson.removed.addresses -ge 2) `
        ("exit $($rep.Code); $(if ($repZip) { "$($repZip.Name), $($entryNames.Count) files" } else { 'no report' }); leaks: $(if ($leaks) { $leaks -join '; ' } else { 'none' }); " +
         "missing: $(if ($absentEntries) { $absentEntries -join ', ' } else { 'none' }); saves or pictures: $($forbidden.Count); network calls in the scripts: $($networkCalls.Count); " +
         "removed: $(if ($reportJson) { ($reportJson.removed.PSObject.Properties | ForEach-Object { "$($_.Name) $($_.Value)" }) -join ', ' })")

    # ---- C11 A6: a launcher run from inside the ZIP (Windows extracts only that file) says so instead of failing obscurely ----
    $lone = Join-Path $scratch 'Temp1_kit.zip'; New-Item -ItemType Directory -Path $lone -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $kit 'Play-Crossroads.cmd'), (Join-Path $kit 'Report-Problem.cmd') -Destination $lone
    $playLone = & cmd.exe /d /c "`"$(Join-Path $lone 'Play-Crossroads.cmd')`" < NUL" 2>&1 | Out-String; $playCode = $LASTEXITCODE
    $reportLone = & cmd.exe /d /c "`"$(Join-Path $lone 'Report-Problem.cmd')`" < NUL" 2>&1 | Out-String; $reportCode = $LASTEXITCODE
    Check 'K17 Play-Crossroads.cmd and Report-Problem.cmd run from inside the ZIP stop with what to do (extract the whole kit first)' (
        $playCode -eq 1 -and $playLone -match 'Extract All' -and $reportCode -eq 1 -and $reportLone -match 'not from inside the ZIP') "Play-Crossroads.cmd alone: exit $playCode; Report-Problem.cmd alone: exit $reportCode"

    # ---- release preparation: the licensing corrections, as built into this kit ----
    $client = [IO.File]::ReadAllBytes((Join-Path $kit 'client\MeitouClient.dll'))
    function Test-Bytes([byte[]]$Hay, [byte[]]$Needle) {
        for ($i = [Array]::IndexOf($Hay, $Needle[0]); $i -ge 0 -and $i -le $Hay.Length - $Needle.Length; $i = [Array]::IndexOf($Hay, $Needle[0], $i + 1)) {
            $match = $true; for ($j = 1; $j -lt $Needle.Length; $j++) { if ($Hay[$i + $j] -ne $Needle[$j]) { $match = $false; break } }
            if ($match) { return $true }
        }
        $false
    }
    $utf8 = [Text.Encoding]::UTF8; $utf16 = [Text.Encoding]::Unicode
    $logoIn = Test-Bytes $client $utf8.GetBytes('kenshi-logo.png'); $chatIn = Test-Bytes $client $utf8.GetBytes('luckyren-mode.png')
    $oldClouds = Test-Bytes $client $utf16.GetBytes('43758.5453123'); $ownClouds = Test-Bytes $client $utf16.GetBytes('Jarzynski and Olano')
    $mz = [IO.Compression.ZipFile]::OpenRead((Get-ChildItem -LiteralPath (Join-Path $kit 'source') -Filter 'MeitouClient-*.zip')[0].FullName)
    $mNames = @($mz.Entries | ForEach-Object { $_.FullName.Substring($_.FullName.IndexOf('/') + 1) }); $mz.Dispose()
    $leftIn = @(@('site/', 'news/', 'assets/branding/kenshi-logo.png', 'assets/luckyren-mode.png', 'src/Meitou.Game/Rendering/Sky/HighClouds.cs') | Where-Object { $prefix = $_; @($mNames | Where-Object { $_ -eq $prefix -or ($prefix.EndsWith('/') -and $_.StartsWith($prefix)) }).Count -gt 0 })
    $cz = [IO.Compression.ZipFile]::OpenRead((Join-Path $kit 'source\crossroads-source.zip')); $cNames = @($cz.Entries | ForEach-Object { $_.FullName }); $cz.Dispose()
    $replOk = @($info.replacements).Count -ge 1 -and @($info.replacements | Where-Object { $cNames -notcontains ('Crossroads/' + $_.file) -or $_.sha256 -ne (Get-FileHash -LiteralPath (Join-Path $workspace $_.file) -Algorithm SHA256).Hash }).Count -eq 0
    $fb = Get-Content -LiteralPath (Join-Path $kit 'kit\feedback.json') -Raw | ConvertFrom-Json
    $addresses = @($fb.github.issues, $fb.github.discussions, $fb.discord, $fb.email | Where-Object { $_ })
    $badAddress = @(@($fb.github.issues, $fb.github.discussions) | Where-Object { $_ -and $_ -notmatch '^https://github\.com/' }) + @(@($fb.discord) | Where-Object { $_ -and $_ -notmatch '^https://(discord\.gg|discord\.com)/' })
    Check 'K18 licensing corrections: no Lo-Fi Games Kenshi wordmark and no third-party chat screenshot in the game; the high clouds are Crossroads'' own code (no adapted Shadertoy pattern); the Meitou source archive leaves out the website, news, both images and the replaced file; the replacement is in the Crossroads source; feedback addresses are only of the accepted kinds' (
        !$logoIn -and !$chatIn -and !$oldClouds -and $ownClouds -and $leftIn.Count -eq 0 -and $replOk -and $badAddress.Count -eq 0) `
        ("client: wordmark $logoIn, chat screenshot $chatIn, upstream cloud hash constant $oldClouds, Crossroads cloud pattern $ownClouds; Meitou archive still holding: $(if ($leftIn) { $leftIn -join ', ' } else { 'none' }); " +
         "replacements: $(@($info.replacements | ForEach-Object { "$($_.file) -> $($_.replaces)" }) -join '; ') (in source, hash equal: $replOk); feedback addresses set: $($addresses.Count)$(if ($addresses.Count -eq 0) { ' (none: awaiting the owner''s confirmation)' })")

    # ---- release preparation: the transparency records (SBOM inside, provenance and checksums beside the ZIP) and a release kit's identity ----
    $sbom = Get-Content -LiteralPath (Join-Path $kit 'licenses\sbom.spdx.json') -Raw | ConvertFrom-Json
    $sbomFiles = @{}; foreach ($f in @($sbom.files)) { $sbomFiles[$f.fileName.Substring(2)] = $f.checksums[0].checksumValue }
    $sbomMismatch = @($binaries | Where-Object { $sbomFiles[$_.File] -ne $_.SHA256.ToLowerInvariant() })
    $nugetHashed = @($sbom.packages | Where-Object { $_.SPDXID -like 'SPDXRef-NuGet-*' -and $_.PSObject.Properties['checksums'] }).Count
    $nugetAll = @($sbom.packages | Where-Object { $_.SPDXID -like 'SPDXRef-NuGet-*' }).Count
    $provFile = $Zip -replace '\.zip$', '.provenance.json'; $sumsFile = ($Zip -replace '\.zip$', '') + '.SHA256SUMS'
    $prov = if (Test-Path -LiteralPath $provFile) { Get-Content -LiteralPath $provFile -Raw | ConvertFrom-Json } else { $null }
    $provOk = $prov -and $prov.subject[0].digest.sha256 -eq $actual.ToLowerInvariant() -and $prov.predicate.buildDefinition.externalParameters.crossroadsCommit -eq $info.crossroadsCommit -and $prov.predicateType -eq 'https://slsa.dev/provenance/v1'
    $sumsOk = $false
    if (Test-Path -LiteralPath $sumsFile) {
        $sumLines = @(Get-Content -LiteralPath $sumsFile | Where-Object { $_ })
        $sumsOk = $sumLines.Count -eq 2 -and @($sumLines | Where-Object { $parts = $_ -split '  ', 2; $f = Join-Path (Split-Path -Parent $Zip) $parts[1]; !(Test-Path -LiteralPath $f) -or (Get-FileHash -LiteralPath $f -Algorithm SHA256).Hash.ToLowerInvariant() -ne $parts[0] }).Count -eq 0
    }
    $releaseOk = $true; $releaseNote = 'a development kit (no release identity)'
    if ($info.release) {
        $rel = Get-Content -LiteralPath (Join-Path $workspace 'tools\release.json') -Raw | ConvertFrom-Json
        $hostBytes = [IO.File]::ReadAllBytes((Join-Path $kit 'host\Crossroads.World.dll'))
        $releaseOk = $info.release.version -eq $rel.version -and $info.release.classification -eq $rel.classification -and $info.release.developer -eq $rel.developer -and !$info.uncommittedChanges `
            -and (Split-Path -Leaf $Zip) -eq "Kenshi-Crossroads-$($rel.version)-win-x64.zip" -and (Test-Bytes $client $utf8.GetBytes($rel.version)) -and (Test-Bytes $hostBytes $utf8.GetBytes($rel.version))
        $releaseNote = "release $($info.release.version) ($($info.release.classification), $($info.release.developer)) from a clean tree, named $(Split-Path -Leaf $Zip), identity in the client and the host: $releaseOk"
    }
    Check 'K19 transparency records: the SPDX SBOM lists every program file with its hash and every NuGet package with the SHA-512 NuGet recorded; the unsigned provenance names this ZIP''s hash and commit; SHA256SUMS verifies; a release kit carries tools/release.json''s identity' (
        $sbom.spdxVersion -eq 'SPDX-2.3' -and $sbomMismatch.Count -eq 0 -and $nugetHashed -eq $nugetAll -and $nugetAll -gt 0 -and $provOk -and $sumsOk -and $releaseOk) `
        ("SBOM: $($sbom.files.Count) files ($($sbomMismatch.Count) differing from binaries.json), $($sbom.packages.Count) packages, NuGet with SHA-512 $nugetHashed of $nugetAll; provenance $(if ($prov) { "subject $($prov.subject[0].name)" } else { 'missing' }) ok $provOk; SHA256SUMS ok $sumsOk; $releaseNote")

    # ---- release preparation: a report from the game's Feedback & Support goes through the same removals; its screenshot and save only as ticked ----
    $stage = Join-Path $scratch 'in-game-report'; New-Item -ItemType Directory -Path (Join-Path $stage 'save') -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $stage 'report.md'), "# Fell through the floor`n`nCategory: bug report`n`n## What happened`n`nMy friend pasted CRX1.MARKERINVITE8x7abcdef into chat; host 192.168.77.78; my folder $profileDir\Documents; I am $($env:USERNAME).`n")
    [IO.File]::WriteAllText((Join-Path $stage 'diagnostics.json'), "{`"session`":{`"Id`":`"$guid1`"},`"token`":`"MARKERTOKEN9x7`",`"graphics`":{`"renderingDevice`":`"Test GPU`"}}")
    [IO.File]::WriteAllText((Join-Path $stage 'screenshot.png'), 'PICTUREMARKER10x7')
    [IO.File]::WriteAllText((Join-Path $stage 'save\quick.save'), 'SAVEMARKER11x7')
    $result = Join-Path $scratch 'in-game-report.result.json'; $reports2 = Join-Path $scratch 'reports-in-game'
    $ig = Invoke-Script (Join-Path $kit 'kit\Report-Problem.ps1') @('-Yes', '-NoOpen', '-NoPause', '-SkipProbe', '-Attach', $stage, '-ResultFile', $result, '-OutFolder', $reports2, '-Kenshi', $fakeA)
    $igResult = if (Test-Path -LiteralPath $result) { Get-Content -LiteralPath $result -Raw | ConvertFrom-Json } else { $null }
    $igLeaks = @(); $igEntries = @(); $igProbe = $null; $igPicture = $false; $igSave = $false
    if ($igResult -and (Test-Path -LiteralPath $igResult.zip)) {
        $iz = [IO.Compression.ZipFile]::OpenRead($igResult.zip)
        foreach ($e in $iz.Entries) {
            $igEntries += $e.FullName
            $sr = New-Object IO.StreamReader($e.Open()); $text = $sr.ReadToEnd(); $sr.Dispose()
            if ($e.FullName -eq 'player/screenshot.png') { $igPicture = $text -eq 'PICTUREMARKER10x7'; continue }
            if ($e.FullName -eq 'player/save/quick.save') { $igSave = $text -eq 'SAVEMARKER11x7'; continue }
            foreach ($m in @('MARKERINVITE8x7', 'MARKERTOKEN9x7', '192.168.77.78', $guid1, $profileDir)) { if ($text.IndexOf($m, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $igLeaks += "$m in $($e.FullName)" } }
            if ($env:USERNAME.Length -ge 3 -and $text -match ('(?i)(?<![A-Za-z0-9])' + [regex]::Escape($env:USERNAME) + '(?![A-Za-z0-9])')) { $igLeaks += "the user name in $($e.FullName)" }
            if ($e.FullName -eq 'preflight.json') { $igProbe = @(($text | ConvertFrom-Json).checks | Where-Object { $_.id -eq 'graphics' })[0].status }
        }
        $iz.Dispose()
    }
    $summaryLeak = $igResult -and ($igResult.summary -match 'MARKERINVITE8x7|192\.168\.77\.78' -or $igResult.summary.IndexOf($profileDir, [StringComparison]::OrdinalIgnoreCase) -ge 0)
    Check 'K20 a report from the game''s Feedback & Support (-Attach): the player''s text and diagnostics get the same removals (invitation code, token, session identifier, private address, profile path, user name), the shareable text too; the ticked screenshot and save are included as they are; no graphics probe from inside the game' (
        $ig.Code -eq 0 -and $igResult -and $igLeaks.Count -eq 0 -and !$summaryLeak -and $igResult.summary -match 'Fell through the floor' -and $igPicture -and $igSave -and $igProbe -eq 'untested' `
            -and ($igEntries -contains 'player/report.md') -and ($igEntries -contains 'player/diagnostics.json')) `
        ("exit $($ig.Code); $(if ($igResult) { "$(Split-Path -Leaf $igResult.zip), $($igEntries.Count) files" } else { 'no result' }); leaks: $(if ($igLeaks) { $igLeaks -join '; ' } else { 'none' }); shareable text clean: $(!$summaryLeak); screenshot included as is: $igPicture; save included as is: $igSave; graphics check: $igProbe")

    # ---- nothing of the PC that built the kit (release preparation) ----
    # tools/kit-privacy.ps1 reads this PC's user name, PC name, domain, profile folder, the workspace's Git commit e-mail, its network names and
    # private addresses, and looks for each in every file of the ZIP and of the ZIPs inside it (as text, and the program files also as
    # UTF-16), with credentials and Kenshi save files. Run in its own scope: its parameters must not replace this script's.
    $privacy = & { param($KitZip, $Root) . (Join-Path $PSScriptRoot 'kit-privacy.ps1'); Find-KitPersonalData -Zip $KitZip -Identifiers @(Get-PrivateIdentifiers $Root) } $Zip $workspace
    $privacyKinds = @($privacy.Identifiers | Select-Object -Unique)
    Check 'K21 the kit carries nothing of the PC that built it: not its user name, PC name, profile folder, Git commit e-mail, network names or private addresses, no credential (GitHub token, Discord webhook, private key, cloud key) and no Kenshi save, in any file or in the source archives'' files' (
        $privacy.Found.Count -eq 0 -and $privacy.Files -gt 1000 -and $privacyKinds -contains 'the user name' -and $privacyKinds -contains 'the profile folder') `
        ("$($privacy.Files) files read ($([math]::Round($privacy.Bytes / 1MB)) MB) for: $($privacyKinds -join ', '); found: $(if ($privacy.Found.Count) { $privacy.Found -join '; ' } else { 'nothing' })")

    # ---- install and uninstall in disposable places ----
    $record = Get-Content -LiteralPath (Join-Path $kit 'state\install.json') -Raw | ConvertFrom-Json
    New-Item -ItemType Directory -Path (Join-Path $fakeLocal 'Meitou\navmesh') -Force | Out-Null; [IO.File]::WriteAllText((Join-Path $fakeLocal 'Meitou\navmesh\cache.bin'), 'cache')
    $un1 = Invoke-Script (Join-Path $kit 'kit\Uninstall.ps1') @('-Yes')
    Start-Sleep -Seconds 6
    $kitGone = !(Test-Path -LiteralPath $kit); $cacheGone = !(Test-Path -LiteralPath (Join-Path $fakeLocal 'Meitou'))
    $kept = (Test-Path -LiteralPath (Join-Path $fakeLocal 'Other\keep.txt')) -and (Test-Path -LiteralPath (Join-Path $fakeLocal 'kenshi\save\keep.sav')) -and (Test-Path -LiteralPath (Join-Path $fakeA 'kenshi_GOG_x64.exe'))
    Check 'K12 uninstall where the kit made the game cache: the kit folder and the cache go; other files, Kenshi saves and Kenshi stay' (
        $record.meitouCacheExisted -eq $false -and $un1.Code -eq 0 -and $kitGone -and $cacheGone -and $kept) `
        "install record: Meitou cache existed before: $($record.meitouCacheExisted); uninstall exit $($un1.Code); kit folder removed: $kitGone; cache removed: $cacheGone; other files kept: $kept"

    $kit2 = Extract (Join-Path $scratch 'b')
    $fakeLocal2 = Join-Path $scratch 'localappdata-2'; New-Item -ItemType Directory -Path (Join-Path $fakeLocal2 'Meitou\save') -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $fakeLocal2 'Meitou\save\mine.txt'), 'another Meitou install''s save')
    $env:CROSSROADS_KIT_TEST_LOCALAPPDATA = $fakeLocal2
    Import-Module (Join-Path $kit2 'kit\Crossroads.Kit.psm1') -Force   # the first kit folder is gone (K12)
    $kitInv2 = Join-Path $kit2 'Player-B.crossroads-invite.json'
    New-InvitationFile $kitInv2 'B' '0123456789ABCDEF0123456789ABCDEF' ([guid]::NewGuid().ToString()) @('127.0.0.1') $closedPort $fpA
    Invoke-Script (Join-Path $kit2 'kit\Join.ps1') @('-Invitation', $kitInv2, '-Kenshi', $fakeA, '-NoPause') | Out-Null
    $record2 = Get-Content -LiteralPath (Join-Path $kit2 'state\install.json') -Raw | ConvertFrom-Json
    $un2 = Invoke-Script (Join-Path $kit2 'kit\Uninstall.ps1') @('-Yes')
    Start-Sleep -Seconds 6
    Check 'K13 uninstall where a Meitou cache existed before the kit: the kit folder goes, the existing Meitou folder and its files stay' (
        $record2.meitouCacheExisted -eq $true -and $un2.Code -eq 0 -and !(Test-Path -LiteralPath $kit2) -and (Test-Path -LiteralPath (Join-Path $fakeLocal2 'Meitou\save\mine.txt'))) `
        "install record: existed before: $($record2.meitouCacheExisted); uninstall exit $($un2.Code); kit folder removed: $(!(Test-Path -LiteralPath $kit2)); existing Meitou file kept: $(Test-Path -LiteralPath (Join-Path $fakeLocal2 'Meitou\save\mine.txt'))"
} catch {
    Check 'harness' $false $_.Exception.ToString()
} finally {
    Remove-Item Env:\CROSSROADS_KIT_TEST_LOCALAPPDATA -ErrorAction SilentlyContinue
}
$report = [ordered]@{ slice = 'C11-A2'; run = $run; utc = (Get-Date).ToUniversalTime().ToString('o'); zip = $Zip; passed = $checks.Count - $failed; failed = $failed; checks = $checks }
[IO.File]::WriteAllText((Join-Path $out 'report.json'), (ConvertTo-Json $report -Depth 6))
Write-Host "$($checks.Count - $failed)/$($checks.Count) kit checks passed (offline; the Kenshi installation was not opened). Report: $(Join-Path $out 'report.json')"
if ($failed -gt 0) { exit 1 } else { exit 0 }
