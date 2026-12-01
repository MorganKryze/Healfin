# Healfin

A read-only Jellyfin 12.4 plugin that measures the server's operational health from inside the process and returns
verdicts an external monitor can read. It never writes to Jellyfin: no database write, no setting change, no item
change.

## What it checks

| Probe | What it tells |
| --- | --- |
| `busy` | Whether the server is busy (scheduled tasks, playback, media files held open, metadata refresh queue) and whether a restart is safe now (`restartReady`: `GO` or `NO-GO`) |
| `reconcile` | Video files on disk against items in the database: dead items, absent files, unreachable library roots |
| `images` | Image coverage per library and item type, kept day by day; alerts on lost images |
| `watched` | Watched state counted in (user, item) couples; alerts on lost watched state |
| `checklist` | After an upgrade: plugin load state, default version served, expected settings |

Heavy probes (`reconcile`, `images`, `watched`) only run in a night window (02:00-06:00 by default) and when the server
is idle. A change is only concluded after three identical readings, so a library scan in progress does not raise a
false alarm.

## Verdicts

Each probe reports `ok`, `warn`, `fail`, `unknown` or `off`. The global `status` is the worst active one, in the order
`fail` > `warn` > `unknown` > `ok`; `off` never counts. `unknown` is never `ok`: a probe that stopped running, failed or
was disabled cannot keep the page green. A result older than its freshness window turns `unknown` (`stale`).

## API

Every route requires an administrator. Jellyfin 12 only accepts `Authorization: MediaBrowser Token="<API key>"`; the
legacy `X-Emby-Token` header and `?api_key=` are refused.

| Route | Purpose |
| --- | --- |
| `GET /Healfin/Summary` | Global status, reason and every probe's last result. Measures nothing, answers in milliseconds |
| `GET /Healfin/Probes/{id}` | One probe's last result with its full detail (paths included; stays on the server) |
| `GET /Healfin/Checklist` | The after-upgrade checklist, control by control |
| `POST /Healfin/Probes/{id}/Run` | Measure now. `409` while the server is starting, while a heavy probe runs, or when the server is not idle (heavy probes) |

## Monitoring with Gatus

Poll the summary from inside your network, with a dedicated API key kept out of version control:

```yaml
endpoints:
  - name: jellyfin-health
    url: "http://jellyfin.example:8096/Healfin/Summary"
    interval: 5m
    headers:
      Authorization: 'MediaBrowser Token="${JELLYFIN_HEALTH_API_KEY}"'
    conditions:
      - "[STATUS] == 200"
      - "[BODY].status == ok"
```

`[STATUS] == 200` also turns red when Healfin failed to load (the route answers `404`). Use
`[BODY].status == any(ok, warn)` instead to page only on `fail` and `unknown`. The body's `reason` names every probe
that is not `ok`, worst first.

Jellyfin API keys are administrator keys: keep the monitor on the internal network and the key in a secret store.

## Before a restart

Ask for a fresh measure, never the summary (it can be up to 30 seconds old):

```sh
curl -s -X POST "http://jellyfin.example:8096/Healfin/Probes/busy/Run" \
  -H "Authorization: MediaBrowser Token=\"$JELLYFIN_API_KEY\"" | jq -r .restartReady   # GO or NO-GO
```

`GO` requires every source to have answered; anything else, including a missing field, means do not restart.

## License

GPLv3, see [LICENSE](LICENSE).
