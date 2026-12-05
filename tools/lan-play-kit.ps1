# Kenshi: Crossroads C11 assignment 2: the private LAN kit. GPL-3.0-or-later.
# Run through `.\tools\play.ps1 kit`, which checks the Meitou pin and makes the patched copies first (the stored diffs of tools/meitou-pin.json,
# as every build).
# Publishes the host (Crossroads.World) and the client (MeitouClient with the Crossroads replica) self-contained for win-x64, adds the launchers,
# the player guide, the licence and notice files, an inventory of every binary (hash, origin, Authenticode state) and the corresponding source,
# writes kit.json and makes one ZIP for both PCs. No Kenshi file is copied, nothing is signed, nothing is downloaded except the .NET packages
# the ordinary restore takes from nuget.org.
# Release preparation: -Release makes a release kit (tools/play.ps1 kit release): only from a clean, committed tree, named
# Kenshi-Crossroads-<version>-win-x64 and carrying the release identity of tools/release.json. Every kit now also carries an SPDX SBOM
# (licenses/sbom.spdx.json) and gets an unsigned provenance statement and a SHA256SUMS file beside its ZIP (tools/release-manifests.ps1).
param([Parameter(Mandatory = $true)][string]$Dotnet, [Parameter(Mandatory = $true)][string]$Workspace, [Parameter(Mandatory = $true)][string]$Meitou,
    [Parameter(Mandatory = $true)][string]$Patched, [Parameter(Mandatory = $true)][string]$Pin, [Parameter(Mandatory = $true)][string]$PlayRoot, [switch]$Release)
$ErrorActionPreference = 'Stop'
. (Join-Path $Workspace 'tools/release-manifests.ps1')
$startedUtc = (Get-Date).ToUniversalTime().ToString('o')
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$pinFile = Get-Content -LiteralPath (Join-Path $Workspace 'tools/meitou-pin.json') -Raw | ConvertFrom-Json
if ($pinFile.commit -ne $Pin) { throw "tools/meitou-pin.json names $($pinFile.commit), the build checked $Pin" }
$tag = $pinFile.tag

function Get-Sha256([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }
function Get-TextSha256([string]$Text) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Text))).Replace('-', '') } finally { $sha.Dispose() }
}

# ---- identity: the Crossroads commit, and a digest of uncommitted changes when there are any ----
$commit = (& git -C $Workspace rev-parse HEAD).Trim()
$status = @(& git -C $Workspace status --porcelain --untracked-files=all)
$build = 'c11lan-' + $commit.Substring(0, 7)
$wipDigest = $null
if ($status.Count -gt 0) {
    $parts = New-Object Text.StringBuilder
    [void]$parts.Append((& git -C $Workspace diff HEAD --binary | Out-String))
    foreach ($file in (& git -C $Workspace ls-files --others --exclude-standard)) { [void]$parts.Append("$file`n" + (Get-Sha256 (Join-Path $Workspace $file)) + "`n") }
    $wipDigest = (Get-TextSha256 $parts.ToString()).Substring(0, 8).ToLowerInvariant()
    $build += ".wip$wipDigest"
}
$stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmm')
$name = "Crossroads-LAN-$build-$stamp"
$releaseInfo = $null
if ($Release) {
    if ($status.Count -gt 0) { throw 'A release kit is built only from a clean, committed tree (git status shows changes).' }
    $releaseInfo = Get-Content -LiteralPath (Join-Path $Workspace 'tools/release.json') -Raw | ConvertFrom-Json
    if ($releaseInfo.version -notmatch '^v\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$') { throw "tools/release.json has no valid version: $($releaseInfo.version)" }
    $name = "Kenshi-Crossroads-$($releaseInfo.version)-win-x64"
}
$kits = Join-Path $PlayRoot 'kits'
$kit = Join-Path $kits $name
if (Test-Path -LiteralPath $kit) { Remove-Item -LiteralPath $kit -Recurse -Force }
New-Item -ItemType Directory -Path $kit | Out-Null
Write-Host "Kit $name (build $build)"

