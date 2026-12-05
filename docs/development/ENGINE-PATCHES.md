# MeitouClient pin and engine patches

## The pin

`tools/meitou-pin.json` is the single source of truth: upstream tag and commit (`v0.24.0`, `5de4342aa41a45e22420da4642bd846a990dd58f`), the
checkout path, the .NET SDK version and target framework, the ordered list of stored diffs with each one's file count, the total number of
patched files (34), the whole-file replacements and the paths left out of the kit's MeitouClient source archive. A different upstream
version is a deliberate re-pin with a regression comparison, never a moving branch.

## Rules

- The pinned checkout is never edited. `tools/play.ps1` refuses a checkout at another commit or with local changes, and checks it again after
  the build.
- Patched copies are made from the pinned **commit** (`git cat-file blob`), not from the working tree, into `build/play/patched`, and the
  diffs are applied there with `git apply` in the listed order. A diff that does not apply, or names a different number of files than the pin
  file says, fails the build.
- `tools/Crossroads.Play.targets` must list every patched file in its `Compile Remove` set so the upstream original is not compiled as well.
- A replacement file may not also be touched by a diff.
- Every change is described in [MEITOU-MODIFICATIONS.md](../../MEITOU-MODIFICATIONS.md) (the GPL modification notice that ships in every
  kit). Keep it current.

## The 14 diffs

See [MEITOU-MODIFICATIONS.md](../../MEITOU-MODIFICATIONS.md) for what each changes. Three kinds:

- **Crossroads changes** (1–11): persistent identity, movement retry, multi-seat coverage and saving, corpse removal, goal-face selection,
  replica ragdoll presentation, NPC think observation, the overhead navigation layer, navmesh tile refusal, the application-control message.
- **Upstream corrections backported verbatim** (12, 13): stored as `git format-patch -1 --full-index --no-signature <commit> -- <its src/
  files>` of the upstream commit. Their pre-image blobs are the pin's and their post-images equal upstream's blobs (the package verifier
  checks this, C8).
- **An upstream correction adapted to the pin** (14): marked `"adapted": true`; its header names the upstream commit and says what is the
  same and what differs.

## Adding or changing a diff

1. In a scratch clone of MeitouClient at the pin, make the change as a commit on top of the earlier diffs applied in order.
2. Export it limited to `src/` and store it as `src/Crossroads.Replica/Engine/<name>-v0.24.0.diff` (LF line endings).
3. Add it to `tools/meitou-pin.json` (`path`, `files`; `upstream` for upstream-derived diffs) and update `patchedFiles`.
4. Add any newly patched file to the `Compile Remove` list in `tools/Crossroads.Play.targets`.
5. Add a row to [MEITOU-MODIFICATIONS.md](../../MEITOU-MODIFICATIONS.md).
6. Add a check that fails without the diff and passes with it (an engine-free scenario where possible, see `tools/engine-ab.ps1`), and run
   the suites the change affects ([TESTING.md](TESTING.md)).

## Re-pinning

A new upstream release means: a new checkout at the new commit, every diff re-made against it (three-way merge of each diff as a commit,
in order; upstream corrections that the new pin already contains are dropped), new file counts, the full regression the change affects, and
updated notices. Upstream-derived diffs 12–14 are removed once the pin contains their commits.
