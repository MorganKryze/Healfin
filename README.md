# Healfin - A Jellyfin Plugin

![Jellyfin](https://img.shields.io/badge/Jellyfin-12.4-00a4dc?logo=jellyfin&logoColor=white) ![Issues](https://img.shields.io/github/issues/MorganKryze/Healfin?logo=github&logoColor=white) ![Version](https://img.shields.io/github/v/release/MorganKryze/Healfin?logo=semantic-release&logoColor=white&label=version&color=AA5CC3) ![Last Commit](https://img.shields.io/github/last-commit/MorganKryze/Healfin/main?logo=github&logoColor=white&label=Last%20Updated&color=AA5CC3&cacheSeconds=3600) ![Build](https://img.shields.io/github/actions/workflow/status/MorganKryze/Healfin/build.yml?branch=main&logo=githubactions&logoColor=white&label=build) ![License](https://img.shields.io/github/license/MorganKryze/Healfin?logoColor=white)

Know your Jellyfin server is healthy before your users tell you it is not. Healfin measures the server from inside the
process, every night and on demand, and returns verdicts a monitor such as Gatus can read: files that left the
database, images that disappeared, watched state that dropped, and whether a restart is safe right now.

Healfin is read-only. It never writes to Jellyfin: no database write, no setting change, no item change.

## Features

- 🩺 **One verdict for the whole server** at `GET /Healfin/Summary`: `ok`, `warn`, `fail` or `unknown`, with a reason
  that names every probe that needs a look. Point your monitor at it.
- 🚦 **Safe to restart?** The `busy` probe checks scheduled tasks, playback (reported or not, such as a download), the
  metadata refresh queue and the database WAL, and answers `GO` or `NO-GO`.
- 🗂️ **Files on disk against the database**: dead items, files no item carries, library roots that went missing.
- 🖼️ **Image coverage, day by day**: a loss of posters or backdrops stays red for a week unless repaired.
- 👁️ **Watched state, counted in (user, item) couples**: a drop after a rescan or a rename shows up, a rewatch does not.
- ✅ **After-upgrade checklist**: plugins that did not load, the version served by default, expected settings.
- 🌙 **Gentle on the server**: heavy probes run once a night from the window opening, the disk walk only when the server
  is idle (a missed night is said and caught up), and a change is only concluded after three identical readings, so a
  library scan in progress never raises a false alarm.
- 🎛️ **An admin page** in the dashboard, quiet when everything is fine and loud only on `warn` and `fail`. It follows
  Jellyfin's theme, light or dark.

## Prerequisites

**Jellyfin 12.4.** Healfin is built for this server version only.

## Installation

Add the Healfin repository in **Dashboard → Plugins → Repositories**:

```plain
https://raw.githubusercontent.com/MorganKryze/Healfin/main/manifest.json
```

Then install **Healfin** from the Catalog and restart Jellyfin.

### Manual

Download `Jellyfin.Plugin.Healfin_12.4.zip` from the [latest release](https://github.com/MorganKryze/Healfin/releases/latest),
unzip it into a `Healfin` folder inside Jellyfin's `plugins` directory, and restart Jellyfin.

## Uninstalling

Uninstall from **Dashboard → Plugins**. Healfin's history stays in `data/healfin/healfin.db` under Jellyfin's data
folder, and its settings in `plugins/configurations/Jellyfin.Plugin.Healfin.xml`. Delete both to remove everything
Healfin stored; otherwise a reinstall picks up the history where it left off.

## Using Healfin

Open **Dashboard → Plugins → Healfin**. The header says the global verdict in one line. Probes that need a look come
first, each with its reason, its age and a **Run** button to measure it again; healthy probes fold into one line. Below,
the policy: thresholds, the night window, paths to ignore and the checklist controls to run.

### Probes

| Probe | What it tells |
| --- | --- |
| `busy` | Whether the server is busy, and whether a restart is safe now (`restartReady`: `GO` or `NO-GO`) |
| `reconcile` | Video files on disk against items in the database: dead items, absent files, unreachable library roots |
| `images` | Image coverage per library and item type; a loss is measured against the best day of the last 7 |
| `watched` | Watched state per user and series; detached rows and couples that could never be re-adopted |
| `versions` | Version groups: a film merged into another film's group (gone from the grid), a film shown twice, a version pointing to a missing item |
| `database` | Whether the server can still write its database, its `-wal` and `-shm` (an annex recreated by another user stops all writes, silently). Linux only |
| `checklist` | After an upgrade: plugin load state, GPU readiness, the version served by default, expected settings |

### Verdicts

Each probe reports `ok`, `warn`, `fail`, `unknown` or `off`. The global `status` is the worst active one, in the order
`fail` > `warn` > `unknown` > `ok`; `off` never counts. `unknown` is never `ok`: a probe that stopped running, failed or
was disabled cannot keep the page green. A result older than its freshness window turns `unknown` (`stale`).

### API

Every route requires an administrator, except `GET /Healfin/Summary/Token`. Jellyfin 12 only accepts
`Authorization: MediaBrowser Token="<API key>"`; the legacy `X-Emby-Token` header and `?api_key=` are refused.

| Route | Purpose |
| --- | --- |
| `GET /Healfin/Summary` | Global status, reason and every probe's last result. Measures nothing, answers in milliseconds |
| `GET /Healfin/Probes/{id}` | One probe's last result with its full detail (paths included; stays on the server) |
| `GET /Healfin/Checklist` | The after-upgrade checklist, control by control |
| `POST /Healfin/Probes/{id}/Run` | Measure now. `409` while the server is starting, while a heavy probe runs, or when the server is not idle (`reconcile`) |
| `POST /Healfin/SummaryToken` | Creates the monitoring token and answers it once (only its hash is kept); replaces the previous one |
| `DELETE /Healfin/SummaryToken` | Revokes the monitoring token |
| `GET /Healfin/Summary/Token` | The summary, for the holder of the monitoring token, sent in the `X-Healfin-Token` header. No Jellyfin session; `401` without a token, with a wrong one, or when none is set |

### Monitoring with Gatus

Poll the summary from inside your network with the monitoring token, so the monitor holds no administrator key:
generate it under **Monitoring token** on the Healfin page, then keep it out of version control.

```yaml
endpoints:
  - name: jellyfin-health
    url: "http://jellyfin.example:8096/Healfin/Summary/Token"
    interval: 5m
    headers:
      X-Healfin-Token: "${HEALFIN_TOKEN}"
    conditions:
      - "[STATUS] == 200"
      - "[BODY].status == ok"
```

The token reads the summary and nothing else: not the details, not Jellyfin's API. An API key on
`GET /Healfin/Summary` works too. `[STATUS] == 200` also turns red when Healfin failed to load (the route answers `404`). Use
`[BODY].status == any(ok, warn)` instead to page only on `fail` and `unknown`. The body's `reason` names every probe
that is not `ok`, worst first. A known and accepted warning from the checklist can be turned off in the policy.

### Before a restart

Ask for a fresh measure, never the summary (it can be up to 30 seconds old):

```sh
curl -s -X POST "http://jellyfin.example:8096/Healfin/Probes/busy/Run" \
  -H "Authorization: MediaBrowser Token=\"$JELLYFIN_API_KEY\"" | jq -r .restartReady   # GO or NO-GO
```

`GO` requires every source to have answered; anything else, including a missing field, means do not restart.

## Privacy and data

- **Healfin stores aggregates only**: counts per library, per item type, per user and series, as internal identifiers.
  No title, no path and no user name reaches the summary.
- **Details stay on the server.** Paths of dead items or missing images appear only in the admin detail route and page.
- **Its own database**, `healfin.db`, keeps the latest results and daily history (400 days by default, 90 for watched
  counts). Jellyfin's own backup does not include it.
- **Nothing leaves the server.** Healfin calls no external service; your monitor pulls the summary.

## FAQ

**Does Healfin ever change my library?**
No. It reads the database through Jellyfin's own connection, never writes to it, and a test in the repository fails
the build if a writing method is ever called.

**Why is a probe `unknown` right after a restart?**
Healfin waits for the server to be stable (120 seconds by default) before measuring anything. During that grace period
every probe reads `starting`.

**A probe says `disabled`. What now?**
A probe disables itself when it meets something it cannot read (a missing service, an unexpected database schema),
rather than raise an error into Jellyfin. It stays disabled until Jellyfin restarts. If it disables itself again,
open an issue with the reason it shows.

**Why does `images` stay red after I deleted some images on purpose?**
A loss is measured against the best day of the last 7 (the loss window, in the policy). It turns green once the
window has passed, or as soon as the images come back.

## Troubleshooting

| Symptom | Likely cause |
| --- | --- |
| `401` from the summary | The API key is sent as `X-Emby-Token` or `?api_key=`; use the `Authorization: MediaBrowser Token="…"` header |
| `403` from the summary | The key or session belongs to a user who is not an administrator |
| `404` from the summary | Healfin is not loaded: check **Dashboard → Plugins** and Jellyfin's log |
| `busy` always `NO-GO · unknown media` | The server does not run on Linux: playback that nobody reports cannot be seen there, so `GO` is never given |
| `night missed, server busy` | A task or a playback kept the server busy through the night window; `reconcile` runs as soon as the server is idle, and **Run** measures now if it is |
| `busy` stays `NO-GO` for hours on a long task | If the task resumes after a restart (e.g. media segment detection), list it under **Interruptible tasks**: it and its ffmpeg keep the server busy, but `GO` is given |
| A known plugin problem keeps the checklist on `warn` | List the plugin under **Excused plugins**: the other plugins are still checked |

## More Jellyfin projects

I also make [JellyLinks](https://github.com/MorganKryze/JellyLinks), direct download links for the people you share
your library with, and [JellyFlare](https://github.com/MorganKryze/JellyFlare), announcements in a banner at the top of
Jellyfin.

## Project status

Healfin is new and maintained. It runs on Jellyfin 12.4 and is tested against a local Jellyfin 12.4 server with
synthetic libraries up to 20,000 files.

## Development

```bash
just build         # Release build
just test          # xUnit tests
just package 0.1.0 # the release ZIP, as the CI builds it
just install 0.1.0 /path/to/jellyfin/plugins   # unpack it into a server's plugins folder
```

Building needs the .NET 10 SDK. To try a build, `docker/compose.yml` starts a Jellyfin 12.4 server on
`http://127.0.0.1:8096`: run `just install 0.1.0 docker/dev-config/data/plugins` first, then
`docker compose -f docker/compose.yml up -d`.

## Security

See [SECURITY.md](.github/SECURITY.md) for what Healfin protects and how to report a vulnerability privately.

## AI Disclosure

Here is how this one was made: C#, a single HTML page, a lot of measuring against a real Jellyfin server, and
[Claude Code](https://claude.com/claude-code) drafting, reviewing and testing at my side. I set the rules, read the
reviews and decide what ships; the tests, the CI and the public history are there to keep both of us honest.

## License

Free software under [GPL-3.0](LICENSE): use it, modify it, share it. What you redistribute stays under the same
license, source included. Running it on your own server is not distribution and asks nothing of you.