# ---- host and client, self-contained ----
$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '--disable-build-servers', '-p:NuGetAudit=false', '-p:DebugType=embedded',
    '--artifacts-path', (Join-Path $PlayRoot 'kit-artifacts'), "-p:MeitouRoot=$Meitou", "-p:CrossroadsPlayPatched=$Patched", "-p:CrossroadsBuild=$build", "-p:CrossroadsTargetFramework=$($pinFile.targetFramework)",
    ('-p:CustomAfterMicrosoftCommonTargets=' + (Join-Path $Workspace 'tools/Crossroads.Play.targets')), "-p:CrossroadsCommit=$commit")
if ($releaseInfo) { $common += @("-p:CrossroadsRelease=$($releaseInfo.version)", "-p:CrossroadsClassification=$($releaseInfo.classification)", "-p:CrossroadsDeveloper=$($releaseInfo.developer)") }
& $Dotnet publish (Join-Path $Workspace 'src/Crossroads.World/Crossroads.World.csproj') @common -o (Join-Path $kit 'host')
if ($LASTEXITCODE -ne 0) { throw 'Publishing the host failed' }
& $Dotnet publish (Join-Path $Meitou 'src/Meitou.Game/Meitou.Game.csproj') @common -o (Join-Path $kit 'client')
if ($LASTEXITCODE -ne 0) { throw 'Publishing the client failed' }
foreach ($required in @('host/Crossroads.World.exe', 'client/MeitouClient.exe')) { if (!(Test-Path -LiteralPath (Join-Path $kit $required))) { throw "Missing after publish: $required" } }
# C11 assignment 5: the main menu's artwork and typeface (tools/Crossroads.Play.targets publishes them beside the client); the flattened reference
# image is a design reference and never part of a kit.
foreach ($required in @('client/crossroads/menu/crossroads-background.png', 'client/crossroads/menu/crossroads-background-native.png', 'client/crossroads/menu/crossroads-logo.png',
        'client/crossroads/menu/crossroads-selection.png', 'client/crossroads/fonts/Cinzel-VariableFont_wght.ttf', 'client/crossroads/fonts/OFL.txt')) {
    if (!(Test-Path -LiteralPath (Join-Path $kit $required))) { throw "Missing after publish: $required" }
}
if (@(Get-ChildItem -LiteralPath $kit -Recurse -File | Where-Object { $_.Name -like '*menu-reference*' }).Count -gt 0) { throw 'The design reference image must not be in a kit' }
# C11 assignment 6: FreeType, OpenAL Soft, GLFW (and, since release preparation, shaderc) built by Crossroads from pinned sources (tools/native), checked against their verified hashes,
# in place of the NuGet binaries: known provenance, their exact source in the kit, and no Visual C++ redistributable needed on a tester's PC.
$nativeBuilt = @(& (Join-Path $Workspace 'tools/native/Install-NativeLibraries.ps1') -ClientFolder (Join-Path $kit 'client'))
if ($nativeBuilt.Count -ne 4) { throw 'The rebuilt native libraries were not all installed' }

# ---- launchers and guide ----
$launcher = Join-Path $kit 'kit'
New-Item -ItemType Directory -Path $launcher | Out-Null
foreach ($file in @('Crossroads.Kit.psm1', 'Host.ps1', 'Run-Host.ps1', 'Join.ps1', 'Play.ps1', 'Report-Problem.ps1', 'Uninstall.ps1', 'Test-NpcLifecycle.ps1', 'Test-NpcLifecycle.cmd',
        'Host-Test-Session.cmd', 'compatibility.json', 'feedback.json')) {
    Copy-Item -LiteralPath (Join-Path $Workspace "tools/kit/$file") -Destination $launcher
}
# C11 assignment 5: Play-Crossroads.cmd is the ordinary way to play (the game's own main menu); Host-World.cmd and Join-Game.cmd stay as the
# assignment 2 launchers (advanced and diagnostic use). C11 assignment 6: Report-Problem.cmd makes a problem report (never sent anywhere).
foreach ($file in @('Play-Crossroads.cmd', 'Report-Problem.cmd', 'Host-World.cmd', 'Join-Game.cmd', 'Uninstall.cmd')) { Copy-Item -LiteralPath (Join-Path $Workspace "tools/kit/$file") -Destination $kit }
Copy-Item -LiteralPath (Join-Path $Workspace 'START-HERE.md') -Destination (Join-Path $kit 'START-HERE.md')

