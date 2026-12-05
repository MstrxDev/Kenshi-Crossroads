# Kenshi: Crossroads: obtains the pinned build dependencies a fresh clone needs, from their official sources, and checks the rest.
# GPL-3.0-or-later. Windows PowerShell 5.1 or PowerShell 7.
#
#   .\tools\bootstrap.ps1            # get what is missing, then report
#   .\tools\bootstrap.ps1 -Check     # report only; download nothing
#
# What it does (docs/development/BUILDING.md):
#   1. MeitouClient: clones the upstream repository (https://github.com/VlcekM/MeitouClient) into the checkout path tools/meitou-pin.json
#      names (default: a folder MeitouClient-v0.24.0 beside this repository) and checks out the pinned commit, detached. An existing checkout
#      must be at that commit with no local changes; it is never modified.
#   2. .NET SDK: downloads the exact SDK version tools/meitou-pin.json names (Microsoft's win-x64 ZIP, located through Microsoft's official
#      release metadata), verifies its SHA-512 against that metadata and extracts it to the path tools/meitou-pin.json names (default:
#      Toolchains/dotnet-sdk-<version>-win-x64 beside this repository). Nothing is installed system-wide. Skipped when CROSSROADS_DOTNET names an
#      SDK of that version.
#   3. Reports, without changing anything: Visual Studio with the C++ workload (needed once, to build the four native libraries from their
#      pinned sources: tools/native/build-native.ps1 fetches those sources itself), Git, and a Kenshi installation (KENSHI_PATH).
# Nothing from a Kenshi installation is downloaded or copied, ever.
param([switch]$Check)
$ErrorActionPreference = 'Stop'
$workspace = Split-Path -Parent $PSScriptRoot
$pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'meitou-pin.json') -Raw | ConvertFrom-Json
$problems = 0
function Say([string]$state, [string]$what) {
    $color = @{ 'OK' = 'Green'; 'GOT' = 'Green'; 'MISSING' = 'Yellow'; 'PROBLEM' = 'Red'; 'NOTE' = 'Gray' }[$state]
    Write-Host ('{0,-8} {1}' -f $state, $what) -ForegroundColor $color
}
function Get-Web([string]$url, [string]$file) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $old = $ProgressPreference; $ProgressPreference = 'SilentlyContinue'
    try { Invoke-WebRequest -Uri $url -OutFile $file -UseBasicParsing } finally { $ProgressPreference = $old }
}

# ---- Git ----
$git = Get-Command git -ErrorAction SilentlyContinue
if ($git) { Say 'OK' ("Git: " + (& git --version)) } else { Say 'PROBLEM' 'Git is not on PATH (https://git-scm.com).'; $problems++ }

# ---- 1. MeitouClient at the pin ----
$meitou = [IO.Path]::GetFullPath((Join-Path $workspace $pin.checkout))
$upstream = ($pin.release -replace '/releases/tag/.*$', '') + '.git'
if (Test-Path -LiteralPath (Join-Path $meitou '.git')) {
    $head = (& git -C $meitou rev-parse HEAD).Trim()
    $dirty = @(& git -C $meitou status --porcelain)
    if ($head -eq $pin.commit -and $dirty.Count -eq 0) { Say 'OK' "MeitouClient $($pin.tag) at $($pin.commit.Substring(0, 7)): $meitou" }
    else { Say 'PROBLEM' "MeitouClient checkout $meitou is at $head with $($dirty.Count) local change(s); the pin is $($pin.commit). Use a separate clean checkout."; $problems++ }
} elseif ($Check) {
    Say 'MISSING' "MeitouClient $($pin.tag) ($($pin.commit)) at $meitou (run without -Check to clone $upstream)"; $problems++
} elseif ($git) {
    if (Test-Path -LiteralPath $meitou) { throw "$meitou exists but is not a Git checkout; move it away first." }
    Say 'NOTE' "Cloning $upstream into $meitou ..."
    & git clone --quiet --no-checkout $upstream $meitou
    if ($LASTEXITCODE -ne 0) { throw "git clone $upstream failed" }
    & git -C $meitou -c advice.detachedHead=false checkout --quiet --detach $pin.commit
    if ($LASTEXITCODE -ne 0) { throw "Could not check out $($pin.commit)" }
    if ((& git -C $meitou rev-parse HEAD).Trim() -ne $pin.commit) { throw 'The MeitouClient checkout is not at the pinned commit' }
    Say 'GOT' "MeitouClient $($pin.tag) at $($pin.commit.Substring(0, 7)): $meitou"
}

