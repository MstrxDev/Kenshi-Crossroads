# Multiplayer guide

Two players, one shared Kenshi world, on one PC or on two PCs on the same home network. Both players need Kenshi installed and **the same
Crossroads ZIP** extracted on their PC (see [START-HERE.md](../START-HERE.md) for installing and the PC check).

## Host a world

1. MULTIPLAYER → **CREATE WORLD**: type a name, choose **2 players**, press Enter. The host makes a fresh world at The Hub with the stock
   start (about 10–20 seconds).
2. On the world's page choose **NETWORK**:
   - **HOME NETWORK** — the other player's PC can join (the host listens on this PC's private home-network address);
   - **THIS PC** — only games on this same PC can join.
   The **PORT** is shown there (default 27861; the host also uses the next port, 27862). The other player never types it: it is inside the
   invitation.
3. Press **HOST AND PLAY** (you play as Player A) or **HOST ONLY** (the world runs without you; see
   [DEDICATED-SERVER.md](DEDICATED-SERVER.md)). A window "Crossroads host - <world>" opens: that window *is* the world.
4. **INVITE A PLAYER** → **COPY INVITATION** (or save it as a file) and send it to the other player.

**Windows Firewall:** the first time you host on HOME NETWORK, Windows may ask whether *Crossroads.World* may communicate. Allow it on
**private networks** only. Crossroads never changes firewall settings itself. If Windows calls your home network "Public", the other PC may
not be able to reach you.

## Join a world

MULTIPLAYER → **JOIN WORLD** → **PASTE** (or choose an invitation file) → **JOIN**. After a short loading screen you are Player B. Later,
**REJOIN WORLD** on the main menu takes you back to the last world.

An invitation is checked before anything happens: a damaged, edited or wrong-build invitation is refused with the reason. Joining is also
refused, with the names of the files, if the two PCs' Kenshi game files differ.

## Playing together

- Each player controls only their own character. Fights, wounds, knock-outs, first aid, items, looting and the world's people are the same
  on both screens, because both games show the host's world.
- The world never pauses and always runs at normal speed. The Esc menu, the settings and any window pause nothing.
- Saving is automatic, by the host, whenever a player's action completes. There is no manual save or load in a shared world.
- What is and is not available: [FEATURES.md](FEATURES.md).

## Leaving, reconnecting and stopping

| You want to... | Do this | What happens |
|---|---|---|
| Take a break | Esc → LEAVE WORLD → DISCONNECT (menu) or QUIT (desktop) | Your character stays in the world and goes on living; the other player plays on |
| Come back | MULTIPLAYER → REJOIN WORLD | You are back as the same character, wherever it is now |
| Recover from a lost connection | Wait, or REJOIN WORLD | The game keeps the world on screen, refuses orders, and reconnects by itself (ESC → RECONNECT if it has stopped trying) |
| Stop the world | MULTIPLAYER → MANAGE WORLDS → your world → STOP HOST (confirm) | Players are told "the host closed the world"; the world is kept as last saved |
| Start it again | The world's page → HOST AND PLAY or HOST ONLY | The world loads exactly as last saved; players' games reconnect by themselves when it is back on its port |

If a player's character dies, that player can still rejoin and watch, but gets no new character.

## Limits of this alpha

- **2 players** per world at most.
- **Home network or one PC only.** No internet play, port forwarding guidance, server list or matchmaking.
- **No accounts or passwords.** Each seat's private code inside the invitation is the only access control, and network traffic is **not
  encrypted**. Share invitations only with the player you invite, and host only on a home network you trust.
- If the host's address changes (for example after the router restarts), make a new invitation.
- Tested automatically on one PC (a host and two real game windows), with an earlier two-PC session on a home network. Independent player
  testing of this release has not yet been completed.

Problems connecting: [TROUBLESHOOTING.md](TROUBLESHOOTING.md#multiplayer).
