# Kenshi: Crossroads C11 assignment 6: builds the game client's native libraries from pinned upstream sources (tools/native/native-pins.json).
# GPL-3.0-or-later. Sources are fetched from the official repositories at the pinned tags and checked against the pinned commits; each library is
# built with Visual Studio's MSVC, CMake and Ninja: Release, static C runtime (/MT), deterministic (/Brepro), no debug information.
# Output: build/native/out/{freetype.dll, soft_oal.dll, glfw3.dll, shaderc_shared.dll}, build/native/out/native-build.json (hashes, imports,
# exports) and
# build/native/source/native-sources.zip (git archives of the exact source of every library, this script and the pin file: the corresponding
# source). tools/native/Install-NativeLibraries.ps1 checks the results against the verified hashes in native-pins.json before any use.
# -Verify builds a second time in fresh folders and compares the hashes (reproducibility). -Offline uses sources already fetched.
# Never touches build/play or the engine checkout.
param([switch]$Verify, [switch]$Offline)
$ErrorActionPreference = 'Stop'
$workspace = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$pins = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'native-pins.json') -Raw | ConvertFrom-Json
$root = Join-Path $workspace 'build/native'
$src = Join-Path $root 'src'
$vs = 'C:\Program Files\Microsoft Visual Studio\18\Community'
if ($env:CROSSROADS_VS) { $vs = $env:CROSSROADS_VS }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
$cmake = Join-Path $vs 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
$ninja = Join-Path $vs 'Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe'
foreach ($tool in $vcvars, $cmake, $ninja) { if (!(Test-Path -LiteralPath $tool)) { throw "Missing build tool: $tool (Visual Studio with the C++ workload; set CROSSROADS_VS)" } }

# 1. Sources at the pinned commits.
New-Item -ItemType Directory -Path $src -Force | Out-Null
foreach ($s in $pins.sources) {
    $dir = Join-Path $src $s.name
    if (!(Test-Path -LiteralPath (Join-Path $dir '.git'))) {
        if ($Offline) { throw "Source $($s.name) not fetched and -Offline given" }
        New-Item -ItemType Directory -Path $dir -Force | Out-Null   # by commit (a tag can move; a branch does)
        & git -C $dir init --quiet; & git -C $dir remote add origin $s.url
        & git -C $dir fetch --quiet --depth 1 origin $s.commit
        if ($LASTEXITCODE -ne 0) { throw "Could not fetch $($s.name) $($s.commit)" }
        & git -C $dir -c advice.detachedHead=false checkout --quiet FETCH_HEAD
    }
    $head = (& git -C $dir rev-parse HEAD).Trim()
    if ($head -ne $s.commit) { throw "$($s.name) is at $head, expected $($s.commit) ($($s.tag))" }
    if (@(& git -C $dir status --porcelain).Count) { throw "$($s.name) source has local changes" }
}
# shaderc and its three pinned dependencies (tools/native/native-pins.json, shaderc), fetched by commit (release preparation: built here too).
foreach ($s in $pins.shaderc.sources) {
    $dir = Join-Path $src $s.name
    if (!(Test-Path -LiteralPath (Join-Path $dir '.git'))) {
        if ($Offline) { throw "Source $($s.name) not fetched and -Offline given" }
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        & git -C $dir init --quiet; & git -C $dir remote add origin $s.url
        & git -C $dir fetch --quiet --depth 1 origin $s.commit
        if ($LASTEXITCODE -ne 0) { throw "Could not fetch $($s.name) $($s.commit)" }
        & git -C $dir -c advice.detachedHead=false checkout --quiet FETCH_HEAD
    }
    if ((& git -C $dir rev-parse HEAD).Trim() -ne $s.commit) { throw "$($s.name) is not at $($s.commit)" }
    if (@(& git -C $dir status --porcelain).Count) { throw "$($s.name) source has local changes" }
}

