# What you can do in Public Alpha I

This is what Kenshi: Crossroads **v0.1.0-alpha.1** actually does, so you know what to expect before installing. Hosted multiplayer and a
dedicated server behave the same (they are the same host program), so they share one "Multiplayer" column.

| Label | Meaning |
|---|---|
| **Available** | Implemented and verified within the scope described |
| **Limited** | Available with restrictions (the note says which) |
| **Experimental** | Implemented, with meaningful gaps in testing |
| **Unavailable** | Not part of this release |
| **Untested** | Not verified by Crossroads (it may or may not work) |
| **MeitouClient** | Singleplayer is MeitouClient's own game: whatever MeitouClient supports. Crossroads adds the menu and separate saves and does not test each system there |

Multiplayer here means a **shared world on one PC or a home network, with up to two players**, verified by automated tests that run a host
and two real game windows on one PC, plus an earlier two-PC session on a home network.

## Characters and exploration

| Feature | Singleplayer | Multiplayer | Notes |
|---|---|---|---|
| Character creation and customization | MeitouClient | **Unavailable** | Shared worlds use the stock start at The Hub |
| Selecting and ordering your own character | MeitouClient | **Available** | Walking and ordinary orders; long walks are many authorized steps |
| Exploring the world, camera controls | MeitouClient | **Available** | The camera is your own; each player can be anywhere in the world |
| Players far apart | — | **Available** | Each player's surroundings stay active on the host |
| Persistent character identity | MeitouClient saves | **Available** | Every person keeps a stable identity through saves, restarts and reconnects |
| Squad management | MeitouClient | **Limited** | Each player controls one character (Player A the start's leader, Player B its second member) |
| Player ownership | — | **Available** | You cannot order, attack or loot the other player's character |
| Recruitment, dismissal | MeitouClient | **Unavailable** | Refused in shared worlds |

## Combat and survival

| Feature | Singleplayer | Multiplayer | Notes |
|---|---|---|---|
| Fighting NPCs together (co-op combat) | MeitouClient | **Available** | Both players see the same swings, hits, reactions, knock-outs and deaths |
| Player versus player | — | **Unavailable** | Attacking the other player is refused |
| Injuries, wounds, bleeding | MeitouClient | **Available** | Each body part's damage, blood and bleeding as the host computes them |
| Unconsciousness and recovery | MeitouClient | **Available** | Knock-out, coming round and getting up, on both screens |
| Death | MeitouClient | **Available** | A player character's death is permanent; the player can still watch |
| First aid | MeitouClient | **Available** | With a kit, on yourself or the other player |
| Corpses | MeitouClient | **Available** | Dead NPCs stay and are removed the same way for both players, and survive restarts as saved |
| Severed limbs, prosthetics | MeitouClient | **Untested** | |
| Crossbows, turrets | MeitouClient | **Untested** | |
| Carrying characters | MeitouClient | **Untested** | |
| Hunger and other survival needs | MeitouClient | **Untested** | The host runs the engine's own rules; not verified in shared worlds |

## Inventory and economy

| Feature | Singleplayer | Multiplayer | Notes |
|---|---|---|---|
| Inventory, picking up items | MeitouClient | **Available** | Every item action is checked so that nothing is duplicated or lost |
| Looting knocked-out or dead NPCs | MeitouClient | **Available** | |
| Equipment (wear, take off), weapons, armour | MeitouClient | **Available** | The character's look follows its gear on both screens |
| Giving items to the other player | — | **Available** | Stand close; the item moves to the other player's inventory |
| Taking from the other player | — | **Unavailable** | Refused |
| Trading, shops, money | MeitouClient | **Unavailable** | |
| Containers, resource collection | MeitouClient | **Untested** | Not verified in shared worlds |

## Building and production

| Feature | Singleplayer | Multiplayer | Notes |
|---|---|---|---|
| Construction, bases | MeitouClient | **Unavailable** | |
| Research, crafting, manufacturing | MeitouClient | **Unavailable** | |
| Farming, power, jobs and automation | MeitouClient | **Unavailable** | |

## World and NPCs

| Feature | Singleplayer | Multiplayer | Notes |
|---|---|---|---|
| NPC spawning, movement and navigation | MeitouClient | **Available** | The host's engine runs them; both players see the same people where the host has them |
| NPC fights (with players, animals and each other) | MeitouClient | **Available** | |
| People appearing, dying and being removed | MeitouClient | **Available** | The same for both players |
| Dialogue | MeitouClient | **Unavailable** | |
| Factions and relations | MeitouClient | **Untested** | The host's engine keeps them; how players' actions change them in a shared world was not verified |
| World activity with no players connected | — | **Limited** | The world runs around every player character while the host runs; it is saved only when a player acts. See [GAME-MODES.md](GAME-MODES.md) |
| World events, autonomous NPC life across the whole map | MeitouClient | **Untested** | Crossroads does not simulate the whole map in detail |

## Multiplayer infrastructure

| Feature | Status | Notes |
|---|---|---|
| Creating and hosting worlds from the game | **Available** | CREATE WORLD, HOST AND PLAY, HOST ONLY, STOP HOST, MANAGE WORLDS |
| Invitations | **Available** | A one-line code or a file; each seat has its own private code |
| Joining, leaving, rejoining | **Available** | |
| Automatic reconnection | **Available** | After a lost connection; also after the host restarts on its port |
| Saving and restart recovery | **Available** | Automatic; a restart returns to the last saved state |
| Players per world | **Limited** | 2 at most |
| Same PC and home network (LAN) | **Available** | The host listens only on this PC or one private home-network address |
| Internet play, server lists, matchmaking | **Unavailable** | |
| Accounts, passwords | **Unavailable** | Access is by invitation only; traffic is not encrypted (use a home network you trust) |
| Mods | **Unavailable** | Base game only |
| Original Kenshi saves | **Limited** | Singleplayer IMPORT GAME only (read, never written) |
| Original Kenshi executable (`kenshi_x64.exe`) | **Unavailable** | Crossroads runs on MeitouClient, not on the original game program |
| In-game feedback and problem reports | **Available** | Nothing is sent automatically |

See also: [GAME-MODES.md](GAME-MODES.md) · [KNOWN-ISSUES.md](KNOWN-ISSUES.md) · [COMPATIBILITY.md](COMPATIBILITY.md)
