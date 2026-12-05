# Architecture decisions and invariants

Each decision below is current. "Invariant" lines are rules a change must not break without an explicit, reviewed decision to change the
architecture. Comments in the code cite the original design records by name (third column); those records are kept in the project's private
pre-release archive, and this page is their public summary.

| # | Decision | Cited in code as |
|---|---|---|
| D1 | World-first host authority | `fg1-real-world.md`, `fg2-replica.md` |
| D2 | Build on MeitouClient, pinned, with stored diffs | `c11-meitou-nightly-upgrade.md`, `c11-a7-upstream-integration.md` |
| D3 | Commit groups and durable publication | `fg3-two-seats.md`, `c5-reconnect.md`, `c8-module-seat.md` |
| D4 | Persistent person identity | Q2–Q4, `Qualification*` types |
| D5 | Invitation-bound seats | `c3-lan.md`, `c11-lan.md` |
| D6 | Every seat keeps its surroundings active | `fg5-coverage.md` |
| D7 | Host-owned time | `c11-main-menu.md`, `c11-session-lifecycle.md` |
| D8 | Persistent characterless seats | `c11-coop-combat.md` sections 7–9 |
| D9 | Co-op actions through the engine's own systems | `c4-coop.md`, `c11-coop-combat.md` |
| D10 | NPC lifecycle replicated from the host | `c11-npc-lifecycle.md` |
| D11 | Session lifecycle with heartbeats and in-game reconnection | `c11-session-lifecycle.md` |
| D12 | The host is its own process | `c11-main-menu.md` |
| D13 | Singleplayer isolation and a read-only Kenshi installation | `c11-main-menu.md` |
| D14 | Transparent, zero-cost releases | `c11-a6-tester-readiness.md`, `release/v0.1.0-alpha.1.md` |
| D15 | Root-cause corrections, including in the engine | `fg4-blocked-retry.md`, `c11-a6-tester-readiness.md`, `release/*.md` |

## D1 — World-first host authority

One host process owns the world and runs the simulation. Clients are replicas: they load the host's verified checkpoint and apply its frames;
their own simulation is presentation only and gated. Orders are requests the host authorizes and executes with the engine's own systems.
*Why:* two simulations of Kenshi never stay identical; one authority makes every outcome (hits, wounds, items) the same for everyone and makes
persistence a property of one place.
*Invariants:* a client never writes shared state; every shared change comes from the host; refusals change nothing.

## D2 — MeitouClient, pinned, with stored diffs

Crossroads runs on MeitouClient, an open-source reimplementation of Kenshi's engine, rather than on the original executable (integrating the
original program is out of scope). The upstream checkout is pinned to one commit and never edited; every engine change is a stored diff
applied to copies at build time, listed in `tools/meitou-pin.json` and described in `MEITOU-MODIFICATIONS.md`. Upstream corrections are
backported as verbatim diffs (or clearly marked adaptations) and dropped when a later pin contains them.
*Why:* a reviewable, reproducible engine with exact provenance, and re-pins that are deliberate.
*Invariants:* no edits in the pinned checkout; every diff listed, counted and noticed; client behaviour changes prefer module hooks and
narrow Harmony patches over diffs.

## D3 — Commit groups and durable publication

Operations in flight form a commit group; when none is still walking, the host captures the world and publishes it as a new revision through
the container and the witness (prepare → publish → advance → check), with receipts. A failed commit rolls the live world back to the last
revision and resynchronizes clients. A world older than its witness, or of another identity, is refused (fencing).
*Why:* a shared world must never publish an unverified state, lose an acknowledged action, or silently load a rolled-back copy.
*Invariants:* a receipt is answered only after its revision is published and checked; a checkpoint is served only after a witness check; a
capture missing a person with an identity key is refused; recovery never publishes an unverified world.
*Known limitation (not an invariant):* there is no periodic or shutdown commit, so unattended activity since the last commit is lost when the
host stops.

## D4 — Persistent person identity

Every person carries a stable key, allocated above a persisted watermark, kept through saves, loads and recruitment, and refused rather than
reused or guessed. *Invariant:* a person's identity never changes or collides; ambiguity fails closed.

## D5 — Invitation-bound seats

A world has one or two seats, each bound to one character and protected by a private code carried in its invitation. One connection per
seat; a connected seat is never taken over. Invitations are untrusted input and are validated strictly. The host binds only to loopback or
one private-network address.
*Invariants:* orders only for the seat's own character; no player-versus-player; seat codes never logged or shown except in the invitation.

## D6 — Every seat keeps its surroundings active

The engine's population system originally followed one camera. Crossroads extends it to several viewers (engine diff 3) and loads
navigation zones around each seat, so two players far apart both have a living world around them; saves capture every seat's surroundings
(diff 7). With nobody connected, every living seat character remains a viewer.

## D7 — Host-owned time

In a shared world the world runs at normal speed, decided by the host; every local pause or speed change is refused at the game clock, and
the protocol has no message to ask for one. Future shared-time policies (votes, host-authorized pause) would be host decisions sent to
clients through the same boundary.

## D8 — Persistent characterless seats

A seat's character can die for good; the seat stays, the player can rejoin and watch, and every order is refused. Nothing is created to
replace it (no respawn, resurrection, character creation or inheritance). The seat record in every committed checkpoint keeps this across
restarts. *Invariant:* the host never makes a character for a seat; an unexplained absence fails safe.

## D9 — Co-op actions through the engine's own systems

Attack, give, pick up, loot, equip and first aid run MeitouClient's own combat, medical, inventory and order systems on the host; there are
no simplified substitutes. Item actions are checked for conservation; ownership rules refuse acting on the other player's character or
inventory.

## D10 — NPC lifecycle from the host

People created, dying and removed on the host are recorded in a lifecycle ledger and reconciled on every replica, including after a
rollback. Corpse removal is persisted correctly (engine diff 4).

## D11 — Session lifecycle

Heartbeats every 2 s with a 10 s silence limit on both sides, deliberate leave and closing messages, automatic reconnection inside the game,
a multiplayer-safe Esc menu, and local save/load refused in a shared world. A rejoin never accepts a checkpoint behind what the client holds.

## D12 — The host is its own process

Hosted multiplayer and the dedicated mode run the same host program in its own window; the game only starts, finds (through the world lock)
and stops it. Leaving or closing the game never stops a world.

## D13 — Singleplayer isolation, read-only Kenshi

Singleplayer is MeitouClient's local game with its saves in the kit's own folder. Original Kenshi saves are listed read-only. Nothing ever
writes into the Kenshi installation (tests verify this on every world or graphical run).

## D14 — Transparent, zero-cost releases

No paid signing or infrastructure. Releases carry SHA256SUMS, an SPDX SBOM and an unsigned provenance record — never described as
signatures — and the full corresponding source. The native libraries are built from pinned source. Problem reports are redacted and never
sent automatically; there is no telemetry.

## D15 — Root-cause corrections

Defects are fixed where they originate, in the engine if necessary (as stored diffs), and covered by a check that fails without the fix.
Acceptance criteria, routes, fixtures and tolerances are not loosened to make a test pass.
