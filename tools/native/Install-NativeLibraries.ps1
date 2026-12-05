# Kenshi: Crossroads C11 assignment 6: puts the client's rebuilt native libraries (tools/native/build-native.ps1) into a client folder, in place of
# the NuGet binaries, after checking each file against the verified hashes in tools/native/native-pins.json. Builds them first when missing
# (needs Visual Studio with C++; sources are fetched at the pinned commits). Refuses anything else. GPL-3.0-or-later.
# Returns one record per library: file, sha256, the package binary it replaced and the source it was built from.
param([Parameter(Mandatory = $true)][string]$ClientFolder)
$ErrorActionPreference = 'Stop'
$workspace = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$pins = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'native-pins.json') -Raw | ConvertFrom-Json
$out = Join-Path $workspace 'build/native/out'
$names = @('freetype.dll', 'soft_oal.dll', 'glfw3.dll', 'shaderc_shared.dll')
function Test-Outputs {
    foreach ($n in $names) {
        $p = Join-Path $out $n
        if (!(Test-Path -LiteralPath $p) -or (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash -ne $pins.outputs.$n.sha256) { return $false }
    }
    $zip = Join-Path $workspace 'build/native/source/native-sources.zip'
    (Test-Path -LiteralPath $zip) -and (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -eq $pins.sourceArchive.sha256
}
if (!(Test-Outputs)) {
    Write-Host 'Building the native libraries from their pinned sources (tools/native/build-native.ps1)...'
    & (Join-Path $PSScriptRoot 'build-native.ps1') | Out-Host
    if (!(Test-Outputs)) { throw 'The rebuilt native libraries do not match the verified hashes in tools/native/native-pins.json' }
}
if (!(Test-Path -LiteralPath $ClientFolder)) { throw "No client folder: $ClientFolder" }
$sources = @{ 'freetype.dll' = 'freetype'; 'soft_oal.dll' = 'openal-soft'; 'glfw3.dll' = 'glfw'; 'shaderc_shared.dll' = 'shaderc' }
foreach ($n in $names) {
    # A self-contained publish (the kit) puts the win-x64 natives beside the game; a workspace build keeps them under runtimes\win-x64\native.
    $targets = @(@((Join-Path $ClientFolder $n), (Join-Path $ClientFolder "runtimes\win-x64\native\$n")) | Where-Object { Test-Path -LiteralPath $_ })
    if ($targets.Count -eq 0) { throw "The client folder has no $n to replace (did the package layout change?)" }
    foreach ($target in $targets) {
        Copy-Item -LiteralPath (Join-Path $out $n) -Destination $target -Force
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $pins.outputs.$n.sha256) { throw "Copying $n failed" }
    }
    if ($n -eq 'shaderc_shared.dll') {
        $parts = @($pins.shaderc.sources | ForEach-Object { "$($_.name) $($_.commit.Substring(0, 7))" }) -join ', '
        $origin = "built from source by tools/native/build-native.ps1: $parts (shaderc's CMake build, HLSL and the SPIR-V optimizer in); source in source/native-sources.zip (shaderc/)"
    } else {
        $s = $pins.sources | Where-Object { $_.name -eq $sources[$n] }
        $extra = if ($n -eq 'freetype.dll') { ' (FreeType 2.13.2 as FreeTypeSharp 3.1.0 pins it) with its 0001-Win64.patch applied, zlib v1.3.1 and libpng v1.6.50 linked in' } else { '' }
        $origin = "built from source by tools/native/build-native.ps1: $($s.name) $($s.tag) ($($s.commit))$extra; source in source/native-sources.zip"
    }
    [pscustomobject]@{ File = $n; SHA256 = $pins.outputs.$n.sha256; Replaces = $pins.outputs.$n.replaces; Origin = $origin }
}
