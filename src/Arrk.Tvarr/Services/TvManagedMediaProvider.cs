using Microsoft.Extensions.Logging;
using Arrk.Core.Enums;
using Arrk.Core.Lifecycle;
using Arrk.Core.Models;
using Arrk.Core.Playback;
using Arrk.Tvarr.Clients;
using Arrk.Tvarr.Services;

namespace Arrk.Tvarr.Services;

/// <summary>
/// Exposes movies and series seasons as lifecycle-managed items. Seasons are the staleness unit for
/// TV, so one unwatched season can be reclaimed without touching the rest of the show. The lifecycle
/// module only sees this contract, so TV remains an optional provider.
/// </summary>
/// <remarks>
/// An item's <see cref="ManagedMediaItem.AddedAt"/> is when its files actually arrived (the newest
/// episode/movie file date), never the date the series or movie was added to the arr. A show added
/// months before it airs must not look "not consumed for months" the moment its first episode
/// imports, or the cleanup job would delete brand-new content.
/// </remarks>
public sealed class TvManagedMediaProvider(
    RadarrService radarr,
    SonarrService sonarr,
    WatchlistService watchlists,
    ILogger<TvManagedMediaProvider> logger) : IManagedMediaProvider
{
    public string Key => WatchActivityServices.Tv;

    public string DisplayName => "TV";

    public async Task<IReadOnlyList<ManagedMediaItem>> GetItemsAsync(CancellationToken ct = default)
    {
        IReadOnlySet<string> bookmarked = await watchlists.GetTrackedItemKeysAsync(Key, ct);
        List<ManagedMediaItem> items = [];

        List<TvMovie> movies;
        try
        {
            movies = await radarr.GetAllMovies(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not list movies for staleness");
            movies = [];
        }

        foreach (TvMovie movie in movies)
        {
            if (!movie.HasFile || movie.SizeOnDisk <= 0 || movie.TmdbId <= 0)
                continue;

            string itemKey = MediaItemKeys.Movie(movie.TmdbId);
            bool kept = bookmarked.Contains(itemKey);
            items.Add(new ManagedMediaItem(
                Key,
                itemKey,
                TvMediaDomains.Movie,
                "movie",
                movie.Title,
                movie.Year > 0 ? movie.Year.ToString() : null,
                movie.PosterUrl,
                movie.SizeOnDisk,
                NormalizeAdded(movie.File?.DateAdded, movie.Added),
                kept,
                kept ? "Bookmarked" : null,
                movie.Id.ToString()));
        }

        List<TvSeries> series;
        try
        {
            series = await sonarr.GetAllSeries(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not list series for staleness");
            series = [];
        }

        foreach (TvSeries show in series)
        {
            string seriesKey = MediaItemKeys.Series(show.TvdbId, show.TmdbId);
            if (string.IsNullOrEmpty(seriesKey))
                continue;

            bool kept = bookmarked.Contains(seriesKey);

            // Staleness starts when files arrived, so read the newest episode-file date per
            // season. Falls back to the series add date only when the arr offers no file dates.
            Dictionary<int, DateTime> fileAddedBySeason = [];
            if (show.SizeOnDisk is > 0)
            {
                try
                {
                    List<EpisodeFileDto> files = await sonarr.GetEpisodeFiles(show.Id, ct);
                    foreach (IGrouping<int, EpisodeFileDto> group in files
                                 .Where(f => f.DateAdded != default)
                                 .GroupBy(f => f.SeasonNumber))
                    {
                        fileAddedBySeason[group.Key] = group.Max(f => f.DateAdded);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Could not read episode files for series {Title} staleness", show.Title);
                }
            }

            List<SeasonCandidate> seasons = show.Seasons
                .Where(s => s.SeasonNumber > 0 && s.SizeOnDisk > 0)
                .Select(s => new SeasonCandidate(
                    s.SeasonNumber,
                    s.SizeOnDisk,
                    s.DownloadedEpisodeCount,
                    SeasonAdded(show, s.SeasonNumber, fileAddedBySeason)))
                .ToList();

            // Older Sonarr responses can omit per-season statistics. Fall back to the episode
            // files once so a show still participates in staleness.
            if (seasons.Count == 0 && show.SizeOnDisk is > 0)
            {
                try
                {
                    List<TvEpisode> episodes = await sonarr.GetEpisodes(show.Id, ct);
                    seasons = episodes
                        .Where(e => e.SeasonNumber > 0 && e.HasFile)
                        .GroupBy(e => e.SeasonNumber)
                        .Select(g => new SeasonCandidate(
                            g.Key,
                            g.Sum(e => e.File?.SizeBytes ?? 0),
                            g.Count(),
                            SeasonAdded(show, g.Select(e => e.File?.DateAdded))))
                        .Where(s => s.SizeOnDisk > 0)
                        .ToList();
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Could not read episodes for series {Title} staleness", show.Title);
                }
            }

            foreach (SeasonCandidate season in seasons)
            {
                items.Add(new ManagedMediaItem(
                    Key,
                    MediaItemKeys.Season(seriesKey, season.SeasonNumber),
                    TvMediaDomains.Tv,
                    "season",
                    show.Title,
                    $"Season {season.SeasonNumber} · {season.EpisodeCount} episode{(season.EpisodeCount == 1 ? "" : "s")}",
                    show.PosterUrl,
                    season.SizeOnDisk,
                    season.AddedAt,
                    kept,
                    kept ? "Bookmarked" : null,
                    $"{show.Id}:{season.SeasonNumber}",
                    seriesKey));
            }
        }

        return items;
    }

    public async Task<ManagedMediaDeleteResult> DeleteAsync(ManagedMediaItem item, CancellationToken ct = default)
    {
        try
        {
            if (item.Domain == TvMediaDomains.Movie)
            {
                if (!int.TryParse(item.LibraryId, out int movieId) || movieId <= 0)
                    return new ManagedMediaDeleteResult(false, 0, "The movie id is missing.");
                await radarr.DeleteMovie(movieId, deleteFiles: true, ct);
                return new ManagedMediaDeleteResult(true, item.SizeOnDisk);
            }

            string[] parts = (item.LibraryId ?? "").Split(':', 2);
            if (parts.Length != 2
                || !int.TryParse(parts[0], out int seriesId)
                || !int.TryParse(parts[1], out int seasonNumber)
                || seriesId <= 0
                || seasonNumber <= 0)
            {
                return new ManagedMediaDeleteResult(false, 0, "The season id is missing.");
            }

            List<TvEpisode> episodes = await sonarr.GetEpisodes(seriesId, ct);
            long freed = 0;
            foreach (TvEpisode episode in episodes.Where(e => e.SeasonNumber == seasonNumber && e.HasFile))
            {
                if (episode.EpisodeFileId <= 0)
                    continue;
                freed += episode.File?.SizeBytes ?? 0;
                await sonarr.DeleteEpisode(episode.EpisodeFileId, ct);
            }

            // Keep the reclaimed season from being re-downloaded by the arr service.
            await sonarr.ToggleSeasonMonitored(seriesId, seasonNumber, monitored: false, ct);
            return new ManagedMediaDeleteResult(true, freed > 0 ? freed : item.SizeOnDisk);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not delete stale {Type} {Title}", item.ItemType, item.Title);
            return new ManagedMediaDeleteResult(false, 0, ex.Message);
        }
    }

    /// <summary>
    /// Picks a non-default date in UTC. With no usable date at all an item counts as added
    /// yesterday, which fails safe: unknown ages are never stale.
    /// </summary>
    static DateTime NormalizeAdded(DateTime? added, DateTime fallback = default) =>
        added is { } value && value != default ? value.ToUniversalTime()
            : fallback != default ? fallback.ToUniversalTime()
            : DateTime.UtcNow.AddDays(-1);

    /// <summary>
    /// A season's baseline: the newest date its files arrived when the arr reports one, otherwise
    /// the series add date. A season that just imported must start its staleness clock at zero.
    /// </summary>
    static DateTime SeasonAdded(TvSeries show, int seasonNumber, Dictionary<int, DateTime> fileAddedBySeason) =>
        fileAddedBySeason.TryGetValue(seasonNumber, out DateTime fileAdded)
            ? NormalizeAdded(fileAdded, show.Added)
            : NormalizeAdded(show.Added);

    static DateTime SeasonAdded(TvSeries show, IEnumerable<DateTime?> fileDates)
    {
        DateTime newest = default;
        foreach (DateTime? date in fileDates)
        {
            if (date is { } added && added != default && added > newest)
                newest = added;
        }

        return NormalizeAdded(newest, show.Added);
    }

    sealed record SeasonCandidate(int SeasonNumber, long SizeOnDisk, int EpisodeCount, DateTime AddedAt);
}
