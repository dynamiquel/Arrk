# Movies, TV, anime and local imports

Find something to watch, request missing titles and import video files you already own.

## Discovery versus library

Open Discover to browse movies, shows and seasonal anime. Discovery is a catalogue of titles you might want; seeing a title there does not mean you have its video file. Movies at `/movies` and TV at `/tv` show your library.

Full discovery needs TMDb credentials configured by an administrator. TMDb supplies movie and TV information and artwork. Without those credentials, search through the library services still works, but discovery and anime results are limited.

Read the title's state before choosing what to do next.

- Downloaded means a movie has a file, or a series has every aired episode.
- Downloaded Monitored means every episode in the seasons selected for monitoring is present.
- Partial means some files are present; Missing means none are present.
- Downloading means a matching transfer is in progress, not that it is ready to watch.

Monitoring means asking the library service to look for missing or improved files. Specials are not counted in normal season progress.

## Add, request and search

1. Search or browse Discover and open the title's details.
2. Check the title, year and, for TV, season or episode scope.
3. As an administrator, use Add to Library and choose the available quality and search options. Other users can request the title for approval.
4. Follow the request on Requests or the transfer on Downloads. Wait for import before expecting playback.

An interactive search lets you inspect individual releases, the downloadable versions of a title. Rejected releases are hidden by default; read rejection reasons before overriding a choice.

For a library using only local files, an administrator can set `services.tv.search.enabled: false`. This hides search and retry actions but keeps import available. It does not make your existing library disappear.

## Quality profiles

A quality profile sets the resolutions Arrk will accept and whether it should upgrade later. Choose the profile when adding or requesting a title. The defaults include Best Available, FHD for 1080p and UHD for 2160p.

Higher resolution is not always better: bitrate, the amount of video data per second, also matters. Default minimum bitrate settings are 3 Mbps for 1080p and 12 Mbps for 2160p. These affect future downloads, not removal of existing files. Upgrades use extra download traffic and storage.

Administrators manage profiles in Configuration under `qualityProfiles.profiles` and bitrate floors under `qualityProfiles.minimumBitratesMbps`. Setting a bitrate tier to zero leaves it unmanaged. Back up before changing the profile list: profiles removed from it can be removed from the library services too. Changes to an existing profile may not update that profile in those services; check there if the results do not match your settings.

## Import a known title

You need an administrator account and a supported video file. An import adds a file to the organised library.

1. Open the matching title in Discover and choose Import beside Add to Library, or open the title already in your library.
2. In the library, movie details offer Import; series details offer Import season episodes; an episode menu offers Import file.
3. Pick where the file comes from:
   - This device uploads files from your phone, tablet or computer. You need enough free space on the server for a temporary copy and the imported file.
   - Server downloads opens a file explorer over the downloads drive. Use it to import something already on the server, such as a download that failed to import automatically. Navigate with the breadcrumb, filter by name and select one or more files; you can gather files from several folders before importing.
4. Choose the video files and any separate subtitle files in the same batch.
5. Review the target and episode mapping, then confirm the import.
6. Wait for the imported file to appear in the library and player.

Arrk copies imports into their final library folders. A device upload's temporary copy is normally deleted afterwards; failed copies can remain for retry until the configured retention period expires. A file picked from the server stays where it was by default, so a torrent can keep seeding and expire on its own; turn on "Delete the server copy" before importing if you want it removed once the import succeeds. Administrators can adjust limits under `services.tv.uploads` if needed.

## Auto-detect and correct a match

Use auto-detect import on a library page when you do not want to select a title first. Arrk suggests a match and shows a score, alternatives and season/episode mapping. The score is a hint, not proof that the match is right.

1. Check the title and year, especially for remakes with the same name.
2. Review every episode mapping, particularly for anime using continuous episode numbers.
3. Choose another candidate or use manual TMDb search if the suggestion is wrong.
4. Enable the replace switch only if you intend to overwrite an existing file.
5. Confirm when the target is correct. Nothing imports before confirmation.

AI matching can help choose between suggestions when enabled, but your review still matters. Separate subtitle files are matched to the imported video and become available after the player library refreshes.

## Finished downloading but not playable

A completed transfer still needs to be imported and then discovered by Jellyfin, the video player service.

1. Check Downloads for completion or an error.
2. Check Events for import activity and any rejection or file-access problem.
3. Confirm the library title actually has a file, not just an entry.
4. Allow time for Jellyfin to refresh, then try playback again.

If import fails, check disk space, folder permissions and the file's match before downloading another copy. An administrator can also import the file manually through Server downloads in the import dialog. Administrators can inspect the underlying library service for more detailed import errors.
