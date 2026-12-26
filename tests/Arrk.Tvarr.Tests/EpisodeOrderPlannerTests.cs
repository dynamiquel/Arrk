using Arrk.Downloads.Abstractions;
using Arrk.Tvarr.Services;

namespace Arrk.Tvarr.Tests;

/// <summary>
/// Episode ordering is a preference, not a lock. These tests pin the safety invariants: a series
/// with a single episode in flight is never touched, ordering only reassigns what the series itself
/// is downloading, and an already-ordered state produces no changes at all.
/// </summary>
public class EpisodeOrderPlannerTests
{
    const int HighWindow = 2;
    const int NormalWindow = 2;

    static EpisodeQueueEntry Entry(int seriesId, string hash, int season, int episode, string title = "Show") =>
        new(seriesId, title, hash, season, episode);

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

    static TorrentFile File(int index, string name, long length = 1000, long completed = 0, bool wanted = true, TorrentPriority priority = TorrentPriority.Normal) =>
        new(index, name, length, completed, wanted, priority);

    static IReadOnlyList<SeriesOrderPlan> Plan(
        List<EpisodeQueueEntry> queue,
        List<TorrentItem> torrents,
        Dictionary<string, IReadOnlyList<TorrentFile>>? files = null,
        int highWindow = HighWindow,
        int normalWindow = NormalWindow) =>
        EpisodeOrderPlanner.Plan(queue, torrents, files ?? [], highWindow, normalWindow);

    [Test]
    public async Task SingleEpisodeInFlight_IsNeverTouched()
    {
        // The core safety guarantee: grabbing one specific episode must not modify its download.
        List<EpisodeQueueEntry> queue = [Entry(1, "h1", 2, 5)];
        List<TorrentItem> torrents = [Torrent("h1")];

        IReadOnlyList<SeriesOrderPlan> plans = Plan(queue, torrents);

        await Assert.That(plans).IsEmpty();
    }

    [Test]
    public async Task SeasonOfSingles_OrdersEpisodesWithWindows()
    {
        // Five single-episode torrents arrive in reverse order; the first two episodes become high,
        // the next two normal, the rest low, and the queue moves put episode 1 outermost.
        List<EpisodeQueueEntry> queue =
        [
            Entry(1, "h5", 1, 5), Entry(1, "h4", 1, 4), Entry(1, "h3", 1, 3),
            Entry(1, "h2", 1, 2), Entry(1, "h1", 1, 1)
        ];
        List<TorrentItem> torrents =
        [
            Torrent("h1", queuePosition: 4), Torrent("h2", queuePosition: 3),
            Torrent("h3", queuePosition: 2), Torrent("h4", queuePosition: 1),
            Torrent("h5", queuePosition: 0)
        ];

        IReadOnlyList<SeriesOrderPlan> plans = Plan(queue, torrents);
        SeriesOrderPlan plan = plans.Single();

        // Diff-only: the two singles moving to high and the one dropping to low are planned; E03/E04
        // already sit at their intended normal priority and produce no change.
        Dictionary<string, TorrentPriority> bandwidth = plan.BandwidthPriorities.ToDictionary(b => b.Hash, b => b.Priority);
        await Assert.That(bandwidth.Count).IsEqualTo(3);
        await Assert.That(bandwidth["h1"]).IsEqualTo(TorrentPriority.High);
        await Assert.That(bandwidth["h2"]).IsEqualTo(TorrentPriority.High);
        await Assert.That(bandwidth["h5"]).IsEqualTo(TorrentPriority.Low);
        await Assert.That(bandwidth.ContainsKey("h3")).IsFalse();
        await Assert.That(bandwidth.ContainsKey("h4")).IsFalse();

        // Reinsertion from the back at the group's own front slot (0), so E01 ends up first.
        IReadOnlyList<TorrentQueueMove> moves = plan.QueueMoves;
        await Assert.That(moves.Count).IsEqualTo(5);
        await Assert.That(moves[0]).IsEqualTo(new TorrentQueueMove("h5", 0));
        await Assert.That(moves[1]).IsEqualTo(new TorrentQueueMove("h4", 0));
        await Assert.That(moves[2]).IsEqualTo(new TorrentQueueMove("h3", 0));
        await Assert.That(moves[3]).IsEqualTo(new TorrentQueueMove("h2", 0));
        await Assert.That(moves[4]).IsEqualTo(new TorrentQueueMove("h1", 0));
    }

