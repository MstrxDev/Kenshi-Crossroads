# Compatibility

"Tested" below means the release's automated acceptance ran on that configuration. Anything else is **untested**: it may work, but it has not
been verified, and it is not called supported. The release kit carries the same information in `kit\compatibility.json`, which the
launcher's PC check uses (it shows OK, UNTESTED, WARNING or PROBLEM per item).

## Tested

| | |
|---|---|
| Windows | Windows 11 Pro, build 26300, 64-bit, **Smart App Control Off** |
| Graphics | NVIDIA GeForce RTX 4060 Ti (16 GB), driver **621.47** for the final checks of this release. Earlier testing of the same engine and patches used driver 621.24 |
| Kenshi | Kenshi 1.0.65 x64 (GOG), base game files unchanged |
| Display | 1920 × 1080. The menu was also rendered off-screen at exactly 2560 × 1440 and 3840 × 2160; larger windows on a real monitor of that size were not tested |
| Network | One PC (host and two game windows, automated). Earlier builds also ran on two PCs on a home network (a Windows 11 Home laptop with Smart App Control Off); this release was not retested there |

## Requirements (untested beyond the configuration above)

| | |
|---|---|
| Windows | Windows 11, or Windows 10 version 22H2 (build 19045), 64-bit. Windows 10 is untested |
| Graphics | Vulkan support and a current driver; about 3 GB of video memory or more recommended. **AMD and Intel graphics are untested.** Crossroads does not require NVIDIA hardware; other GPUs are simply not verified yet |
| Kenshi | A legitimately acquired installation (GOG or Steam). The **Steam** version is untested. Both players' base game files must be identical |
| Disk | About 2 GB where the kit is extracted, about 2 GB on the user-profile drive (caches) |
| Runtime | Nothing to install: the .NET runtime is inside the kit, no Visual C++ redistributable is needed |

No minimum graphics-driver version is established.

## Windows security features

| Configuration | Status |
|---|---|
| Smart App Control **Off** | Tested |
| Smart App Control **On** | **Known limitation of this alpha.** Windows may refuse one of the game's unsigned files; the game then closes with a message naming the file. That message path was designed but has not been exercised against a real block |
| Smart App Control **Evaluation** mode | Untested. Windows can switch Smart App Control On by itself, and the limitation then applies |
| Microsoft Defender SmartScreen, downloaded files (Mark of the Web) | Untested. SmartScreen may warn about an unrecognised download; that is a reputation warning, not a malware finding |
| Antivirus | Untested beyond Microsoft Defender's defaults on the test PC |

Crossroads never asks you to turn off Smart App Control, SmartScreen, Defender or your firewall, or to add exclusions. The release's
`SHA256SUMS`, SBOM and provenance file let you check the download; they are **not** digital signatures. Trusted code signing and verified
Smart App Control On compatibility are required before Crossroads leaves alpha.

Windows 10's end of support by Microsoft (October 2025) is a separate matter from Crossroads compatibility: Windows 10 22H2 is simply
untested here.

## Kenshi, saves and mods

- **Original Kenshi program** (`kenshi_x64.exe`, `kenshi_GOG_x64.exe`): Crossroads does not use or modify it. It runs on MeitouClient, an
  open-source reimplementation of Kenshi's engine, which reads Kenshi's game data.
- **Original Kenshi saves:** singleplayer IMPORT GAME starts a new game from one (read only). Multiplayer worlds cannot be made from them.
- **Mods:** not supported. Crossroads uses the base game data only, in singleplayer and multiplayer.
- **MeitouClient installs:** Crossroads is self-contained and does not need or change a separate MeitouClient installation. Both use the same
  navigation cache folder; switching between them can make the first load of an area slower while the cache is rebuilt.

See also: [KNOWN-ISSUES.md](KNOWN-ISSUES.md) · [TROUBLESHOOTING.md](TROUBLESHOOTING.md)
