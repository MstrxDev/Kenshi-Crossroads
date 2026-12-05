<p align="center">
  <img src="assets/menu/crossroads-background-native.png" alt="Kenshi: Crossroads main-menu artwork: a lone katana planted in a moonlit desert, ruins on the horizon" width="100%">
</p>

<h1 align="center">Kenshi: Crossroads</h1>

<p align="center"><em>Every journey leaves a mark.</em></p>

<p align="center">
  <strong>Shared, persistent multiplayer worlds for Kenshi.</strong><br>
  Public Alpha I · v0.1.0-alpha.1 · Windows · Developed by Mstrx
</p>

---

Kenshi: Crossroads lets you and a friend live in **the same Kenshi world**: explore it, fight side by side, patch each other up, share your
gear, and come back to find your characters where you left them. One PC hosts the world; the world keeps running in its own window whether
or not anyone is playing. Singleplayer is still there, with its own saves.

Crossroads is an independent, open-source project built on **[MeitouClient](https://github.com/VlcekM/MeitouClient)**, an open-source
reimplementation of Kenshi's engine. You need your own copy of Kenshi.

> **Early alpha.** This is the first public release. It has been through extensive automated testing, including real game windows playing
> together, but **independent player testing of this release has not yet been completed**. Expect rough edges — and please tell us about
> them.

## Three ways to play

| | |
|---|---|
| **Singleplayer** — *your world, your pace* | Kenshi on the MeitouClient engine, with pause, game speed and your own saves |
| **Hosted Multiplayer** — *share the wasteland with friends* | Create a world, host it from the main menu, send your friend a one-line invitation |
| **Dedicated Server** — *a shared world that does not revolve around one player* | Run the world without playing in it; players come and go |

Details and a side-by-side comparison: **[docs/GAME-MODES.md](docs/GAME-MODES.md)**.

## What you can do together (Public Alpha I)

- **Explore** the real Kenshi world from The Hub, each player with their own character, as far apart as you like.
- **Fight together** against people and animals: the same hits, wounds, knock-outs and deaths on both screens.
- **Survive together**: bleeding, unconsciousness and recovery, first aid on yourself or your friend.
- **Share gear**: pick up, loot, equip and hand items to each other, with every item accounted for.
- **Leave and return**: disconnect, rejoin or reconnect automatically; your character stays in the world.
- **Keep the world**: the host saves automatically, and a restarted world comes back exactly as it was saved.

Not yet in shared worlds: trading, recruiting, building, research and dialogue; more than two players; internet play; mods. The full,
honest list: **[docs/FEATURES.md](docs/FEATURES.md)**.

## Why it is built this way

Crossroads is **world-first**. One host process owns the world and runs Kenshi's simulation; players' games show that world and ask the host
to act on their behalf.

- **One authoritative world.** Every order is checked and carried out by the host, so both players always see the same fight, the same
  wounds and the same items.
- **Persistent identity.** Every person in the world keeps a stable identity through saves, restarts and reconnects.
- **World-save integrity.** Each save is checked before it is published, a world never loads from a save older than one it already
  published, and a damaged world is refused rather than changed.
- **The world does not wait for you.** The host keeps running with nobody connected, and the surroundings of every player character stay
  active.

For developers: **[docs/development/ARCHITECTURE.md](docs/development/ARCHITECTURE.md)**.

## Download and install

1. Download `Kenshi-Crossroads-v0.1.0-alpha.1-win-x64.zip` and `SHA256SUMS` from the
   **[Releases](https://github.com/MstrxDev/Kenshi-Crossroads/releases)** page. Check the ZIP: `Get-FileHash <the ZIP>` in PowerShell must
   match its line in `SHA256SUMS`.
2. Right-click the ZIP → **Extract All...** into a normal folder such as `C:\Games\Crossroads` (not OneDrive, not inside the ZIP).
3. Double-click **Play-Crossroads.cmd**. It checks your PC, finds your Kenshi installation and opens the main menu.

Everything a player needs is in **[START-HERE.md](START-HERE.md)** (also inside the ZIP).

**You need:** Windows 11 (or Windows 10 22H2, untested), 64-bit; your own installed copy of Kenshi (tested: GOG 1.0.65); a Vulkan graphics
card with about 3 GB of video memory or more; about 4 GB of free disk space. The .NET runtime is included.

## Compatibility at a glance

- **Tested:** Windows 11 Pro with Smart App Control Off, NVIDIA GeForce RTX 4060 Ti (driver 621.47), Kenshi 1.0.65 (GOG).
- **Untested:** AMD and Intel graphics, Windows 10, Steam Kenshi, other configurations.
- **Known limitation:** Smart App Control **On** may refuse the game's files (this alpha is not code-signed). Crossroads never asks you to
  turn off any Windows protection.
- **Graphics:** if you get a graphics-related crash, close other graphics-intensive applications, keep enough system memory free, and
  restart Crossroads.

More: [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md) · [docs/KNOWN-ISSUES.md](docs/KNOWN-ISSUES.md)

## Documentation

| For players | For developers |
|---|---|
| [START-HERE.md](START-HERE.md) — install, play, the multiplayer walkthrough | [docs/development/README.md](docs/development/README.md) — where to begin |
| [docs/GAME-MODES.md](docs/GAME-MODES.md) — singleplayer, hosted, dedicated | [docs/development/BUILDING.md](docs/development/BUILDING.md) — build from source |
| [docs/MULTIPLAYER.md](docs/MULTIPLAYER.md) — host, invite, join | [docs/development/ARCHITECTURE.md](docs/development/ARCHITECTURE.md) — how it works |
| [docs/DEDICATED-SERVER.md](docs/DEDICATED-SERVER.md) — a world without a player | [docs/development/TESTING.md](docs/development/TESTING.md) — the test suites |
| [docs/FEATURES.md](docs/FEATURES.md) — what works today | [docs/development/ENGINE-PATCHES.md](docs/development/ENGINE-PATCHES.md) — the MeitouClient pin and patches |
| [docs/KNOWN-ISSUES.md](docs/KNOWN-ISSUES.md), [docs/TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md), [docs/FAQ.md](docs/FAQ.md) | [docs/development/RELEASING.md](docs/development/RELEASING.md) — reproducible releases |
| [ROADMAP.md](ROADMAP.md), [CHANGELOG.md](CHANGELOG.md) | [CONTRIBUTING.md](CONTRIBUTING.md), [SECURITY.md](SECURITY.md) |

## Feedback and community

- **Found a bug?** In the game choose **FEEDBACK & SUPPORT** (it prepares a report with personal details removed and sends nothing by
  itself), or open an [issue](https://github.com/MstrxDev/Kenshi-Crossroads/issues).
- **Ideas and questions:** [Discussions](https://github.com/MstrxDev/Kenshi-Crossroads/discussions).
- **Security issues:** please report privately, see [SECURITY.md](SECURITY.md).
- **Want to help?** Code, testing on other hardware, documentation: [CONTRIBUTING.md](CONTRIBUTING.md).

## Built on MeitouClient

The game client and the world simulation are **MeitouClient** by Martin Vlcek and contributors (GPL-3.0-or-later with an additional
permission), pinned at release v0.24.0, with fourteen Crossroads patches applied at build time and documented in
[MEITOU-MODIFICATIONS.md](MEITOU-MODIFICATIONS.md). Crossroads adds the multiplayer host, the shared-world protocol, the Crossroads menus and
world management. Crossroads does not run or modify the original Kenshi executable.

## Disclaimer

> Kenshi: Crossroads is an independent, unofficial, community-developed multiplayer framework for Kenshi. It is not affiliated with,
> endorsed by, or sponsored by Lo-Fi Games Ltd.
>
> Kenshi and its associated intellectual property belong to their respective rights holders.
>
> Kenshi: Crossroads does not distribute proprietary Kenshi game assets and requires a legitimately acquired copy of Kenshi.

## Licence

- Code, scripts and documentation: **GPL-3.0-or-later** ([LICENSE](LICENSE)), with MeitouClient's additional permission
  ([MEITOU-LICENSE-EXCEPTION.md](MEITOU-LICENSE-EXCEPTION.md)).
- Main-menu artwork: **CC BY 4.0**, trademarks excluded ([assets/menu/LICENSE.md](assets/menu/LICENSE.md)).
- Menu typeface Cinzel: **SIL Open Font License 1.1**.
- Third-party components and notices: [THIRD-PARTY.md](THIRD-PARTY.md).
