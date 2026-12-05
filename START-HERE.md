# Kenshi: Crossroads — start here

*Every journey leaves a mark.*

**Kenshi: Crossroads** lets two people play Kenshi together in one shared, persistent world: one PC hosts the world, the other player joins
it from the same PC or over your home network. It also keeps Kenshi's singleplayer, with its own saves. This is **Public Alpha I**
(v0.1.0-alpha.1, the first public alpha; a development build says DEVELOPMENT BUILD at the bottom of its main menu): expect rough edges, and
please report them (FEEDBACK & SUPPORT in the game, or "Reporting a problem" below).

> Kenshi: Crossroads is an independent, unofficial, community-developed multiplayer framework for Kenshi. It is not affiliated with,
> endorsed by, or sponsored by Lo-Fi Games Ltd. Kenshi and its associated intellectual property belong to their respective rights holders.
> Kenshi: Crossroads does not distribute proprietary Kenshi game assets and requires a legitimately acquired copy of Kenshi.

You do not need to know anything about programming, Git or .NET. Everything is started by double-clicking a file in this folder.

---

## 1. What you need

| | |
|---|---|
| Windows | Windows 11, 64-bit (tested: Windows 11 Pro with Smart App Control **Off**). Windows 10 version 22H2, 64-bit, meets the requirements but has **not been tested**. Smart App Control **On** is not supported in this alpha (see "Windows security") |
| Kenshi | A legitimately acquired copy of **Kenshi** installed on the same PC. Tested with Kenshi 1.0.65 (GOG). The Steam version should work but has not been tested. Crossroads only *reads* Kenshi's game files; it never changes your Kenshi installation or your Kenshi saves |
| Graphics | A graphics card with Vulkan support and an up-to-date driver (about 3 GB of video memory or more is recommended). Tested on an NVIDIA GeForce RTX 4060 Ti; AMD and Intel graphics have not been tested yet |
| Disk | About 2 GB free where you put this folder, and about 2 GB free on the drive of your user folder |
| Network (multiplayer) | Both players on the same PC, or both PCs on the same home network (Wi-Fi or cable). Internet play is not supported yet |

Nothing else needs installing: the .NET runtime the game uses is inside this folder, and no Visual C++ package is needed.

## 2. Installing

1. **Extract the whole ZIP**: right-click the Crossroads ZIP file → **Extract All...** → choose a folder such as `C:\Games\Crossroads`.
   - Do **not** run it from inside the ZIP.
   - Do **not** put it in OneDrive, Dropbox, Google Drive or another synchronised folder (your Desktop and Documents often are): Crossroads
     writes your worlds there while you play, and a sync program can damage them.
2. Both players use **the same ZIP**. A game from a different ZIP cannot join (the game tells you so).

To remove Crossroads later, double-click **Uninstall.cmd**: it removes this folder (with its worlds and singleplayer saves) and nothing else.

## 3. Starting the game

Double-click **Play-Crossroads.cmd**.

1. A window checks your PC first and shows one line per check:
   - **OK** — fine. **UNTESTED** — it should work, but this exact setup was not tested (please tell us how it went).
   - **WARNING** — it may not work well (for example a small graphics card); the game still starts.
   - **PROBLEM** — the game cannot work like this; the window says what to do, and stops.
2. The first time, it looks for Kenshi. If you have more than one copy, it asks which one to use. If it cannot find Kenshi, paste the folder
   that holds `kenshi_x64.exe` (Steam) or `kenshi_GOG_x64.exe` (GOG).
3. The game opens on the **Kenshi: Crossroads** main menu: SINGLEPLAYER, MULTIPLAYER, SETTINGS, CREDITS, FEEDBACK & SUPPORT, EXIT. Use
   the mouse, or the arrow keys and Enter (Esc goes back). Alt+Enter switches to full screen.

Leave the small window open while you play; it closes by itself when the game ends.

### Windows security

This alpha's programs are **not code-signed**. Windows has three separate protections that can react to that. None of them should be
switched off or weakened for Crossroads:

