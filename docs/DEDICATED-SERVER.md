# Dedicated server

A Crossroads world can run on its own, without anyone playing on the PC that hosts it. That is a **dedicated server**: the world host
(`host\Crossroads.World.exe`) simulates the world without drawing it ("headless"), and players come and go.

It is the same host program as hosted multiplayer, with the same rules: up to two players, home network or the same PC, automatic saving
when players act. See [GAME-MODES.md](GAME-MODES.md) for how the modes compare.

## Requirements

- A Windows PC with Kenshi installed (the host reads Kenshi's base game data) and the Crossroads ZIP extracted, as in
  [START-HERE.md](../START-HERE.md). The host itself draws nothing, but starting it from the game's menu needs the game to open once.
- The same home network as the players (or the players on the same PC).
- The host window must stay open: it is the world.

## Run a world without playing

1. Start Crossroads (Play-Crossroads.cmd). MULTIPLAYER → CREATE WORLD (once), or MANAGE WORLDS → an existing world.
2. Choose NETWORK: **HOME NETWORK** (or THIS PC), then **HOST ONLY**. The world page says *hosted* at an address and port, and a window
   "Crossroads host - <world>" opens.
3. INVITE A PLAYER → COPY INVITATION for Player B. To play yourself later, press **PLAY** on the world page (you join as Player A).
4. Close the game if you like (Esc / EXIT): the host keeps running.

To stop it: start Crossroads, MULTIPLAYER → MANAGE WORLDS → the world (the menu finds the running host) → **STOP HOST**. Closing the host's
window also ends it, abruptly.

## What the server does while nobody is playing

- The world keeps running at normal speed around every living player character: NPCs move, fight and live there, and time passes.
- That activity is **saved only when a player next completes an action**. If the host stops before anyone acts again, the world returns to
  the last save.
- While the host is stopped nothing happens, and there is no catch-up afterwards.
- A disconnected player's character stays in the world and can be attacked, hurt or killed.

## Advanced: the console launcher

The kit also has **Host-World.cmd**, an older console launcher. It hosts one fixed world named `lan` (two seats) in the kit's `data` folder
(making it the first time), writes the invitation files `invitations\Player-A.crossroads-invite.json` and `Player-B.crossroads-invite.json`,
opens the host window and then Player A's game. `Host-World.cmd -NoPlayer` skips Player A's game. Stop that host with **Q** in its window.
That world also appears in the game's MANAGE WORLDS. The in-game HOST ONLY above is the recommended way.

## Not available yet

Internet or cloud hosting, running as a Windows service, remote administration, more than two players, configurable world rules, and
scheduled saving. Development priorities may change; see [ROADMAP.md](../ROADMAP.md).
