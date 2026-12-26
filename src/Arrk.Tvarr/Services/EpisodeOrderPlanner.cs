using Arrk.Downloads.Abstractions;

namespace Arrk.Tvarr.Services;

/// <summary>One Sonarr queue row: an episode still being downloaded for a series.</summary>
public sealed record EpisodeQueueEntry(
    int SeriesId,
    string SeriesTitle,
    string DownloadId,
    int SeasonNumber,
    int EpisodeNumber);

/// <summary>A per-torrent bandwidth priority assignment.</summary>
public sealed record TorrentBandwidthPriority(string Hash, TorrentPriority Priority);

/// <summary>Per-file priority assignments inside one multi-episode torrent (a season pack).</summary>
public sealed record PackFilePriorities(string Hash, IReadOnlyDictionary<int, TorrentPriority> PrioritiesByFileIndex);

/// <summary>Everything the reconciler should change for one series' in-flight downloads. Empty parts mean no change.</summary>
public sealed record SeriesOrderPlan(
    int SeriesId,
    string SeriesTitle,
    IReadOnlyList<TorrentBandwidthPriority> BandwidthPriorities,
    IReadOnlyList<TorrentQueueMove> QueueMoves,
    IReadOnlyList<PackFilePriorities> FilePriorities);

/// <summary>
/// Pure planning for episode download order: Sonarr queue rows plus the downloader's current state go
/// in, intended priority changes come out. Same inputs always produce the same plan, so the reconciler
/// can run every minute and only ever send the differences.
///
/// <para>
/// Ordering is a preference, not a lock: earlier episodes are pushed to the front of the download
/// queue, given higher bandwidth priority, and (inside a season pack) have their files fetched first.
/// Later episodes still download whenever there is spare capacity.
/// </para>
/// </summary>
public static class EpisodeOrderPlanner
{
    /// <summary>
    /// Hashes whose file list the caller should fetch before planning: torrents that carry two or more
    /// distinct episodes (season packs) and are still downloading.
    /// </summary>
    public static IReadOnlyCollection<string> PackHashes(
        IReadOnlyList<EpisodeQueueEntry> queue,
        IReadOnlyList<TorrentItem> torrents)
    {
        Dictionary<string, TorrentItem> torrentsByHash =
            torrents.ToDictionary(t => t.Hash, t => t, StringComparer.OrdinalIgnoreCase);

        HashSet<string> hashes = new(StringComparer.OrdinalIgnoreCase);
        foreach (IGrouping<string, EpisodeQueueEntry> group in queue.GroupBy(e => e.DownloadId, StringComparer.OrdinalIgnoreCase))
        {
            bool isPack = group
                .Select(e => (e.SeasonNumber, e.EpisodeNumber))
                .Distinct()
                .Count() >= 2;

            if (isPack
                && torrentsByHash.TryGetValue(group.Key, out TorrentItem? torrent)
                && torrent.State is TorrentState.Downloading or TorrentState.Queued)
            {
                hashes.Add(group.Key);
            }
        }

        return hashes;
    }

