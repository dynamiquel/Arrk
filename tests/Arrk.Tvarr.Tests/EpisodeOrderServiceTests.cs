using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Arrk.Downloads.Abstractions;
using Arrk.TestSupport;
using Arrk.Tvarr.Clients;
using Arrk.Tvarr.Services;
using Arrk.Tvarr.Tests.Fakes;

namespace Arrk.Tvarr.Tests;

/// <summary>
/// The reconciler only ever sends differences to the downloader: a single-episode grab produces no
/// downloader calls at all, a season grab orders torrents and pack files, and an unreachable Sonarr
/// or downloader is logged and skipped rather than thrown.
/// </summary>
public class EpisodeOrderServiceTests
{
    static FakeHttpMessageHandler SonarrHandler(string queueJson) => new()
    {
        Fallback = (request, _) => Task.FromResult(FakeHttpMessageHandler.JsonResponse(
            request.RequestUri!.AbsolutePath switch
            {
                "/api/v3/queue" => queueJson,
                _ => "{}"
            }))
    };

    static EpisodeOrderService Service(
        FakeHttpMessageHandler sonarr,
        ITorrentReader torrents,
        RecordingTorrentPrioritizer prioritizer,
        TvConfig? config = null) =>
        new(
            new SonarrClient("http://localhost", "key", sonarr),
            new MutableOptionsMonitor<TvConfig>(config ?? new TvConfig()),
            torrents,
            prioritizer,
            NullLogger<EpisodeOrderService>.Instance);

    static string QueueJson(params string[] records) => $$"""
        {
          "page": 1,
          "pageSize": 200,
          "totalRecords": {{records.Length}},
          "records": [ {{string.Join(", ", records)}} ]
        }
        """;

    static string QueueRecord(int seriesId, string hash, int season, int episode, string series = "Show") => $$"""
        {
          "id": 1, "seriesId": {{seriesId}}, "episodeId": 1, "downloadId": "{{hash}}",
          "status": "downloading",
          "episode": { "seasonNumber": {{season}}, "episodeNumber": {{episode}} },
          "series": { "title": "{{series}}" }
        }
        """;

    static TorrentItem Torrent(
        string hash,
        TorrentState state = TorrentState.Downloading,
        int queuePosition = 0,
        TorrentPriority bandwidth = TorrentPriority.Normal) =>
        new()
        {
            Hash = hash,
            Name = hash,
            State = state,
            QueuePosition = queuePosition,
            BandwidthPriority = bandwidth
        };

    [Test]
    public async Task SingleEpisodeGrab_MakesNoDownloaderCalls()
    {
        // The user-facing guarantee: grabbing one specific episode leaves the downloader alone,
        // not even a file listing.
        FakeHttpMessageHandler sonarr = SonarrHandler(QueueJson(QueueRecord(7, "h1", 1, 5)));
        RecordingTorrentDownloader torrents = new();
        torrents.Torrents.Add(Torrent("h1"));
        RecordingTorrentPrioritizer prioritizer = new();

        await Service(sonarr, torrents, prioritizer).ApplyEpisodeOrderAsync();

        await Assert.That(prioritizer.BandwidthCalls).IsEmpty();
        await Assert.That(prioritizer.QueueMoves).IsEmpty();
        await Assert.That(prioritizer.FilePriorityCalls).IsEmpty();
    }

    [Test]
    public async Task SeasonGrab_OrdersSinglesAndPackFiles()
    {
        // E01 and E02 arrive as single torrents (out of order), E03-E06 sit in one season pack.
        FakeHttpMessageHandler sonarr = SonarrHandler(QueueJson(
            QueueRecord(7, "h1", 1, 1),
            QueueRecord(7, "h2", 1, 2),
            QueueRecord(7, "pack", 1, 3),
            QueueRecord(7, "pack", 1, 4),
            QueueRecord(7, "pack", 1, 5),
            QueueRecord(7, "pack", 1, 6)));
        RecordingTorrentDownloader torrents = new();
        torrents.Torrents.AddRange([
            Torrent("h1", queuePosition: 3),
            Torrent("h2", queuePosition: 2),
            Torrent("pack", queuePosition: 1)
        ]);
        RecordingTorrentPrioritizer prioritizer = new()
        {
            Files =
            {
                ["pack"] =
                [
                    new TorrentFile(0, "Show.S01E03.mkv", 1000, 0, true, TorrentPriority.Normal),
                    new TorrentFile(1, "Show.S01E04.mkv", 1000, 0, true, TorrentPriority.Normal),
                    new TorrentFile(2, "Show.S01E05.mkv", 1000, 0, true, TorrentPriority.Normal),
                    new TorrentFile(3, "Show.S01E06.mkv", 1000, 0, true, TorrentPriority.Normal)
                ]
            }
        };

        await Service(sonarr, torrents, prioritizer).ApplyEpisodeOrderAsync();

        // E01/E02 are high; the pack's earliest episode (E03) is normal, which it already is, so
        // only the two singles get a bandwidth call.
        await Assert.That(prioritizer.BandwidthCalls.Count).IsEqualTo(2);
        await Assert.That(prioritizer.BandwidthCalls[0].Hash).IsEqualTo("h1");
        await Assert.That(prioritizer.BandwidthCalls[0].Priority).IsEqualTo(TorrentPriority.High);
        await Assert.That(prioritizer.BandwidthCalls[1].Hash).IsEqualTo("h2");
        await Assert.That(prioritizer.BandwidthCalls[1].Priority).IsEqualTo(TorrentPriority.High);

        // The pack is reinserted first at the group's front slot (1), then E02, then E01.
        await Assert.That(prioritizer.QueueMoves.Count).IsEqualTo(3);
        await Assert.That(prioritizer.QueueMoves[0]).IsEqualTo(new TorrentQueueMove("pack", 1));
        await Assert.That(prioritizer.QueueMoves[1]).IsEqualTo(new TorrentQueueMove("h2", 1));
        await Assert.That(prioritizer.QueueMoves[2]).IsEqualTo(new TorrentQueueMove("h1", 1));

        // Inside the pack E05/E06 drop to low; E03/E04 already sit at their intended priorities.
        await Assert.That(prioritizer.FilePriorityCalls.Count).IsEqualTo(1);
        (string hash, IReadOnlyDictionary<int, TorrentPriority> priorities) = prioritizer.FilePriorityCalls[0];
        await Assert.That(hash).IsEqualTo("pack");
        await Assert.That(priorities.Count).IsEqualTo(2);
        await Assert.That(priorities[2]).IsEqualTo(TorrentPriority.Low);
        await Assert.That(priorities[3]).IsEqualTo(TorrentPriority.Low);
    }