- **Smart App Control** (Windows 11). When it is **On**, Windows may refuse to load one of the game's files, and the game closes with a
  message box "Windows blocked ..., so Kenshi: Crossroads has to close". **Playing on a PC where Smart App Control is on is not supported
  in this alpha.** Do not turn Smart App Control off for Crossroads; please report it instead (Report-Problem.cmd): the report tells the
  team which file was refused.
- **Microsoft Defender SmartScreen** may say "Windows protected your PC" about a downloaded file it has not seen often. That is a warning
  about how well known the file is, not a virus finding. Only you can decide whether to trust a download: check it first (below), and if in
  doubt, do not run it.
- **Your antivirus** may flag or quarantine a file. Do not add exclusions for Crossroads; report it (with the antivirus's message).

**Checking a download.** Each release has a `SHA256SUMS` file beside the ZIP. In PowerShell, `Get-FileHash <the ZIP>` must show the same
SHA-256 as that file's line for the ZIP. The kit's `licenses/sbom.spdx.json` (every file and component, with hashes) and the release's
provenance file record how it was built. They are transparency records, **not** a signature, and Windows does not treat them as one.

## 4. Singleplayer

SINGLEPLAYER is single-player Kenshi on the MeitouClient engine (NEW GAME, LOAD GAME, CONTINUE, IMPORT GAME from an original Kenshi save).
It needs no network, no host and no other player, and it is completely separate from multiplayer: your singleplayer saves stay in this
folder's `saves`, and pause and game speed work as usual.

## 5. Multiplayer in short

- One player **hosts**: MULTIPLAYER → CREATE WORLD (once), then HOST AND PLAY (or HOST ONLY). The world runs in its own window on the host's
  PC (titled "Crossroads host - ..."). Closing the game does **not** stop the world; STOP HOST does.
- The host **invites** the other player: INVITE A PLAYER → COPY INVITATION, and sends that one line of text (chat, e-mail, a text file).
  An invitation is like a key to your world: send it only to the player you invite.
- The other player **joins**: MULTIPLAYER → JOIN WORLD → paste the invitation → JOIN.
- Later, either player gets back in with **REJOIN WORLD**.

**Network choice (the host's world page).** NETWORK: **HOME NETWORK** lets the other PC join; **THIS PC** only lets games on the same PC
join. The port is shown on the world page; the other player never needs to type it (it is inside the invitation).

**Windows Firewall.** The first time you host on your home network, Windows may ask whether *Crossroads.World* may communicate on networks.
The other PC can only reach your world if you allow it on **private networks** (your home network). That is your decision; Crossroads never
changes firewall settings itself. Do not allow it on public networks, and never turn the firewall off. If your home network is set to
"Public" in Windows, the other player may be unable to reach you.

## 6. The multiplayer test

Please go through these steps together, in order, and note anything that does not match the **expected result**. (This same sequence is
run automatically on every test build: each step below is one automated check.)

| # | Do this | Expected result |
|---|---|---|
| 1 | Both players: double-click **Play-Crossroads.cmd**. | The PC check shows no PROBLEM. The Kenshi: Crossroads main menu opens; the line at the bottom names the build (the same on both PCs). |
| 2 | Host: MULTIPLAYER → CREATE WORLD, type a name, choose 2 players, press Enter. On the world page choose NETWORK: HOME NETWORK, then **HOST ONLY**. | After a few seconds the world page says the world is **hosted** at your PC's address and port. A window "Crossroads host - ..." is open. |
| 3 | Host: **INVITE A PLAYER** → **COPY INVITATION**, send the copied line to the other player. Then BACK and **PLAY**. | "Copied" is shown. You are in the world as **Player A**, at The Hub, with the start's characters. The top of the screen shows "Crossroads · Player A · connected". |
| 4 | Other player: MULTIPLAYER → **JOIN WORLD** → **PASTE** → **JOIN**. | After a short loading screen you are in the same world as **Player B**. Each player sees the other's character. |
| 5 | Each player: select your own character and order it to walk somewhere. | Your character walks. You see the other player's character walk too. |
| 6 | Player B: select Player A's character and try to order it to walk. | Nothing happens: each player controls only their own character. |
| 7 | Either player: press the pause button or a game-speed button (or their keys). | The game says the host keeps this world's time; the world keeps running at normal speed. (In a shared world nobody pauses or speeds up.) |
| 8 | Player A: give an item to Player B (stand next to each other; pick up an item in your character's inventory and drop it on Player B's character, or right-click it into Player B's open inventory). Player B: wear it. | Both players see the item move to Player B and Player B wear it. |
| 9 | Find a fight: hostile people or animals roam outside The Hub. Both players attack the same enemy. | Both see the same fight: the same hits, injuries and knock-downs. The enemy goes down on both screens. |
| 10 | Loot the downed enemy. If someone is hurt, use a first aid kit on them. | The loot and the treatment work and both players see the result. |
| 11 | Player B: Esc → LEAVE WORLD → DISCONNECT. Then MULTIPLAYER → **REJOIN WORLD**. | Player A plays on while B is away. B comes back as the same character, where it was. |
| 12 | Host: Esc → LEAVE WORLD → DISCONNECT, then MULTIPLAYER → MANAGE WORLDS → your world → **STOP HOST** (confirm). Then **HOST AND PLAY**. Player B: REJOIN WORLD if the game does not reconnect by itself. | Player B is told the host stopped. The world starts again exactly as it was last saved by the host (characters, items, places). Both players are back in it. |
| 13 | Either player: double-click **Report-Problem.cmd** (see below) and save a report. | A ZIP file is saved in this folder's `reports` folder. Nothing is sent anywhere. |
| 14 | Player B, in the world: Esc → **FEEDBACK & SUPPORT**. Choose the category MULTIPLAYER OR CONNECTION, write a title and what happened, then **PREPARE REPORT**. Look at the preview, then CLOSE and Esc. | The world keeps running the whole time (no pause, no disconnect). The report is saved in this folder's `reports` folder, without the invitation code, your user name, folders or network addresses. The preview says nothing has been sent. |
| 15 | Player B: Esc → LEAVE WORLD → DISCONNECT. On the main menu: **FEEDBACK & SUPPORT**, category FEATURE REQUEST, write an idea, PREPARE REPORT, then **DELETE REPORT** and CLOSE. | The report is saved, then deleted from this PC. You are back on the main menu. |

When you are done: Esc → LEAVE WORLD → QUIT on both PCs, and on the host's PC MULTIPLAYER → MANAGE WORLDS → STOP HOST (or keep the world
running for later).

## 7. Disconnecting, reconnecting and the host

- **Leaving** (Esc → LEAVE WORLD): DISCONNECT goes back to the main menu, QUIT closes the game. The world keeps running on the host either way,
  and your character stays in it.
- **Losing the connection**: the game keeps the world on screen, stops taking orders and reconnects by itself when it can. You can also go back
  to the main menu and use REJOIN WORLD.
- **Your seat is yours**: while one game is connected as Player B, nobody else can take Player B, not even with the invitation.
- **The host's window is the world**: use STOP HOST to stop it cleanly. Closing that window ends the world abruptly.
- **Saving is the host's**: the host saves the shared world automatically each time a player's action completes (a walk arrives, an item
  changes hands, a fight ends). Stopping the host, cleanly or not, returns the world to that last save: what happened after it,
  including anything the world did while nobody was playing, is not kept.
- **Time belongs to the host**: in a shared world the game never pauses, not even in the menus.

## 8. What this alpha supports, and what it does not (yet)

Supported in multiplayer:
- Two players (Player A and Player B) in one shared world, each with their own character from the stock start at The Hub.
- Walking and the other ordinary orders for your own character; fighting people and animals; injuries, knock-outs and recovery; first aid;
  picking up, giving, wearing and looting items; people of the world being born, dying and being removed, the same for both players.
- Hosting from the game, invitations (copied text or a file), joining, leaving, rejoining, reconnecting, stopping and restarting the host.

Not in this alpha:
- More than two players; choosing or creating characters for a shared world. A character that dies in a shared world stays dead: that
  player can still watch, but cannot get a new character.
- Trading with NPCs, recruiting, building, and other systems not listed above, in shared worlds.
- Saving or loading in a shared world (the host keeps the world), pausing or changing speed in a shared world.
- Playing over the internet, server lists or matchmaking; mods (Crossroads uses the base game only, in both singleplayer and multiplayer).

## 9. Known limitations

- **Smart App Control On** is not supported in this alpha (see "Windows security").
- Only one PC configuration has been fully tested (see `kit\compatibility.json`); other PCs show **UNTESTED** in the PC check.
- **Graphics stability.** Crossroads has been tested on an NVIDIA GeForce RTX 4060 Ti using driver 621.47. If you experience a
  graphics-related crash, close other graphics-intensive applications, ensure sufficient available system memory, and restart Crossroads.
  AMD and Intel graphics compatibility has not yet been verified.
- If you experience a graphics-device error, close other GPU-intensive applications, ensure sufficient available system memory, and restart Crossroads.
- **Rare file-access conflict.** Very rarely, Windows briefly keeps a just-written file busy (the cause was not identified). A join can then
  fail with an error: join again. If it happens while the host saves, the host checks and keeps the save. No save damage was seen.
- If the host's address on your network changes (for example after restarting the router), make a new invitation.
- Both PCs need identical Kenshi game files (the same Kenshi version, no changed base files). If they differ, joining is refused with the
  names of the files that differ.
- Independent player testing of this release has not yet been completed: the steps above were run automatically on one PC. Your reports
  help.

## 10. Reporting a problem

**In the game: FEEDBACK & SUPPORT** (on the main menu, or Esc in a game, singleplayer or multiplayer). Choose a category (bug report, crash
or performance, multiplayer or connection, feature request, general feedback), write a title and what happened, and press PREPARE REPORT.
The game adds what helps the team (versions, Windows, graphics card, frame times, the session, the game's recent logs) and, if you leave it
ticked, a screenshot taken when you opened the form. In a singleplayer game you can also tick a copy of your game, saved at that moment. A
shared world keeps running while the form is open.

The report is saved as a ZIP in this folder's `reports` folder, with invitation codes, your user name, your PC's name, personal folder paths
and network addresses **removed**, and you see it before you do anything with it. **The game sends nothing.** Its preview offers the
project's GitHub pages: bug reports open a new issue, ideas and feedback a new discussion, in your browser with the report's text filled
in (you need a GitHub account to post). The report goes only where you send it yourself, with the ZIP attached if you choose. Please look
at the text and the ZIP before you share them. COPY TEXT copies the report's text; SHOW REPORT FILE shows the ZIP; DELETE REPORT removes it
from this PC.

**When the game does not start, or crashed:** double-click **Report-Problem.cmd** (it works without the game). It collects this build's
details, the PC check, your graphics card and driver, and the records of your last game sessions and hosted worlds, with the same removals,
and **never** your saves, screenshots or other files. You see the list of files (and can open them) before the ZIP is saved. Nothing is
sent anywhere. After a crash or a failed start, Play-Crossroads.cmd offers to make a report for you.

Project page: <https://github.com/MstrxDev/Kenshi-Crossroads> (issues, discussions, guides and source code).

## 11. Folders in this kit

| Folder | What is in it |
|---|---|
| `client`, `host` | The game and the world host (with their own .NET runtime) |
| `data` | Your multiplayer worlds (on the host's PC) |
| `saves` | Your singleplayer saves |
| `runs`, `state` | Records of your game sessions and the kit's own settings |
| `reports` | Problem reports you saved |
| `licenses`, `source` | Licences of everything in this kit, and its source code |
