using Microsoft.Extensions.Logging.Abstractions;
using Arrk.Downloads.Abstractions;
using Arrk.TestSupport;
using Arrk.Tvarr.Clients;
using Arrk.Tvarr.Services;

namespace Arrk.Tvarr.Tests;

/// <summary>
/// Verifies the recovery of completed downloads the arrs refuse to re-import because their
/// download history already marks the torrent hash as imported. The flows run against the real
/// clients over a scripted transport, so the exact arr API calls and payloads are asserted.
/// </summary>
public class DownloadImportRecoveryTests
{
    const string Hash = "62B47CF49129CC49FEB0541F1FB60F9F5E18572A";
    const string Name = "Harry.Potter.S01E01.2160p.AMZN.WEB-DL.DV.HDR10+.DDP5.1.Atmos.H265.MP4-BTM";
    const string DownloadDir = "/downloads/complete/tv";
    const string Root = $"{DownloadDir}/{Name}";

    const string EmptyQueue = """
        { "page": 1, "pageSize": 20, "totalRecords": 0, "records": [] }
        """;

    const string TrackedQueue = $$"""
        { "page": 1, "pageSize": 20, "totalRecords": 1, "records": [
          { "id": 7, "seriesId": 10, "episodeId": 192, "status": "downloading",
            "title": "{{Name}}", "downloadId": "{{Hash}}" } ] }
        """;

    /// <summary>Grabbed this morning, imported at 08:20, files deleted since - the stuck state.</summary>
    const string SonarrHistory = $$"""
        { "page": 1, "pageSize": 100, "totalRecords": 3, "records": [
          { "id": 1167, "eventType": "grabbed", "date": "2026-12-26T10:09:44Z",
            "downloadId": "{{Hash}}", "sourceTitle": "{{Name}}", "seriesId": 10, "episodeId": 192 },
          { "id": 1162, "eventType": "downloadFolderImported", "date": "2026-12-26T08:20:45Z",
            "downloadId": "{{Hash}}", "sourceTitle": "{{Name}}", "seriesId": 10, "episodeId": 192 },
          { "id": 1160, "eventType": "grabbed", "date": "2026-12-26T08:16:36Z",
            "downloadId": "{{Hash}}", "sourceTitle": "{{Name}}", "seriesId": 10, "episodeId": 192 } ] }
        """;

    const string MissingEpisodes = """
        [ { "id": 192, "seriesId": 10, "seasonNumber": 1, "episodeNumber": 1,
            "title": "The Boy Who Lived", "monitored": false, "hasFile": false, "episodeFileId": 0 } ]
        """;

    const string CompleteEpisodes = """
        [ { "id": 192, "seriesId": 10, "seasonNumber": 1, "episodeNumber": 1,
            "title": "The Boy Who Lived", "monitored": false, "hasFile": true, "episodeFileId": 501 } ]
        """;

    const string Suggestions = $$"""
        [ { "path": "{{Root}}/harry.s01e01.mkv", "name": "harry.s01e01.mkv", "size": 7200000000,
            "quality": { "quality": { "id": 5, "name": "WEBDL-2160p" } },
            "languages": [ { "id": 1, "name": "English" } ],
            "releaseGroup": "BTM", "seasonNumber": 1, "indexerFlags": 0, "rejections": [],
            "series": { "id": 10, "title": "Harry Potter" },
            "episodes": [ { "id": 192, "seriesId": 10, "seasonNumber": 1, "episodeNumber": 1 } ] } ]
        """;

    const string RadarrHistory = $$"""
        { "page": 1, "pageSize": 100, "totalRecords": 2, "records": [
          { "id": 41, "eventType": "grabbed", "date": "2026-12-20T10:00:00Z",
            "downloadId": "{{Hash}}", "sourceTitle": "Batman.2026.2160p.WEB-DL-BTM", "movieId": 18 },
          { "id": 40, "eventType": "movieFileImported", "date": "2026-12-20T09:00:00Z",
            "downloadId": "{{Hash}}", "sourceTitle": "Batman.2026.2160p.WEB-DL-BTM", "movieId": 18 } ] }
        """;

