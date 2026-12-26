
namespace Arrk.Downloads.Abstractions;

/// <summary>Semantic download priority used by the ordering seams. Clients map it to their own scale.</summary>
public enum TorrentPriority
{
    Low,
    Normal,
    High
}

/// <summary>One file inside a torrent, with the state ordering needs: identity, progress and current priority.</summary>
public sealed record TorrentFile(
    int Index,
    string Name,
    long Length,
    long BytesCompleted,
    bool Wanted,
    TorrentPriority Priority)
{
    public bool IsComplete => Length > 0 && BytesCompleted >= Length;
}

/// <summary>A queue-position assignment for one torrent.</summary>
public sealed record TorrentQueueMove(string Hash, int Position);

/// <summary>
/// Torrent ordering mutations: queue position, per-torrent bandwidth priority and per-file priority
/// inside a single torrent (used to pull a season pack's earliest episodes forward). A client that
/// cannot order downloads simply does not implement this.
/// </summary>
public interface ITorrentPrioritizer
{
    /// <summary>
    /// Lists a torrent's files with their current download priority. Torrent files are indexed in the
    /// order the client lays them out; the index is the handle for <see cref="SetTorrentFilePrioritiesAsync"/>.
    /// Returns an empty list for an unknown hash.
    /// </summary>
    Task<IReadOnlyList<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default);

    /// <summary>Sets a torrent's bandwidth priority relative to the downloader's other torrents.</summary>
    Task SetTorrentBandwidthPriorityAsync(string hash, TorrentPriority priority, CancellationToken ct = default);

    /// <summary>
    /// Assigns one torrent's position in the download queue. Moves must be applied one at a time in the
    /// order the caller issues them; the caller sequences moves so the final arrangement is the intended one.
    /// </summary>
    Task SetTorrentQueuePositionAsync(string hash, int position, CancellationToken ct = default);

    /// <summary>Sets per-file priorities inside one torrent. Only the files in the map are changed.</summary>
    Task SetTorrentFilePrioritiesAsync(
        string hash,
        IReadOnlyDictionary<int, TorrentPriority> prioritiesByFileIndex,
        CancellationToken ct = default);
}
