# Frequently asked questions

**What is Kenshi: Crossroads?**
An independent, unofficial, open-source multiplayer framework for Kenshi: two players share one persistent world, hosted on one of their
PCs. It is built on MeitouClient, an open-source reimplementation of Kenshi's engine. It is not affiliated with, endorsed by, or sponsored
by Lo-Fi Games Ltd.

**Do I need to own Kenshi?**
Yes. Crossroads contains no Kenshi game files; it reads your own legitimately acquired installation and never changes it.

**Is this full Kenshi multiplayer?**
Not yet. Public Alpha I synchronizes exploration, combat, injuries and recovery, first aid, items and the world's people for two players.
Trading, recruiting, building, research and dialogue are not available in shared worlds yet. See [FEATURES.md](FEATURES.md).

**Does it modify Kenshi or the original game program?**
No. Crossroads does not use or patch `kenshi_x64.exe`. It runs its own game client (MeitouClient with Crossroads' changes) on Kenshi's data.

**Can I keep playing singleplayer?**
Yes: SINGLEPLAYER in the main menu, with its own saves. Your original Kenshi saves are untouched; you can start a new singleplayer game from
one with IMPORT GAME.

**How many players?**
Two per world in this alpha.

**Can we play over the internet?**
Not yet. The host only accepts players on the same PC or the same home network.

**Can the world keep running when I am not playing?**
Yes: HOST ONLY runs the world without your game ([DEDICATED-SERVER.md](DEDICATED-SERVER.md)). It keeps running while nobody is connected,
but that activity is only saved when a player next acts.

**Can we pause or speed up?**
Not in a shared world: the host keeps time at normal speed. Singleplayer pauses and speeds up as usual.

**What happens to my character when I leave?**
It stays in the world and goes on living: it can be attacked or even killed while you are away. You come back as the same character with
REJOIN WORLD.

**Does it work with mods?**
No, base game only for now.

**Does it work on AMD or Intel graphics, or on Windows 10?**
They are untested, not known to be broken. Tell us how it goes.

**Why does Windows warn about it?**
This alpha's files are not code-signed. SmartScreen may warn about the download, and Smart App Control On may refuse a file (not supported in
this alpha). Check the download with `SHA256SUMS`; never turn protections off for Crossroads.

**Does the game collect data or phone home?**
No. Nothing is sent anywhere unless you share a report yourself.

**Has it been tested by players?**
It has extensive automated testing, including real game windows playing together. Independent player testing of this release has not yet
been completed — your feedback is welcome.

**How can I help?**
Play, report bugs, suggest ideas in Discussions, or contribute code and documentation: [CONTRIBUTING.md](../CONTRIBUTING.md).