    const string MissingMovie = """
        { "id": 18, "title": "Batman Knightfall", "year": 2026, "tmdbId": 100,
          "hasFile": false, "added": "2026-10-01T00:00:00Z", "images": [] }
        """;

    const string MovieSuggestions = $$"""
        [ { "path": "{{Root}}/batman.mkv", "name": "batman.mkv", "size": 6000000000,
            "quality": { "quality": { "id": 5, "name": "WEBDL-2160p" } },
            "languages": [ { "id": 1, "name": "English" } ],
            "releaseGroup": "BTM", "indexerFlags": 0, "rejections": [],
            "movie": { "id": 18, "title": "Batman Knightfall" } } ]
        """;

    static TorrentItem Torrent(
        string name = Name,
        string hash = Hash,
        string[]? labels = null,
        string category = "tv") => new()
    {
        Hash = hash,
        Name = name,
        Category = category,
        Labels = labels ?? ["tv"],
        Progress = 1,
        State = TorrentState.Seeding,
        DownloadDir = DownloadDir,
    };

    static DownloadImportRecoveryService Service(
        out FakeHttpMessageHandler sonarr,
        out FakeHttpMessageHandler radarr,
        Func<Uri, string> sonarrJson,
        Func<Uri, string> radarrJson,
        params TorrentItem[] torrents)
    {
        sonarr = new FakeHttpMessageHandler
        {
            Fallback = (request, _) =>
                Task.FromResult(FakeHttpMessageHandler.JsonResponse(sonarrJson(request.RequestUri!)))
        };
        radarr = new FakeHttpMessageHandler
        {
            Fallback = (request, _) =>
                Task.FromResult(FakeHttpMessageHandler.JsonResponse(radarrJson(request.RequestUri!)))
        };

        SonarrClient sonarrClient = new("http://localhost", "key", sonarr);
        RadarrClient radarrClient = new("http://localhost", "key", radarr);

        return new DownloadImportRecoveryService(
            new SonarrService(sonarrClient, NullLogger<SonarrService>.Instance),
            new RadarrService(radarrClient, NullLogger<RadarrService>.Instance),
            sonarrClient,
            radarrClient,
            new FakeTorrentReader([.. torrents]),
            NullLogger<DownloadImportRecoveryService>.Instance);
    }

    static string SonarrStuckFlow(
        Uri uri,
        string queue = EmptyQueue,
        string history = SonarrHistory,
        string episodes = MissingEpisodes,
        string suggestions = Suggestions) =>
        uri.AbsolutePath switch
        {
            "/api/v3/queue" => queue,
            "/api/v3/history" => history,
            "/api/v3/episode" => episodes,
            "/api/v3/episodefile" => "[]",
            "/api/v3/manualimport" => suggestions,
            _ => "{}"
        };

    static string RadarrStuckFlow(
        Uri uri,
        string queue = EmptyQueue,
        string history = RadarrHistory,
        string movie = MissingMovie,
        string suggestions = MovieSuggestions) =>
        uri.AbsolutePath switch
        {
            "/api/v3/queue" => queue,
            "/api/v3/history" => history,
            _ when uri.AbsolutePath.StartsWith("/api/v3/movie/", StringComparison.Ordinal) => movie,
            "/api/v3/manualimport" => suggestions,
            _ => "{}"
        };

