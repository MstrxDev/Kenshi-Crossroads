# Triage of a Crossroads problem report (for developers)

A tester's `crossroads-problem-report-<time>.zip` (made by `Report-Problem.cmd`, `tools/kit/Report-Problem.ps1`). Nothing in
it was sent automatically; the tester chose to share it. Secrets and personal details were replaced before it was saved (see "What was
removed"); never ask a tester for their invitation code or save files to diagnose a problem.

## 1. First look (two minutes)

1. `report.json`: the kit build, the sessions included, what was removed, the file list.
2. `kit.json`: build id (`c11lan-<commit>`; a `.wip` build is a development kit, not a candidate), Crossroads commit, Meitou tag and commit,
   `nativeBuiltFromSource` (FreeType, OpenAL Soft, GLFW with their hashes). Reproduce on the same commit and engine pin only.
3. `preflight.json` (made when the report was made) and `sessions/<run>/preflight.json` (made when that game started): any `problem` or
   `warning` explains most start-up failures. `untested` means the PC differs from `kit/compatibility.json` (the tested baseline).
4. `system.json`: Windows build, GPUs and driver versions, memory, Smart App Control state, Kenshi version.

## 2. Where the failure is

| Symptom | Look at | Typical cause |
|---|---|---|
| Game never started | `sessions/<run>/summary.json` (`outcome`, `exitCode`, `smartAppControl`, `codeIntegrityEvents`), `client.err`, `preflight.json` (`graphics`) | Smart App Control / application control block (`0x800711C7` in `client.err`); no Vulkan device (`graphics` problem, the hardware probe's `problem`); kit run from inside the ZIP or a synchronised folder |
| Crash while playing | `client.err`, the end of `game-output.log` and `client.jsonl` | an exception in the client; note the last `k` lines before it |
| Could not join | `client.jsonl` `join-refused` (`reason`: `invitation`, `seat-taken`, `version`, `kenshi-data`, `unreachable`, `checkpoint`), the host's `host-logs/*.log` `hello-refused` (`reason`: `build`, `data`, with the differing files) | a different kit; different Kenshi data or load order; the host not reachable (network, firewall on the host's PC: the tester's decision) |
| Disconnected or desync | `client.jsonl` `link`, `reconnect`, `resync-*`, `halted`, `authority`; the host's `player-left` (`reason`: `timeout`, `left`, `closing`) | network loss (heartbeat 10 s), host stop or crash; a `halted` client line names its cause |
| Host failed to start or stopped | `host-logs/host-*.err` (first line), `host-*.log` `world-loaded`, `stopped`; `worlds/*.json` | rollback protection (checkpoint behind its witness), a second host for the world (lock), port in use |
| Kenshi installation changed | `summary.json` `preservation` (`Changed`) | must never happen: treat as a defect |

The client's `client.jsonl` lines are JSON with `k` (kind); the host's are JSON with `kind`. Host ticks restart from the checkpoint after a
restart: match client and host rows by `execution` and revision, not by tick alone.

## 3. What was removed (and how it reads)

| Replaced | Reads as |
|---|---|
| Invitation codes (`CRX1.…`), `code` / `invite` / `joinCode` / `token` / `password` values | `CRX1.<invitation-code-removed>`, `<removed>` |
| Session identifiers (`session`, `--session`) | `<session-removed>` |
| The tester's user name, PC name, profile and local app-data paths, the kit's own path | `<user>`, `<pc>`, `%USERPROFILE%`, `%LOCALAPPDATA%`, `<kit>` |
| Private network addresses | `<lan-address-1>`, `<lan-address-2>`, … (the same address is the same name throughout one report) |

World identities, person keys (`<world>:<n>`), revisions, hashes, build ids and loopback addresses are kept: they are needed to diagnose
and identify nothing personal. Saves, screenshots, Kenshi's files and any other file are never collected.

## 4. Before reproducing

- Same kit build (or the same commit with `.\tools\play.ps1 kit`), same Meitou pin (`tools/meitou-pin.json`).
- Compare the tester's Kenshi data with the baseline: `preflight.json` → `kenshi-data`.
- Graphics problems: compare the GPU and driver with `kit/compatibility.json` → `tested.gpus`; the hardware probe is
  `client\MeitouClient.exe --recommend-preset <file>`.
- Record what you find against the build id in the issue, and keep the report private (it still holds world details and logs).
