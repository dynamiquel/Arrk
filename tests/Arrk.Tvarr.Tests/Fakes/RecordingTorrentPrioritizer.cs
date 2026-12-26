using Arrk.Downloads.Abstractions;

namespace Arrk.Tvarr.Tests.Fakes;

/// <summary>Minimal <see cref="ITorrentPrioritizer"/> that records ordering changes for assertions.</summary>
public sealed class RecordingTorrentPrioritizer : ITorrentPrioritizer
{
    public Dictionary<string, IReadOnlyList<TorrentFile>> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string Hash, TorrentPriority Priority)> BandwidthCalls { get; } = [];

    public List<TorrentQueueMove> QueueMoves { get; } = [];

    public List<(string Hash, IReadOnlyDictionary<int, TorrentPriority> Priorities)> FilePriorityCalls { get; } = [];

    public Task<IReadOnlyList<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default)
        => Task.FromResult(Files.GetValueOrDefault(hash) ?? (IReadOnlyList<TorrentFile>)[]);

    public Task SetTorrentBandwidthPriorityAsync(string hash, TorrentPriority priority, CancellationToken ct = default)
    {
        BandwidthCalls.Add((hash, priority));
        return Task.CompletedTask;
    }

    public Task SetTorrentQueuePositionAsync(string hash, int position, CancellationToken ct = default)
    {
        QueueMoves.Add(new TorrentQueueMove(hash, position));
        return Task.CompletedTask;
    }

    public Task SetTorrentFilePrioritiesAsync(
        string hash,
        IReadOnlyDictionary<int, TorrentPriority> prioritiesByFileIndex,
        CancellationToken ct = default)
    {
        FilePriorityCalls.Add((hash, prioritiesByFileIndex));
        return Task.CompletedTask;
    }
}
