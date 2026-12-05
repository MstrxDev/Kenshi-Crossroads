# Troubleshooting

Nothing here asks you to weaken Windows security, turn off your firewall or antivirus, or delete your saves. If a step does not help, make
a report (**Report-Problem.cmd**, or FEEDBACK & SUPPORT in the game) and share it on the
[issue tracker](https://github.com/MstrxDev/Kenshi-Crossroads/issues).

## Installing and starting

| Problem | Try this |
|---|---|
| Nothing happens, or errors about missing files | Extract the **whole** ZIP first (right-click → Extract All...). Do not run it from inside the ZIP |
| The kit is in OneDrive, Dropbox, Desktop or Documents | Move the extracted folder to a plain local folder such as `C:\Games\Crossroads`; sync programs can damage worlds while you play |
| The PC check says **PROBLEM** | Read its line: it says what is wrong and what to do (for example not enough disk space, no Vulkan graphics) |
| The PC check says **UNTESTED** | Not an error: your PC differs from the tested one. Continue, and tell us how it went |
| "Kenshi not found" | Paste the folder that holds `kenshi_x64.exe` (Steam) or `kenshi_GOG_x64.exe` (GOG) when asked. Crossroads needs your own installed copy of Kenshi |
| "Windows protected your PC" (SmartScreen) | A reputation warning for an unrecognised download. Check the ZIP against `SHA256SUMS` first (`Get-FileHash <the ZIP>` in PowerShell); if in doubt, do not run it |
| "Windows blocked ..., so Kenshi: Crossroads has to close" | Smart App Control (or another application-control policy) refused an unsigned file. Playing with Smart App Control On is not supported in this alpha. Please make a report with Report-Problem.cmd; do not turn the protection off for Crossroads |
| Your antivirus quarantined a file | Report it with the antivirus's message. Do not add exclusions |
| The first start takes long | The first start builds shader and terrain caches (a minute or two); later starts are faster |

## Graphics

| Problem | Try this |
|---|---|
| The game ends with a graphics error or crashes | Close other graphics-intensive programs (games, video or 3D tools, AI and rendering tools), make sure enough system memory is free, update your graphics driver, and restart Crossroads |
| AMD or Intel graphics | Not tested yet. Please report what happens, with a report from Report-Problem.cmd |
| Window size | Alt+Enter switches to full screen. Very large windows are limited to your desktop's size |

## Multiplayer

| Problem | Try this |
|---|---|
| The other PC cannot join | Host with NETWORK: **HOME NETWORK** (THIS PC only allows games on the same PC). When Windows asks about *Crossroads.World*, allow it on **private** networks. If Windows calls your network "Public", the other PC may be unable to reach you: in Windows' network settings you can choose whether your home network is private (your decision) |
| Cannot connect to the host | Check the host's window ("Crossroads host - ...") is open, or start the world again from MANAGE WORLDS |
| The invitation is refused | Use the latest invitation; a pasted line must be complete. If the host's address changed (router restart), the host makes a new invitation |
| The game says the builds differ | Both players must use the same Crossroads ZIP |
| Joining refused because Kenshi files differ | Both PCs need the same Kenshi version with unchanged base game files; the message names the files that differ |
| The seat is already taken | A seat can be used by one game at a time. Close the other game using that seat, or wait for it to time out (about 10 seconds after it loses its connection) |
| Your game shows "reconnecting" | The connection was lost; the game reconnects by itself. Esc → RECONNECT if it has stopped trying, or LEAVE WORLD and REJOIN WORLD |
| A join failed with a file error | Rare (a file briefly held by Windows). Join again |
| The world lost recent progress after a restart | Expected in this alpha: the host saves when players complete actions, and a stop returns to the last save |
| "Port already in use" when hosting | Another host may still be running (look for its window), or another program uses the port: choose another PORT on the world page |
| My character died | In a shared world death is permanent; you can rejoin and watch |

## Saves and worlds

- **Singleplayer saves:** the `saves` folder of your Crossroads folder.
- **Multiplayer worlds:** the `data` folder on the host's PC. Back up the whole Crossroads folder (with the host stopped) to keep them.
- A world listed as **unavailable** is damaged or incomplete; Crossroads shows why and changes nothing.
- Crossroads never writes to your Kenshi installation or your original Kenshi saves.
- **Uninstall.cmd** removes the whole Crossroads folder, including worlds and saves: back them up first if you want to keep them.

## Reporting a bug

1. Make a report: in the game **FEEDBACK & SUPPORT** → PREPARE REPORT, or, if the game does not start, **Report-Problem.cmd**.
2. Look at it: the preview and the ZIP's files. Invitation codes, your user name, PC name, folders and network addresses are removed
   automatically, but check before sharing.
3. Share it: the report's buttons open a new GitHub issue (bugs) or discussion (ideas) with the text filled in; attach the ZIP if you choose.
   Nothing is ever sent automatically.

Security problems: please follow [SECURITY.md](../SECURITY.md) instead of opening a public issue.