# 2. The MSVC x64 environment, for this script only. The caller's process environment is put back exactly as it was when the script ends
# (also on failure): vcvars sets, among others, Platform=x64, which MSBuild reads, so a .NET build run later in the same PowerShell session
# (tools/play.ps1 build, then kit) would otherwise compile the AnyCPU libraries for x64.
$envBefore = @{}
foreach ($e in [Environment]::GetEnvironmentVariables('Process').GetEnumerator()) { $envBefore[[string]$e.Key] = [string]$e.Value }
function Restore-Environment {
    # Only what changed is touched: removing added variables and resetting changed ones (an untouched variable, empty or not, stays as it is).
    foreach ($k in @([Environment]::GetEnvironmentVariables('Process').Keys)) { if (!$envBefore.ContainsKey([string]$k)) { [Environment]::SetEnvironmentVariable([string]$k, $null, 'Process') } }
    foreach ($k in $envBefore.Keys) { if ([string][Environment]::GetEnvironmentVariable($k, 'Process') -cne $envBefore[$k]) { [Environment]::SetEnvironmentVariable($k, $envBefore[$k], 'Process') } }
}
try {
$installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'   # vcvars uses vswhere from here
if (Test-Path -LiteralPath $installer) { $env:PATH = $installer + ';' + $env:PATH }
$envLines = & cmd.exe /d /s /c "`"$vcvars`" >nul 2>nul && set"
if (!($envLines | Where-Object { $_ -match '^VCToolsVersion=' })) { throw "The MSVC environment could not be set up ($vcvars)" }
foreach ($line in $envLines) {
    # Only what vcvars changes (re-setting an unchanged variable, or one with an empty value, would delete an empty-valued variable).
    if ($line -match '^([^=]+)=(.*)$' -and $Matches[2] -ne '' -and [string][Environment]::GetEnvironmentVariable($Matches[1], 'Process') -cne $Matches[2]) {
        [Environment]::SetEnvironmentVariable($Matches[1], $Matches[2], 'Process')
    }
}
$env:PATH = (Split-Path $ninja) + ';' + $env:PATH
# Native tools write banners and warnings to stderr; Windows PowerShell 5.1 would turn those into errors under 'Stop': their exit codes decide.
$clVersion = & { $ErrorActionPreference = 'Continue'; ((& cl.exe 2>&1) | Select-Object -First 1).ToString().Trim() }

# Location independence: MSVC names C++ anonymous namespaces and lambdas (in RTTI) after a hash of each translation unit's absolute path, so
# the same sources built in another folder gave other bytes for the C++ libraries (OpenAL Soft, shaderc) while the C ones matched. /d1trimfile
# removes the native build root from those paths: every compile sees build/native-relative paths, whatever folder the repository is in.
$trimRoot = [IO.Path]::GetFullPath($root).TrimEnd('\')
if ($trimRoot -match ' ') { throw "The native build needs a repository path without spaces ($trimRoot): clone the repository into a folder such as C:\Dev." }
# First in each flag list: an argument ending in a backslash is mis-quoted by Windows PowerShell 5.1.
$trim = "/d1trimfile:$trimRoot\"

function Invoke-CMake([string]$Name, [string]$Source, [string]$Build, [string[]]$Options, [string]$Target) {
    $ErrorActionPreference = 'Continue'
    if (Test-Path -LiteralPath $Build) { Remove-Item -LiteralPath $Build -Recurse -Force }
    $common = @('-G', 'Ninja', '-S', $Source, '-B', $Build, '-DCMAKE_BUILD_TYPE=Release', "-DCMAKE_MAKE_PROGRAM=$ninja",
        '-DCMAKE_POLICY_VERSION_MINIMUM=3.5', '-DCMAKE_POLICY_DEFAULT_CMP0091=NEW', '-DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded',
        "-DCMAKE_C_FLAGS=$trim /Brepro", "-DCMAKE_CXX_FLAGS=$trim /Brepro /EHsc",
        '-DCMAKE_SHARED_LINKER_FLAGS=/Brepro', '-DCMAKE_STATIC_LINKER_FLAGS=/Brepro', '-DCMAKE_EXE_LINKER_FLAGS=/Brepro')
    $log = & $cmake @common @Options 2>&1
    if ($LASTEXITCODE -ne 0) { $log | Select-Object -Last 30 | ForEach-Object { Write-Host "$_" }; throw "$Name configure failed" }
    $buildArgs = @('--build', $Build)
    if ($Target) { $buildArgs += @('--target', $Target) }
    $log = & $cmake @buildArgs 2>&1
    if ($LASTEXITCODE -ne 0) { $log | Select-Object -Last 30 | ForEach-Object { Write-Host "$_" }; throw "$Name build failed" }
}

function Build-All([string]$Base) {
    $b = Join-Path $Base 'build'
    $zlibB = Join-Path $b 'zlib'; $pngB = Join-Path $b 'libpng'; $ftB = Join-Path $b 'freetype'; $alB = Join-Path $b 'openal-soft'; $glB = Join-Path $b 'glfw'
    # Each library is built from a fresh copy of its pinned commit (some builds write into their source folder: zlib renames zconf.h), with the
    # pin's own patch applied where it names one (FreeType: as the fork's Windows build does). The checkouts are never changed.
    function Copy-Source([string]$Name) {
        $s = $pins.sources | Where-Object { $_.name -eq $Name }
        $work = Join-Path $root 'work'   # the same path for every build (the verifying build included): nothing path-dependent differs
        New-Item -ItemType Directory -Path $work -Force | Out-Null
        $copy = Join-Path $work "$Name-src"
        if (Test-Path -LiteralPath $copy) { Remove-Item -LiteralPath $copy -Recurse -Force }
        $zip = Join-Path $work "$Name-src.zip"
        & git -C (Join-Path $src $Name) archive --format=zip -o $zip $s.commit
        if ($LASTEXITCODE -ne 0) { throw "git archive of $Name failed" }
        Expand-Archive -LiteralPath $zip -DestinationPath $copy
        if ($s.PSObject.Properties['patch'] -and $s.patch) {
            # Not inside the Crossroads repository (git apply in a repository's subfolder skips paths outside it): a plain patch in the copy.
            $ceiling = $env:GIT_CEILING_DIRECTORIES; $env:GIT_CEILING_DIRECTORIES = $work
            try { & { $ErrorActionPreference = 'Continue'; & git -C $copy apply --whitespace=nowarn --verbose $s.patch 2>&1 | Out-Null } }
            finally { $env:GIT_CEILING_DIRECTORIES = $ceiling }
            if ($LASTEXITCODE -ne 0) { throw "$($s.patch) does not apply to $Name $($s.commit)" }
        }
        $copy
    }
    $zlibSrc = Copy-Source 'zlib'; $pngSrc = Copy-Source 'libpng'; $ftSrc = Copy-Source 'freetype'; $alSrc = Copy-Source 'openal-soft'; $glSrc = Copy-Source 'glfw'
    if (!(Select-String -LiteralPath (Join-Path $ftSrc 'include\freetype\fttypes.h') -Pattern 'signed __int64  FT_Long' -Quiet)) { throw 'FreeType''s Win64 patch was not applied' }
    Invoke-CMake 'zlib' $zlibSrc $zlibB @('-DZLIB_BUILD_EXAMPLES=OFF') 'zlibstatic'
    $zlibLib = Join-Path $zlibB 'zlibstatic.lib'
    $zlibInc = $zlibSrc + ';' + $zlibB
    Invoke-CMake 'libpng' $pngSrc $pngB @('-DPNG_SHARED=OFF', '-DPNG_STATIC=ON', '-DPNG_TESTS=OFF', '-DPNG_TOOLS=OFF',
        '-DPNG_FRAMEWORK=OFF', "-DZLIB_LIBRARY=$zlibLib", "-DZLIB_INCLUDE_DIR=$zlibInc") 'png_static'
    $pngLib = (Get-ChildItem -LiteralPath $pngB -Filter 'libpng16_static.lib' -Recurse | Select-Object -First 1).FullName
    if (!$pngLib) { throw 'libpng static library not found' }
    $pngInc = $pngSrc + ';' + $pngB
    Invoke-CMake 'freetype' $ftSrc $ftB @('-DBUILD_SHARED_LIBS=ON', '-DFT_REQUIRE_ZLIB=ON', '-DFT_REQUIRE_PNG=ON',
        '-DFT_DISABLE_BZIP2=ON', '-DFT_DISABLE_BROTLI=ON', '-DFT_DISABLE_HARFBUZZ=ON',
        "-DZLIB_LIBRARY=$zlibLib", "-DZLIB_INCLUDE_DIR=$zlibInc", "-DPNG_LIBRARY=$pngLib", "-DPNG_PNG_INCLUDE_DIR=$pngInc") 'freetype'
    Invoke-CMake 'openal-soft' $alSrc $alB @('-DALSOFT_UTILS=OFF', '-DALSOFT_EXAMPLES=OFF', '-DALSOFT_INSTALL=OFF',
        '-DALSOFT_INSTALL_CONFIG=OFF', '-DALSOFT_INSTALL_HRTF_DATA=OFF', '-DALSOFT_INSTALL_AMBDEC_PRESETS=OFF', '-DALSOFT_INSTALL_EXAMPLES=OFF',
        '-DALSOFT_INSTALL_UTILS=OFF') 'OpenAL'
    Invoke-CMake 'glfw' $glSrc $glB @('-DBUILD_SHARED_LIBS=ON', '-DGLFW_BUILD_EXAMPLES=OFF', '-DGLFW_BUILD_TESTS=OFF',
        '-DGLFW_BUILD_DOCS=OFF', '-DGLFW_INSTALL=OFF') 'glfw'
    # Release preparation: shaderc_shared.dll from shaderc's own CMake build, its three dependencies where that build expects them
    # (third_party/glslang, spirv-tools, spirv-headers), each a fresh copy of its pinned commit. HLSL on and the SPIR-V optimizer in, as in
    # Silk.NET's binary; tests, examples and executables off. Install rules stay defined (never run): at these commits shaderc's skip-install
    # switch leaves glslang's on (it hands glslang the string "$<NOT:ON>") while it drops SPIRV-Tools', and glslang's export then fails. The
    # version headers its Python scripts write are fixed (SOURCE_DATE_EPOCH, a
    # forced SPIRV-Tools description) and git cannot see the Crossroads repository around the copy (GIT_CEILING_DIRECTORIES), so nothing in the
    # binary depends on the clock or the checkout.
    $scWork = Join-Path $root 'work'
    $scTree = Join-Path $scWork 'shaderc-src'
    if (Test-Path -LiteralPath $scTree) { Remove-Item -LiteralPath $scTree -Recurse -Force }
    foreach ($part in @(@('shaderc', '.'), @('glslang', 'third_party/glslang'), @('SPIRV-Tools', 'third_party/spirv-tools'), @('SPIRV-Headers', 'third_party/spirv-headers'))) {
        $s = $pins.shaderc.sources | Where-Object { $_.name -eq $part[0] }
        $zip = Join-Path $scWork "$($part[0])-src.zip"
        & git -C (Join-Path $src $part[0]) archive --format=zip -o $zip $s.commit
        if ($LASTEXITCODE -ne 0) { throw "git archive of $($part[0]) failed" }
        $dest = Join-Path $scTree $part[1]
        New-Item -ItemType Directory -Path $dest -Force | Out-Null
        & { $ErrorActionPreference = 'Continue'; & tar.exe -xf $zip -C $dest 2>&1 | Out-Null }
        if ($LASTEXITCODE -ne 0) { throw "Extracting $($part[0]) failed" }
    }
    $scB = Join-Path $b 'shaderc'
    $saved = @{ SOURCE_DATE_EPOCH = $env:SOURCE_DATE_EPOCH; FORCED_BUILD_VERSION_DESCRIPTION = $env:FORCED_BUILD_VERSION_DESCRIPTION; GIT_CEILING_DIRECTORIES = $env:GIT_CEILING_DIRECTORIES }
    $env:SOURCE_DATE_EPOCH = '1767225600'   # 2026-01-01T00:00:00Z
    $env:FORCED_BUILD_VERSION_DESCRIPTION = 'SPIRV-Tools ' + ($pins.shaderc.sources | Where-Object { $_.name -eq 'SPIRV-Tools' }).commit
    $env:GIT_CEILING_DIRECTORIES = $scWork
    try {
        Invoke-CMake 'shaderc' $scTree $scB @('-DSHADERC_SKIP_TESTS=ON', '-DSHADERC_SKIP_EXAMPLES=ON',
            '-DSHADERC_SKIP_COPYRIGHT_CHECK=ON', '-DSHADERC_ENABLE_SHARED_CRT=OFF', '-DSHADERC_ENABLE_WERROR_COMPILE=OFF',
            '-DSPIRV_SKIP_TESTS=ON', '-DSPIRV_SKIP_EXECUTABLES=ON', '-DSPIRV_WERROR=OFF', '-DENABLE_GLSLANG_BINARIES=OFF', '-DGLSLANG_TESTS=OFF',
            '-DENABLE_HLSL=ON', '-DENABLE_OPT=ON') 'shaderc_shared'
    } finally { foreach ($k in @($saved.Keys)) { [Environment]::SetEnvironmentVariable($k, $saved[$k], 'Process') } }
    $out = Join-Path $Base 'out'
    New-Item -ItemType Directory -Path $out -Force | Out-Null
    Copy-Item -LiteralPath (Get-ChildItem -LiteralPath $ftB -Filter 'freetype.dll' -Recurse | Select-Object -First 1).FullName -Destination (Join-Path $out 'freetype.dll') -Force
    Copy-Item -LiteralPath (Get-ChildItem -LiteralPath $alB -Filter 'OpenAL32.dll' -Recurse | Select-Object -First 1).FullName -Destination (Join-Path $out 'soft_oal.dll') -Force
    Copy-Item -LiteralPath (Get-ChildItem -LiteralPath $glB -Filter 'glfw3.dll' -Recurse | Select-Object -First 1).FullName -Destination (Join-Path $out 'glfw3.dll') -Force
    Copy-Item -LiteralPath (Get-ChildItem -LiteralPath $scB -Filter 'shaderc_shared.dll' -Recurse | Select-Object -First 1).FullName -Destination (Join-Path $out 'shaderc_shared.dll') -Force
    return $out
}

$sw = [Diagnostics.Stopwatch]::StartNew()
$out = Build-All $root
$dumpbin = (Get-Command dumpbin.exe).Source
$results = [ordered]@{}
foreach ($f in 'freetype.dll', 'soft_oal.dll', 'glfw3.dll', 'shaderc_shared.dll') {
    $p = Join-Path $out $f
    $imports = @(& $dumpbin /nologo /dependents $p | Where-Object { $_ -match '^\s+\S+\.dll\s*$' } | ForEach-Object { $_.Trim() })
    $exports = @(& $dumpbin /nologo /exports $p | Where-Object { $_ -match '^\s+\d+\s+[0-9A-F]+\s+[0-9A-F]+\s+\S+' }).Count
    $vcrt = @($imports | Where-Object { $_ -match '^(VCRUNTIME|MSVCP|MSVCR|CONCRT)' })
    if ($vcrt.Count) { throw "$f still imports the Visual C++ runtime: $($vcrt -join ', ')" }
    $results[$f] = [ordered]@{ sha256 = (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash; bytes = (Get-Item -LiteralPath $p).Length; exports = $exports; imports = $imports }
}
# Release preparation: shaderc_shared.dll must export every shaderc function the binary it replaces exports (Silk.NET.Shaderc binds them by
# name): compared with the Silk.NET.Shaderc.Native package's binary when the package is in the workspace's package folder.
$silk = Join-Path $workspace 'build/play/packages/silk.net.shaderc.native/2.23.0/runtimes/win-x64/native/shaderc_shared.dll'
function Get-ExportNames([string]$Path) { @(& $dumpbin /nologo /exports $Path | Where-Object { $_ -match '^\s+\d+\s+[0-9A-F]+\s+[0-9A-F]+\s+\S+' } | ForEach-Object { ($_.Trim() -split '\s+')[3] }) }
if (Test-Path -LiteralPath $silk) {
    $ours = Get-ExportNames (Join-Path $out 'shaderc_shared.dll')
    $theirs = @(Get-ExportNames $silk | Where-Object { $_ -like 'shaderc_*' })
    $missing = @($theirs | Where-Object { $ours -notcontains $_ })
    if ($theirs.Count -eq 0) { throw 'No shaderc export read from the replaced binary' }
    if ($missing.Count) { throw "shaderc_shared.dll lacks exports of the binary it replaces: $($missing -join ', ')" }
    $results['shaderc_shared.dll']['replacedExportsMatched'] = $theirs.Count
}
$reproducible = $null
if ($Verify) {
    $second = Build-All (Join-Path $root 'verify')
    $reproducible = $true
    foreach ($f in $results.Keys) {
        $h = (Get-FileHash -LiteralPath (Join-Path $second $f) -Algorithm SHA256).Hash
        $results[$f]['secondBuildSha256'] = $h
        if ($h -ne $results[$f].sha256) { $reproducible = $false }
    }
}

# 3. The corresponding source: a git archive of each library at its pinned commit, with this script and the pin file.
$sourceDir = Join-Path $root 'source'
if (Test-Path -LiteralPath $sourceDir) { Remove-Item -LiteralPath $sourceDir -Recurse -Force }
$stage = Join-Path $sourceDir 'stage'
New-Item -ItemType Directory -Path $stage -Force | Out-Null
foreach ($s in $pins.sources) {
    & git -C (Join-Path $src $s.name) archive --format=zip --prefix="$($s.name)-$($s.tag)/" -o (Join-Path $stage "$($s.name)-$($s.tag).zip") $s.commit
    if ($LASTEXITCODE -ne 0) { throw "git archive failed for $($s.name)" }
}
New-Item -ItemType Directory -Path (Join-Path $stage 'shaderc') | Out-Null
foreach ($s in $pins.shaderc.sources) {
    & git -C (Join-Path $src $s.name) archive --format=zip --prefix="$($s.name)-$($s.commit.Substring(0, 7))/" -o (Join-Path $stage "shaderc\$($s.name)-$($s.commit.Substring(0, 7)).zip") $s.commit
    if ($LASTEXITCODE -ne 0) { throw "git archive failed for $($s.name)" }
}
# The pin file without its own record of the archive's hash (that would make the archive name itself), then the build script.
$pinText = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'native-pins.json'))
[IO.File]::WriteAllText((Join-Path $stage 'native-pins.json'), [regex]::Replace($pinText, '(?m)^\s*"sourceArchive".*\r?\n', ''))
Copy-Item -LiteralPath $PSCommandPath -Destination $stage
# Deterministic: every staged file gets the same timestamp, so the archive (and its recorded hash) is the same on every build of these pins.
foreach ($f in Get-ChildItem -LiteralPath $stage -Recurse -File) { $f.LastWriteTimeUtc = [datetime]::new(2026, 1, 1, 0, 0, 0, [DateTimeKind]::Utc) }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$sourceZip = Join-Path $sourceDir 'native-sources.zip'
# Entries named with forward slashes, in a fixed order (Windows PowerShell's CreateFromDirectory writes backslashes, which other tools misread).
$archive = [IO.Compression.ZipFile]::Open($sourceZip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($f in (Get-ChildItem -LiteralPath $stage -Recurse -File | Sort-Object { $_.FullName.Substring($stage.Length + 1).Replace('\', '/') } -CaseSensitive)) {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $f.FullName, $f.FullName.Substring($stage.Length + 1).Replace('\', '/'), [IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $archive.Dispose() }

$record = [ordered]@{
    built = (Get-Date).ToUniversalTime().ToString('o'); seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
    compiler = $clVersion; cmake = ((& $cmake --version) | Select-Object -First 1); toolchain = $pins.toolchain
    sources = $pins.sources; shaderc = $pins.shaderc.sources; outputs = $results; reproducible = $reproducible
    sourceArchive = [ordered]@{ file = 'native-sources.zip'; sha256 = (Get-FileHash -LiteralPath $sourceZip -Algorithm SHA256).Hash; bytes = (Get-Item -LiteralPath $sourceZip).Length }
}
$record | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $out 'native-build.json') -Encoding UTF8
foreach ($f in $results.Keys) { '{0,-14} {1}  {2,8} bytes  {3} exports  imports: {4}' -f $f, $results[$f].sha256, $results[$f].bytes, $results[$f].exports, ($results[$f].imports -join ', ') }
"source archive: $sourceZip ($([math]::Round((Get-Item $sourceZip).Length / 1MB, 1)) MB)"
if ($Verify) { "reproducible (second clean build identical): $reproducible" }
"elapsed: $([math]::Round($sw.Elapsed.TotalSeconds))s"
} finally { Restore-Environment }
