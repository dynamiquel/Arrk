# Local media import

How administrators add media they already own, without an indexer. The arrs remain the library of
record; Arrk resolves the target, hands the file to the arr's `ManualImport` and reports the
result. TV behaviour is in [`tv.md`](tv.md).

## Model

```
device   --raw upload--> Arrk --> $downloads/stackarr-uploads/<batch>/<file> --.
                                                                              |
server   --picker-------> Arrk --> $downloads/<wherever the user found it>  --'
                                                                              |
                                   | /api/v3/manualimport (folder scan)
                                   v
                            Radarr / Sonarr --ManualImport (copy)--> /movies or /shows
                                   |
                                   v
                               Jellyfin scan
```

- **Two sources, one pipeline.** The import dialog opens with a source chooser: **This device**
  (upload from a phone, tablet or computer) or **Server downloads** (browse the `$downloads`
  drive and pick files already on the server, such as a download that failed to import
  automatically). Future sources (FTP, NAS) become another card in the same chooser.
- Device uploads are staged under the existing `$downloads` root in
  `$downloads/stackarr-uploads/<batch>/`, which both arr containers already mount. No extra
  volume is introduced. The internal folder name deliberately keeps the `stackarr` identity (see
  [`contracts.md`](contracts.md)).
- Server files are referenced **in place**: nothing is copied up front, and the batch records
  point straight at the file's real path under `$downloads`. Both arrs already see the same
  drive, so the arr scans the folder the file lies in.
- The arrs' `/downloads` mount is read-only, so manual import always uses `copy`. Arrk deletes
  its own staged copy after success; failed copies are kept for retry and removed by the
  retention sweep.
- A server file is **kept by default** after a successful import so a torrent can keep seeding
  and expire on its own. The confirmation step offers a "delete the server copy" switch for
  one-off downloads the user wants removed immediately.
- The arr chooses the final path, filename, quality and metadata. Arrk never writes into the
  media roots itself.
- Local import is administrator-only; other users keep the request flow.
- Only supported video containers and optional sidecar subtitles are accepted. The allowlist lives
  in `TvUploadFormats` and is used by the picker, browser listing, registration and tests.
- Uploaded filenames are data, never instructions for the AI matcher.

## Flows

- **From discovery:** `RemoteMediaDialog` offers **Import** beside **Add to Library** when the
  TMDB/TVDB identity is already known. Arrk adds the title without an indexer search, brings in
  the file(s), reprocesses them against that target and runs `ManualImport`.
- **From the library:** the movie dialog has **Import**; the series dialog has **Import season**
  and each episode menu has **Import file**; the library pages offer auto-detect import.
- **Source chooser:** the dialog opens with one card per source. **This device** opens the
  browser file picker and streams the files in. **Server downloads** opens the downloads-drive
  browser described below. Every batch is one source; the chooser is the only place to switch.
- **Auto-detect:** register first, ask the arrs what they can parse, then show the best match
  with a 0–100 score, other candidates, a manual TMDB search, the parsed season/episode, and a
  replace switch when a file already exists. Nothing is written until the user confirms; the
  default quality profile is used automatically.
- **Seasons and episodes:** Sonarr's own suggestions are preferred (scene names, absolute-numbered
  anime, multi-episode files, season packs). If it cannot map a file, a deterministic parser reads
  `SxxEyy`, `1x02`, `Season N`, `E07` and absolute forms, falling back to the chosen season and next
  missing episode. The mapping is shown for correction. A multi-episode file imports as one
  `multiEpisode` row covering the range.

## Server downloads browser

`TvServerFileService` lists one folder of `$downloads` per call for the picker's file explorer:
breadcrumb navigation, a name filter, folder rows and selectable file rows. The selection survives
folder navigation, so one import can gather files from several folders.

- Every path — listing and registration — goes through `TvServerFileService.ResolveWithinRoot`,
  which rejects `..` segments and verifies the resolved path stays inside the downloads root. A
  rooted input is anchored inside the drive instead of escaping it.
- Dotfiles and the `stackarr-uploads` staging folder are hidden; only supported video/subtitle
  formats are listed. The browser is an import picker, not a general file manager.
- `TvUploadStore.RegisterServerFilesAsync` turns the picked paths into batch rows (`Source` =
  `server`, `StoredPath` on the host, `ContainerPath` under `/downloads`). It validates the
  whole batch first: one bad path leaves no partial rows. It refuses files from the staging
  area.
