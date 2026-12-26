using Arrk.Core.Configuration;
using Arrk.TestSupport;
using Arrk.Tvarr.Services;

namespace Arrk.Tvarr.Tests;

/// <summary>
/// Exercises the downloads-drive browser the server-import source uses: listings stay inside the
/// volume, hide Arrk's own staging folder and dotfiles, and only offer importable formats.
/// </summary>
public class TvServerFileServiceTests
{
    static (TvServerFileService Service, string Root) Build()
    {
        string root = Path.Combine(Path.GetTempPath(), $"stackarr-serverfiles-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        ArrkConfig config = new() { Storage = new StorageConfig { Downloads = root } };
        TvServerFileService service = new(new MutableOptionsMonitor<ArrkConfig>(config));
        return (service, root);
    }

    static string WriteFile(string root, string relativePath, string content = "media")
    {
        string full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    [Test]
    public async Task List_ShowsFoldersAndSupportedFilesAtTheRoot()
    {
        (TvServerFileService service, string root) = Build();
        Directory.CreateDirectory(Path.Combine(root, "torrents"));
        Directory.CreateDirectory(Path.Combine(root, TvUploadStore.StagingFolderName));
        WriteFile(root, "Moana.2026.1080p.mkv");
        WriteFile(root, "readme.txt", "not media");
        WriteFile(root, ".hidden.srt", "sub");

        TvServerFolder folder = await service.ListAsync("");

        await Assert.That(folder.Path).IsEmpty();
        await Assert.That(folder.Entries.Select(entry => entry.Name)).Contains("torrents");
        await Assert.That(folder.Entries.Select(entry => entry.Name)).Contains("Moana.2026.1080p.mkv");
        await Assert.That(folder.Entries.Any(entry => entry.Name is "readme.txt" or ".hidden.srt"
            or TvUploadStore.StagingFolderName)).IsFalse();

        TvServerEntry file = folder.Entries.Single(entry => entry.Name == "Moana.2026.1080p.mkv");
        await Assert.That(file.IsDirectory).IsFalse();
        await Assert.That(file.Path).IsEqualTo("Moana.2026.1080p.mkv");
        await Assert.That(file.SizeBytes).IsEqualTo(5);
    }

    [Test]
    public async Task List_NavigatesSubFoldersWithDirectoriesFirst()
    {
        (TvServerFileService service, string root) = Build();
        WriteFile(root, "manual/Re.Zero.S01E01.mkv");
        WriteFile(root, "manual/Moana.2026.1080p.mkv");
        Directory.CreateDirectory(Path.Combine(root, "manual", "subs"));

        TvServerFolder folder = await service.ListAsync("manual");

        await Assert.That(folder.Path).IsEqualTo("manual");
        await Assert.That(folder.Entries[0].Name).IsEqualTo("subs");
        await Assert.That(folder.Entries[0].IsDirectory).IsTrue();
        await Assert.That(folder.Entries[1].Name).IsEqualTo("Moana.2026.1080p.mkv");
        await Assert.That(folder.Entries[2].Name).IsEqualTo("Re.Zero.S01E01.mkv");
        await Assert.That(folder.Entries[1].Path).IsEqualTo("manual/Moana.2026.1080p.mkv");
    }

    [Test]
    public async Task List_RejectsPathsOutsideTheDownloadsDrive()
    {
        (TvServerFileService service, string root) = Build();
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(root)!, "outside"));

        await Assert.ThrowsAsync<TvUploadException>(async () => await service.ListAsync("../outside"));
        await Assert.ThrowsAsync<TvUploadException>(async () => await service.ListAsync(".."));
        await Assert.ThrowsAsync<TvUploadException>(async () => await service.ListAsync("/etc"));
    }

    [Test]
    public async Task List_RejectsAMissingFolder()
    {
        (TvServerFileService service, _) = Build();

        await Assert.ThrowsAsync<TvUploadException>(async () => await service.ListAsync("ghost"));
    }

    [Test]
    public async Task ResolveWithinRoot_AcceptsPlainAndMixedSeparatorPaths()
    {
        (TvServerFileService _, string root) = Build();

        await Assert.That(TvServerFileService.ResolveWithinRoot(root, "")).IsEqualTo(root);
        await Assert.That(TvServerFileService.ResolveWithinRoot(root, "a\\b"))
            .IsEqualTo(Path.Combine(root, "a", "b"));

        // A rooted input is anchored inside the drive rather than rejected: it can never escape
        // the root, and the picker only produces relative paths anyway.
        await Assert.That(TvServerFileService.ResolveWithinRoot(root, "/absolute.mkv"))
            .IsEqualTo(Path.Combine(root, "absolute.mkv"));
    }

    [Test]
    public async Task ResolveWithinRoot_RejectsTraversalSegments()
    {
        (TvServerFileService _, string root) = Build();

        await Assert.ThrowsAsync<TvUploadException>(async () =>
            TvServerFileService.ResolveWithinRoot(root, "../sibling.mkv"));
        await Assert.ThrowsAsync<TvUploadException>(async () =>
            TvServerFileService.ResolveWithinRoot(root, "a/../../escape.mkv"));
    }

    [Test]
    public async Task ToContainerPath_MapsToTheArrDownloadsMount()
    {
        (TvServerFileService _, string root) = Build();

        string containerPath = TvServerFileService.ToContainerPath(
            root,
            Path.Combine(root, "manual", "Moana.2026.1080p.mkv"));

        await Assert.That(containerPath).IsEqualTo("/downloads/manual/Moana.2026.1080p.mkv");
    }
}
