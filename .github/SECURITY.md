# Security Policy

## Supported versions

Healfin is maintained on its latest release, tested against Jellyfin 12.4. Fixes ship as a new release; older versions
do not get backports.

## Reporting a vulnerability

Please **do not open a public issue** for a security problem.

Report it privately through GitHub: **Security → Report a vulnerability** on this repository. Include what you found, how
to reproduce it, and what an attacker could do with it. You will get an answer within a week.

## What Healfin protects, and how

- **Read-only by design.** Healfin never writes to Jellyfin: no database write, no setting change, no item change. It
  reads the database through Jellyfin's own connection, and a test fails the build if the plugin ever calls a writing
  method of Jellyfin or Entity Framework.
- **Administrators only.** Every route requires a Jellyfin administrator. Jellyfin 12 API keys are administrator keys:
  keep the key your monitor uses in a secret store and poll from inside your network.
- **No markup from the server.** The admin page runs in an administrator's session. Every value it shows (probe
  reasons, plugin names, paths) is inserted as text, never as HTML, and the page loads no external resource and injects
  no script into the web client.
- **Personal data stays aggregated.** The summary holds counts and reasons, never a title, a path or a user name. Paths
  appear only in the admin detail route and page.
- **Nothing leaves the server.** Healfin calls no external service.

## Trust chain

Jellyfin does not sign plugins. The MD5 checksum in `manifest.json` detects a corrupted or altered download; it does not
prove who built it. GitHub Actions in this repository are pinned to full commit SHAs, and releases are built by the CI
from a tag.

## Out of scope

- Issues in Jellyfin itself.
- Attacks that require Jellyfin administrator credentials or physical access to the server.