# ---- 2. The pinned .NET SDK ----
$version = $pin.dotnetSdk
if ($env:CROSSROADS_DOTNET) { $dotnet = $env:CROSSROADS_DOTNET } else { $dotnet = [IO.Path]::GetFullPath((Join-Path $workspace $pin.dotnet)) }
function Get-SdkVersion([string]$exe) { try { (& $exe --version 2>$null | Select-Object -First 1).Trim() } catch { '' } }
if ((Test-Path -LiteralPath $dotnet) -and (Get-SdkVersion $dotnet) -eq $version) { Say 'OK' ".NET SDK $version`: $dotnet" }
elseif ($env:CROSSROADS_DOTNET) { Say 'PROBLEM' "CROSSROADS_DOTNET ($dotnet) is not the .NET SDK $version."; $problems++ }
elseif ($Check) { Say 'MISSING' ".NET SDK $version at $dotnet (run without -Check to download it from Microsoft)"; $problems++ }
else {
    $channel = ($version -split '\.')[0..1] -join '.'
    $metaUrl = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$channel/releases.json"
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ("crossroads-sdk-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmp | Out-Null
    try {
        Say 'NOTE' "Reading Microsoft's release metadata: $metaUrl"
        Get-Web $metaUrl (Join-Path $tmp 'releases.json')
        $meta = Get-Content -LiteralPath (Join-Path $tmp 'releases.json') -Raw | ConvertFrom-Json
        $file = $null
        foreach ($r in @($meta.releases)) {
            foreach ($s in @(@($r.sdk) + @($r.sdks))) {
                if ($s -and $s.version -eq $version) { $file = @($s.files | Where-Object { $_.name -eq 'dotnet-sdk-win-x64.zip' })[0] }
            }
            if ($file) { break }
        }
        if (!$file -or !$file.url -or !$file.hash) { throw "Microsoft's release metadata names no win-x64 ZIP for SDK $version" }
        $zip = Join-Path $tmp 'dotnet-sdk-win-x64.zip'
        Say 'NOTE' "Downloading $($file.url)"
        Get-Web $file.url $zip
        $sha = [Security.Cryptography.SHA512]::Create()
        $stream = [IO.File]::OpenRead($zip)
        try { $hash = -join ($sha.ComputeHash($stream) | ForEach-Object { $_.ToString('x2') }) } finally { $stream.Dispose() }
        if ($hash -ne $file.hash.ToLowerInvariant()) { throw "SHA-512 mismatch for the downloaded SDK (got $hash, Microsoft lists $($file.hash))" }
        Say 'OK' "SHA-512 matches Microsoft's release metadata"
        $target = Split-Path -Parent $dotnet
        if (Test-Path -LiteralPath $target) { throw "$target exists but holds no .NET SDK $version; move it away first." }
        New-Item -ItemType Directory -Path $target -Force | Out-Null
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $target)
        if ((Get-SdkVersion $dotnet) -ne $version) { throw "The extracted SDK at $target does not report version $version" }
        Say 'GOT' ".NET SDK $version`: $dotnet"
    } finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

# ---- 3. Reported only ----
$vs = 'C:\Program Files\Microsoft Visual Studio\18\Community'
if ($env:CROSSROADS_VS) { $vs = $env:CROSSROADS_VS }
if (Test-Path -LiteralPath (Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat')) { Say 'OK' "Visual Studio with C++: $vs" }
else { Say 'MISSING' "Visual Studio 2026 (18) with the 'Desktop development with C++' workload at $vs (or set CROSSROADS_VS). Needed to build the native libraries once (tools/native/build-native.ps1)."; $problems++ }
$kenshi = if ($env:KENSHI_PATH) { $env:KENSHI_PATH } else { 'C:\GOG Games\Kenshi' }
if ((Test-Path -LiteralPath (Join-Path $kenshi 'data\gamedata.base'))) { Say 'OK' "Kenshi installation: $kenshi (read only; never modified)" }
else { Say 'NOTE' "No Kenshi installation at $kenshi (set KENSHI_PATH). Engine-free tests and builds do not need one; world, graphical and kit tests do." }

if ($problems) { Write-Host "$problems item(s) need attention (see above)."; exit 1 }
Write-Host 'Ready: .\tools\play.ps1 build'
exit 0
