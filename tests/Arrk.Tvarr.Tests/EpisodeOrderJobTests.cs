using Microsoft.Extensions.Logging.Abstractions;
using Arrk.Core.Enums;
using Arrk.Core.Services;
using Arrk.TestSupport;
using Arrk.Tvarr.Clients;
using Arrk.Tvarr.Jobs;
using Arrk.Tvarr.Services;
using Arrk.Tvarr.Tests.Fakes;

namespace Arrk.Tvarr.Tests;

/// <summary>
/// The ordering job only runs for a healthy TV service with ordering enabled; it swallows a failed
/// pass and lets the next minute's tick retry.
/// </summary>
public class EpisodeOrderJobTests
{
    static FakeHttpMessageHandler SonarrHandler() => new()
    {
        Fallback = (request, _) => Task.FromResult(FakeHttpMessageHandler.JsonResponse(
            request.RequestUri!.AbsolutePath switch
            {
                "/api/v3/queue" => """
                    {
                      "page": 1,
                      "pageSize": 200,
                      "totalRecords": 2,
                      "records": [
                        { "id": 1, "seriesId": 7, "episodeId": 10, "downloadId": "h1", "status": "downloading",
                          "episode": { "seasonNumber": 1, "episodeNumber": 1 }, "series": { "title": "Show" } },
                        { "id": 2, "seriesId": 7, "episodeId": 11, "downloadId": "h2", "status": "downloading",
                          "episode": { "seasonNumber": 1, "episodeNumber": 2 }, "series": { "title": "Show" } }
                      ]
                    }
                    """,
                _ => "{}"
            }))
    };

    static EpisodeOrderJob Job(
        ServiceRegistry registry,
        FakeHttpMessageHandler sonarr,
        RecordingTorrentDownloader torrents,
        RecordingTorrentPrioritizer prioritizer,
        TvConfig? config = null)
    {
        EpisodeOrderService service = new(
            new SonarrClient("http://localhost", "key", sonarr),
            new MutableOptionsMonitor<TvConfig>(config ?? new TvConfig()),
            torrents,
            prioritizer,
            NullLogger<EpisodeOrderService>.Instance);

        return new EpisodeOrderJob(
            registry,
            service,
            new MutableOptionsMonitor<TvConfig>(config ?? new TvConfig()),
            NullLogger<EpisodeOrderJob>.Instance);
    }

    static ServiceRegistry HealthyTvRegistry()
    {
        ServiceRegistry registry = new();
        Service tv = new(new TvServiceDefinition())
        {
            State = new ServiceState
            {
                ServiceKey = TvServiceDefinition.StaticKey,
                AggregateState = ContainerState.Running
            }
        };
        registry.Register(tv);
        return registry;
    }

    [Test]
    public async Task HealthyTv_AppliesEpisodeOrder()
    {
        FakeHttpMessageHandler sonarr = SonarrHandler();
        RecordingTorrentDownloader torrents = new();
        torrents.Torrents.AddRange([
            new() { Hash = "h1", Name = "h1", State = TorrentState.Downloading, QueuePosition = 2 },
            new() { Hash = "h2", Name = "h2", State = TorrentState.Downloading, QueuePosition = 1 }
        ]);
        RecordingTorrentPrioritizer prioritizer = new();

        await Job(HealthyTvRegistry(), sonarr, torrents, prioritizer).Execute(CancellationToken.None);

        await Assert.That(sonarr.Requests.Any(r => r.Uri.AbsolutePath == "/api/v3/queue")).IsTrue();
        await Assert.That(prioritizer.BandwidthCalls.Count).IsEqualTo(2);
        await Assert.That(prioritizer.QueueMoves.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Disabled_DoesNotReadTheQueue()
    {
        FakeHttpMessageHandler sonarr = SonarrHandler();
        RecordingTorrentDownloader torrents = new();
        RecordingTorrentPrioritizer prioritizer = new();
        EpisodeOrderJob job = Job(
            HealthyTvRegistry(), sonarr, torrents, prioritizer,
            new TvConfig { EpisodeOrder = new TvEpisodeOrderConfig { Enabled = false } });

        await job.Execute(CancellationToken.None);

        await Assert.That(sonarr.Requests).IsEmpty();
        await Assert.That(prioritizer.BandwidthCalls).IsEmpty();
    }

    [Test]
    public async Task UnhealthyTvService_DoesNotReadTheQueue()
    {
        FakeHttpMessageHandler sonarr = SonarrHandler();
        RecordingTorrentDownloader torrents = new();
        RecordingTorrentPrioritizer prioritizer = new();

        await Job(new ServiceRegistry(), sonarr, torrents, prioritizer).Execute(CancellationToken.None);

        await Assert.That(sonarr.Requests).IsEmpty();
        await Assert.That(prioritizer.BandwidthCalls).IsEmpty();
    }

    [Test]
    public async Task FailingPass_IsSwallowed()
    {
        FakeHttpMessageHandler sonarr = new()
        {
            Fallback = (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("Sonarr is down"))
        };
        RecordingTorrentDownloader torrents = new();
        RecordingTorrentPrioritizer prioritizer = new();

        await Job(HealthyTvRegistry(), sonarr, torrents, prioritizer).Execute(CancellationToken.None);

        await Assert.That(prioritizer.BandwidthCalls).IsEmpty();
    }
}
