# Testing

All tests are automated and run on one Windows PC. "Graphical" tests start real MeitouClient game windows; "world" tests load the real Kenshi
world from your installation (read only: checks P1/P2 verify the installation and save folders are unchanged after every such run). Every
run writes a report to `build/play/e2e/<UTC time>/report.json`, with host and client logs beside it.

```powershell
.\tools\play.ps1 build                                    # build first (or use 'test', which builds, then runs)
.\tools\play.ps1 test-only --only "L,NAV,LC,SC"           # selected scenarios; quote the list in PowerShell
.\tools\play.ps1 test-only --graphical --only "GCB"       # graphical scenarios need --graphical
```

Close the original Kenshi game before world or graphical runs (one check compares the installation before and after). Before long graphical
runs, also make sure no other heavy GPU workload is running on the PC: an overlapped run is not valid graphics evidence.

## Engine-free (seconds; no Kenshi installation needed)

`L` (replica admission rules), `NAV` (movement), `LC` (NPC lifecycle reconciliation), `SC` (save capture on MeitouClient's synthetic test
town), `CBU` (co-op wire payloads), `MM` (main-menu logic), `GF` (goal-face rule), `TC` (NPC think observation), `OL` (overhead navigation
layer), `NZ` (navigation zones), `SQ` (squads), `BO` (shared-bed occupants). Asked for alone, they never open the Kenshi installation.

## Headless world (a host and headless replicas on the real Kenshi world)

| Names | What | Typical time |
|---|---|---|
| `S1`, `S10` | One authorized movement end to end (execution, arrival, capture, commit, restore, duplicate rejection, publication-boundary faults); the movement stream and resync | about 1 min |
| `T1`–`T3`, `T4A`–`T4J`, `M` | Two seats: admission, ownership, joint commits, fault matrix | a few min |
| `CB` | Co-op: equip, give, pick up, a two-player fight, loot, first aid, knock-out and recovery, rejoin, host restart | 1–6 min |
| `DS` | Persistent seats after a character's death (restarts, refused loads) | about 3–5 min |
| `SL` | Session lifecycle: heartbeat, silent and black-holed connections, leave, closing, restart | about 4 min |
| `NLR` | A death after the last commit rolls back everywhere | under 1 min |
| `RB`, `HJ`, `W21C`, `W21H`, `WS`, `WNAV`, `OLW`, `NZW` | Report windows, host jump trace, hostile-creature regions, wiped squad, navigation on real zones | 1–4 min each |
| `W` / `NL` | **Extended:** two players separate along the roads, reunite, disconnect and restart (W); the same walk with NPC lifecycle checks and headless replicas (NL) | 20–25 min |
| `WC`, `WE`, `W21R` | Control arm, emergent (unfixtured) walk, region trace | 6–22 min |

## Graphical (real game windows)

| Names | What | Typical time |
|---|---|---|
| `GFX`, `GFX2`, `GNL` | Replica presentation, two clients, NPC lifecycle on screen | 4–6 min each |
| `GCB`, `GDS`, `GKO` | Co-op combat, dead seats, knock-out presentation, with two real clients | 2–4 min each |
| `GSL` | Session lifecycle with two real clients | about 5 min |
| `GMM`, `GMW` | Main menu, singleplayer, credits, feedback form; world creation, hosting, invitations, rejoin | 2 and 6.5 min |
| `GHR` | Menus and the feedback form at large window sizes and at 2560 × 1440 and 3840 × 2160 off-screen | a few min |
| `GHB` | A one-tick step at a commit boundary | about 2.5 min |
| `GFX5` | **Extended:** client queue bounds under zone-streaming stalls | 15–20 min |
| `TL` | START-HERE's multiplayer walkthrough (TL1–TL15) on two extracted copies of the packaged kit, through Play-Crossroads.cmd | about 5 min |

`TL` needs a built kit (`.\tools\play.ps1 kit` or `kit release`).

## Kit checks

| Command | What | Time |
|---|---|---|
| `.\tools\kit-check.ps1` | K1–K21 (23 checks), offline, against the latest kit: contents, launchers, licences, native origins and imports, SBOM/provenance/SHA256SUMS, release identity, feedback addresses, and K21 privacy (nothing of the building PC in any file, nested ZIPs included). Uses a fake Kenshi and profile; safe while you play | under 1 min |
| `.\tools\kit-smoke.ps1` | KS1–KS16 + P1/P2: a kit host and two kit clients on loopback, ownership, NPC lifecycle, refusals, leave/rejoin, host restart, the kit's own menu hosting | about 3 min |
| `python -I tools/verify-package.py` | Package checks C1–C10 of a release kit against its commit ([RELEASING.md](RELEASING.md)) | about 2 min |
| `.\tools\kit-privacy.ps1 -Repository` | This PC's identifiers in the tree and the whole history | seconds |

## Engine comparisons

`tools/engine-ab.ps1`, `tools/sc-baseline.ps1` and `tools/gf-baseline.ps1` build the uncorrected engine in a scratch folder and run the
matching checks against it, to show that a stored diff is what makes a check pass (expected to fail without it). They never touch the
normal build.

## Rules

- A failed run is reported as it was; a passing re-run does not erase it.
- Acceptance criteria are not relaxed to make a run pass; a failing check is investigated to its cause.
- Test-only host controls (`CROSSROADS_TEST_LIFECYCLE` and friends) exist only for these tests and are never enabled in a player's kit.
