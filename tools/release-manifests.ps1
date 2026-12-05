# Kenshi: Crossroads release preparation (Package R). GPL-3.0-or-later. Dot-sourced by tools/lan-play-kit.ps1 (Windows PowerShell 5.1).
# The transparency records of a kit, all made by the build itself and none of them a signature: they let anyone check what a kit holds and
# rebuild it, and they say so plainly (none is a Microsoft-trusted Authenticode signature, and Windows does not read them):
#   New-KitSbom        licenses/sbom.spdx.json inside the kit: an SPDX 2.3 software bill of materials. Every program file (its SHA-256),
#                      every NuGet package with the SHA-512 NuGet recorded when it restored the package (dependency verification), the pinned
#                      Meitou engine, the native libraries with their pinned source commits, the .NET runtime, and Crossroads at its commit.
#   New-KitProvenance  <kit>.provenance.json beside the ZIP: an in-toto Statement (v1) with a SLSA provenance (v1) predicate naming the ZIP's
#                      SHA-256, the Crossroads commit, the engine pin, the stored diffs and replacements, the native source archive and the SDK.
#                      Unsigned: it records how the kit was built; it does not prove who built it.
#   Write-Sha256Sums   SHA256SUMS beside the ZIP: the ZIP, its provenance and its SBOM, in the usual "hash  name" form.

