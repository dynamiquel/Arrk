using Arrk.Downloads.Abstractions;

namespace Arrk.Tvarr.Tests;

/// <summary>Serves a fixed set of torrents so recovery logic can be exercised without a client.</summary>
sealed class FakeTorrentReader(List<TorrentItem> torrents) : ITorrentReader
{
    public Task<TorrentItem?> GetTorrent(string id, CancellationToken ct = default) =>
        Task.FromResult(torrents.FirstOrDefault(t =>
            string.Equals(t.Hash, id, StringComparison.OrdinalIgnoreCase)));

    public Task<List<TorrentItem>> GetTorrents(string filter = "all", CancellationToken ct = default) =>
        Task.FromResult(torrents.ToList());
}
