# Licensing and third-party notices

## Kenshi: Crossroads

The source code, scripts and documentation of Kenshi: Crossroads are licensed under the **GNU General Public License, version 3 or (at your
option) any later version** ([LICENSE](LICENSE)). The game client and the world host are built from MeitouClient (below) and are distributed
under the same licence, with MeitouClient's additional permission ([MEITOU-LICENSE-EXCEPTION.md](MEITOU-LICENSE-EXCEPTION.md)).

The main-menu artwork has its own licence ([assets/menu/LICENSE.md](assets/menu/LICENSE.md)), and so does the menu typeface (below).

## Kenshi

> Kenshi: Crossroads is an independent, unofficial, community-developed multiplayer framework for Kenshi. It is not affiliated with,
> endorsed by, or sponsored by Lo-Fi Games Ltd.
>
> Kenshi and its associated intellectual property belong to their respective rights holders.
>
> Kenshi: Crossroads does not distribute proprietary Kenshi game assets and requires a legitimately acquired copy of Kenshi.

Crossroads reads the player's own Kenshi installation in place (its base game data) and never changes it. No Kenshi file is included in this
repository or in any Crossroads release. This notice is not a licence of, or a claim to, any Kenshi content, and it does not grant or
imply any trademark permission.

## MeitouClient

- MeitouClient by Martin Vlcek and contributors, <https://github.com/VlcekM/MeitouClient>, GPL-3.0-or-later with the additional permission in
  [MEITOU-LICENSE-EXCEPTION.md](MEITOU-LICENSE-EXCEPTION.md).
- Pinned revision: release `v0.24.0`, commit `5de4342aa41a45e22420da4642bd846a990dd58f` (`tools/meitou-pin.json`).
- Crossroads' changes to it (14 stored diffs, one replaced file, two left-out images): [MEITOU-MODIFICATIONS.md](MEITOU-MODIFICATIONS.md).
- Upstream's notices for its own dependencies and embedded content (including Harmony, DotRecast, MoonSharp, the SMAA lookup tables and a
  CC0 cirrus texture): [MEITOU-THIRD-PARTY-NOTICES.md](MEITOU-THIRD-PARTY-NOTICES.md); each release kit also carries upstream's own
  `THIRD_PARTY_NOTICES.md` at the pin as `licenses/MEITOU-v0.24.0-THIRD_PARTY_NOTICES.md`.

## Libraries in the release kit

| Component | Licence | Notes |
|---|---|---|
| .NET runtime (self-contained, win-x64) | MIT, with Microsoft's third-party notices | Signed by Microsoft; its `LICENSE.TXT` and `THIRD-PARTY-NOTICES.TXT` ship beside the client and the host |
| NuGet packages used by MeitouClient and Crossroads (Silk.NET 2.23.0, BepuPhysics/BepuUtilities 2.4.0, DotRecast 2026.3.1, Lib.Harmony 3.0.0-rc.7, FreeTypeSharp 3.1.0, StbImageSharp, StbTrueTypeSharp, NVorbis, MoonSharp and others) | MIT, Apache-2.0, Zlib, BSD-3-Clause, Unlicense or MIT, as each states | Every package and file is listed in the kit's `licenses/packages.json`, `licenses/binaries.json` and the SPDX SBOM `licenses/sbom.spdx.json`; licence texts in `licenses/` |
| FreeType 2.13.2 (with zlib 1.3.1 and libpng 1.6.50 linked in) | FreeType License (FTL); zlib; libpng-2.0 | `freetype.dll`, **built by Crossroads** from pinned source (`tools/native`) |
| OpenAL Soft 1.23.1 | LGPL-2.0-or-later | `soft_oal.dll`, **built by Crossroads** from pinned source; a separate, replaceable library |
| GLFW 3.4 | Zlib | `glfw3.dll`, **built by Crossroads** from pinned source |
| shaderc (with glslang, SPIRV-Tools, SPIRV-Headers) | Apache-2.0; glslang BSD-3-Clause and others; SPIRV-Headers MIT-style | `shaderc_shared.dll`, **built by Crossroads** from pinned source |

The exact source of the four native libraries, with the build script and its pins, is in every kit as `source/native-sources.zip`
(`tools/native/native-pins.json` records their commits and hashes). Their licence texts are in this repository's
[native/c4-notices](native/c4-notices) and in the kit's `licenses/native`. Every binary's origin is listed in
[docs/kit-license-status.md](docs/kit-license-status.md) (the kit's `licenses/STATUS.md`).

## Fonts

**Cinzel** (the menu typeface), by Natanael Gama, The Cinzel Project Authors, SIL Open Font License 1.1, unmodified, from the official
Google Fonts repository at a pinned commit: [assets/fonts/cinzel](assets/fonts/cinzel) (`OFL.txt`, `SOURCE.md`).

## Main-menu artwork

The Kenshi: Crossroads main-menu artwork in [assets/menu](assets/menu) (background, wordmark, selection brushstroke) is licensed under
**Creative Commons Attribution 4.0 International (CC BY 4.0)**, to the extent of the rights the project holds in it; trademarks and names are
excluded. Details and attribution: [assets/menu/LICENSE.md](assets/menu/LICENSE.md). It contains no Kenshi or Lo-Fi Games asset.

## Not legal advice

These notices record engineering facts about what the repository and its releases contain. They are not a legal opinion and not a formal
legal clearance.