    [Test]
    public async Task AlreadyOrderedSeason_PlansNothing()
    {
        // Idempotency: when the downloader already matches the intended state, no changes are planned.
        List<EpisodeQueueEntry> queue =
        [
            Entry(1, "h1", 1, 1), Entry(1, "h2", 1, 2), Entry(1, "h3", 1, 3),
            Entry(1, "h4", 1, 4), Entry(1, "h5", 1, 5)
        ];
        List<TorrentItem> torrents =
        [
            Torrent("h1", queuePosition: 0, bandwidth: TorrentPriority.High),
            Torrent("h2", queuePosition: 1, bandwidth: TorrentPriority.High),
            Torrent("h3", queuePosition: 2, bandwidth: TorrentPriority.Normal),
            Torrent("h4", queuePosition: 3, bandwidth: TorrentPriority.Normal),
            Torrent("h5", queuePosition: 4, bandwidth: TorrentPriority.Low)
        ];

        IReadOnlyList<SeriesOrderPlan> plans = Plan(queue, torrents);

        await Assert.That(plans).IsEmpty();
    }

    [Test]
    public async Task QueueOrderFollowsEpisodeOrder_NotArrivalOrder()
    {
        // E02 arrived first and sits ahead of E01; the move sequence targets the group's own
        // earliest slot so an unrelated torrent ahead of the group keeps its position.
        List<EpisodeQueueEntry> queue = [Entry(1, "h2", 1, 2), Entry(1, "h1", 1, 1)];
        List<TorrentItem> torrents =
        [
            Torrent("other", queuePosition: 0),
            Torrent("h2", queuePosition: 1),
            Torrent("h1", queuePosition: 2)
        ];

        SeriesOrderPlan plan = Plan(queue, torrents).Single();

        // Insert E02 first at slot 1, then E01 at slot 1: E01 ends at 1, E02 at 2, "other" stays at 0.
        await Assert.That(plan.QueueMoves.Count).IsEqualTo(2);
        await Assert.That(plan.QueueMoves[0]).IsEqualTo(new TorrentQueueMove("h2", 1));
        await Assert.That(plan.QueueMoves[1]).IsEqualTo(new TorrentQueueMove("h1", 1));
    }

