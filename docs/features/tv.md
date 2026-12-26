# TV: movies and shows

How the `tv` concept is implemented. Music has its own guide in [`music.md`](music.md).

## Model

Radarr is the library of record for movies, Sonarr for TV and anime, TMDB is discovery and
metadata, and Arrk is the single UI driving both.

Arrk keeps no TV library database. Every "do I have this?" answer comes from Radarr or
Sonarr; TMDB is used for search, artwork and metadata. The arrs remain the source of truth and
their UIs stay usable for advanced work.

```
Arrk UI (/movies, /tv, /discover/*)
       |                    |
  library + writes     discovery/metadata
       v                    v
  Radarr / Sonarr         TMDB
       |     |
   Prowlarr  Transmission
       |
  /media/tv/{movies,shows}
       |
   Jellyfin
```

`Arrk.Tvarr` registers the `tv` service, its DI graph, jobs and Razor class library.
Domain/provider keys (`TvMediaDomains`, `TvProviderIds`, `TvReleaseKinds`) live in
`Arrk.Tv.Abstractions`.

## Containers and config

Both containers use the LinuxServer images, the stack network, named config volumes, a
`/downloads` read-only bind and `$tv:movies` → `/movies` (Radarr) or `$tv:shows` → `/shows`
(Sonarr) read-write. API keys default to `arrk`. They provision after `indexer`,
`torrent_downloader` and `bazarr` (when the optional backend is enabled), so Prowlarr,
Transmission and Bazarr exist first. Proxy is opt-in per service and exposes the arr's own
UI/API.

| Key | Default | Effect |
|---|---|---|
| `services.tv.enabled` | `true` | Hides the TV UI, Discover tabs and request handler; jobs keep running |
| `services.tv.proxy` | `false` | Publishes `/radarr` and `/sonarr` through Traefik |
| `services.tv.failedDownloads.retriggerSearch` | `true` | Blocklists failed releases and searches again |
| `services.tv.missingSearch.enabled` | `true` | Hourly sweep for monitored items still missing a file |
| `services.tv.search.enabled` | `true` | Shows search, retry and interactive-search actions; disable for a local-only library |
| `services.tv.episodeOrder.enabled` | `true` | Orders episode downloads so the earliest episodes finish first |
| `services.tv.episodeOrder.highWindow` | `2` | How many of the earliest in-flight episodes get high priority |
| `services.tv.episodeOrder.normalWindow` | `2` | Episodes after the high window that keep normal priority; the rest are low |

Quality profiles come from the top-level `qualityProfiles` section, including
`minimumBitratesMbps` per resolution tier (defaults `1080p: 3`, `2160p: 12`; `0` leaves a tier
unmanaged). TMDB credentials live under `metadata` (with root-level fallbacks). `storage.tv`
defaults to `$media/tv`.

## Sync jobs

| Job | Cadence | Purpose |
|---|---|---|
| `RootFolderSyncJob` | 30s + config change | Adds `/movies` and `/shows` root folders |
| `QualityProfileSyncJob` | 30s + config change | Applies bitrate floors, custom formats and configured profiles |
| `DownloadClientSyncJob` | 30s + config change | Creates/repairs the Transmission client |
| `ProwlarrAppSyncJob` | 30s + config change | Registers Radarr and Sonarr in Prowlarr |
| `FailedDownloadHandlingSyncJob` | 30s + config change | Keeps `autoRedownloadFailed` in sync |
| `MediaImportMonitorJob` | 1 min | Emits import notifications |
| `DownloadImportRecoveryJob` | 1 min | Re-imports completed downloads the arrs refuse to re-import |
| `MissingContentSearchJob` | Hourly | Searches monitored missing movies/episodes |
| `TorrentCleanupJob` | 1 min | Processes failed-torrent cleanup rows |
| `EpisodeOrderJob` | 1 min | Orders in-flight episode downloads (see below) |

Quality profile sync deletes every arr profile not listed in `qualityProfiles.profiles` and never
updates an existing profile, so the configured list is authoritative.

## Library model

`MediaItem` is the single view model for library and discovery. It carries identity, artwork,
quality/technical info, library state, download state, watch state and request state.

