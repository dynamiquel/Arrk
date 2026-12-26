using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Arrk.Downloads.Abstractions;
using Arrk.Tvarr.Clients;

namespace Arrk.Tvarr.Services;

/// <summary>
/// Converges the downloader towards episode order for TV downloads that are in flight. Runs every
/// minute from <see cref="Jobs.EpisodeOrderJob"/>: reads Sonarr's queue, plans the intended
/// priorities with <see cref="EpisodeOrderPlanner"/> and sends only the differences. Sonarr's own
/// search behaviour is never changed - ordering is applied to whatever the downloader is holding.
/// </summary>
public class EpisodeOrderService(
    SonarrClient sonarr,
    IOptionsMonitor<TvConfig> config,
    ITorrentReader? torrents = null,
    ITorrentPrioritizer? prioritizer = null,
    ILogger<EpisodeOrderService>? logger = null)
{
    public async Task ApplyEpisodeOrderAsync(CancellationToken ct = default)
    {
        if (torrents is null || prioritizer is null)
            return; // The configured downloader cannot order downloads.

        List<EpisodeQueueEntry> entries = await ReadQueueEntriesAsync(ct);
        if (entries.Count == 0)
            return;

        List<TorrentItem> torrentItems;
        try
        {
            torrentItems = await torrents.GetTorrents("all", ct);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Episode ordering could not list torrents");
            return;
        }

        TvEpisodeOrderConfig episodeOrder = config.CurrentValue.EpisodeOrder;
        int highWindow = Math.Max(0, episodeOrder.HighWindow);
        int normalWindow = Math.Max(0, episodeOrder.NormalWindow);

        // Fetch file lists only for season packs so the tick stays cheap.
        Dictionary<string, IReadOnlyList<TorrentFile>> filesByHash = new(StringComparer.OrdinalIgnoreCase);
        foreach (string hash in EpisodeOrderPlanner.PackHashes(entries, torrentItems))
        {
            try
            {
                filesByHash[hash] = await prioritizer.GetTorrentFilesAsync(hash, ct);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Episode ordering could not read files of torrent {Hash}", hash);
            }
        }

        IReadOnlyList<SeriesOrderPlan> plans =
            EpisodeOrderPlanner.Plan(entries, torrentItems, filesByHash, highWindow, normalWindow);
        if (plans.Count == 0)
            return;

        foreach (SeriesOrderPlan plan in plans)
        {
            int changes = 0;

            foreach (TorrentBandwidthPriority bandwidth in plan.BandwidthPriorities)
            {
                if (await TryAsync(() => prioritizer.SetTorrentBandwidthPriorityAsync(bandwidth.Hash, bandwidth.Priority, ct), bandwidth.Hash))
                    changes++;
            }

            foreach (TorrentQueueMove move in plan.QueueMoves)
            {
                if (await TryAsync(() => prioritizer.SetTorrentQueuePositionAsync(move.Hash, move.Position, ct), move.Hash))
                    changes++;
            }

            foreach (PackFilePriorities pack in plan.FilePriorities)
            {
                if (await TryAsync(() => prioritizer.SetTorrentFilePrioritiesAsync(pack.Hash, pack.PrioritiesByFileIndex, ct), pack.Hash))
                    changes++;
            }

            if (changes > 0)
                logger?.LogInformation(
                    "Ordered episode downloads for {SeriesTitle}: {Bandwidth} bandwidth, {QueueMoves} queue moves, {Packs} season packs adjusted",
                    plan.SeriesTitle, plan.BandwidthPriorities.Count, plan.QueueMoves.Count, plan.FilePriorities.Count);
        }
    }

    async Task<List<EpisodeQueueEntry>> ReadQueueEntriesAsync(CancellationToken ct)
    {
        List<SonarrQueueItemDto> queue;
        try
        {
            queue = await sonarr.GetQueue(ct);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Episode ordering could not read the Sonarr queue");
            return [];
        }

        return queue
            .Where(i => i.Episode is not null && !string.IsNullOrWhiteSpace(i.DownloadId))
            .Select(i => new EpisodeQueueEntry(
                i.SeriesId,
                i.Series?.Title ?? "",
                i.DownloadId,
                i.Episode!.SeasonNumber,
                i.Episode!.EpisodeNumber))
            .ToList();
    }

    async Task<bool> TryAsync(Func<Task> operation, string hash)
    {
        try
        {
            await operation();
            return true;
        }
        catch (Exception ex)
        {
            // One unreachable torrent must not stop the rest of the ordering pass.
            logger?.LogWarning(ex, "Episode ordering change failed for torrent {Hash}", hash);
            return false;
        }
    }
}