    [Test]
    public async Task SeasonPack_OrdersFilesByEpisode()
    {
        // One torrent holds the whole season: files for the first episodes become high, later ones
        // low. Complete, unwanted, unparsable and out-of-flight files are left untouched.
        List<EpisodeQueueEntry> queue =
        [
            Entry(1, "pack", 1, 1), Entry(1, "pack", 1, 2), Entry(1, "pack", 1, 3),
            Entry(1, "pack", 1, 4), Entry(1, "pack", 1, 5), Entry(1, "pack", 1, 6)
        ];
        List<TorrentItem> torrents = [Torrent("pack")];
        Dictionary<string, IReadOnlyList<TorrentFile>> files = new(StringComparer.OrdinalIgnoreCase)
        {
            ["pack"] =
            [
                File(0, "Show.S01E01.1080p.WEB-DL.mkv"),
                File(1, "Show.S01E02.1080p.WEB-DL.mkv"),
                File(2, "Show.S01E03.1080p.WEB-DL.mkv"),        // already normal, no change
                File(3, "Show.S01E04.1080p.WEB-DL.mkv", completed: 1000),  // complete
                File(4, "Show.S01E05.1080p.WEB-DL.mkv"),
                File(5, "Show.S01E06.1080p.WEB-DL.mkv", wanted: false),    // not wanted
                File(6, "poster.jpg"),                                     // not an episode
                File(7, "Show.S01E99.1080p.WEB-DL.mkv")                    // not in flight
            ]
        };

        SeriesOrderPlan plan = Plan(queue, torrents, files).Single();

        PackFilePriorities pack = plan.FilePriorities.Single();
        await Assert.That(pack.Hash).IsEqualTo("pack");
        await Assert.That(pack.PrioritiesByFileIndex.Count).IsEqualTo(3);
        await Assert.That(pack.PrioritiesByFileIndex[0]).IsEqualTo(TorrentPriority.High);
        await Assert.That(pack.PrioritiesByFileIndex[1]).IsEqualTo(TorrentPriority.High);
        await Assert.That(pack.PrioritiesByFileIndex[4]).IsEqualTo(TorrentPriority.Low);

        // The pack behaves like its earliest episode (E01) for torrent-level priority, and a lone
        // torrent has no queue order to fix.
        await Assert.That(plan.BandwidthPriorities.Single().Priority).IsEqualTo(TorrentPriority.High);
        await Assert.That(plan.QueueMoves).IsEmpty();
    }

    [Test]
    public async Task MultiEpisodeFile_OrdersByItsFirstEpisode()
    {
        List<EpisodeQueueEntry> queue =
        [
            Entry(1, "pack", 1, 1), Entry(1, "pack", 1, 2), Entry(1, "pack", 1, 3)
        ];
        List<TorrentItem> torrents = [Torrent("pack")];
        Dictionary<string, IReadOnlyList<TorrentFile>> files = new(StringComparer.OrdinalIgnoreCase)
        {
            ["pack"] =
            [
                File(0, "Show.S01E01-E02.1080p.WEB-DL.mkv", priority: TorrentPriority.Low),
                File(1, "Show.S01E03.1080p.WEB-DL.mkv", priority: TorrentPriority.Low)
            ]
        };

        SeriesOrderPlan plan = Plan(queue, torrents, files).Single();
        IReadOnlyDictionary<int, TorrentPriority> priorities = plan.FilePriorities.Single().PrioritiesByFileIndex;

        // The E01-E02 file orders by E01 (high); E03 is next in line (normal).
        await Assert.That(priorities[0]).IsEqualTo(TorrentPriority.High);
        await Assert.That(priorities[1]).IsEqualTo(TorrentPriority.Normal);
    }

    [Test]
    public async Task EarlierSeasonsRankAheadOfLaterSeasonEpisodes()
    {
        // A full-series grab: S01E01-E04 plus S02E01-E02. Season 1 orders first.
        List<EpisodeQueueEntry> queue =
        [
            Entry(1, "s2e2", 2, 2), Entry(1, "s2e1", 2, 1),
            Entry(1, "s1e4", 1, 4), Entry(1, "s1e3", 1, 3),
            Entry(1, "s1e2", 1, 2), Entry(1, "s1e1", 1, 1)
        ];
        List<TorrentItem> torrents =
        [
            Torrent("s1e1", queuePosition: 0), Torrent("s1e2", queuePosition: 1),
            Torrent("s1e3", queuePosition: 2), Torrent("s1e4", queuePosition: 3),
            Torrent("s2e1", queuePosition: 4), Torrent("s2e2", queuePosition: 5)
        ];

        SeriesOrderPlan plan = Plan(queue, torrents).Single();
        Dictionary<string, TorrentPriority> bandwidth = plan.BandwidthPriorities.ToDictionary(b => b.Hash, b => b.Priority);

        // The S01 singles land in the high and normal windows; the S02 singles are behind all of
        // season 1 and drop to low. E03/E04 already sit at normal and produce no change.
        await Assert.That(bandwidth.Count).IsEqualTo(4);
        await Assert.That(bandwidth["s1e1"]).IsEqualTo(TorrentPriority.High);
        await Assert.That(bandwidth["s1e2"]).IsEqualTo(TorrentPriority.High);
        await Assert.That(bandwidth["s2e1"]).IsEqualTo(TorrentPriority.Low);
        await Assert.That(bandwidth["s2e2"]).IsEqualTo(TorrentPriority.Low);
        await Assert.That(bandwidth.ContainsKey("s1e3")).IsFalse();
        await Assert.That(bandwidth.ContainsKey("s1e4")).IsFalse();

        // Already queued in episode order across both seasons, so no moves are needed.
        await Assert.That(plan.QueueMoves).IsEmpty();
    }

