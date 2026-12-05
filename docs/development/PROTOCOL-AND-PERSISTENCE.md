# Protocol and persistence

## Network

The host listens on **two TCP ports**: the control channel on `port` (default 27861) and the state channel on `port + 1`. It binds only to
loopback or to one private-network IPv4 address of the PC (RFC 1918); `0.0.0.0` and public addresses are refused (`src/Crossroads.World/Program.cs`).
Traffic is not encrypted; access is controlled by seat codes.

### Control channel (`src/Crossroads.Protocol/Messages.cs`, `src/Crossroads.Replica/Shared/PlayWire.cs`)

Bounded UTF-8 JSON lines (one message per line, at most 64 KiB, `Wire.Version` 1; optional fields omitted when absent).

- **Hello**: the client names its seat and the seat's code and states its build; the host answers with its build
  (`crossroads-build=<id>`). A client joins only a host of its own build; different base game files are refused with the files named.
- **Requests and results**: orders (move, attack, give, pick up, loot, equip, first aid) are admitted or refused with a reason
  (`Admitted`, `NotOwner`, `PvpRefused`, ...), then end as `Arrived`/`CommitPending`/committed, `Interrupted` (the character was downed) or
  abandoned with the engine's own message. One operation in flight per person.
- **Session**: `ping` every 2 s, answered `pong`; 10 s of silence on either side ends the session (`player-left`, reason `timeout`);
  `leave` ends it on purpose; `closing` is sent by a host that is shutting down. TCP keepalive is also on. A connected seat is never taken
  over.

### State channel

Binary messages, each a one-byte type and a little-endian 32-bit length before the payload (at most 64 MiB): the **checkpoint** (Brotli of the committed container, served only after a witness check),
per-tick **frames** (magic `CRF4`: positions and states of everyone within the interest radius (40,000 world units) of any seat's character, body and ground
digests, lifecycle events, fighters), **resync** (the host reloaded its live world from the last commit: execution, revision, reason, then
the checkpoint), and request/answer pairs a replica uses when a digest differs (person descriptions, body state, loose items).

### Joining and resynchronization

A join or reconnection: hello on the control channel → the state channel delivers the committed checkpoint → the client verifies it against
the world's identity and the lineage it already holds (`ReplicaLineage.CheckRejoin`: same world, not an execution it left, not a revision
behind what it holds as durable) → writes it as its save and loads it → applies frames from then on. A host rollback (an operation that did
not commit) sends a resync and every client reloads the committed state. A lost connection keeps the world on screen, gated, until the
client has reconnected and loaded a verified checkpoint.

## Persistence

### Commits

The host saves only through **commits**. Operations in flight form one commit group, sealed by the first arrival; when nobody in the group is
still walking (walks arrive, fights end, items have moved), the host:

1. captures the world in MeitouClient's save format (every person with an identity key must be in the capture; a commit that would drop one
   is refused);
2. writes the seat record (`crossroads seats v1`: each seat's person and whether it is alive or dead) into the candidate;
3. publishes it through the container and witness (below) as the next **revision**, with the receipts of the group;
4. answers every operation of the group.

A refused or failed commit rolls the live world back to the last committed revision and resynchronizes every client. There is **no periodic
or shutdown commit**: world activity that no completed operation captured is lost when the host stops. This is a known limitation of the
alpha, not an invariant.

### The container and the witness (`src/Crossroads.World/DurableWorld.cs`, `src/Crossroads.Replica/Durability/`)

- The committed world is `worlds/<name>/committed.q3` (the container, `QualificationContainer`, current format 3): the save, the receipts and
  the revision, bound to the world's identity.
- A separate **witness** (`QualificationLineage`) records the last published revision and digest. Publication order: verify the candidate →
  witness *prepare* (it holds the candidate bytes) → container *publish* → witness *advance* → witness *check*. Recovery after an
  interruption at any step completes or rolls back to a verified state (`RecoveredAccepted` and friends) and never publishes an unverified
  world.
- **Fencing:** a container older than the witness (a rolled-back copy) is refused, and so is a container of another world. The host checks the
  witness periodically while it runs.
- **Identity:** every person carries a stable key across saves, loads and recruitment (engine diff 1), allocated above a persisted watermark
  and refused rather than reused.

### What a restart restores

Exactly the last committed revision: people, bodies (wounds, knock-outs), inventories, dead NPCs, seats (a dead seat stays dead), and the
lineage. Clients reconnect and load it.

### Files of a world (in the host's data folder)

`instances/<name>.json` (manifest: world identity, seats and their codes), `instances/<name>.world.json` (display name),
`instances/<name>.host` (lock while hosted), the stop file, `worlds/<name>/committed.q3` and the witness. Seat codes live only on the host's
PC and in invitations.