    [Test]
    public async Task SecondPass_WithAppliedState_SendsNothing()
    {
        // After the downloader reflects the intended state, the next tick is silent.
        FakeHttpMessageHandler sonarr = SonarrHandler(QueueJson(
            QueueRecord(7, "h1", 1, 1),
            QueueRecord(7, "h2", 1, 2)));
        RecordingTorrentDownloader torrents = new();
        torrents.Torrents.AddRange([
            Torrent("h2", queuePosition: 1),
            Torrent("h1", queuePosition: 2)
        ]);
        RecordingTorrentPrioritizer prioritizer = new();
        EpisodeOrderService service = Service(sonarr, torrents, prioritizer);

        await service.ApplyEpisodeOrderAsync();
        await Assert.That(prioritizer.BandwidthCalls.Count).IsEqualTo(2);

        // Mirror what the calls changed: E01 is now high at slot 1, E02 high at slot 2.
        torrents.Torrents.Clear();
        torrents.Torrents.AddRange([
            Torrent("h1", queuePosition: 1, bandwidth: TorrentPriority.High),
            Torrent("h2", queuePosition: 2, bandwidth: TorrentPriority.High)
        ]);
        prioritizer.BandwidthCalls.Clear();
        prioritizer.QueueMoves.Clear();

        await service.ApplyEpisodeOrderAsync();

        await Assert.That(prioritizer.BandwidthCalls).IsEmpty();
        await Assert.That(prioritizer.QueueMoves).IsEmpty();
    }

    [Test]
    public async Task UnreachableSonarr_IsSkippedWithoutThrowing()
    {
        FakeHttpMessageHandler sonarr = new()
        {
            Fallback = (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("Sonarr is down"))
        };
        RecordingTorrentDownloader torrents = new();
        torrents.Torrents.Add(Torrent("h1"));
        RecordingTorrentPrioritizer prioritizer = new();

        await Service(sonarr, torrents, prioritizer).ApplyEpisodeOrderAsync();

        await Assert.That(prioritizer.BandwidthCalls).IsEmpty();
    }

    [Test]
    public async Task UnreachableDownloader_IsSkippedWithoutThrowing()
    {
        FakeHttpMessageHandler sonarr = SonarrHandler(QueueJson(
            QueueRecord(7, "h1", 1, 1),
            QueueRecord(7, "h2", 1, 2)));
        ThrowingTorrentReader torrents = new();
        RecordingTorrentPrioritizer prioritizer = new();

        await Service(sonarr, torrents, prioritizer).ApplyEpisodeOrderAsync();

        await Assert.That(prioritizer.BandwidthCalls).IsEmpty();
    }

    [Test]
    public async Task DownloaderWithoutPrioritizer_IsANoOp()
    {
        FakeHttpMessageHandler sonarr = SonarrHandler(QueueJson(
            QueueRecord(7, "h1", 1, 1),
            QueueRecord(7, "h2", 1, 2)));
        EpisodeOrderService service = new(
            new SonarrClient("http://localhost", "key", sonarr),
            new MutableOptionsMonitor<TvConfig>(new TvConfig()),
            torrents: new RecordingTorrentDownloader(),
            prioritizer: null,
            logger: NullLogger<EpisodeOrderService>.Instance);

        await service.ApplyEpisodeOrderAsync();

        await Assert.That(sonarr.Requests.Where(r => r.Uri.AbsolutePath == "/api/v3/queue")).IsEmpty();
    }

    /// <summary>A reader that fails, to prove the pass swallows downloader outages.</summary>
    sealed class ThrowingTorrentReader : ITorrentReader
    {
        public Task<TorrentItem?> GetTorrent(string id, CancellationToken ct = default)
            => Task.FromException<TorrentItem?>(new HttpRequestException("Transmission is down"));

        public Task<List<TorrentItem>> GetTorrents(string filter = "all", CancellationToken ct = default)
            => Task.FromException<List<TorrentItem>>(new HttpRequestException("Transmission is down"));
    }
}
