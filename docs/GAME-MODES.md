# Ways to play

Kenshi: Crossroads offers three ways to play. Everything here describes **Public Alpha I (v0.1.0-alpha.1)** as it was built and tested;
anything that has not been verified is marked as such.

## Singleplayer — *your world, your pace*

MAIN MENU → SINGLEPLAYER. Single-player Kenshi on the MeitouClient engine: NEW GAME (MeitouClient's starts and character editor), LOAD
GAME, CONTINUE, and IMPORT GAME (starts a new singleplayer game from an original Kenshi save, which is only read). No network, host,
invitation or account is involved. Pause and every game speed work as in MeitouClient. Your saves go to the `saves` folder of your
Crossroads folder, separate from your original Kenshi saves (which Crossroads lists read-only and never writes).

Crossroads adds the menu and keeps singleplayer separate; *what* singleplayer can do is MeitouClient's. Crossroads does not claim parity with
the original Kenshi game.

## Hosted Multiplayer — *share the wasteland with friends*

MAIN MENU → MULTIPLAYER → CREATE WORLD (a name, 1 or 2 players) → on the world's page **HOST AND PLAY**. A world host starts in its own
window ("Crossroads host - ...") and your game joins it as Player A. INVITE A PLAYER gives you a one-line invitation for Player B, who joins
with MULTIPLAYER → JOIN WORLD. Both of you play in the same world, each with your own character.

## Dedicated Server — *a shared world that does not revolve around one player*

The same world host, without playing in it: on the world's page choose **HOST ONLY**. The host runs in its own window and keeps the world
going whether or not anyone is connected; you can close the game, and players join or leave whenever they like. "Dedicated" (sometimes
called "headless") means the host never draws the game: it simulates the world without a graphics window. See
[DEDICATED-SERVER.md](DEDICATED-SERVER.md).

**Hosted multiplayer and a dedicated server are the same program** (`host\Crossroads.World.exe`) with the same rules; they differ only in
whether you also start your own game as Player A. The host is always a separate process: leaving the world, going back to the menu or closing
the game never stops it.

## Comparison

| | Singleplayer | Hosted Multiplayer | Dedicated Server |
|---|---|---|---|
| Playing alone | Yes | Yes (a 1-player world, or a 2-player world with nobody else joined) | Yes: join your own world as Player A with PLAY |
| Friends joining | No | One more player (Player B): **2 players at most** | Same as hosted: 2 players at most |
| Pause | Yes | **No.** The pause key, speed keys, speed buttons and menus pause nothing; the game says that the host keeps the world's time | Same: no pause |
| Game speed | All of MeitouClient's speeds | **Normal speed only.** No player can change it, and there is no way to ask the host to | Same |
| Who owns world time | You | The host. It runs at normal speed for as long as it runs | The host |
| Must a game window stay open? | Yes (it is the game) | No: the host's own window is the world. Closing your game leaves the world running | No game is needed after HOST ONLY |
| Server process | None | `Crossroads.World` in its own window, started by the game | The same process |
| World activity with nobody connected | — | The world keeps running on the host around every living player character (see "Persistence" below) | Same |
| A disconnected player's character | — | Stays in the world and goes on living: it can be attacked, hurt or killed. Only the area right around it stays active while the other player is connected | Same |
| Saving | Your saves (save, load, quicksave, autosave) | **The host saves automatically** each time a player's action completes. No manual save or load in a shared world | Same |
| Restarting | Load a save | STOP HOST, then HOST AND PLAY (or HOST ONLY): the world comes back exactly as last saved | Same |
| Reconnecting | — | Automatic after a lost connection; or REJOIN WORLD from the main menu, as the same character, where it is | Same |
| Characters | Any start, character creation | The stock start at The Hub: Player A is the start's leader, Player B its second member. No character creation, no other starts | Same |
| A character's death | As in MeitouClient | Permanent: that player can rejoin and watch, but gets no new character | Same |
| Mods | Not supported (base game only) | Not supported | Not supported |

## Persistence and the world while you are away

- **What runs.** While the host runs, the world runs: NPCs, fights, travel and time go on. The host keeps the surroundings of every player
  character active. With nobody connected, every living player character's surroundings stay active ("unattended world"). With one player
  connected, a disconnected player's character keeps only the area right around it active. Crossroads does **not** simulate the whole map
  continuously in detail; distant parts of the world follow MeitouClient's own rules for areas away from the players.
- **What is saved.** The host saves the world (one "committed revision") every time a player's action completes: a walk arrives, an item is
  given, picked up, equipped or looted, first aid ends, a fight ends. A world nobody acts in is **not** saved, however long it runs.
- **Stopping the host.** STOP HOST closes the world cleanly (players are told) but does not save anything extra: the world goes back to its
  last save. Closing the host's window or a crash does the same, abruptly.
- **While the host is off,** nothing happens in the world. There is no catch-up for the time it was off.
- **Protection.** A world refuses to load from a save that is older than one it already published (rollback protection), and a damaged world
  is shown as unavailable rather than changed.

## Rules in a shared world

- You control only your own character. Ordering, attacking (no player-versus-player) or looting the other player's character is refused, in
  plain words.
- The host decides everything that happens; your game shows the host's world. A refused or failed action says why and changes nothing.
- One host per world, and one game per seat: while Player B is connected, nobody else can take Player B, even with the invitation.

## Moving worlds between modes

Not supported. A multiplayer world is created by the host and lives in the host's `data` folder; it cannot be loaded in singleplayer, and a
singleplayer save cannot become a multiplayer world. IMPORT GAME (original Kenshi saves) is singleplayer only.

See also: [MULTIPLAYER.md](MULTIPLAYER.md) · [FEATURES.md](FEATURES.md) · [KNOWN-ISSUES.md](KNOWN-ISSUES.md)
