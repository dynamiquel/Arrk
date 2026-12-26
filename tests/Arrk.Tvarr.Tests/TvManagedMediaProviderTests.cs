using Microsoft.Extensions.Logging.Abstractions;
using Arrk.Core.Lifecycle;
using Arrk.Core.Playback;
using Arrk.TestSupport;
using Arrk.Tvarr.Clients;
using Arrk.Tvarr.Services;

namespace Arrk.Tvarr.Tests;

/// <summary>
/// Verifies the staleness baseline the TV provider reports: an item ages from when its files
/// arrived, never from when the series or movie was added to the arr. A show added long before it
/// airs must not look months old the moment its first episode imports.
/// </summary>
public class TvManagedMediaProviderTests
{
    /// <summary>Series added 2026-10-24 (a month before its content arrived).</summary>
    const string SeriesAddedLongBeforeAiring = """
        [{ "id": 10, "title": "Harry Potter", "tvdbId": 433637, "tmdbId": 224377,
           "added": "2026-10-24T00:00:00Z", "status": "continuing",
           "statistics": { "episodeFileCount": 2, "episodeCount": 8, "sizeOnDisk": 14400000000 },
           "seasons": [ { "seasonNumber": 1, "monitored": false,
               "statistics": { "episodeFileCount": 2, "episodeCount": 8, "sizeOnDisk": 14400000000 } } ] }]
        """;

    /// <summary>Same series, but the per-season statistics older Sonarr builds omitted.</summary>
    const string SeriesWithoutSeasonStatistics = """
        [{ "id": 10, "title": "Harry Potter", "tvdbId": 433637, "tmdbId": 224377,
           "added": "2026-10-24T00:00:00Z", "status": "continuing",
           "statistics": { "episodeFileCount": 2, "episodeCount": 8, "sizeOnDisk": 14400000000 },
           "seasons": [ { "seasonNumber": 1, "monitored": false } ] }]
        """;

    const string EpisodeFiles = """
        [ { "id": 501, "seriesId": 10, "seasonNumber": 1, "size": 7200000000,
            "path": "/shows/433637/Season 1/harry.s01e01.mkv", "dateAdded": "2026-12-26T08:19:00Z" },
          { "id": 502, "seriesId": 10, "seasonNumber": 1, "size": 7200000000,
            "path": "/shows/433637/Season 1/harry.s01e02.mkv", "dateAdded": "2026-12-26T08:20:00Z" } ]
        """;

    const string EpisodesWithFiles = """
        [ { "id": 192, "seriesId": 10, "seasonNumber": 1, "episodeNumber": 1, "title": "The Boy Who Lived",
            "monitored": false, "hasFile": true, "episodeFileId": 501 },
          { "id": 193, "seriesId": 10, "seasonNumber": 1, "episodeNumber": 2, "title": "The Sorting Hat",
            "monitored": false, "hasFile": true, "episodeFileId": 502 } ]
        """;

    /// <summary>Movie added to Radarr 2026-10-01; its file arrived 2026-12-25.</summary>
    const string Movies = """
        [ { "id": 18, "title": "Batman Knightfall", "year": 2026, "tmdbId": 100,
            "added": "2026-10-01T00:00:00Z", "hasFile": true, "sizeOnDisk": 6000000000,
            "movieFile": { "id": 90, "size": 6000000000, "path": "/movies/100/batman.mkv",
                           "dateAdded": "2026-12-25T10:00:00Z" },
            "images": [] } ]
        """;

    static TvManagedMediaProvider Provider(
        string series = SeriesAddedLongBeforeAiring,
        string episodeFiles = EpisodeFiles,
        string episodes = EpisodesWithFiles,
        string movies = Movies)
    {
        FakeHttpMessageHandler sonarrHandler = new()
        {
            Fallback = (request, _) => Task.FromResult(FakeHttpMessageHandler.JsonResponse(
                request.RequestUri!.AbsolutePath switch
                {
                    "/api/v3/series" => series,
                    "/api/v3/episode" => episodes,
                    "/api/v3/episodefile" => episodeFiles,
                    _ => "{}"
                }))
        };
        FakeHttpMessageHandler radarrHandler = new()
        {
            Fallback = (request, _) => Task.FromResult(FakeHttpMessageHandler.JsonResponse(
                request.RequestUri!.AbsolutePath == "/api/v3/movie" ? movies : "{}"))
        };

        TestDbContextFactory dbFactory = new(TestDb.Options());
        WatchlistService watchlists = new(dbFactory, new StubSubscriptionService(), TimeProvider.System);

        return new TvManagedMediaProvider(
            new RadarrService(
                new RadarrClient("http://localhost", "key", radarrHandler),
                NullLogger<RadarrService>.Instance),
            new SonarrService(
                new SonarrClient("http://localhost", "key", sonarrHandler),
                NullLogger<SonarrService>.Instance),
            watchlists,
            NullLogger<TvManagedMediaProvider>.Instance);
    }

    [Test]
    public async Task Season_ages_from_the_newest_episode_file_not_the_series_add_date()
    {
        IReadOnlyList<ManagedMediaItem> items = await Provider().GetItemsAsync();

        ManagedMediaItem season = items.Single(i => i.ItemType == "season");
        await Assert.That(season.AddedAt).IsEqualTo(new DateTime(2026, 12, 26, 8, 20, 0, DateTimeKind.Utc));
    }

    [Test]
    public async Task Movie_ages_from_its_file_date_not_the_library_add_date()
    {
        IReadOnlyList<ManagedMediaItem> items = await Provider().GetItemsAsync();

        ManagedMediaItem movie = items.Single(i => i.ItemType == "movie");
        await Assert.That(movie.AddedAt).IsEqualTo(new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc));
    }

    [Test]
    public async Task Season_falls_back_to_the_series_add_date_when_no_file_dates_exist()
    {
        IReadOnlyList<ManagedMediaItem> items =
            await Provider(episodeFiles: "[]").GetItemsAsync();

        ManagedMediaItem season = items.Single(i => i.ItemType == "season");
        await Assert.That(season.AddedAt).IsEqualTo(new DateTime(2026, 10, 24, 0, 0, 0, DateTimeKind.Utc));
    }

    [Test]
    public async Task Season_without_per_season_statistics_uses_the_episode_file_dates()
    {
        IReadOnlyList<ManagedMediaItem> items =
            await Provider(series: SeriesWithoutSeasonStatistics).GetItemsAsync();

        ManagedMediaItem season = items.Single(i => i.ItemType == "season");
        await Assert.That(season.AddedAt).IsEqualTo(new DateTime(2026, 12, 26, 8, 20, 0, DateTimeKind.Utc));
    }
}
