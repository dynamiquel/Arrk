using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Arrk.Downloads.Abstractions;
using Arrk.Tvarr.Clients;
using Arrk.Tvarr.Models;
using Arrk.Tv.Abstractions;

namespace Arrk.Tvarr.Services;

/// <summary>
/// Re-imports completed downloads the arrs will not import again themselves.
///
/// The arrs key their download history by torrent hash. Deleting an episode or movie file after it
/// was imported leaves that history still marking the hash as imported, so re-grabbing the same
/// release produces a download the arr instantly treats as already imported: it never enters the
/// queue (so nothing shows progress) and it is never imported when it finishes. This monitor finds
/// those finished downloads and runs the arr's own <c>ManualImport</c> command for them - the one
/// arr-native way to re-import - so a re-grab lands in the library exactly like a first grab.
///
/// Only untracked downloads with arr history are touched: live queue items belong to the arr, and
/// torrents the arr has never seen are its completed-download handling's business. Files are
/// imported in copy mode so seeding continues; the download copy is reclaimed later by the seeding
/// and storage cleanup jobs.
/// </summary>
public sealed class DownloadImportRecoveryService(
    SonarrService sonarr,
    RadarrService radarr,
    SonarrClient sonarrClient,
    RadarrClient radarrClient,
    ITorrentReader? torrents,
    ILogger<DownloadImportRecoveryService> logger)
{
    const string ImportMode = "copy";
    const int MaxAttempts = 3;

    readonly ConcurrentDictionary<string, short> _attempts = new(StringComparer.OrdinalIgnoreCase);

    enum RecoveryOutcome
    {
        Recovered,
        NothingToDo,
        Failed
    }

    public async Task PollAsync(CancellationToken ct = default)
    {
        if (torrents is null)
            return;

        List<TorrentItem> all;
        try
        {
            all = await torrents.GetTorrents("all", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Could not list torrents for download import recovery");
            return;
        }

        List<TorrentItem> candidates = all.Where(IsCandidate).ToList();

        // Route the candidates to their arrs up front so only the queues that are actually
        // needed are fetched. Arrk-owned music grabs resolve to no arr at all.
        List<string> targets = candidates
            .SelectMany(t => DownloadEventHandler.ResolveTargets(t.Category, t.Labels))
            .Distinct()
            .ToList();
        if (targets.Count == 0)
            return;

        // One queue snapshot per needed arr per pass; the queue is the cheap way to leave
        // tracked downloads (still downloading, or completed and pending import) to the arr
        // itself. An arr that cannot be reached skips this pass entirely - an outage must not
        // burn a download's bounded retries.
        List<SonarrQueueItemDto>? sonarrQueue = null;
        List<RadarrQueueItemDto>? radarrQueue = null;

        if (targets.Contains("Sonarr"))
        {
            try
            {
                sonarrQueue = await sonarr.GetQueue(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Could not read the Sonarr queue for download import recovery");
            }
        }

        if (targets.Contains("Radarr"))
        {
            try
            {
                radarrQueue = await radarr.GetQueue(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Could not read the Radarr queue for download import recovery");
            }
        }

        foreach (TorrentItem torrent in candidates)
        {
            if (_attempts.TryGetValue(torrent.Hash, out short attempts) && attempts >= MaxAttempts)
                continue;

            RecoveryOutcome outcome = RecoveryOutcome.NothingToDo;
            foreach (string target in DownloadEventHandler.ResolveTargets(torrent.Category, torrent.Labels))
            {
                RecoveryOutcome targetOutcome;
                try
                {
                    if (target == "Sonarr")
                    {
                        if (sonarrQueue is null)
                            continue;
                        targetOutcome = await RecoverSonarrAsync(torrent, sonarrQueue, ct);
                    }
                    else
                    {
                        if (radarrQueue is null)
                            continue;
                        targetOutcome = await RecoverRadarrAsync(torrent, radarrQueue, ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Download import recovery failed for {Name}", torrent.Name);
                    targetOutcome = RecoveryOutcome.Failed;
                }

                if (targetOutcome == RecoveryOutcome.Failed)
                    outcome = RecoveryOutcome.Failed;
                else if (targetOutcome == RecoveryOutcome.Recovered && outcome != RecoveryOutcome.Failed)
                    outcome = RecoveryOutcome.Recovered;
            }

            if (outcome == RecoveryOutcome.Recovered)
                _attempts.TryRemove(torrent.Hash, out _);
            else if (outcome == RecoveryOutcome.Failed)
                RecordFailure(torrent);
        }
    }

    /// <summary>
    /// A torrent is a recovery candidate once its download has fully finished and its files are
    /// still where the client put them. Errored and missing-file torrents carry nothing to import.
    /// </summary>
    static bool IsCandidate(TorrentItem torrent) =>
        torrent.Progress >= 1
        && torrent.State is not (TorrentState.Error or TorrentState.MissingFiles)
        && !string.IsNullOrWhiteSpace(torrent.Hash)
        && !string.IsNullOrWhiteSpace(torrent.DownloadDir);

    async Task<RecoveryOutcome> RecoverSonarrAsync(TorrentItem torrent, List<SonarrQueueItemDto> queue, CancellationToken ct)
    {
        if (queue.Any(q => string.Equals(q.DownloadId, torrent.Hash, StringComparison.OrdinalIgnoreCase)))
            return RecoveryOutcome.NothingToDo;

        List<HistoryDto> history = await sonarr.GetHistoryByDownloadId(torrent.Hash, ct);
        if (history.Count == 0)
            return RecoveryOutcome.NothingToDo;

        int seriesId = history.Select(h => h.SeriesId).FirstOrDefault(id => id is > 0) ?? 0;
        if (seriesId <= 0)
            return RecoveryOutcome.NothingToDo;

        HashSet<int> episodeIds = [.. history
            .Where(h => h.EpisodeId is > 0)
            .Select(h => h.EpisodeId!.Value)];

        List<TvEpisode> episodes = await sonarr.GetEpisodes(seriesId, ct);
        Dictionary<int, TvEpisode> episodesById = episodes.ToDictionary(e => e.Id);

        // Nothing to recover while every episode this download provides still has its file.
        if (episodeIds.Count > 0
            && episodeIds.All(id => episodesById.TryGetValue(id, out TvEpisode? episode) && episode.HasFile))
        {
            return RecoveryOutcome.NothingToDo;
        }

        List<ManualImportResourceDto> suggestions = await GetSuggestionsAsync(sonarrClient, torrent, ct);
        List<ManualImportFileDto> files = [];

        foreach (ManualImportResourceDto suggestion in suggestions)
        {
            if (suggestion.Series is null
                || suggestion.Series.Id != seriesId
                || suggestion.Episodes.Count == 0
                || suggestion.Rejections.Count > 0)
            {
                continue;
            }

            // Never import over an episode that kept its file: only the missing ones are recovered.
            if (suggestion.Episodes.Any(e => episodesById.TryGetValue(e.Id, out TvEpisode? episode) && episode.HasFile))
                continue;

            files.Add(new ManualImportFileDto
            {
                Path = suggestion.Path,
                SeriesId = seriesId,
                SeasonNumber = suggestion.SeasonNumber ?? suggestion.Episodes[0].SeasonNumber,
                EpisodeIds = [.. suggestion.Episodes.Select(e => e.Id)],
                Quality = suggestion.Quality,
                Languages = suggestion.Languages,
                ReleaseGroup = suggestion.ReleaseGroup,
                ReleaseType = suggestion.Episodes.Count > 1 ? "multiEpisode" : "singleEpisode",
                IndexerFlags = suggestion.IndexerFlags
            });
        }

        if (files.Count == 0)
        {
            logger.LogInformation(
                "Completed download {Name} maps to missing episodes but offered no importable files",
                torrent.Name);
            return RecoveryOutcome.Failed;
        }

        await sonarrClient.SendManualImport(files, ImportMode, ct);
        logger.LogInformation(
            "Re-imported {Count} file(s) from completed download {Name} through Sonarr manual import",
            files.Count, torrent.Name);
        return RecoveryOutcome.Recovered;
    }

    async Task<RecoveryOutcome> RecoverRadarrAsync(TorrentItem torrent, List<RadarrQueueItemDto> queue, CancellationToken ct)
    {
        if (queue.Any(q => string.Equals(q.DownloadId, torrent.Hash, StringComparison.OrdinalIgnoreCase)))
            return RecoveryOutcome.NothingToDo;

        List<HistoryDto> history = await radarr.GetHistoryByDownloadId(torrent.Hash, ct);
        if (history.Count == 0)
            return RecoveryOutcome.NothingToDo;

        int movieId = history.Select(h => h.MovieId).FirstOrDefault(id => id is > 0) ?? 0;
        if (movieId <= 0)
            return RecoveryOutcome.NothingToDo;

        TvMovie? movie = await radarr.GetMovie(movieId, ct);
        if (movie is null || movie.HasFile)
            return RecoveryOutcome.NothingToDo;

        List<ManualImportResourceDto> suggestions = await GetSuggestionsAsync(radarrClient, torrent, ct);
        List<ManualImportFileDto> files = [];

        foreach (ManualImportResourceDto suggestion in suggestions)
        {
            if (suggestion.Movie is null || suggestion.Movie.Id != movieId || suggestion.Rejections.Count > 0)
                continue;

            files.Add(new ManualImportFileDto
            {
                Path = suggestion.Path,
                MovieId = suggestion.Movie.Id,
                Quality = suggestion.Quality,
                Languages = suggestion.Languages,
                ReleaseGroup = suggestion.ReleaseGroup,
                IndexerFlags = suggestion.IndexerFlags
            });
        }

        if (files.Count == 0)
        {
            logger.LogInformation(
                "Completed download {Name} maps to a missing movie file but offered no importable files",
                torrent.Name);
            return RecoveryOutcome.Failed;
        }

        await radarrClient.SendManualImport(files, ImportMode, ct);
        logger.LogInformation(
            "Re-imported {Count} file(s) from completed download {Name} through Radarr manual import",
            files.Count, torrent.Name);
        return RecoveryOutcome.Recovered;
    }

    /// <summary>
    /// Asks the arr what it can see of this torrent's files. The torrent's own root is scanned
    /// first; single-file torrents keep their file directly in the download directory, so the
    /// wider scan is the fallback and is filtered back down to this torrent's paths.
    /// </summary>
    async Task<List<ManualImportResourceDto>> GetSuggestionsAsync(ArrClient client, TorrentItem torrent, CancellationToken ct)
    {
        string root = OutputPath(torrent);

        List<ManualImportResourceDto> suggestions = [];
        try
        {
            suggestions = await client.GetManualImport(root, filterExistingFiles: false, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Manual import scan of {Folder} failed; retrying with the download directory", root);
        }

        if (suggestions.Count > 0 || string.IsNullOrWhiteSpace(torrent.DownloadDir) || torrent.DownloadDir == root)
            return suggestions;

        suggestions = await client.GetManualImport(torrent.DownloadDir, filterExistingFiles: false, ct);
        return suggestions
            .Where(s => BelongsToTorrent(s.Path, torrent))
            .ToList();
    }

    /// <summary>
    /// The torrent's content root in the download client's path namespace, matching what the client
    /// created on disk. Transmission replaces colons in torrent names when it creates paths.
    /// </summary>
    static string OutputPath(TorrentItem torrent) =>
        $"{torrent.DownloadDir.TrimEnd('/')}/{torrent.Name.Replace(':', '_')}";

    static bool BelongsToTorrent(string path, TorrentItem torrent) =>
        string.Equals(path, OutputPath(torrent), StringComparison.Ordinal)
        || path.StartsWith($"{OutputPath(torrent)}/", StringComparison.Ordinal);

    /// <summary>
    /// Bounded retries: a download whose import keeps failing is logged each time and then left
    /// alone until the process restarts, so a broken torrent cannot churn the arrs forever.
    /// </summary>
    void RecordFailure(TorrentItem torrent)
    {
        short attempts = _attempts.AddOrUpdate(torrent.Hash, 1, (_, count) => (short)(count + 1));
        if (attempts >= MaxAttempts)
        {
            logger.LogWarning(
                "Download import recovery gave up on {Name} after {Attempts} attempts",
                torrent.Name, attempts);
        }
    }
}
