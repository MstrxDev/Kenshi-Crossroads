# Developer documentation

Start here if you want to build, understand, change or release Kenshi: Crossroads.

| Document | What it covers |
|---|---|
| [BUILDING.md](BUILDING.md) | Prerequisites, `tools/bootstrap.ps1`, building the host and client, running them, building a kit |
| [ARCHITECTURE.md](ARCHITECTURE.md) | The world-first authority model, the processes, the source layout, how Crossroads plugs into MeitouClient |
| [PROTOCOL-AND-PERSISTENCE.md](PROTOCOL-AND-PERSISTENCE.md) | The two network channels, joining and resynchronization, commits, the world container and its witness |
| [DECISIONS.md](DECISIONS.md) | Architecture decisions and the invariants every change must keep |
| [ENGINE-PATCHES.md](ENGINE-PATCHES.md) | The MeitouClient pin, the 14 stored diffs, and how to add, update or retire one |
| [TESTING.md](TESTING.md) | The test suites (engine-free, headless world, graphical, kit), what each needs and how long it takes |
| [RELEASING.md](RELEASING.md) | Release kits, reproducibility, SBOM, provenance and package verification |
| [SUPPORT-TRIAGE.md](SUPPORT-TRIAGE.md) | Reading a player's problem report |

## Repository layout

```
src/Crossroads.Protocol/     line-based JSON wire format shared by host and client
src/Crossroads.World/        the world host (Crossroads.World.exe): genesis, host, headless replica
src/Crossroads.Replica/      code compiled INTO MeitouClient's projects at build time
  Client/                    the game client's Crossroads module: menus, sessions, replica, co-op, feedback
  Shared/                    compiled into both the host and the client: wire kinds, bodies, lineage, build identity
  Identity/, Durability/     persistent person identity and the commit container, injected into Meitou.Simulation
  Engine/                    the stored engine diffs and the one whole-file replacement
tests/Crossroads.PlayEndToEnd/  the end-to-end test runner (engine-free, headless world and graphical checks)
tools/                       build (play.ps1), kit (lan-play-kit.ps1), bootstrap, verification, privacy, native builds, perf
tools/kit/                   the player kit's launchers and scripts (Play-Crossroads.cmd and friends)
assets/                      menu artwork and typeface
native/                      licence texts of the natively built libraries
```

## Names you will meet in code comments

The code grew through numbered internal milestones, and comments often cite them or internal design records by file name
(`docs/c11-coop-combat.md`, `docs/fg3-two-seats.md` and so on). Those records are part of the project's private pre-release archive and
are not in this repository; [DECISIONS.md](DECISIONS.md) summarizes what they decided. A rough key:

| In comments | Means |
|---|---|
| C1–C8 | The earliest multiplayer prototype stages (not in this repository) |
| FG1–FG5 | The first real-world slices: one movement on the real Kenshi world (FG1), the replica client (FG2), two seats (FG3), the blocked-retry correction (FG4), multi-seat world coverage (FG5) |
| C11, "assignment N" / A1–A7 | Release hardening: NPC lifecycle (A1), LAN kit (A2), co-op combat and persistent seats (A3), session lifecycle (A4), main menu and hosting (A5), tester readiness (A6), MeitouClient v0.24.0 integration (A7) |
| Package R, release preparation | Release identity, SBOM/provenance, natives built from source, feedback form |
| Q2–Q4, "Qualification" | The original identity, container and witness work the persistence layer is adapted from (`Qualification*` types) |
| W, NL, GFX5, TL, ... | Test scenario names ([TESTING.md](TESTING.md)) |