| State | Meaning |
|---|---|
| `Downloaded` | Movie has a file; series has every aired episode |
| `Downloaded Monitored` | Every episode in monitored seasons is present |
| `Partial` | Some episodes or files exist |
| `Missing` | Nothing is present |
| `Not Released` | No file and the release window is closed |
| Downloading | A matching arr queue item exists |

Specials (season 0) are ignored for season counts and progress. `ReleaseStatus` is the single
decision point for the Not Released badge.

## Discovery and search

`MediaCatalogService` answers from TMDB when configured and falls back to arr lookup. Library
membership is always overlaid from Radarr/Sonarr by TMDB or TVDB id.

- Movies: Trending, Popular, Top Rated, Upcoming, Now Playing, New Releases.
- Shows: Trending, Popular, Top Rated, On The Air, Airing Today, New Releases.
- Anime: animation genre with an East Asian origin/language filter, excluding kids, with
  seasonal browsing.
- Search uses TMDB multi/movie/TV search, or arr lookup without TMDB.
- Discover uses TMDB discover with genre, year and sort filters.

Without TMDB credentials, Discover warns and only local/arr-backed search works.

## Adding and searching

- Movie: adds under `/movies/<tmdbId>` with `MinimumAvailability = "released"`, the chosen
  profile and optional immediate search.
- Series: adds under `/shows/<tvdbId>` with seasons/episodes monitored per the dialog.

Search is delegated to the arrs through native commands (`SeriesSearch`, `SeasonSearch`,
`EpisodeSearch`, `MoviesSearch`). Interactive search uses `/api/v3/release` and the shared
release picker. Arrk does not implement release selection, loop avoidance or queue awareness.

Interactive candidates are mapped to a shared `ReleaseCandidate` (title, indexer, protocol, size,
seeders, score, rejection reasons, grab keys). Rejected releases are hidden by default. A
series-level interactive search is not offered because multiple seasons make one release list
ambiguous.

## Local import

Administrators can add files they already own without an indexer. The import dialog offers two
sources: **This device** uploads from a phone, tablet or computer into a staging folder under
`$downloads/stackarr-uploads`, and **Server downloads** browses the downloads drive and imports a
file in place — for example a download that failed to import automatically. Either way the file is
handed to Radarr/Sonarr with `ManualImport` in copy mode, so the arr still chooses the final path,
quality and metadata. Discovery offers **Import** beside **Add to Library**; movie, season and
episode dialogs offer import; the library pages offer auto-detect import with a scored match
confirmation. Local import is admin-only and accepts only the supported video containers plus
optional sidecar subtitles. Server files stay in downloads by default; an explicit switch deletes
them after a successful import. See [`local-import.md`](local-import.md).

## Download and import lifecycle

1. The arr grabs through Transmission.
2. The arr imports into `/movies` or `/shows`.
3. `MediaImportMonitor` polls history for `downloadFolderImported` records and records a
   `downloads.imported` notification with artwork. A season pack is announced once as a range.
4. Library pages poll the arrs (10s movies, 15s shows) for status and watch state.

On first run the monitor looks back two hours only, so an existing library is not replayed.

### Re-importing a deleted download

The arrs key their download history by torrent hash. When an episode or movie file is deleted after
it was imported, that history still marks the hash as imported, so grabbing the same release again
produces a download the arr instantly treats as already imported: it never appears in the arr queue
(no progress on the Arrk pages) and is never imported when it completes.

`DownloadImportRecoveryService` closes that hole. Every minute it finds fully downloaded torrents
that are **not** in the arr queue, **do** have arr history (so they belong to Radarr or Sonarr),
and map to episodes or a movie whose file is missing, then runs the arr's own `ManualImport`
command over the torrent's folder in copy mode - the one arr-native way to re-import. Imports
happen per file, so an episode that kept its file is never overwritten, suggestions the arr
rejects are left alone, and a download that keeps failing is retried at most three times per
process. The download copy stays in place so seeding continues; the seeding and storage cleanup
jobs reclaim it later. Unknown torrents without arr history are untouched: the arrs' own
completed-download handling owns those.

## Episode download order

Sonarr has no native way to download a season's episodes in order: it grabs whatever the indexers
offer and pushes every torrent to Transmission at once. Arrk closes the gap in the download client,
so the ordering applies no matter how the grab happened (request, UI search, retry, or a grab made
directly in Sonarr).

