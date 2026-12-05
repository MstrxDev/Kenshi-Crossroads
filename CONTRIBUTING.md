# Contributing to Kenshi: Crossroads

Thank you for helping. Crossroads is a small open-source project; bug reports, testing on other hardware, documentation and code are all
welcome.

## Ways to help

- **Report bugs**: in the game use FEEDBACK & SUPPORT (it fills in the details and removes personal information), or open an
  [issue](https://github.com/MstrxDev/Kenshi-Crossroads/issues/new/choose) with the bug template.
- **Test other configurations**: AMD or Intel graphics, Windows 10, Steam Kenshi, two PCs on a home network. A report from
  Report-Problem.cmd plus a short description of what you did is very valuable.
- **Suggest ideas** in [Discussions](https://github.com/MstrxDev/Kenshi-Crossroads/discussions) (Ideas category).
- **Improve documentation**: player guides are in the repository root and `docs/`; developer guides in `docs/development/`.
- **Write code**: see below.

## Before you start coding

1. Read [docs/development/README.md](docs/development/README.md), then [ARCHITECTURE.md](docs/development/ARCHITECTURE.md) and
   [DECISIONS.md](docs/development/DECISIONS.md). They explain the world-first authority model and the invariants changes must keep.
2. Build it: [docs/development/BUILDING.md](docs/development/BUILDING.md). `.\tools\bootstrap.ps1` gets the pinned dependencies.
3. For anything larger than a small fix, open an issue or discussion first so we can agree on the approach.

## Ground rules for changes

- **The host is the authority.** Clients ask; the host checks, acts and commits. Never let a client decide the shared world's state.
- **Do not weaken safeguards to make something pass**: ownership checks, item conservation, save verification, rollback protection and the
  tests' acceptance criteria stay as strict as they are. Fix causes, not symptoms.
- **Engine changes are stored diffs.** MeitouClient is pinned and never edited in place; a change to it is a new or updated diff in
  `src/Crossroads.Replica/Engine` listed in `tools/meitou-pin.json`, with a line in [MEITOU-MODIFICATIONS.md](MEITOU-MODIFICATIONS.md). See
  [ENGINE-PATCHES.md](docs/development/ENGINE-PATCHES.md).
- **Never write to a Kenshi installation or a player's saves**, and never add Kenshi game files to the repository.
- **Never commit secrets or personal data** (tokens, user names, PC names, home-network addresses, personal saves). `.\tools\kit-privacy.ps1
  -Repository` checks the tree and history for this PC's identifiers.
- **Line endings:** `.gitattributes` is `* -text`; keep each file's existing line endings (most are LF; a few scripts are CRLF).
- **Licensing:** contributions are made under the repository's licences (GPL-3.0-or-later for code and docs). Third-party code or assets need
  a compatible licence and a notice in [THIRD-PARTY.md](THIRD-PARTY.md).

## Testing

Run the tests that cover what you changed ([docs/development/TESTING.md](docs/development/TESTING.md)). Engine-free checks run in seconds
without a Kenshi installation; world and graphical tests need Kenshi installed (they read it and never change it). Say in your pull request
which tests you ran and their results, including failures.

## Commits and pull requests

- Commit messages follow [Conventional Commits](https://www.conventionalcommits.org/):
  `feat:`, `fix:`, `perf:`, `refactor:`, `docs:`, `test:`, `build:`, `chore:` — for example
  `fix: restore player connection after host restart`.
- Keep commits focused and their messages accurate about what changed.
- Pull requests describe the problem, the change, the tests run and any limitation. The template asks for these.
- Published history is not rewritten; `main` is never force-pushed.

## Community standards

Be respectful and constructive. Harassment, personal attacks and discrimination are not welcome in issues, discussions or pull requests.
Keep discussions about the project. The maintainer may edit, hide or lock content that breaks these rules.
