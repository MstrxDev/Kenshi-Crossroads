# Changelog

Notable changes to Kenshi: Crossroads, for players. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versions
follow [Semantic Versioning](https://semver.org/) with pre-release labels.

## [0.1.0-alpha.1] — Public Alpha I

The first public release.

### Added

- **Shared multiplayer worlds** for two players, on one PC or a home network: create a world, host it from the main menu (HOST AND PLAY or
  HOST ONLY), invite a player with a one-line invitation, join, leave, rejoin and reconnect automatically.
- **Co-op combat and survival**: fighting people and animals together, wounds, bleeding, knock-outs and recovery, first aid, permanent death
  (the player can still watch).
- **Shared items**: picking up, looting, equipping and handing items to each other, with every item action checked so nothing is duplicated
  or lost.
- **A living shared world**: the world's people appear, die and are removed consistently for both players; each player's surroundings stay
  active even when the players are far apart.
- **Persistent worlds**: one host owns the world and saves it automatically when players act; a restarted world comes back exactly as
  saved; world-save integrity protection refuses rolled-back or damaged worlds.
- **Dedicated (host-only) mode**: a world that runs without anyone playing on the host PC.
- **The Kenshi: Crossroads main menu**: singleplayer, multiplayer, world management, settings, credits, feedback.
- **Singleplayer** on the MeitouClient engine with its own saves; IMPORT GAME from an original Kenshi save (read only).
- **Feedback & Support** in the game and **Report-Problem.cmd**: reports with personal details removed, saved locally, never sent
  automatically.
- **Release transparency**: SHA256SUMS, an SPDX software bill of materials and a provenance record with every release; full corresponding
  source inside the kit.

### Known limitations

Two players, home network only, no trading, recruiting, building or dialogue in shared worlds, no mods, Smart App Control On not supported,
AMD and Intel graphics untested, and independent player testing not yet completed. See [docs/KNOWN-ISSUES.md](docs/KNOWN-ISSUES.md).

[0.1.0-alpha.1]: https://github.com/MstrxDev/Kenshi-Crossroads/releases/tag/v0.1.0-alpha.1
