# Known issues and limitations — Public Alpha I

What we know about v0.1.0-alpha.1, sorted by kind. "Observed" means it happened in our testing; "untested" means we simply have not checked
it, which is not the same as broken.

## Observed issues

| Issue | What you see | What we know | What to do |
|---|---|---|---|
| **Graphics-related crash under a heavy competing GPU workload** | The game ends with an error; with two game windows on one PC, both can end at once | Seen once in testing (driver 621.24), while another program's heavy GPU workload ran and system memory was exhausted. Not reproduced in later runs without that workload. The exact cause inside the driver is not known. The engine has no recovery from a lost graphics device | Close other graphics-intensive programs, keep enough system memory free, and restart Crossroads |
| **Rare file-access conflict** | Very rarely a join ends with an error | Windows briefly kept a just-written file busy; seen twice in testing (once in 592 game sessions, once in 162 host saves). The program holding the file was not identified. When it hit a host save, the host checked and kept the save. No save damage was observed | Join again. Do not add antivirus exclusions |
| **A roaming NPC group disappears** | Once in testing, a roaming bandit group was removed from the world | Not traced to its cause; it may be the engine's own population behaviour. The removal was the same for every player | Nothing; report it if you see it with details |

## Functional limitations of this alpha

- **Two players** per world; **home network or the same PC** only; no internet play, server list or matchmaking.
- **No accounts and no encryption.** The invitation's private code is the only access control. Share invitations only with your player.
- **Shared worlds start at The Hub** with the stock start; no character creation or other starts in multiplayer.
- **Death is permanent** in a shared world: the player can watch but gets no new character.
- **Not synchronized in shared worlds:** trading, shops, recruitment, dialogue, construction, research, crafting, farming and jobs (see
  [FEATURES.md](FEATURES.md)).
- **No pause or speed change** in a shared world; time is the host's and runs at normal speed.
- **Saving happens when players act.** The host saves after each completed player action. Anything the world did since then — including while
  nobody was connected — is lost if the host stops or crashes. A host crash in the middle of a fight returns the world to before that fight.
- **A disconnected player's character stays in the world** and can be attacked or killed while its player is away.
- **No catch-up:** while the host is stopped, the world does not advance.
- **Mods are not supported**; both players need identical Kenshi base game files.
- **The original Kenshi game program is not used**; Crossroads runs on MeitouClient. Singleplayer is MeitouClient's game; parity with the
  original Kenshi is not claimed.
- **First start is slower:** the first game start after installing builds shader and terrain caches, which can take a minute or two.
- If the host's network address changes, previous invitations stop working: make a new one.

## Untested

- **AMD and Intel graphics**, and NVIDIA drivers other than 621.47 (and 621.24 in earlier testing).
- **Windows 10** version 22H2, and Windows 11 configurations other than the tested one.
- **Smart App Control On** is a known limitation (the game may be refused); **Evaluation** mode is untested.
- **SmartScreen and other antivirus programs** with a downloaded release.
- **Steam** Kenshi (only the GOG version was tested).
- **Displays above 1920 × 1080** on a real monitor (rendering at 2560 × 1440 and 3840 × 2160 was verified off-screen).
- **Two PCs with this exact release** (an earlier build was played on two PCs on a home network).
- **Independent player testing:** extensive automated testing has been completed, but independent player testing of this release has not yet
  been completed.

## Not bugs, but worth knowing

- This alpha's files are **not code-signed**; Windows may show SmartScreen warnings for the download. Check the ZIP against `SHA256SUMS`.
- Crossroads never changes your Kenshi installation or your original saves, and never sends anything without your action.

Report anything else: in the game, **FEEDBACK & SUPPORT**, or <https://github.com/MstrxDev/Kenshi-Crossroads/issues>.