function Get-Sha256Hex([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

function ConvertTo-SpdxId([string]$Text) { 'SPDXRef-' + ([regex]::Replace($Text, '[^A-Za-z0-9.\-]', '-')) }

function New-KitSbom([string]$Kit, [string]$Name, [string]$Commit, $PinFile, $NativePins, $Binaries, $PackageRecords, [string]$Packages, [string]$Created) {
    $doc = [ordered]@{
        spdxVersion = 'SPDX-2.3'; dataLicense = 'CC0-1.0'; SPDXID = 'SPDXRef-DOCUMENT'; name = $Name
        documentNamespace = "urn:uuid:" + [guid]::NewGuid().ToString()
        creationInfo = [ordered]@{ created = $Created; creators = @('Tool: Kenshi Crossroads tools/lan-play-kit.ps1', 'Organization: Kenshi: Crossroads') }
        comment = 'Made by the kit build. A record for inspection and rebuilding; not a signature.'
        packages = New-Object System.Collections.ArrayList; files = New-Object System.Collections.ArrayList; relationships = New-Object System.Collections.ArrayList
    }
    $kitId = 'SPDXRef-Kit'
    [void]$doc.packages.Add([ordered]@{ SPDXID = $kitId; name = $Name; versionInfo = $Commit; downloadLocation = 'NOASSERTION'; filesAnalyzed = $true
        licenseConcluded = 'NOASSERTION'; licenseDeclared = 'GPL-3.0-or-later'; copyrightText = 'NOASSERTION'; supplier = 'Organization: Kenshi: Crossroads'
        comment = 'The kit: Crossroads (host, client module, launchers) and the MeitouClient engine with the stored Crossroads diffs and replacements.' })
    [void]$doc.relationships.Add([ordered]@{ spdxElementId = 'SPDXRef-DOCUMENT'; relationshipType = 'DESCRIBES'; relatedSpdxElement = $kitId })
    $meitouId = 'SPDXRef-MeitouClient'
    [void]$doc.packages.Add([ordered]@{ SPDXID = $meitouId; name = 'MeitouClient'; versionInfo = $PinFile.tag; downloadLocation = "git+https://github.com/VlcekM/MeitouClient@$($PinFile.commit)"
        filesAnalyzed = $false; licenseConcluded = 'NOASSERTION'; licenseDeclared = 'GPL-3.0-or-later'; copyrightText = 'NOASSERTION'
        externalRefs = @([ordered]@{ referenceCategory = 'PERSISTENT-ID'; referenceType = 'gitoid'; referenceLocator = "gitoid:commit:sha1:$($PinFile.commit)" })
        comment = "Compiled from the pinned commit with $(@($PinFile.diffs).Count) stored Crossroads diffs and $(@($PinFile.replacements).Count) replaced file(s) (source/README.md)." })
    [void]$doc.relationships.Add([ordered]@{ spdxElementId = $kitId; relationshipType = 'CONTAINS'; relatedSpdxElement = $meitouId })
    foreach ($s in @($NativePins.sources) + @($NativePins.shaderc.sources)) {
        $id = ConvertTo-SpdxId ('Native-' + $s.name)
        [void]$doc.packages.Add([ordered]@{ SPDXID = $id; name = $s.name; versionInfo = $(if ($s.PSObject.Properties['tag']) { $s.tag } else { $s.commit.Substring(0, 7) })
            downloadLocation = "git+$($s.url)@$($s.commit)"; filesAnalyzed = $false; licenseConcluded = 'NOASSERTION'; licenseDeclared = 'NOASSERTION'; copyrightText = 'NOASSERTION'
            comment = "Built from source by tools/native/build-native.ps1 at commit $($s.commit) ($($s.license)); source in source/native-sources.zip." })
        [void]$doc.relationships.Add([ordered]@{ spdxElementId = $kitId; relationshipType = 'CONTAINS'; relatedSpdxElement = $id })
    }
    foreach ($r in @($PackageRecords)) {
        $parts = $r.Package -split '/'
        if ($parts.Count -lt 2) { continue }
        $parts[0] = $parts[0] -replace '^runtimepack\.', ''   # the .NET runtime pack, as deps.json names it
        $id = ConvertTo-SpdxId ('NuGet-' + $r.Package)
        $pkg = [ordered]@{ SPDXID = $id; name = $parts[0]; versionInfo = $parts[1]; downloadLocation = "https://www.nuget.org/api/v2/package/$($parts[0])/$($parts[1])"
            filesAnalyzed = $false; licenseConcluded = 'NOASSERTION'; licenseDeclared = 'NOASSERTION'; copyrightText = 'NOASSERTION'
            externalRefs = @([ordered]@{ referenceCategory = 'PACKAGE-MANAGER'; referenceType = 'purl'; referenceLocator = "pkg:nuget/$($parts[0])@$($parts[1])" }) }
        # The SHA-512 NuGet wrote when it restored (and verified) the package: dependency verification against nuget.org's own record.
        $folder = Join-Path $Packages ($parts[0].ToLowerInvariant() + '\' + $parts[1].ToLowerInvariant())
        $sha = @(Get-ChildItem -LiteralPath $folder -Filter '*.nupkg.sha512' -ErrorAction SilentlyContinue | Select-Object -First 1)
        if ($sha.Count) {
            $hex = -join ([Convert]::FromBase64String((Get-Content -LiteralPath $sha[0].FullName -Raw).Trim()) | ForEach-Object { $_.ToString('x2') })
            $pkg['checksums'] = @([ordered]@{ algorithm = 'SHA512'; checksumValue = $hex })
        }
        [void]$doc.packages.Add($pkg)
        [void]$doc.relationships.Add([ordered]@{ spdxElementId = $kitId; relationshipType = 'CONTAINS'; relatedSpdxElement = $id })
    }
    $i = 0
    foreach ($b in @($Binaries)) {
        $i++
        $fid = "SPDXRef-File-$i"
        [void]$doc.files.Add([ordered]@{ SPDXID = $fid; fileName = './' + $b.File; checksums = @([ordered]@{ algorithm = 'SHA256'; checksumValue = $b.SHA256.ToLowerInvariant() })
            licenseConcluded = 'NOASSERTION'; copyrightText = 'NOASSERTION'
            comment = $(if ($b.NativeOrigin) { "native: $($b.NativeOrigin)" } elseif ($b.Managed) { 'managed assembly' } else { 'program file' }) + "; Authenticode: $($b.Authenticode)" })
        [void]$doc.relationships.Add([ordered]@{ spdxElementId = $kitId; relationshipType = 'CONTAINS'; relatedSpdxElement = $fid })
    }
    $out = Join-Path $Kit 'licenses\sbom.spdx.json'
    [IO.File]::WriteAllText($out, (ConvertTo-Json $doc -Depth 8), (New-Object Text.UTF8Encoding($false)))
    $out
}

function New-KitProvenance([string]$Zip, [string]$Commit, [string]$Build, $PinFile, $NativePins, [string]$Workspace, [string]$Sdk, $Release, [string]$Started, [string]$Finished) {
    $diffs = @($PinFile.diffs | ForEach-Object { [ordered]@{ uri = "file:$($_.path)"; digest = [ordered]@{ sha256 = (Get-Sha256Hex (Join-Path $Workspace $_.path)) } } })
    $repl = @($PinFile.replacements | Where-Object { $_ } | ForEach-Object { [ordered]@{ uri = "file:$($_.path)"; digest = [ordered]@{ sha256 = (Get-Sha256Hex (Join-Path $Workspace $_.path)) }; annotations = [ordered]@{ replaces = $_.replaces } } })
    $statement = [ordered]@{
        _type = 'https://in-toto.io/Statement/v1'
        subject = @([ordered]@{ name = [IO.Path]::GetFileName($Zip); digest = [ordered]@{ sha256 = (Get-Sha256Hex $Zip) } })
        predicateType = 'https://slsa.dev/provenance/v1'
        predicate = [ordered]@{
            buildDefinition = [ordered]@{
                buildType = 'urn:kenshi-crossroads:build:play.ps1-kit:v1'
                externalParameters = [ordered]@{ crossroadsCommit = $Commit; build = $Build; release = $Release; command = $(if ($Release) { 'tools/play.ps1 kit release' } else { 'tools/play.ps1 kit' }) }
                internalParameters = [ordered]@{ dotnetSdk = $Sdk; targetFramework = $PinFile.targetFramework; runtime = 'win-x64, self-contained' }
                resolvedDependencies = @(
                    [ordered]@{ uri = "git+https://github.com/VlcekM/MeitouClient@refs/tags/$($PinFile.tag)"; digest = [ordered]@{ gitCommit = $PinFile.commit } },
                    [ordered]@{ uri = 'file:build/native/source/native-sources.zip'; digest = [ordered]@{ sha256 = $NativePins.sourceArchive.sha256.ToLowerInvariant() } }
                ) + $diffs + $repl
            }
            runDetails = [ordered]@{
                builder = [ordered]@{ id = 'urn:kenshi-crossroads:builder:local-windows' }
                metadata = [ordered]@{ invocationId = [guid]::NewGuid().ToString(); startedOn = $Started; finishedOn = $Finished }
            }
        }
        comment = 'Unsigned provenance written by the kit build: how this ZIP was made and from what. Not a signature, and not read by Windows.'
    }
    $out = $Zip -replace '\.zip$', '.provenance.json'
    [IO.File]::WriteAllText($out, (ConvertTo-Json $statement -Depth 10), (New-Object Text.UTF8Encoding($false)))
    $out
}

function Write-Sha256Sums([string]$Folder, [string[]]$Files) {
    $lines = foreach ($f in $Files) { "$(Get-Sha256Hex $f)  $([IO.Path]::GetFileName($f))" }
    $out = Join-Path $Folder 'SHA256SUMS'
    [IO.File]::WriteAllText($out, (($lines -join "`n") + "`n"), (New-Object Text.UTF8Encoding($false)))
    $out
}