`EpisodeOrderJob` runs every minute and converges Transmission towards episode order:

1. Sonarr's queue is read in full (one row per episode; a season pack's rows share the torrent
   hash). Episodes still in the queue are "in flight".
2. `EpisodeOrderPlanner` (pure, no I/O) groups the rows by series and sorts each series' in-flight
   episodes by (season, episode) - earlier seasons rank ahead of later episodes. The first
   `highWindow` episodes are high priority, the next `normalWindow` normal, the rest low.
3. Single-episode torrents get their bandwidth priority set from their episode's tier and are moved
   into episode order in the download queue.
4. Season packs get per-file priorities: each episode file gets its episode's tier, so the pack's
   first episodes complete first. Files are matched by parsing the file name with the local-import
   parser; complete, unwanted, unmatched or unparseable files (for example absolute-numbered anime)
   are left untouched.
5. Only differences are sent, so a settled state costs no RPC calls and the next tick re-checks.

Invariants:

- **A series with fewer than two distinct episodes in flight is never touched.** Grabbing one
  specific episode is a complete no-op - not even a file listing.
- **Queue moves stay within the series' own torrents.** Torrents are reinserted at the series'
  earliest current queue position, so torrents ahead of the group are never displaced. Torrents
  interleaved inside the group's span end up behind the ordered block (kept in their own order).
- Only `Downloading`/`Queued` torrents are adjusted; seeding, paused, errored and missing-file
  torrents are left to the cleanup jobs. Music and movie torrents are never matched, because only
  hashes present in Sonarr's queue are considered.

The pass is a preference, not a lock: low-priority episodes still download when there is spare
capacity. It is skipped while TV is disabled or unhealthy, and silently no-ops when the downloader
does not implement `ITorrentPrioritizer`.

## Deletion and failed downloads

Deleting a movie or series removes matching torrents from Transmission (arr deletes do not),
deletes the arr entry, then publishes `MediaRemovedEvent` so Requests can cancel outstanding
requests.

Failed downloads have two paths, both governed by `services.tv.failedDownloads.retriggerSearch`:

1. The arr's own handling, kept enabled by `FailedDownloadHandlingSyncJob`.
2. Arrk-owned cleanup: when DownloadManagement deletes a slow, stalled or errored torrent, TV
   maps its category (`tv` → Sonarr, `movies` → Radarr, otherwise both), writes a
   `PendingTorrentCleanup` row and resolves it through the arr's `ResolveFailedDownload`, which
   blocklists the release and searches again. It gives up after five attempts. Error deletions
   are ignored when the switch is off; slow/stalled/seeding cleanup always queues.

`MissingContentSearchJob` retries unavailable releases hourly, independent of failure events.

## Requests

`TvarrRequestHandler` contributes movie, series, season and episode capabilities. Two TV-specific
rules matter: an existing series makes season/episode requests look already-in-library, and
quality profile ids are merged across Radarr and Sonarr even though the backends have independent
namespaces. See [`requests.md`](requests.md).

## Rules and sharp edges

1. `enabled: false` hides the UI only; sync and cleanup jobs keep calling the arrs.
2. Configured quality profiles are authoritative; `CutoffQuality` is ignored.
3. The arrs ship `minSize = 0`, so size alone never rejects a release. The sync job applies the
   configured minimum bitrates (converted to MB/min) to every matching quality definition.
   Existing files are kept, but the arr will not grab below the floor again.
4. `qualityProfileName`, `qualities` and `indexerSync` in `services.tv` are inert.
5. `/downloads` is read-only in both arrs.
6. Root folders must exist first; `GetDefaultRootFolder` falls back to `/tv` even though the mount
   is `/shows`, and the sync job creates the real one within 30 seconds.
7. Upgrade downloads are not shown as "downloading" on library pages.
8. The shared release picker assumes one provider and routes a grab by indexer name.
9. Without TMDB, anime fallback filters only the Animation genre and does not set the anime flag.
10. Search is delegated to the arrs; Arrk does not fan out searches itself.
11. Episode order is a best effort inside the downloader: absolute-numbered anime packs cannot be
    file-ordered, and Transmission's piece selection treats priority as a preference, so a rare
    piece of a low-priority episode can still arrive early.