- Cancelling a batch or letting it expire never deletes a server file; only the user's explicit
  "delete the server copy" switch removes it, and only after a successful import.

## Matching

`TvImportFilename` parses the release name. `TvImportMatcher` scores candidate titles from the arrs
(and TMDB as a last resort) by normalised title, containment, token overlap, Levenshtein distance,
year agreement, a strong penalty for same-name remakes, and a small preference for library entries.
The score is a suggestion, not a promise: the dialog always allows replacing the match. A candidate
must reach `TvImportMatcher.AutoPickThreshold` to be the default; otherwise warnings explain the
weak match.

When AI and `ai.features.importMatching` are enabled, `TvImportAiMatcher` may choose among the top
deterministic candidates using the same modes as music ranking (`off`, `shadow`, `ambiguous`,
`always`). The model receives bounded facts and can only pick an existing candidate; unknown picks,
low confidence, failures and disabled AI keep the deterministic match. Decisions appear on `/ai`.

## Subtitles

Sidecar subtitles (`.srt`, `.ass`, `.ssa`, `.vtt`, `.sub`, `.idx`, `.sup`) may join the same batch
from either source. After the video imports, Arrk matches each subtitle by season/episode or
filename similarity and copies it beside the video with a language suffix. Jellyfin picks it up on
the next scan.

## API and state

| Route | Purpose |
|---|---|
| `POST /api/tv/uploads?batchId=&kind=&mediaType=&fileName=` | Raw-body device upload; requires `X-Arrk-Upload` and Admin |
| `GET /api/tv/uploads/batch/{batchId}` | Current batch rows for reconnect/status |
| `DELETE /api/tv/uploads/batch/{batchId}` | Cancel a batch (staged copies only) |

Server browsing and registration are Blazor service calls (`TvServerFileService` /
`TvUploadStore`), not HTTP endpoints: the dialog is the only client and it is already
admin-gated. An HTTP surface can be added later if a standalone file explorer arrives.

`TvUploadRecord` stores one durable row per file (batch, source, path, size, status, resolved
target). `Source` is `device` or `server` (`TvImportSource`); pre-migration rows backfill as
`device`. Statuses are `staged`, `importing`, `imported`, `failed` and `removed`. Cleanup
decisions key off the source: staged copies are Arrk's to delete, server files are not.

## Configuration

```yaml
services:
  tv:
    uploads:
      maxFileSizeGb: 100
      retentionHours: 72
      deleteAfterImport: true

ai:
  features:
    importMatching:
      enabled: true
      mode: ambiguous       # off | shadow | ambiguous | always
      maxCandidates: 8
      minConfidence: 0.6
      ambiguityScoreWindow: 8
```

`maxFileSizeGb` and the staging lifecycle apply to device uploads; server files are never size
limited (they are already on the server) and are never touched by the retention sweep.

## Rules

1. Admin-only; the dialog and the HTTP endpoint both enforce it.
2. The arr is the authority for quality, languages, rejections and the final path.
3. Staging is always inside `$downloads`, never a new volume.
4. Import mode is `copy`; Arrk owns cleanup of its staged copies.
5. Server files stay on the downloads drive unless the user explicitly asks for deletion, and
   then only after a successful import. Cancelling or expiry never removes them.
6. A destructive replace requires the explicit switch.
7. AI never invents a title and only runs after the deterministic matcher has candidates.
8. Unknown extensions are rejected before a byte is written or a server path is registered.
9. Browser and registration paths cannot escape `$downloads`.
10. Successful imports flow through the arr import history and `MediaImportedEvent`, so Jellyfin
    scans and notifications keep working.
11. User-facing copy never names the underlying library managers. Providers are simply movies and
    shows; the arrs only appear in logs, config and dependency metadata.
12. `services.tv.search.enabled: false` hides search, retry and interactive-search actions. Import
    becomes the standalone action in the movie dialog and the remaining action on discovery items.

## Tests

`TvServerFileServiceTests` cover the browser: listings, hidden entries, traversal rejection and
path mapping. `TvUploadStoreTests` cover registration (in-place rows, rejections, duplicates,
staging-area refusal) and source-aware cleanup (cancel, retention sweep, post-import removal).
`TvImportServiceTests` run the full pipeline for both sources, including folder selection per
source and the keep/delete behaviour of the server original.
