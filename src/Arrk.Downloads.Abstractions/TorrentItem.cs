namespace Arrk.Downloads.Abstractions;

public class TorrentItem
{
    public string Hash { get; init; } = "";
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";

    /// <summary>Every client label on the torrent (e.g. the arr category plus Arrk's own markers).</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];
    public double Progress { get; init; }
    public double DownloadSpeed { get; init; }
    public double UploadSpeed { get; init; }
    public double Ratio { get; init; }
    /// <summary>Total seconds this torrent has spent seeding (Transmission's <c>secondsSeeding</c>).</summary>
    public long SecondsSeeding { get; init; }
    public int Seeds { get; init; }
    public int Peers { get; init; }
    public TorrentState State { get; init; }
    public DateTime AddedOn { get; init; }
    public long Size { get; init; }
    public long Downloaded { get; init; }
    public string RemainingTime { get; init; } = "";

    /// <summary>
    /// The download directory the torrent writes to, in the download client's own path namespace
    /// (e.g. <c>/downloads/complete/tv</c>). The arrs mount the same volume, so this path is also
    /// what they see when scanning for imports.
    /// </summary>
    public string DownloadDir { get; init; } = "";

    /// <summary>Position in the downloader's queue, or -1 when the client does not report one.</summary>
    public int QueuePosition { get; init; } = -1;

    /// <summary>The torrent's current bandwidth priority relative to the downloader's other torrents.</summary>
    public TorrentPriority BandwidthPriority { get; init; } = TorrentPriority.Normal;
}

public enum TorrentState
{
    Downloading,
    Seeding,
    Paused,
    Queued,
    Error,
    MissingFiles,
    Unknown
}

public class TorrentTransferStats
{
    public long DownloadSpeed { get; init; }
    public long UploadSpeed { get; init; }
    public long TotalDownloaded { get; init; }
    public long TotalUploaded { get; init; }
}