# ---- licences and notices ----
$licenses = Join-Path $kit 'licenses'
New-Item -ItemType Directory -Path $licenses | Out-Null
foreach ($notice in @('LICENSE', 'MEITOU-LICENSE-EXCEPTION.md', 'MEITOU-THIRD-PARTY-NOTICES.md', 'THIRD-PARTY.md', 'MEITOU-MODIFICATIONS.md')) { Copy-Item -LiteralPath (Join-Path $Workspace $notice) -Destination $kit }
# Upstream Meitou's notices at the pin: they name every package below and its licence, with full texts for Harmony and DotRecast.
Copy-Item -LiteralPath (Join-Path $Meitou 'THIRD_PARTY_NOTICES.md') -Destination (Join-Path $licenses "MEITOU-$tag-THIRD_PARTY_NOTICES.md")
# Full licence texts the packages themselves do not carry (the legacy kit's verified set, plus GLFW's zlib licence, same text for 3.4).
Copy-Item -LiteralPath (Join-Path $Workspace 'native/c4-notices') -Destination (Join-Path $licenses 'native') -Recurse
Copy-Item -LiteralPath (Join-Path $Workspace 'native/c3-glfw/glfw-3.4/LICENSE.md') -Destination (Join-Path $licenses 'native/GLFW-LICENSE.md')
$licenseIndex = @'
# Licence texts for the components of this kit

