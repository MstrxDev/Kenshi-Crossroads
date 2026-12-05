# Releasing

## Release identity

`tools/release.json` holds the identity a release kit carries: project, developer, tagline, version (`v0.1.0-alpha.1`), classification
(`Public Alpha I`) and the unofficial-project notice. `.\tools\play.ps1 kit release` refuses to run unless the working tree is clean and
committed, then embeds the identity and the commit in the host and the client (assembly metadata `CrossroadsBuild`, `CrossroadsCommit`,
`CrossroadsRelease`, `CrossroadsClassification`, `CrossroadsDeveloper`). The main menu's footer shows it. Development kits and workspace
builds have no release identity and say DEVELOPMENT BUILD.

Because the build id and commit are compiled in, **every kit built from a new commit changes `MeitouClient.dll` and the host's
`Crossroads.World.dll`, `Crossroads.World.exe` and `Crossroads.Protocol.dll`**, even if nothing else changed.

## Building a release

From a fresh clone of the release commit (no other changes in the tree):

```powershell
.\tools\bootstrap.ps1
.\tools\play.ps1 kit release
```

Outputs in `build/play/kits`:

| File | What |
|---|---|
| `Kenshi-Crossroads-<version>-win-x64.zip` | The kit |
| `Kenshi-Crossroads-<version>-win-x64.SHA256SUMS` | SHA-256 of the ZIP and the provenance file (`sha256sum -c` format) |
| `Kenshi-Crossroads-<version>-win-x64.provenance.json` | An in-toto Statement v1 with a SLSA provenance v1 predicate: the ZIP's hash, the commit, the MeitouClient pin, the native pins, the builder. **Unsigned**, and says so |
| inside the ZIP: `licenses/sbom.spdx.json` | SPDX 2.3: every program file with its SHA-256, every NuGet package with NuGet's SHA-512 |
| inside the ZIP: `source/` | The corresponding source: this repository at the commit, the pinned MeitouClient tree (less the excluded paths), the native libraries' sources |

None of these is a digital signature, and the documentation never calls them one. Release files are not code-signed; trusted signing is a
requirement for leaving alpha.

## Verifying a release

1. `.\tools\kit-check.ps1` — K1–K21 against the new kit.
2. `python -I tools/verify-package.py [--compare <extracted earlier kit>]` — C1 clean tree at the commit; C2 build identity; C3 hash chain
   (ZIP = SHA256SUMS = provenance); C4 ZIP = built folder; C5 source archive = committed tree; C6 MeitouClient source archive = pinned
   tree less exclusions; C7 diffs listed, committed and in the source; C8 diffs re-applied to the pristine pin = the compiled copies, and the
   upstream-derived files equal their reviewed post-images; C9 notices and source README current; C10 binary set against an earlier kit,
   with every differing binary listed.
3. `.\tools\play.ps1 test-only --graphical --only "TL"`, `.\tools\kit-smoke.ps1`, and any graphical check covering what changed (for example
   `GMM` for menu text).

## Reproducibility, stated precisely

- **Source reconstruction:** a clean clone, the pinned MeitouClient commit and the stored diffs reproduce the exact patched sources (C8).
- **Managed builds** are deterministic: two kit builds from the same commit with the same SDK were identical except `kit.json` (which records
  the build time).
- **Native libraries** are deterministic on the recorded MSVC toolchain and independent of the repository folder (identical builds from two
  different folders were verified); another MSVC version produces different bytes ([BUILDING.md](BUILDING.md)).
- Bit-for-bit reproduction of a published release by a third party has **not** been demonstrated; anyone can compare their build with the
  published SHA-256 values and the SBOM.

## Publishing (maintainer)

Tag the release commit `v<version>`, create a GitHub **pre-release** for alpha versions, attach the ZIP, `SHA256SUMS` and the provenance
file, and use [CHANGELOG.md](../../CHANGELOG.md) for the notes. Public history is never rewritten.
