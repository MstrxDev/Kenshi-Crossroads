# Kenshi: Crossroads C11 assignment 2: remove this kit from this PC. GPL-3.0-or-later.
# Started by Uninstall.cmd. Removes this kit's folder (programs, the world made here, invitations, records) and, only if this kit created it
# (state\install.json), the per-user Meitou cache folder. Never touches a Kenshi installation, Kenshi's save folders, another Meitou install's
# files, firewall or security settings. Options: -Yes (no question; the kit's own checks) -KeepFolder (remove nothing inside the kit folder).
param([switch]$Yes, [switch]$KeepFolder)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Crossroads.Kit.psm1') -Force
$root = Get-KitRoot
$code = 0
try {
    Write-Host 'Kenshi: Crossroads - remove this kit from this PC'
    $recordFile = Get-KitPath 'state\install.json'
    $record = $null
    if (Test-Path -LiteralPath $recordFile) { $record = Get-Content -LiteralPath $recordFile -Raw | ConvertFrom-Json }
    $cache = Join-Path (Get-LocalAppData) 'Meitou'
    $removeCache = $record -and -not $record.meitouCacheExisted -and (Test-Path -LiteralPath $cache)

    $running = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { try { $_.Path -and $_.Path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) } catch { $false } })
    if ($running.Count -gt 0) {
        throw (New-Problem "Crossroads is still running from this folder ($(($running | ForEach-Object { $_.ProcessName }) -join ', '))." @(
            'Close the game, and stop the host with Q in its window, then run Uninstall.cmd again.'))
    }

    Write-Host ''
    Write-Host 'This removes:'
    if (!$KeepFolder) {
        Write-Host "  - this kit's folder and everything in it: $root"
        # C11 assignment 5: the game keeps its singleplayer saves and the worlds this PC hosts inside the kit's folder.
        foreach ($kept in @(@('saves', 'your Crossroads singleplayer saves'), @('data', 'the shared worlds made or hosted on this PC'), @('state\client\screenshots', 'your in-game screenshots'))) {
            $path = Get-KitPath $kept[0]
            if ((Test-Path -LiteralPath $path) -and @(Get-ChildItem -LiteralPath $path -Recurse -File -ErrorAction SilentlyContinue).Count -gt 0) { Write-Host "    including $($kept[1]) ($path): copy them elsewhere first to keep them" }
        }
    }
    if ($removeCache) { Write-Host "  - $cache (game caches this kit created)" }
    elseif (Test-Path -LiteralPath $cache) { Write-Host "  - nothing in $cache : it existed before this kit, so it is left as it is" }
    Write-Host 'It never touches your Kenshi installation, your Kenshi saves or any other program.'
    if (!$Yes) {
        $answer = Read-Host 'Type YES to remove'
        if ($answer -cne 'YES') { throw (New-Problem 'Nothing was removed.' @('Run Uninstall.cmd again and type YES (capital letters) to remove the kit.')) }
    }

    $removed = @()
    if ($removeCache) { Remove-Item -LiteralPath $cache -Recurse -Force; $removed += $cache }
    $note = Join-Path ([IO.Path]::GetTempPath()) ('crossroads-uninstall-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.json')
    $info = [ordered]@{ kitRoot = $root; removed = $removed + $(if (!$KeepFolder) { @($root) } else { @() }); cacheLeft = $(if (!$removeCache -and (Test-Path -LiteralPath $cache)) { $cache } else { $null })
        time = (Get-Date).ToUniversalTime().ToString('o') }
    [IO.File]::WriteAllText($note, (ConvertTo-Json $info -Depth 4))
    if (!$KeepFolder) {
        # The folder is removed after this window closes (a running script cannot remove its own folder).
        Start-Process -FilePath 'cmd.exe' -ArgumentList ('/c timeout /t 3 /nobreak >nul & rmdir /s /q ' + (ConvertTo-Arg $root)) -WorkingDirectory ([IO.Path]::GetTempPath()) -WindowStyle Hidden | Out-Null
        Write-Host "Done. The kit folder disappears in a few seconds. A note of what was removed: $note" -ForegroundColor Green
    } else { Write-Host "Done. A note of what was removed: $note" -ForegroundColor Green }
} catch {
    Write-Problem $_.Exception
    $code = 1
} finally {
    if (!$Yes) { Read-Host 'Press Enter to close this window' | Out-Null }
}
exit $code
