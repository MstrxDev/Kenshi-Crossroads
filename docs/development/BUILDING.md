# Building Kenshi: Crossroads from source

Everything below uses only this repository and public sources. Kenshi's own files are never downloaded, copied or committed: tests that need
a world read your legitimately acquired installation in place and never change it.

## Prerequisites

| | Version | Obtained by |
|---|---|---|
| Windows | 10 or 11, x64 | — |
| Git | any recent | <https://git-scm.com> |
| PowerShell | Windows PowerShell 5.1 (built in) or PowerShell 7 | — |
| .NET SDK | exactly **11.0.100** (`tools/meitou-pin.json`, `dotnetSdk`) | `tools/bootstrap.ps1` downloads Microsoft's win-x64 ZIP and verifies its SHA-512 against Microsoft's release metadata; or set `CROSSROADS_DOTNET` to your own `dotnet.exe` of that version |
| MeitouClient | release **v0.24.0**, commit `5de4342aa41a45e22420da4642bd846a990dd58f` | `tools/bootstrap.ps1` clones <https://github.com/VlcekM/MeitouClient> and checks out that commit |
| Visual Studio 2026 (18) | with the **Desktop development with C++** workload (MSVC, Windows SDK, CMake and Ninja are used from it) | Visual Studio installer. Needed once, to build the four native libraries; `CROSSROADS_VS` can point at another installation folder |
| Python | 3.x | Used by the package verifier and perf scripts only |
| Kenshi | 1.0.65 recommended (GOG tested) | Your own copy. `KENSHI_PATH` (default `C:\GOG Games\Kenshi`). Not needed for building or for the engine-free tests |

Nothing is installed system-wide by the scripts. NuGet packages are restored into `build/play/packages` from nuget.org with the
versions the projects pin.

## Layout on disk

`tools/meitou-pin.json` names paths relative to this repository. With the defaults:

```
<any folder>/
  Kenshi-Crossroads/                        this repository
  MeitouClient-v0.24.0/                     the pinned MeitouClient checkout (never edited)
  Toolchains/dotnet-sdk-11.0.100-win-x64/   the pinned .NET SDK
```

## Steps

```powershell
git clone https://github.com/MstrxDev/Kenshi-Crossroads.git
cd Kenshi-Crossroads
.\tools\bootstrap.ps1          # MeitouClient at the pin, the .NET SDK; reports Visual Studio, Git and Kenshi
.\tools\play.ps1 build         # patches MeitouClient copies, builds host, client and tests; builds the natives the first time
```

The first build also runs `tools/native/build-native.ps1`, which fetches FreeType, zlib, libpng, OpenAL Soft, GLFW, shaderc, glslang,
SPIRV-Tools and SPIRV-Headers from their official repositories at the commits in `tools/native/native-pins.json`, builds them with MSVC and
checks the results against the hashes recorded there (see "Native libraries" below). Outputs: `build/play/artifacts/bin/...`.

### Run it

```powershell
$env:KENSHI_PATH = 'D:\Games\Kenshi'                 # if Kenshi is not in the default GOG folder
.\tools\play.ps1 test-only --only "L,NAV,LC,SC"      # engine-free checks, seconds, no Kenshi needed
.\tools\play.ps1 kit                                 # a development kit under build/play/kits; extract it and run Play-Crossroads.cmd
```

The development kit is the easiest way to play a build: extract it twice (one folder per player), start one copy, CREATE WORLD, HOST AND
PLAY with NETWORK: THIS PC, invite, and join from the second copy. Its menu footer says DEVELOPMENT BUILD. Test suites:
[TESTING.md](TESTING.md).

`.\tools\play.ps1 client` and `.\tools\play.ps1 host ...` start the workspace builds directly; a hand-started workspace client needs
`DOTNET_ROOT` set to the pinned SDK folder.

## Native libraries and reproducibility

The kit ships four native DLLs built by Crossroads from pinned sources (`freetype.dll`, `soft_oal.dll`, `glfw3.dll`, `shaderc_shared.dll`).
`tools/native/Install-NativeLibraries.ps1` accepts only outputs whose SHA-256 equals `tools/native/native-pins.json`. Those hashes were
produced with the exact toolchain recorded in that file (Visual Studio 18, MSVC 14.51.36231, Windows SDK 10.0.26100.0). The builds are
deterministic (`/Brepro`, static CRT) and were byte-identical across rebuilds on that toolchain, but **another MSVC version will normally
produce different bytes**, and the check then stops the build. The same check covers the native source archive
(`build/native/source/native-sources.zip`, `sourceArchive` in the pin file), which is assembled with `git archive` and therefore also depends
on Git's line-ending setting: the recorded hash was made with Git for Windows' default `core.autocrlf=true`. So:

- to reproduce the release bit for bit, use the recorded toolchain;
- for development with a different toolchain, `$env:CROSSROADS_NATIVE = 'package'` keeps the NuGet packages' own native binaries in
  workspace builds (a development escape only: the kit builder always uses the verified Crossroads-built ones);
- updating `native-pins.json` to new hashes is a deliberate change to review like any other.

The native build is independent of where the repository is: it passes MSVC `/d1trimfile:` with the `build/native` folder, so C++
anonymous-namespace and lambda names no longer depend on the absolute path (verified: identical results from two different folders).

## Common problems

| Symptom | Cause |
|---|---|
| "Pinned Meitou checkout missing" / "is at ..., expected ..." / "has local changes" | Run `tools/bootstrap.ps1`; never edit the pinned checkout (changes go in stored diffs) |
| "The .NET 11.0.100 SDK named in tools/meitou-pin.json is missing" | Run `tools/bootstrap.ps1`, or set `CROSSROADS_DOTNET` |
| "Missing build tool: ...vcvars64.bat" | Install Visual Studio with the C++ workload, or set `CROSSROADS_VS` |
| "The rebuilt native libraries do not match the verified hashes" | A different MSVC version (see above) |
| "<diff> does not apply to the pinned upstream files" | The pinned checkout is not at the pin, or a diff was edited incorrectly |
| `dotnet` says "The command could not be loaded" | Run the scripts from the repository root (its `global.json`), not from another folder |
| `fatal error C1056: cannot update the time date stamp field` during the native build | Another program (often real-time antivirus scanning) briefly held a file the compiler had just written. Run the build again; do not add antivirus exclusions |
| "The native build needs a repository path without spaces" | Clone the repository into a folder whose path has no spaces |
