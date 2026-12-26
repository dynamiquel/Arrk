using Microsoft.Extensions.Options;
using Arrk.Core;
using Arrk.Core.Configuration;
using Arrk.Core.Services;

namespace Arrk.Tvarr.Services;

/// <summary>One directory or file under the server's downloads drive, as the import picker sees it.</summary>
public sealed record TvServerEntry(
    string Name,
    string Path,
    bool IsDirectory,
    long SizeBytes,
    DateTime ModifiedAtUtc);

/// <summary>A browsable folder listing: the folder's path relative to the downloads root and its entries.</summary>
public sealed record TvServerFolder(string Path, IReadOnlyList<TvServerEntry> Entries);

/// <summary>
/// Lists the server's <c>$downloads</c> drive for the import picker, so an administrator can
/// import a file that already sits on the server — for example a download that failed to import
/// automatically. Files are referenced in place: nothing is copied or staged until the arr
/// imports it, and the original is only removed when the user asks for it.
///
/// The listing is deliberately narrow rather than a general file manager: dotfiles and the
/// internal upload staging folder are hidden, and only importable video/subtitle formats are
/// shown. Every path goes through <see cref="ResolveWithinRoot"/> so a crafted path cannot
/// escape the drive.
/// </summary>
public sealed class TvServerFileService(IOptionsMonitor<ArrkConfig> config)
{
    public string DownloadsRoot()
    {
        VolumePathResolver resolver = new(config.CurrentValue.Storage);
        return resolver.ResolveToLocalPath(RelativeVolumes.Downloads);
    }

    /// <summary>
    /// Lists one folder of the downloads drive. <paramref name="relativePath"/> is empty for the
    /// root and uses forward slashes below it; paths outside the root are rejected.
    /// </summary>
    public Task<TvServerFolder> ListAsync(string relativePath, CancellationToken ct = default)
    {
        string root = DownloadsRoot();
        string fullPath = ResolveWithinRoot(root, relativePath);

        if (!Directory.Exists(fullPath))
            throw new TvUploadException("That folder is not in the downloads drive (or it no longer exists).");

        List<TvServerEntry> entries = [];
        IEnumerable<string> paths;
        try
        {
            paths = Directory.EnumerateFileSystemEntries(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TvUploadException("Arrk could not read that folder. Check its permissions.");
        }

        foreach (string path in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (IsHidden(path))
                continue;

            bool isDirectory = Directory.Exists(path);
            if (!isDirectory && !TvUploadFormats.IsSupported(path))
                continue;

            try
            {
                bool isFile = !isDirectory;
                long sizeBytes = 0;
                DateTime modifiedAtUtc;
                if (isFile)
                {
                    FileInfo info = new(path);
                    sizeBytes = info.Length;
                    modifiedAtUtc = info.LastWriteTimeUtc;
                }
                else
                {
                    modifiedAtUtc = new DirectoryInfo(path).LastWriteTimeUtc;
                }

                entries.Add(new TvServerEntry(
                    Path.GetFileName(path),
                    RelativePath(root, path),
                    isDirectory,
                    sizeBytes,
                    modifiedAtUtc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A download client can remove or lock the entry between listing and reading it.
                continue;
            }
        }

        List<TvServerEntry> ordered = [.. entries
            .OrderBy(entry => !entry.IsDirectory)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)];

        return Task.FromResult(new TvServerFolder(RelativePath(root, fullPath), ordered));
    }

    static bool IsHidden(string fullPath)
    {
        string name = Path.GetFileName(fullPath);
        return name.StartsWith(".", StringComparison.Ordinal)
            || string.Equals(name, TvUploadStore.StagingFolderName, StringComparison.Ordinal);
    }

    /// <summary>
    /// Resolves a picker-supplied relative path to a full local path and rejects anything that
    /// leaves the downloads root. Both the listing and the batch registration go through this
    /// guard, so a crafted path cannot point outside the drive.
    /// </summary>
    public static string ResolveWithinRoot(string root, string relativePath)
    {
        string rooted = EnsureRooted(root);
        string normalized = (relativePath ?? "").Replace('\\', '/').Trim('/');
        if (normalized.Length == 0)
            return rooted;

        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Any(segment => segment is "." or ".."))
            throw new TvUploadException("Paths outside the downloads drive cannot be imported.");

        string full = EnsureRooted(Path.Combine([rooted, .. segments]));
        if (!full.StartsWith(rooted + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new TvUploadException("Paths outside the downloads drive cannot be imported.");

        return full;
    }

    /// <summary>The path Radarr/Sonarr see for a file inside their <c>/downloads</c> mount.</summary>
    public static string ToContainerPath(string root, string fullPath) =>
        $"{TvUploadStore.ContainerDownloadsRoot}/{RelativePath(root, fullPath)}";

    /// <summary>The picker-facing path: forward slashes, empty at the root.</summary>
    public static string RelativePath(string root, string fullPath)
    {
        string rooted = EnsureRooted(root);
        string relative = fullPath.Length > rooted.Length
            ? fullPath[(rooted.Length + 1)..]
            : "";
        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    // Both sides are normalised to the same separator style so the prefix comparison above
    // cannot be fooled by a sibling directory that merely shares the root's name.
    static string EnsureRooted(string path) =>
        Path.GetFullPath(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
}
