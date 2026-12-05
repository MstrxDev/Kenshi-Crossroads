# Security policy

## Supported versions

Kenshi: Crossroads is in alpha. Only the latest release receives fixes.

| Version | Supported |
|---|---|
| 0.1.0-alpha.1 (Public Alpha I) | Yes |

## Reporting a vulnerability

Please **do not** open a public issue for a security problem.

Report it privately through GitHub's private vulnerability reporting: on the repository's **Security** tab, choose **Report a
vulnerability**. Include what you found, how to reproduce it, which version and what you think the impact is. You will get an answer as soon
as the maintainer can; this is a volunteer project without a guaranteed response time.

If private reporting is not available, open an issue that only asks for a private contact, without any details of the problem.

## What is in scope

- The world host (`Crossroads.World`): the network protocol, invitations and seat codes, world saving and loading.
- The game client's Crossroads code: joining, invitation parsing, problem reports and their redaction.
- The kit's launchers and scripts (`Play-Crossroads.cmd`, `Report-Problem.cmd`, `Uninstall.cmd` and the scripts in `kit\`).
- Build and release tooling in this repository.

Vulnerabilities in MeitouClient itself belong upstream (<https://github.com/VlcekM/MeitouClient>); tell us too if Crossroads ships the
affected code.

## Security model of this alpha (what to expect)

- The host listens only on the local PC or one private home-network address, never on a public interface.
- Each seat has a private code inside its invitation; there are no accounts or passwords, and **network traffic is not encrypted**. Use
  Crossroads only on a home network you trust and share invitations only with your player.
- Invitations are treated as untrusted input: size, format, field types and addresses are checked before use.
- Problem reports remove invitation codes, tokens, user and PC names, personal folder paths and private addresses before they are saved, and
  nothing is sent without the player's action. Players are still asked to review a report before sharing it.
- Release files are **not code-signed**. `SHA256SUMS`, the SPDX SBOM and the provenance record let you check a download; they are not
  signatures.