| Component (package) | Licence | Text |
|---|---|---|
| Crossroads, MeitouClient (host, client, launchers) | GPL-3.0-or-later with Meitou's additional permission | ../LICENSE, ../MEITOU-LICENSE-EXCEPTION.md |
| .NET runtime (Microsoft.NETCore.App.Runtime.win-x64) | MIT, with its third-party notices | ../host/LICENSE.TXT, ../host/THIRD-PARTY-NOTICES.TXT (same beside ../client) |
| Microsoft.Extensions.DependencyModel, Microsoft.DotNet.PlatformAbstractions | MIT | packages/<package>/<version>/LICENSE.TXT |
| Silk.NET 2.23.0 (Core, Maths, GLFW, Input, Windowing, Vulkan, OpenAL, Shaderc) | MIT | native/SILK-LICENSE.md |
| glfw3.dll: GLFW 3.4 (tag 3.4, commit 7b6aead), built by Crossroads from that source (tools/native) | Zlib | native/GLFW-LICENSE.md; source: ../source/native-sources.zip |
| shaderc_shared.dll: shaderc 8c2e602 with glslang efd24d7, SPIRV-Tools 33e0256 and SPIRV-Headers 2a611a9, built by Crossroads from that source (tools/native; it replaces Silk.NET.Shaderc.Native 2.23.0's binary of the same commits) | Apache-2.0; glslang BSD-3-Clause/MIT-style | native/SHADERC-LICENSE.txt, GLSLANG-LICENSE.txt, SPIRV-TOOLS-LICENSE.txt, SPIRV-HEADERS-LICENSE.txt; source: ../source/native-sources.zip (shaderc/) |
| soft_oal.dll: OpenAL Soft 1.23.1 (commit d3875f3), built by Crossroads from that source (tools/native); separately replaceable | LGPL-2.0-or-later (its COPYING: GNU LGPL version 2) | native/OPENAL-COPYING.txt; source: ../source/native-sources.zip |
| freetype.dll: FreeType 2.13.2 as FreeTypeSharp 3.1.0 pins it (ryancheung/freetype 7d3c6bb: upstream VER-2-13-2 with its 0001-Win64.patch), with zlib 1.3.1 and libpng 1.6.50 linked in, built by Crossroads from those sources (tools/native) | FreeType License (FTL, chosen of FTL or GPL-2.0); libpng-2.0; zlib | native/FREETYPE-LICENSE.txt, LIBPNG-LICENSE.txt, ZLIB-LICENSE.txt; source: ../source/native-sources.zip |
| FreeTypeSharp 3.1.0 (the managed FreeType binding; its own freetype.dll is not shipped) | MIT | native/FREETYPESHARP-LICENSE.txt |
| BepuPhysics, BepuUtilities 2.4.0 | Apache-2.0 | native/SHADERC-LICENSE.txt (the Apache License 2.0 text) |
| DotRecast.Core, DotRecast.Recast 2026.3.1 | Zlib | MEITOU-PINTAG-THIRD_PARTY_NOTICES.md, section DotRecast |
| Lib.Harmony 3.0.0-rc.7 (0Harmony.dll with MonoMod and Mono.Cecil merged in), Lib.Harmony.Ref 3.0.0-rc.7 | MIT | packages/lib.harmony/3.0.0-rc.7/LICENSE; MEITOU-PINTAG-THIRD_PARTY_NOTICES.md, section Harmony |
| NVorbis 0.10.5 | MIT | packages/nvorbis/0.10.5/LICENSE |
| StbImageSharp 2.30.16, StbTrueTypeSharp 1.26.12 | Unlicense OR MIT; public domain | MEITOU-PINTAG-THIRD_PARTY_NOTICES.md, NuGet packages table |
| MoonSharp 3.0.0-beta.1 (the Lua interpreter of Meitou.Lua, in the client since Meitou v0.24.0's line; no Lua mod is loaded in a Crossroads game) | BSD-3-Clause (KopiLua parts; MIT parts) | packages/moonsharp/3.0.0-beta.1/LICENSE; MEITOU-PINTAG-THIRD_PARTY_NOTICES.md, section MoonSharp |
| SMAA lookup tables (AreaTex, SearchTex, embedded in MeitouClient.dll) | MIT | MEITOU-PINTAG-THIRD_PARTY_NOTICES.md, section SMAA |
| Cirrus texture (high-cirrus.png, embedded in MeitouClient.dll; "Clouds with Transparency" by wickedinsignia) | CC0 1.0 | MEITOU-PINTAG-THIRD_PARTY_NOTICES.md, section Cirrus Texture |
| High clouds (the altocumulus pattern in client/MeitouClient.dll) | Kenshi: Crossroads' own code (GPL-3.0-or-later), replacing the pattern Meitou adapted from "2D Clouds" by drift (Shadertoy): none of that pattern is in this kit (Meitou's notices still list it for Meitou's own builds) | ../MEITOU-MODIFICATIONS.md; source: ../source/crossroads-source.zip (src/Crossroads.Replica/Engine/replacements/HighClouds.cs) |
| Kenshi wordmark (Lo-Fi Games' logo, embedded in Meitou's own client) | not in this kit: left out of the game and out of the Meitou source archive | none |
| Cinzel (the main menu's typeface; client/crossroads/fonts, Google Fonts ofl/cinzel at commit 3dd7884) | SIL Open Font License 1.1 | fonts/Cinzel-OFL.txt (the same text beside the font), fonts/Cinzel-SOURCE.md |
| Kenshi: Crossroads main menu artwork (client/crossroads/menu: background, wordmark, brushstroke) | CC BY 4.0, for the rights the project holds in it; trademarks and names (Kenshi, Kenshi: Crossroads) excluded | ARTWORK-LICENSE.md, ../THIRD-PARTY.md |

packages.json lists every package the two programs name and the files copied from it; binaries.json lists every EXE and DLL with its hash,
origin and Authenticode state; sbom.spdx.json is the same in SPDX 2.3, with each NuGet package's SHA-512 as NuGet recorded it. STATUS.md: where
every native binary comes from, its corresponding source in ../source, and what remains open.
'@
[IO.File]::WriteAllText((Join-Path $licenses 'README.md'), $licenseIndex.Replace('PINTAG', $tag))
Copy-Item -LiteralPath (Join-Path $Workspace 'docs/kit-license-status.md') -Destination (Join-Path $licenses 'STATUS.md')
Copy-Item -LiteralPath (Join-Path $Workspace 'assets/menu/LICENSE.md') -Destination (Join-Path $licenses 'ARTWORK-LICENSE.md')
New-Item -ItemType Directory -Path (Join-Path $licenses 'fonts') | Out-Null
Copy-Item -LiteralPath (Join-Path $Workspace 'assets/fonts/cinzel/OFL.txt') -Destination (Join-Path $licenses 'fonts/Cinzel-OFL.txt')
Copy-Item -LiteralPath (Join-Path $Workspace 'assets/fonts/cinzel/SOURCE.md') -Destination (Join-Path $licenses 'fonts/Cinzel-SOURCE.md')
$packages = Join-Path $PlayRoot 'packages'
$packageRecords = @{}
foreach ($part in @('host', 'client')) {
    $depsFile = Get-ChildItem -LiteralPath (Join-Path $kit $part) -Filter '*.deps.json' | Where-Object { $_.Name -in @('Crossroads.World.deps.json', 'MeitouClient.deps.json') } | Select-Object -First 1
    $deps = Get-Content -LiteralPath $depsFile.FullName -Raw | ConvertFrom-Json
    foreach ($entry in $deps.libraries.PSObject.Properties) {
        $library = $entry.Value
        if ($library.type -notin @('package', 'runtimepack')) { continue }
        $packagePath = if ($library.type -eq 'runtimepack') { ($entry.Name -replace '^runtimepack\.', '').ToLowerInvariant() } else { $library.path }
        $source = Join-Path $packages $packagePath
        if (!(Test-Path -LiteralPath $source)) { throw "Package folder missing for its notices: $packagePath" }
        $copied = @()
        foreach ($file in (Get-ChildItem -LiteralPath $source -File -Recurse | Where-Object { $_.Name -match '^(LICENSE|LICENCE|NOTICE|THIRD.PARTY.NOTICES|COPYING|COPYRIGHT)' -or $_.Extension -eq '.nuspec' })) {
            $relative = $file.FullName.Substring($source.Length + 1)
            $destination = Join-Path $licenses ('packages/' + $packagePath + '/' + $relative)
            New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $destination -Force
            $copied += $relative
            if ($library.type -eq 'runtimepack' -and $file.Name -in @('LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')) { Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $kit "$part/$($file.Name)") -Force }
        }
        if (!$packageRecords.ContainsKey($entry.Name)) { $packageRecords[$entry.Name] = [pscustomobject]@{ Package = $entry.Name; UsedBy = @(); Files = $copied; LicenseTextIncluded = @($copied | Where-Object { $_ -notlike '*.nuspec' }).Count -gt 0 } }
        $packageRecords[$entry.Name].UsedBy += $part
    }
    foreach ($required in @('LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')) { if (!(Test-Path -LiteralPath (Join-Path $kit "$part/$required"))) { throw "Runtime notice missing in ${part}: $required" } }
}
[IO.File]::WriteAllText((Join-Path $licenses 'packages.json'), (ConvertTo-Json -InputObject @($packageRecords.Values | Sort-Object Package) -Depth 6))

# ---- every binary: hash, managed or native, the package a native one comes from, and its Authenticode state ----
$nativeIndex = @{}
# (-Include does not filter with -LiteralPath in Windows PowerShell 5.1: filter on the extension instead.)
function Test-Binary($File) { $File.Extension -in @('.dll', '.exe') }
foreach ($file in (Get-ChildItem -LiteralPath $packages -Recurse -File -ErrorAction SilentlyContinue | Where-Object { (Test-Binary $_) -and $_.FullName -match '[\\/]runtimes[\\/]win-x64[\\/]native[\\/]' })) {
    $key = $file.Name.ToLowerInvariant()
    if (!$nativeIndex.ContainsKey($key)) { $nativeIndex[$key] = @() }
    $nativeIndex[$key] += $file.FullName
}
$binaries = @()
foreach ($file in (Get-ChildItem -LiteralPath $kit -Recurse -File | Where-Object { Test-Binary $_ })) {
    $relative = $file.FullName.Substring($kit.Length + 1).Replace('\', '/')
    $hash = Get-Sha256 $file.FullName
    $managed = $true
    try { [void][Reflection.AssemblyName]::GetAssemblyName($file.FullName) } catch { $managed = $false }
    $origin = $null
    if (!$managed) {
        $built = $nativeBuilt | Where-Object { $relative -eq "client/$($_.File)" -and $_.SHA256 -eq $hash } | Select-Object -First 1
        if ($built) { $origin = $built.Origin }
        if (!$origin) { foreach ($candidate in @($nativeIndex[$file.Name.ToLowerInvariant()])) { if ($candidate -and (Get-Sha256 $candidate) -eq $hash) { $origin = $candidate.Substring($packages.Length + 1).Replace('\', '/'); break } } }
        if (!$origin -and $file.Name -in @('Crossroads.World.exe', 'MeitouClient.exe')) { $origin = '.NET apphost (Microsoft.NETCore.App.Host.win-x64), stamped with this application' }
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $file.FullName
    $binaries += [pscustomobject]@{ File = $relative; SHA256 = $hash; Bytes = $file.Length; Managed = $managed; NativeOrigin = $origin
        Authenticode = "$($signature.Status)"; Signer = $(if ($signature.SignerCertificate) { $signature.SignerCertificate.Subject } else { $null }); FileVersion = $file.VersionInfo.FileVersion }
}
[IO.File]::WriteAllText((Join-Path $licenses 'binaries.json'), (ConvertTo-Json -InputObject $binaries -Depth 4))
$unsigned = @($binaries | Where-Object { $_.Authenticode -ne 'Valid' })
$unmatched = @($binaries | Where-Object { -not $_.Managed -and -not $_.NativeOrigin })

# ---- corresponding source ----
$sourceDir = Join-Path $kit 'source'
New-Item -ItemType Directory -Path $sourceDir | Out-Null
$crossroadsZip = [IO.Compression.ZipFile]::Open((Join-Path $sourceDir 'crossroads-source.zip'), [IO.Compression.ZipArchiveMode]::Create)
try {
    # The whole repository (every tracked file, and untracked ones not ignored in a development kit).
    $files = @(& git -C $Workspace ls-files --cached --others --exclude-standard)
    # (The approved design reference image is a design reference, not source: it stays out of every kit.)
    foreach ($file in ($files | Select-Object -Unique | Where-Object { $_ -notlike 'assets/menu/reference/*' })) {
        $full = Join-Path $Workspace $file
        if (Test-Path -LiteralPath $full -PathType Leaf) { [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($crossroadsZip, $full, 'Crossroads/' + $file.Replace('\', '/'), [IO.Compression.CompressionLevel]::Optimal) }
    }
} finally { $crossroadsZip.Dispose() }
$meitouZip = Join-Path $sourceDir "MeitouClient-$tag-$($Pin.Substring(0, 7)).zip"
# The pinned upstream tree as committed (read from the checkout's object store; the checkout is not modified), without what no Crossroads build
# uses (tools/meitou-pin.json sourceArchiveExcludes: the website, the launcher's news, Lo-Fi Games' Kenshi wordmark, a screenshot of a third
# party's chat message) and without the files Crossroads replaces (their replacements are in crossroads-source.zip).
$excluded = @($pinFile.sourceArchiveExcludes) + @($pinFile.replacements | Where-Object { $_ } | ForEach-Object { $_.replaces })
& git -C $Meitou archive --format=zip --prefix=MeitouClient-$tag/ -o $meitouZip $Pin -- . @($excluded | ForEach-Object { ":(exclude)$_" })
if ($LASTEXITCODE -ne 0) { throw 'git archive of the pinned Meitou tree failed' }
$diffs = @($pinFile.diffs | ForEach-Object { $_.path })
# C11 assignment 6: the exact source of the native libraries Crossroads builds (git archives at the pinned commits, the build script and its pins).
$nativePins = Get-Content -LiteralPath (Join-Path $Workspace 'tools/native/native-pins.json') -Raw | ConvertFrom-Json
$nativeZip = Join-Path $Workspace 'build/native/source/native-sources.zip'
if ((Get-Sha256 $nativeZip) -ne $nativePins.sourceArchive.sha256) { throw 'build/native/source/native-sources.zip is not the verified source archive' }
Copy-Item -LiteralPath $nativeZip -Destination (Join-Path $sourceDir 'native-sources.zip')
$nativeLines = ($nativePins.sources | ForEach-Object { "  - $($_.name) $($_.tag), commit $($_.commit), $($_.url) ($($_.license))" }) -join "`n"
$sourceReadme = @"
# Corresponding source of this kit

- crossroads-source.zip: the Crossroads sources this kit was built from (commit $commit$(if ($wipDigest) { ", with uncommitted changes, digest $wipDigest" })).
- $([IO.Path]::GetFileName($meitouZip)): MeitouClient $tag, commit $Pin, as committed upstream (https://github.com/VlcekM/MeitouClient), without
  what no program in this kit uses ($($pinFile.sourceArchiveExcludes -join ', '): the website, the launcher's news, Lo-Fi Games' Kenshi wordmark
  and a screenshot of a third party's chat message, the last two also left out of the game) and without the file(s) Crossroads replaces:
  $(($pinFile.replacements | Where-Object { $_ } | ForEach-Object { "$($_.replaces) (by Crossroads' own $($_.path), inside crossroads-source.zip)" }) -join '; ').
- The client and the host compile the upstream projects with $($diffs.Count) Crossroads diffs applied to copies of $($pinFile.patchedFiles) upstream files
  (inside crossroads-source.zip, applied in this order by tools/play.ps1): $($diffs -join ', ').
- native-sources.zip: the exact source of client/freetype.dll, client/soft_oal.dll, client/glfw3.dll and client/shaderc_shared.dll, which Crossroads builds itself
  (tools/native/build-native.ps1: Visual Studio's MSVC, CMake and Ninja; Release, static C runtime, deterministic). Each library at its pinned commit:
$nativeLines
  Rebuild: run Crossroads\tools\native\build-native.ps1 (it fetches the same commits) and compare with the hashes in tools/native/native-pins.json.
  shaderc (folder shaderc/), built with its own CMake build and its dependencies in third_party/: $(($nativePins.shaderc.sources | ForEach-Object { "$($_.name) $($_.commit)" }) -join ', ').
- To rebuild: extract both archives side by side as Crossroads/ and MeitouClient-$tag/, install the .NET $($pinFile.dotnetSdk) SDK named in
  Crossroads/tools/meitou-pin.json, then run ``.\tools\play.ps1 kit`` in Crossroads/ (it refuses a Meitou checkout at another commit; the archive is not a
  git checkout, so check out $Pin from the upstream repository instead, or adjust the pin check).
"@
[IO.File]::WriteAllText((Join-Path $sourceDir 'README.md'), $sourceReadme)

# ---- kit.json ----
$sdk = (& $Dotnet --version).Trim()
$info = [ordered]@{ name = $name; build = $build; created = (Get-Date).ToUniversalTime().ToString('o'); crossroadsCommit = $commit; uncommittedChanges = ($status.Count -gt 0)
    uncommittedDigest = $wipDigest; meitou = [ordered]@{ tag = $tag; commit = $Pin }; dotnetSdk = $sdk; runtime = 'win-x64, self-contained'
    release = $(if ($releaseInfo) { [ordered]@{ project = $releaseInfo.project; version = $releaseInfo.version; classification = $releaseInfo.classification; developer = $releaseInfo.developer } } else { $null })
    diffs = @($diffs | ForEach-Object { [ordered]@{ file = $_; sha256 = (Get-Sha256 (Join-Path $Workspace $_)) } })
    replacements = @($pinFile.replacements | Where-Object { $_ } | ForEach-Object { [ordered]@{ file = $_.path; sha256 = (Get-Sha256 (Join-Path $Workspace $_.path)); replaces = $_.replaces } })
    sourceArchiveExcludes = @($pinFile.sourceArchiveExcludes)
    manifests = [ordered]@{ sbom = 'licenses/sbom.spdx.json'; provenance = '<kit>.provenance.json beside the ZIP (unsigned)'; checksums = '<kit>.SHA256SUMS beside the ZIP' }
    binaries = [ordered]@{ total = $binaries.Count; withoutValidAuthenticode = $unsigned.Count; nativeWithoutKnownOrigin = @($unmatched | ForEach-Object { $_.File }) }
    nativeBuiltFromSource = @($nativeBuilt | ForEach-Object { [ordered]@{ file = "client/$($_.File)"; sha256 = $_.SHA256; replaces = $_.Replaces; origin = $_.Origin } })
    nativeSourceArchive = [ordered]@{ file = 'source/native-sources.zip'; sha256 = $nativePins.sourceArchive.sha256 }
    compatibility = 'kit/compatibility.json'
    kenshiDataChecked = @('gamedata.base', 'Newwworld.mod', 'Dialogue.mod', 'rebirth.mod') }
[IO.File]::WriteAllText((Join-Path $launcher 'kit.json'), (ConvertTo-Json $info -Depth 6))

# ---- the software bill of materials (inside the kit, before the ZIP) ----
[void](New-KitSbom $kit $name $commit $pinFile $nativePins $binaries @($packageRecords.Values | Sort-Object Package) $packages $startedUtc)

# ---- checks: what must be there, and no Kenshi game file ----
foreach ($required in @('Play-Crossroads.cmd', 'kit/Play.ps1', 'Report-Problem.cmd', 'kit/Report-Problem.ps1', 'kit/compatibility.json', 'kit/feedback.json', 'source/native-sources.zip',
        'licenses/fonts/Cinzel-OFL.txt', 'Host-World.cmd', 'Join-Game.cmd', 'Uninstall.cmd', 'START-HERE.md', 'LICENSE', 'MEITOU-MODIFICATIONS.md', 'licenses/ARTWORK-LICENSE.md', 'kit/kit.json', 'kit/Crossroads.Kit.psm1',
        'licenses/packages.json', 'licenses/binaries.json', 'licenses/README.md', 'licenses/native/GLFW-LICENSE.md', 'licenses/native/OPENAL-COPYING.txt', 'licenses/sbom.spdx.json',
        'source/crossroads-source.zip', 'source/README.md')) {
    if (!(Test-Path -LiteralPath (Join-Path $kit $required))) { throw "Kit is missing $required" }
}
$kenshiLike = @(Get-ChildItem -LiteralPath $kit -Recurse -File | Where-Object { $_.Extension -in @('.mod', '.base', '.mesh', '.skeleton', '.anim', '.wem', '.bnk', '.pck', '.fcs', '.layout', '.imageset') })
if ($kenshiLike.Count -gt 0) { throw "Kit contains Kenshi-type game files: $(($kenshiLike | Select-Object -First 5 | ForEach-Object { $_.Name }) -join ', ')" }

# ---- one ZIP for both PCs ----
$zip = "$kit.zip"
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
# Entries named with forward slashes under the kit's folder (Windows PowerShell's CreateFromDirectory writes backslashes, which other tools misread).
$kitArchive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($f in Get-ChildItem -LiteralPath $kit -Recurse -File) {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($kitArchive, $f.FullName, "$name/" + $f.FullName.Substring($kit.Length + 1).Replace('\', '/'), [IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $kitArchive.Dispose() }
$zipHash = Get-Sha256 $zip
[IO.File]::WriteAllText("$zip.sha256", "$zipHash  $([IO.Path]::GetFileName($zip))`n")
# ---- beside the ZIP: its unsigned provenance and the checksums of what a release publishes ----
$provenance = New-KitProvenance $zip $commit $build $pinFile $nativePins $Workspace $sdk $(if ($releaseInfo) { $releaseInfo.version } else { $null }) $startedUtc ((Get-Date).ToUniversalTime().ToString('o'))
$sums = Write-Sha256Sums $kits @($zip, $provenance)
Move-Item -LiteralPath $sums -Destination "$kit.SHA256SUMS" -Force
[IO.File]::WriteAllText((Join-Path $kits 'latest.txt'), $zip)
Write-Host ''
Write-Host "Private LAN kit: $zip"
Write-Host ("  {0:N0} MB, SHA-256 {1}" -f ((Get-Item -LiteralPath $zip).Length / 1MB), $zipHash)
Write-Host "  build $build; $($binaries.Count) binaries, $($unsigned.Count) without a valid Authenticode signature; native binaries of unknown origin: $($unmatched.Count)"
Write-Host 'Copy the same ZIP to both PCs (a USB stick is best), extract it, and follow START-HERE.md.'
