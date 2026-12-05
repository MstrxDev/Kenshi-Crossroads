# Release kit: where every binary comes from

This file ships in every release kit as `licenses/STATUS.md`. `licenses/README.md` (the licence index), `licenses/packages.json`,
`licenses/binaries.json` and `licenses/sbom.spdx.json` list every package and program file with its hash; this page explains the origins.

## Programs

| Binary | Origin | Licence | Source |
|---|---|---|---|
| `host/Crossroads.World.exe`, `.dll`, `host/Crossroads.Protocol.dll` | Kenshi: Crossroads, built from this release's commit | GPL-3.0-or-later | `source/crossroads-source.zip` |
| `client/MeitouClient.exe`, `.dll`, `client/Meitou.*.dll` (and the host's `Meitou.*.dll`) | MeitouClient v0.24.0 (`5de4342`) with Crossroads' 14 stored diffs and code compiled in (`MEITOU-MODIFICATIONS.md`) | GPL-3.0-or-later with MeitouClient's additional permission | `source/MeitouClient-v0.24.0-5de4342.zip` + `source/crossroads-source.zip` |
| NuGet libraries (Silk.NET, BepuPhysics, DotRecast, Lib.Harmony, FreeTypeSharp, StbImageSharp, StbTrueTypeSharp, NVorbis, MoonSharp, Microsoft.Extensions.DependencyModel and others) | The published NuGet packages, unchanged | As each package states (MIT, Apache-2.0, Zlib, BSD-3-Clause, Unlicense or MIT) | Their own projects; versions and SHA-512 in the SBOM |
| .NET runtime (`Microsoft.NETCore.App.Runtime.win-x64` 11.0.0), apphosts | Microsoft, Authenticode-signed (apphosts stamped for each program) | MIT, with Microsoft's third-party notices beside each program | Microsoft's source release |

## Native libraries built by Crossroads

Built by `tools/native/build-native.ps1` from the official repositories at pinned commits, with Visual Studio's MSVC (14.51), CMake and
Ninja: Release, static C runtime (no Visual C++ redistributable needed), deterministic and independent of the build folder. Each exports the same functions as the NuGet binary
it replaces and imports only Windows system DLLs. `tools/native/native-pins.json` records the commits and hashes; the build refuses any
other result. Exact source: `source/native-sources.zip`.

| Binary | Built from | Replaces | Licence | SHA-256 |
|---|---|---|---|---|
| `client/freetype.dll` | FreeType 2.13.2 as FreeTypeSharp 3.1.0 pins it (`ryancheung/freetype` `7d3c6bb`, upstream `VER-2-13-2` with its `0001-Win64.patch`), with zlib 1.3.1 (`51b7f2a`) and libpng 1.6.50 (`2b97891`) linked in | FreeTypeSharp 3.1.0's binary | FreeType License (FTL, chosen of FTL or GPL-2.0); zlib; libpng-2.0 | `DBF471203CEEE673841500048C2DBDD08DCC8D599D9ACC64003377DFDCEDD343` |
| `client/soft_oal.dll` | OpenAL Soft 1.23.1 (`d3875f3`) | Silk.NET.OpenAL.Soft.Native 1.23.1's binary | LGPL-2.0-or-later (a separate DLL you may replace) | `D00783713A6266C6F7ACC38B3BD69D9C84699915FBBDB197EA31069DA4F30FF0` |
| `client/glfw3.dll` | GLFW 3.4 (`7b6aead`) | Ultz.Native.GLFW 3.4.0's binary | Zlib | `E71FC1F29471E9CEEB9AC1785AAD11703D48410FD5FA37B1D8EBD9E48A0835EE` |
| `client/shaderc_shared.dll` | shaderc `8c2e602` with glslang `efd24d7`, SPIRV-Tools `33e0256`, SPIRV-Headers `2a611a9` | Silk.NET.Shaderc.Native 2.23.0's binary | Apache-2.0; glslang BSD-3-Clause and others; SPIRV-Headers MIT-style | `BB109717747303F09E77CC66C3473908EF71F636EA2C444006DCABFC83914544` |

No NVIDIA or AMD runtime library ships in the kit.

## Embedded content

| Content | Where | Licence |
|---|---|---|
| High clouds | Crossroads' own code in `MeitouClient.dll` (`src/Crossroads.Replica/Engine/replacements/HighClouds.cs`); MeitouClient's adapted third-party cloud shader is not compiled or shipped | GPL-3.0-or-later |
| SMAA lookup tables, cirrus texture | Embedded in `MeitouClient.dll` by upstream | MIT; CC0 1.0 (MeitouClient's notices) |
| Lo-Fi Games' Kenshi logo, a third-party chat screenshot | **Left out** of the client and of the MeitouClient source archive (kit check K18) | — |
| Menu artwork | `client/crossroads/menu` | CC BY 4.0 for the rights the project holds; trademarks excluded (`licenses/ARTWORK-LICENSE.md`) |
| Cinzel typeface | `client/crossroads/fonts` | SIL Open Font License 1.1 |

## Signing and open items

- **Not code-signed.** The kit's own programs, MeitouClient's, the NuGet libraries and the natives above carry no Authenticode signature;
  the .NET runtime and Silk.NET binaries keep their publishers' signatures. SHA256SUMS, the SBOM and the provenance record are not
  signatures.
- **Not legal advice.** These records are engineering facts. No formal legal review of the name, the trademark use or the artwork has been
  made.
