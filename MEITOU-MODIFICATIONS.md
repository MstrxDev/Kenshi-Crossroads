# Modifications to MeitouClient made by Kenshi: Crossroads

Kenshi: Crossroads builds its game client and its world host from **MeitouClient**, an open-source reimplementation of Kenshi's engine by
Martin Vlcek and contributors (<https://github.com/VlcekM/MeitouClient>), licensed under GPL-3.0-or-later with the additional permission in
[MEITOU-LICENSE-EXCEPTION.md](MEITOU-LICENSE-EXCEPTION.md). This file is the notice of the changes Crossroads makes to it.

- **Upstream revision:** release `v0.24.0`, commit `5de4342aa41a45e22420da4642bd846a990dd58f` (named in `tools/meitou-pin.json`). The upstream
  checkout itself is never edited.
- **How the changes are applied:** `tools/play.ps1` copies the upstream files the diffs touch from the pinned commit, applies the 14 stored
  diffs below in the order `tools/meitou-pin.json` lists them (34 files), copies in the one whole-file replacement, and compiles the result
  with Crossroads' own sources (`tools/Crossroads.Play.targets`). The modified files are derivative works under GPL-3.0-or-later.
- **Date:** changes made between November and December 2026; this set is the one shipped in v0.1.0-alpha.1 (December 2026).
- **Corresponding source:** every release kit carries `source/crossroads-source.zip` (this repository at the kit's commit, including every diff
  below) and `source/MeitouClient-v0.24.0-5de4342.zip` (the pinned upstream tree, less the paths listed at the end).

## The stored diffs

| # | Diff | Upstream files | What it changes |
|---|---|---|---|
| 1 | `src/Crossroads.Replica/Identity/identity-v0.24.0.diff` | 7 in `Meitou.Simulation` (`CharacterTable`, recruitment dialogue, population roaming and system, save capture, save loading, saved population) | Persistent person identity: every person keeps a stable key across saves, loads and recruitment, with an allocator watermark and fail-closed rules. Works with `src/Crossroads.Replica/Identity/QualificationIdentity.cs` and `QualificationRecruitment.cs` |
| 2 | `src/Crossroads.Replica/Engine/blocked-retry-v0.24.0.diff` | 3 in `Meitou.Simulation` (`CharacterTable`, `Movement/MovementSystem`, `MovementSystem.Splice`) | A walk blocked by another body retries its route instead of ending, and records where it was blocked |
| 3 | `src/Crossroads.Replica/Engine/multi-seat-coverage-v0.24.0.diff` | 4 in `Meitou.Simulation/Population` | The population system keeps the surroundings of every player character active (several viewers), not only one camera's |
| 4 | `src/Crossroads.Replica/Engine/corpse-removal-v0.24.0.diff` | 4 in `Meitou.Simulation` (bodies, captives, corpse disposal, saved population) | A body the engine destroys for good is recorded as destroyed, so the next save does not bring that person back alive |
| 5 | `src/Crossroads.Replica/Engine/goal-face-v0.24.0.diff` | 2 in `Meitou.Simulation/Navigation` (`NavWorld`, `ZoneNavMesh`) | Choosing the navigation polygon for a walk's goal uses the original game's box rule, sized by upstream's own `NavQuery.GoalFloorReach`, instead of upstream v0.24.0's nearer fallback, which could leave a walker stranded |
| 6 | `src/Crossroads.Replica/Engine/replica-ragdoll-v0.24.0.diff` | 1: `Meitou.Simulation/Ragdolls/RagdollSystem.cs` | An opt-in presenting mode: a client shows knocked-down bodies where the host placed them instead of moving them with its own ragdoll physics |
| 7 | `src/Crossroads.Replica/Engine/multi-seat-save-v0.24.0.diff` | 2 in `Meitou.Simulation/Saving` (`SaveCapture`, `SaveCapture.Wild`) | A save keeps the dead and the surroundings of every player character, not only those near the squad leader |
| 8 | `src/Crossroads.Replica/Engine/think-observation-v0.24.0.diff` | 2 in `Meitou.Simulation/Ai` (`AiSystem`, `Blackboard`) | Read-only counters of NPC decision-making (evaluations, turns, goal take-ups) for diagnostics and tests; no behaviour change |
| 9 | `src/Crossroads.Replica/Engine/overhead-layer-v0.24.0.diff` | 1: `Meitou.Simulation/Navigation/NavmeshWalkability.cs` | A character with no navigation layer within reach stands on the highest layer below it, not on a floor overhead (under bridges and overhangs) |
| 10 | `src/Crossroads.Replica/Engine/tile-refusal-v0.24.0.diff` | 6 in `Meitou.Simulation/Navigation` | A navigation tile the mesh builder refuses is recorded with the builder's reason, kept out of the cache and reported, instead of silently leaving a hole |
| 11 | `src/Crossroads.Replica/Engine/blocked-message-v0.24.0.diff` | 1: `Meitou.Game/Host/GameConsole.cs` | When Windows' application control refuses a file, the message names the file, explains the limitation and points to START-HERE and Report-Problem.cmd; it never tells the player to turn a protection off |
| 12 | `src/Crossroads.Replica/Engine/bed-occupants-v0.24.0.diff` | 1: `Meitou.Simulation/Locks/Fixtures.cs` | **Upstream's own correction, unmodified:** commit `3e3ce9daf66d98fa59af6ae780eee140b867d030` (fixes upstream issue #1568, release `v0.24.1`): a bed's occupant list is copy-on-write, so parallel NPC thinking no longer crashes. Stored as `git format-patch` of that commit |
| 13 | `src/Crossroads.Replica/Engine/transient-retire-v0.24.0.diff` | 2 in `Meitou.Game/Rendering/Gpu/Core` (`TransientImagePool`, `VulkanDevice`) | **Upstream's own correction, unmodified:** commit `44b3a688788c110ef94336ca713cd60acc30ce1c` (upstream pull request #1561, release `v0.24.1`): a released transient image is retired at once, preventing a use-after-free that could lose the graphics device. Stored as `git format-patch` of that commit |
| 14 | `src/Crossroads.Replica/Engine/terrain-resolve-barrier-v0.24.0.diff` | 2 in `Meitou.Game/Rendering` (`Frame/WorldFrame.Draw.cs`, `Post/PostProcess.TerrainResolve.cs`) | **Upstream's correction, adapted to the pin** (it does not apply verbatim): commit `51f2ebcfb155c79c74a260f74d64e36d8ad2bc32` (release `v0.24.5`): the terrain resolve's render targets are created before the scene pass opens, so their aliasing barrier is no longer recorded inside rendering. The diff's header states what matches upstream and what differs |

Diffs 12–14 become removable once a later pin contains their upstream commits.

## Whole-file replacement

| File | Replaces | Why |
|---|---|---|
| `src/Crossroads.Replica/Engine/replacements/HighClouds.cs` | `src/Meitou.Game/Rendering/Sky/HighClouds.cs` | Kenshi: Crossroads' own high-cloud layer (GPL-3.0-or-later): new noise (a PCG hash with gradient noise after Jarzynski and Olano, 2020) and new layer functions, with the same uniforms, sliders and behaviour. The upstream file, which adapts a third-party shader, is neither compiled nor included in the kit's Meitou source archive |

## Upstream content left out

- `assets/branding/kenshi-logo.png` (Lo-Fi Games' Kenshi logo) and `assets/luckyren-mode.png` (a screenshot of a third party's message) are
  left out of the Crossroads client (`tools/Crossroads.Play.targets`) and out of the kit's Meitou source archive.
- The upstream `site/` and `news/` folders and the replaced `HighClouds.cs` are left out of that archive; no Crossroads build uses them.

## Code compiled into the upstream projects

Crossroads' own sources in `src/Crossroads.Replica` (client, identity, durability and shared code) are compiled into the upstream
`Meitou.Game` and `Meitou.Simulation` projects at build time and change the client's behaviour through Harmony patches and module hooks;
they are listed in `tools/Crossroads.Play.targets`. They are GPL-3.0-or-later, like the rest of Kenshi: Crossroads.

Upstream's own notices for MeitouClient and its dependencies are in [MEITOU-THIRD-PARTY-NOTICES.md](MEITOU-THIRD-PARTY-NOTICES.md) and, in
every kit, `licenses/MEITOU-v0.24.0-THIRD_PARTY_NOTICES.md`. This file records engineering facts; it is not a legal opinion.