    [Test]
    public async Task SeedingTorrents_AreLeftAlone()
    {
        // E01's torrent has finished downloading (import pending) - only E02 is still downloading.
        List<EpisodeQueueEntry> queue = [Entry(1, "h1", 1, 1), Entry(1, "h2", 1, 2)];
        List<TorrentItem> torrents =
        [
            Torrent("h1", state: TorrentState.Seeding, queuePosition: 0, bandwidth: TorrentPriority.Low),
            Torrent("h2", queuePosition: 1)
        ];

        SeriesOrderPlan plan = Plan(queue, torrents).Single();

        await Assert.That(plan.BandwidthPriorities.Single().Hash).IsEqualTo("h2");
        await Assert.That(plan.BandwidthPriorities.Single().Priority).IsEqualTo(TorrentPriority.High);
        await Assert.That(plan.QueueMoves).IsEmpty();
    }

    [Test]
    public async Task UnknownQueuePositions_SkipQueueMovesButKeepPriorities()
    {
        // A downloader that does not report queue positions still gets bandwidth ordering.
        List<EpisodeQueueEntry> queue = [Entry(1, "h1", 1, 1), Entry(1, "h2", 1, 2)];
        List<TorrentItem> torrents =
        [
            Torrent("h1", queuePosition: -1),
            Torrent("h2", queuePosition: -1)
        ];

        SeriesOrderPlan plan = Plan(queue, torrents).Single();

        await Assert.That(plan.QueueMoves).IsEmpty();
        await Assert.That(plan.BandwidthPriorities.Count).IsEqualTo(2);
    }

    [Test]
    public async Task OtherSeries_IsPlannedIndependently()
    {
        List<EpisodeQueueEntry> queue =
        [
            Entry(1, "a1", 1, 1), Entry(1, "a2", 1, 2),
            Entry(2, "b1", 3, 1)
        ];
        List<TorrentItem> torrents =
        [
            Torrent("a1", queuePosition: 2), Torrent("a2", queuePosition: 1),
            Torrent("b1", queuePosition: 0)
        ];

        // Only series 1 has two episodes in flight; series 2's single episode is untouched.
        IReadOnlyList<SeriesOrderPlan> plans = Plan(queue, torrents);

        await Assert.That(plans.Count).IsEqualTo(1);
        await Assert.That(plans[0].SeriesId).IsEqualTo(1);
    }

    [Test]
    public async Task PackHashes_OnlyReturnsDownloadingMultiEpisodeTorrents()
    {
        List<EpisodeQueueEntry> queue =
        [
            Entry(1, "pack", 1, 1), Entry(1, "pack", 1, 2), Entry(1, "pack", 1, 3),
            Entry(2, "single", 1, 1)
        ];
        List<TorrentItem> torrents =
        [
            Torrent("pack"),
            Torrent("seeding-pack", state: TorrentState.Seeding),
            Torrent("single")
        ];
        queue.Add(Entry(2, "seeding-pack", 2, 1));
        queue.Add(Entry(2, "seeding-pack", 2, 2));

        IReadOnlyCollection<string> hashes = EpisodeOrderPlanner.PackHashes(queue, torrents);

        await Assert.That(hashes.Count).IsEqualTo(1);
        await Assert.That(hashes.Single()).IsEqualTo("pack");
    }
}
