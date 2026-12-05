# Architecture

## World-first authority

Crossroads is built around one rule: **the world is the authority, and it lives in the host.** A player's game never decides what happens
in a shared world. It shows the host's world and asks the host to act.

```
            control channel (port)          ┌──────────────────────────────────────────┐
 Game A  ───────────────────────────────▶   │  Crossroads.World host                    │
 (MeitouClient + Crossroads module)         │   - MeitouClient's simulation (headless)   │
            state channel (port + 1)        │   - seats, admission, ownership rules      │
        ◀───────────────────────────────    │   - commit groups → durable container      │
                                            │   - world-save witness (rollback fence)    │
 Game B  ◀──────────────▶                   └──────────────────────────────────────────┘
                                                         │ reads (never writes)
                                                         ▼
                                                 Kenshi installation (base game data)
```

- **The host** (`src/Crossroads.World`, `Crossroads.World.exe`) loads the world from its committed container, runs MeitouClient's
  simulation without rendering, admits players by seat, authorizes and executes every order with the engine's own systems, groups
  completed operations into commits, and streams the live world to clients.
- **The client** is MeitouClient's game (`Meitou.Game`, assembly `MeitouClient`) with Crossroads' module compiled in
  (`src/Crossroads.Replica/Client`). In a shared world it is a **replica**: it loads the host's verified checkpoint as its save, then applies
  the host's frames; its own simulation is presentation only, gated so it cannot change shared state. Orders become requests to the host.
- **Singleplayer** is MeitouClient's own local game; the module does nothing to it beyond the menu and pointing saves at the kit's folder.

## Processes and lifecycle

- The host is always **its own process** with its own window, started by the game's menu (`Crossroads.World host --name ... --listen ...
  --port ... --data ... --log ...`) or by the kit's console launcher. Leaving the world or closing the game never stops it.
- One host per world: the host holds `instances/<name>.host` (a lock with its process, address, port and log) for its lifetime; a second host
  for the same world refuses to start. A later game finds a running host through that lock.
- STOP HOST writes the world's stop file; the host sends `closing` to every player and stops. It does **not** commit on the way out: the
  world is kept as last committed.
- `Crossroads.World genesis --name ... --seats 1|2` makes a new world from Kenshi's stock start at The Hub. `Crossroads.World replica ...`
  runs a headless replica (used by tests).

## How Crossroads plugs into MeitouClient

MeitouClient is pinned (`tools/meitou-pin.json`) and never edited in place. `tools/play.ps1`:

1. checks the pinned checkout is at the pinned commit with no local changes;
2. copies the 34 upstream files the stored diffs touch, from the pinned commit, into `build/play/patched`;
3. applies the 14 diffs in order and copies in the replacement file ([ENGINE-PATCHES.md](ENGINE-PATCHES.md));
4. builds with `tools/Crossroads.Play.targets`, which swaps the patched copies into the upstream projects (`Compile Remove`/`Include`),
   compiles `src/Crossroads.Replica` into `Meitou.Game` and `Meitou.Simulation`, embeds the build identity, leaves two upstream images out
   of the client and publishes the menu art and font beside it;
5. installs the four native libraries Crossroads builds from pinned source (`tools/native`).

Client behaviour is changed through MeitouClient's module and UI hooks and Harmony patches at narrow points (title actions, the game clock,
save and load entry points, the Esc menu), not by forking upstream files; the engine diffs are reserved for simulation, persistence,
navigation and rendering corrections that cannot be made from outside.

## Main components

| Area | Where | What |
|---|---|---|
| Admission and ownership | `PlayHost.cs`, `PlayHost.Seats.cs` | Seat binding by invitation code, one connection per seat, orders only for the seat's own character, player-versus-player refused |
| Operations and commits | `PlayHost.cs` (`Complete`), `DurableWorld.cs` | Operations in flight form a commit group; when none is still walking, the host captures the world, verifies it and publishes it |
| Co-op actions | `PlayHost.Coop.cs`, `Shared/CoopWire.cs`, `Shared/CoopBodies.cs` | Attack, give, pick up, loot, equip, first aid; item conservation; exact body state (medical state, inventory) per commit |
| Streaming | `PlayHost.Stream.cs`, `Shared/PlayWire.cs` | Per-tick frames of everyone within the interest radius of any seat's character; body and ground digests with on-demand detail |
| Coverage | `NavCoverage.cs`, engine diff 3 | The engine's population and navigation keep every seat character's surroundings active (several viewers, zones loaded per seat) |
| NPC lifecycle | `LifecycleLedger.cs`, `Shared/LifecycleReconciler.cs` | People created, dying and removed on the host are reconciled on every replica |
| Lineage | `Shared/ReplicaLineage.cs`, `Durability/` | World identity, execution and revision; a client never accepts a checkpoint behind what it already holds |
| Sessions | `Client/ReplicaSession.cs`, `Client/ReplicaMenus.cs` | Join, leave, heartbeat, automatic reconnection, the multiplayer Esc menu, local save/load refused in a shared world |
| Menus and hosting | `Client/ReplicaFrontend.cs`, `Client/ReplicaWorlds.cs`, `Shared/LocalWorlds.cs` | The Crossroads main menu, world list, creation, hosting, invitations |
| Time authority | `Client/ReplicaClient.cs` | In a shared world every local pause or speed change is refused at `SimulationClock.SetSpeed` |
| Feedback | `Client/ReplicaFeedback.cs`, `tools/kit/Report-Problem.ps1` | The in-game report form and the redacting report tool |

## Kit

`.\tools\play.ps1 kit [release]` (`tools/lan-play-kit.ps1`) publishes self-contained win-x64 builds of the host and client, adds the
launchers (`tools/kit`), notices, the SBOM and the corresponding source (`source/`), and zips it. See [RELEASING.md](RELEASING.md).