    static List<CapturedRequest> Posts(FakeHttpMessageHandler handler) =>
        handler.Requests
            .Where(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v3/command")
            .ToList();

    /// <summary>The default JSON encoder escapes '+' as a unicode sequence inside posted bodies.</summary>
    static string JsonBody(string value) => value.Replace("+", "\\u002B");

    [Test]
    public async Task Completed_download_whose_import_was_deleted_is_reimported()
    {
        DownloadImportRecoveryService service = Service(
            out FakeHttpMessageHandler sonarr,
            out _,
            uri => SonarrStuckFlow(uri),
            _ => "{}",
            Torrent());

        await service.PollAsync();

        List<CapturedRequest> posts = Posts(sonarr);
        await Assert.That(posts.Count).IsEqualTo(1);
        await Assert.That(posts[0].Body).Contains("\"name\":\"ManualImport\"");
        await Assert.That(posts[0].Body).Contains("\"importMode\":\"copy\"");
        await Assert.That(posts[0].Body).Contains("\"seriesId\":10");
        await Assert.That(posts[0].Body).Contains("\"episodeIds\":[192]");
        await Assert.That(posts[0].Body).Contains(JsonBody($"{Root}/harry.s01e01.mkv"));

        CapturedRequest scan = sonarr.Requests.Single(r => r.Method == HttpMethod.Get
            && r.Uri.AbsolutePath == "/api/v3/manualimport");
        await Assert.That(Uri.UnescapeDataString(scan.Uri.Query)).Contains($"folder={Root}");
    }

    [Test]
    public async Task Downloads_still_tracked_in_the_queue_are_left_to_sonarr()
    {
        DownloadImportRecoveryService service = Service(
            out FakeHttpMessageHandler sonarr,
            out _,
            uri => SonarrStuckFlow(uri, queue: TrackedQueue),
            _ => "{}",
            Torrent());

        await service.PollAsync();

        await Assert.That(Posts(sonarr).Count).IsEqualTo(0);
        await Assert.That(sonarr.Requests.Any(r => r.Uri.AbsolutePath == "/api/v3/history")).IsFalse();
    }

    [Test]
    public async Task Nothing_is_imported_when_every_episode_still_has_its_file()
    {
        DownloadImportRecoveryService service = Service(
            out FakeHttpMessageHandler sonarr,
            out _,
            uri => SonarrStuckFlow(uri, episodes: CompleteEpisodes),
            _ => "{}",
            Torrent());

        await service.PollAsync();

        await Assert.That(Posts(sonarr).Count).IsEqualTo(0);
        await Assert.That(sonarr.Requests.Any(r => r.Uri.AbsolutePath == "/api/v3/manualimport")).IsFalse();
    }

    [Test]
    public async Task Torrents_the_arr_has_never_seen_are_ignored()
    {
        const string noHistory = """
            { "page": 1, "pageSize": 100, "totalRecords": 0, "records": [] }
            """;

        DownloadImportRecoveryService service = Service(
            out FakeHttpMessageHandler sonarr,
            out _,
            uri => SonarrStuckFlow(uri, history: noHistory),
            _ => "{}",
            Torrent());

        await service.PollAsync();

        await Assert.That(sonarr.Requests.Any(r => r.Uri.AbsolutePath == "/api/v3/episode")).IsFalse();
        await Assert.That(Posts(sonarr).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Rejected_suggestions_are_not_imported()
    {
        const string rejected = $$"""
            [ { "path": "{{Root}}/harry.s01e01.mkv", "name": "harry.s01e01.mkv", "size": 7200000000,
                "quality": { "quality": { "id": 5, "name": "WEBDL-2160p" } },
                "languages": [ { "id": 1, "name": "English" } ],
                "releaseGroup": "BTM", "seasonNumber": 1, "indexerFlags": 0,
                "rejections": [ { "reason": "Sample rejection", "type": "permanent" } ],
                "series": { "id": 10, "title": "Harry Potter" },
                "episodes": [ { "id": 192, "seriesId": 10, "seasonNumber": 1, "episodeNumber": 1 } ] } ]
            """;

        DownloadImportRecoveryService service = Service(
            out FakeHttpMessageHandler sonarr,
            out _,
            uri => SonarrStuckFlow(uri, suggestions: rejected),
            _ => "{}",
            Torrent());

        await service.PollAsync();

        await Assert.That(Posts(sonarr).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Failed_recoveries_stop_after_three_attempts()
    {
        DownloadImportRecoveryService service = Service(
            out FakeHttpMessageHandler sonarr,
            out _,
            uri => SonarrStuckFlow(uri, suggestions: "[]"),
            _ => "{}",
            Torrent());

        for (int poll = 0; poll < 5; poll++)
            await service.PollAsync();

        await Assert.That(sonarr.Requests.Count(r => r.Uri.AbsolutePath == "/api/v3/history"))
            .IsEqualTo(3);
        await Assert.That(Posts(sonarr).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Arrk_owned_music_torrents_are_skipped()
    {
        DownloadImportRecoveryService service = Service(
            out FakeHttpMessageHandler sonarr,
            out FakeHttpMessageHandler radarr,
            uri => SonarrStuckFlow(uri),
            uri => RadarrStuckFlow(uri),
            Torrent(labels: ["stackarr-music"]));

        await service.PollAsync();

        await Assert.That(sonarr.Requests.Count).IsEqualTo(0);
        await Assert.That(radarr.Requests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Incomplete_downloads_are_not_candidates()
    {
        TorrentItem downloading = new()
        {
            Hash = Hash,
            Name = Name,
            Category = "tv",
            Labels = ["tv"],
            Progress = 0.4,
            State = TorrentState.Downloading,
            DownloadDir = DownloadDir,
        };
        DownloadImportRecoveryService service = Service(
            out FakeHttpMessageHandler sonarr,
            out _,
            uri => SonarrStuckFlow(uri),
            _ => "{}",
            downloading);

        await service.PollAsync();

        await Assert.That(sonarr.Requests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Single_file_torrents_scan_the_download_directory()
    {
        const string fileName = "Harry.Potter.S01E01.2160p.AMZN.WEB-DL.BTM.mkv";
        const string filePath = $"{DownloadDir}/{fileName}";

        // The torrent folder is the file itself, so the first scan finds nothing; the second scan
        // of the download directory must be filtered back down to this torrent's file.
        const string directoryScan = $$"""
            [ { "path": "{{DownloadDir}}/some.other.release/s01e01.mkv", "name": "s01e01.mkv",
                "size": 1, "quality": { "quality": { "id": 5, "name": "WEBDL-2160p" } },
                "languages": [ { "id": 1, "name": "English" } ],
                "releaseGroup": "OTHER", "indexerFlags": 0, "rejections": [],
                "series": { "id": 10, "title": "Harry Potter" },
                "episodes": [ { "id": 192, "seriesId": 10, "seasonNumber": 1, "episodeNumber": 1 } ] },
              { "path": "{{filePath}}", "name": "{{fileName}}", "size": 7200000000,
                "quality": { "quality": { "id": 5, "name": "WEBDL-2160p" } },
                "languages": [ { "id": 1, "name": "English" } ],
                "releaseGroup": "BTM", "indexerFlags": 0, "rejections": [],
                "series": { "id": 10, "title": "Harry Potter" },
                "episodes": [ { "id": 192, "seriesId": 10, "seasonNumber": 1, "episodeNumber": 1 } ] } ]
            """;

        DownloadImportRecoveryService service = Service(
            out FakeHttpMessageHandler sonarr,
            out _,
            uri => uri.AbsolutePath switch
            {
                "/api/v3/queue" => EmptyQueue,
                "/api/v3/history" => SonarrHistory,
                "/api/v3/episode" => MissingEpisodes,
                "/api/v3/episodefile" => "[]",
                "/api/v3/manualimport" => uri.Query.Contains(Uri.EscapeDataString($"{DownloadDir}/{fileName}"))
                    ? "[]"
                    : directoryScan,
                _ => "{}"
            },
            _ => "{}",
            Torrent(name: fileName));

        await service.PollAsync();

        List<CapturedRequest> posts = Posts(sonarr);
        await Assert.That(posts.Count).IsEqualTo(1);
        await Assert.That(posts[0].Body).Contains(filePath);
        await Assert.That(posts[0].Body).DoesNotContain("some.other.release");
    }

    [Test]
    public async Task Completed_movie_download_whose_import_was_deleted_is_reimported()
    {
        DownloadImportRecoveryService service = Service(
            out FakeHttpMessageHandler sonarr,
            out FakeHttpMessageHandler radarr,
            _ => "{}",
            uri => RadarrStuckFlow(uri),
            Torrent(category: "movies", labels: ["movies"]));

        await service.PollAsync();

        // A movie torrent never touches Sonarr.
        await Assert.That(sonarr.Requests.Count).IsEqualTo(0);

        List<CapturedRequest> posts = Posts(radarr);
        await Assert.That(posts.Count).IsEqualTo(1);
        await Assert.That(posts[0].Body).Contains("\"name\":\"ManualImport\"");
        await Assert.That(posts[0].Body).Contains("\"movieId\":18");
        await Assert.That(posts[0].Body).Contains(JsonBody($"{Root}/batman.mkv"));
    }
}