    /// <summary>
    /// Computes the ordering changes for every series with two or more distinct episodes in flight.
    /// Series with fewer are left completely alone, so grabbing a single specific episode is a no-op.
    /// </summary>
    public static IReadOnlyList<SeriesOrderPlan> Plan(
        IReadOnlyList<EpisodeQueueEntry> queue,
        IReadOnlyList<TorrentItem> torrents,
        IReadOnlyDictionary<string, IReadOnlyList<TorrentFile>> filesByHash,
        int highWindow,
        int normalWindow)
    {
        Dictionary<string, TorrentItem> torrentsByHash =
            torrents.ToDictionary(t => t.Hash, t => t, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, IReadOnlyList<TorrentFile>> files =
            new(filesByHash, StringComparer.OrdinalIgnoreCase);

        List<SeriesOrderPlan> plans = [];

        foreach (IGrouping<int, EpisodeQueueEntry> seriesGroup in queue.GroupBy(e => e.SeriesId))
        {
            // The single-episode guard: with one episode in flight there is nothing to order, and a
            // user who grabbed exactly that episode must not find its download touched at all.
            List<EpisodeQueueEntry> orderedEntries = seriesGroup
                .OrderBy(e => e.SeasonNumber)
                .ThenBy(e => e.EpisodeNumber)
                .ToList();
            if (orderedEntries.Select(e => (e.SeasonNumber, e.EpisodeNumber)).Distinct().Count() < 2)
                continue;

            Dictionary<(int Season, int Episode), TorrentPriority> tiers = BuildTiers(orderedEntries, highWindow, normalWindow);

            List<TorrentItem> seriesTorrents = seriesGroup
                .Select(e => torrentsByHash.GetValueOrDefault(e.DownloadId))
                .Where(t => t is not null)
                .Select(t => t!)
                .DistinctBy(t => t.Hash, StringComparer.OrdinalIgnoreCase)
                .ToList();

            List<TorrentBandwidthPriority> bandwidth =
                PlanBandwidthPriorities(seriesGroup, seriesTorrents, tiers);
            List<TorrentQueueMove> queueMoves = PlanQueueMoves(seriesGroup, seriesTorrents);
            List<PackFilePriorities> filePriorities = PlanFilePriorities(seriesGroup, seriesTorrents, tiers, files);

            if (bandwidth.Count == 0 && queueMoves.Count == 0 && filePriorities.Count == 0)
                continue;

            plans.Add(new SeriesOrderPlan(
                seriesGroup.Key,
                seriesGroup.First().SeriesTitle,
                bandwidth,
                queueMoves,
                filePriorities));
        }

        return plans;
    }

    /// <summary>
    /// Tiers over the series' in-flight episodes in (season, episode) order: the first
    /// <paramref name="highWindow"/> episodes are high, the next <paramref name="normalWindow"/> normal,
    /// everything behind them low. Earlier seasons rank ahead of later episodes of a later season.
    /// </summary>
    static Dictionary<(int Season, int Episode), TorrentPriority> BuildTiers(
        IReadOnlyList<EpisodeQueueEntry> orderedEntries,
        int highWindow,
        int normalWindow)
    {
        Dictionary<(int Season, int Episode), TorrentPriority> tiers = [];

        int position = 0;
        foreach (EpisodeQueueEntry entry in orderedEntries)
        {
            (int season, int episode) = (entry.SeasonNumber, entry.EpisodeNumber);
            if (tiers.ContainsKey((season, episode)))
                continue;

            tiers[(season, episode)] = position < highWindow
                ? TorrentPriority.High
                : position < highWindow + normalWindow
                    ? TorrentPriority.Normal
                    : TorrentPriority.Low;
            position++;
        }

        return tiers;
    }

    /// <summary>
    /// Bandwidth priority per torrent: the tier of the torrent's earliest in-flight episode (a season
    /// pack behaves like its first episode, which its file priorities pull to the front anyway).
    /// </summary>
    static List<TorrentBandwidthPriority> PlanBandwidthPriorities(
        IEnumerable<EpisodeQueueEntry> seriesEntries,
        IReadOnlyList<TorrentItem> seriesTorrents,
        Dictionary<(int Season, int Episode), TorrentPriority> tiers)
    {
        List<TorrentBandwidthPriority> changes = [];

        foreach (TorrentItem torrent in seriesTorrents)
        {
            if (torrent.State is not (TorrentState.Downloading or TorrentState.Queued))
                continue;

            (int Season, int Episode) earliest = seriesEntries
                .Where(e => HashEquals(e.DownloadId, torrent.Hash))
                .Select(e => (e.SeasonNumber, e.EpisodeNumber))
                .OrderBy(e => e.SeasonNumber)
                .ThenBy(e => e.EpisodeNumber)
                .First();

            TorrentPriority target = tiers[earliest];
            if (target != torrent.BandwidthPriority)
                changes.Add(new TorrentBandwidthPriority(torrent.Hash, target));
        }

        return changes;
    }

    /// <summary>
    /// Queue moves so the series' downloading torrents sit in episode order. Torrents are reinserted at
    /// the series' earliest current position from the back, which leaves them contiguous and ordered;
    /// torrents ahead of that position are never displaced. No moves when already in order.
    /// </summary>
    static List<TorrentQueueMove> PlanQueueMoves(
        IEnumerable<EpisodeQueueEntry> seriesEntries,
        IReadOnlyList<TorrentItem> seriesTorrents)
    {
        List<TorrentItem> movable = seriesTorrents
            .Where(t => t is { State: TorrentState.Downloading or TorrentState.Queued, QueuePosition: >= 0 })
            .ToList();

        if (movable.Count < 2)
            return [];

        // A torrent orders by its earliest in-flight episode; the hash tiebreak keeps repeated grabs
        // of the same episode deterministic.
        List<TorrentItem> ordered = movable
            .OrderBy(t => EarliestEpisode(seriesEntries, t))
            .ThenBy(t => t.Hash, StringComparer.Ordinal)
            .ToList();

        bool inOrder = true;
        int previous = int.MinValue;
        foreach (TorrentItem torrent in ordered)
        {
            if (torrent.QueuePosition <= previous)
            {
                inOrder = false;
                break;
            }
            previous = torrent.QueuePosition;
        }

        if (inOrder)
            return [];

        int front = ordered.Min(t => t.QueuePosition);
        List<TorrentQueueMove> moves = new(ordered.Count);
        // Insert the last episode first and the earliest last: every insert pushes the ones already
        // placed one slot back, so the earliest episode ends up outermost at the front.
        for (int i = ordered.Count - 1; i >= 0; i--)
            moves.Add(new TorrentQueueMove(ordered[i].Hash, front));

        return moves;
    }

    /// <summary>
    /// Per-file priorities inside season packs: each episode file gets its episode's tier, so the
    /// pack's earliest episodes complete first. Files that are complete, unwanted, not parseable as
    /// season/episode, or outside the torrent's in-flight episodes are left untouched.
    /// </summary>
    static List<PackFilePriorities> PlanFilePriorities(
        IEnumerable<EpisodeQueueEntry> seriesEntries,
        IReadOnlyList<TorrentItem> seriesTorrents,
        Dictionary<(int Season, int Episode), TorrentPriority> tiers,
        Dictionary<string, IReadOnlyList<TorrentFile>> files)
    {
        List<PackFilePriorities> plans = [];

        foreach (TorrentItem torrent in seriesTorrents)
        {
            if (torrent.State is not (TorrentState.Downloading or TorrentState.Queued))
                continue;

            List<(int Season, int Episode)> torrentEpisodes = seriesEntries
                .Where(e => HashEquals(e.DownloadId, torrent.Hash))
                .Select(e => (e.SeasonNumber, e.EpisodeNumber))
                .Distinct()
                .ToList();

            // Only season packs carry more than one episode; a single-episode torrent has no inner
            // order to set.
            if (torrentEpisodes.Count < 2)
                continue;

            if (!files.TryGetValue(torrent.Hash, out IReadOnlyList<TorrentFile>? torrentFiles))
                continue;

            HashSet<(int Season, int Episode)> inFlight = [.. torrentEpisodes];
            Dictionary<int, TorrentPriority> changes = [];

            foreach (TorrentFile file in torrentFiles)
            {
                if (!file.Wanted || file.IsComplete)
                    continue;

                // Only trust explicit season+episode names: absolute-numbered anime packs cannot be
                // mapped reliably, and guessing would reorder the wrong files.
                TvParsedFile parsed = TvImportFilename.Parse(file.Name);
                if (parsed.SeasonNumber is not int season || parsed.EpisodeNumber is not int episode)
                    continue;

                // A multi-episode file (E01-E02) orders by its first episode; a file whose episode is
                // not in flight (already imported or unmonitored) is left alone.
                if (!inFlight.Contains((season, episode)))
                    continue;

                TorrentPriority target = tiers[(season, episode)];
                if (target != file.Priority)
                    changes[file.Index] = target;
            }

            if (changes.Count > 0)
                plans.Add(new PackFilePriorities(torrent.Hash, changes));
        }

        return plans;
    }

    static (int Season, int Episode) EarliestEpisode(IEnumerable<EpisodeQueueEntry> entries, TorrentItem torrent) =>
        entries
            .Where(e => HashEquals(e.DownloadId, torrent.Hash))
            .Select(e => (e.SeasonNumber, e.EpisodeNumber))
            .OrderBy(e => e.SeasonNumber)
            .ThenBy(e => e.EpisodeNumber)
            .First();

    static bool HashEquals(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
