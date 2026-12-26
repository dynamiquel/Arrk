using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Arrk.Core;
using Arrk.Core.Configuration;
using Arrk.TestSupport;
using Arrk.Tvarr.Models;
using Arrk.Tvarr.Services;

namespace Arrk.Tvarr.Tests;

public class TvUploadStoreTests
{
    static (TvUploadStore Store, string Root, TestDbContextFactory Db) Build(string? downloads = null)
    {
        string root = downloads ?? Path.Combine(Path.GetTempPath(), $"stackarr-upload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        ArrkConfig config = new()
        {
            Storage = new StorageConfig { Downloads = root }
        };
        TvConfig tv = new()
        {
            Uploads = new TvUploadConfig { MaxFileSizeGb = 1, RetentionHours = 1 }
        };

        TestDbContextFactory db = new(TestDb.Options());
        TvUploadStore store = new(
            db,
            new MutableOptionsMonitor<ArrkConfig>(config),
            new MutableOptionsMonitor<TvConfig>(tv),
            NullLogger<TvUploadStore>.Instance);

        return (store, root, db);
    }

    static MemoryStream Content(string text) => new(Encoding.UTF8.GetBytes(text));

    [Test]
    public async Task Stage_WritesUnderDownloadsAndRecordsTheContainerPath()
    {
        (TvUploadStore store, string root, _) = Build();
        string batch = Guid.NewGuid().ToString("N");

        TvUploadRecord record = await store.StageAsync(
            Content("media"), "Movie.2026.1080p.mkv", 5, batch, "movie", "movie");

        await Assert.That(record.Status).IsEqualTo(TvUploadStatus.Staged);
        await Assert.That(record.ContainerPath).IsEqualTo($"/downloads/stackarr-uploads/{batch}/Movie.2026.1080p.mkv");
        await Assert.That(File.Exists(record.StoredPath)).IsTrue();
        await Assert.That(record.StoredPath.StartsWith(root, StringComparison.Ordinal)).IsTrue();
        await Assert.That(record.SizeBytes).IsEqualTo(5);
    }

    [Test]
    public async Task Stage_RejectsUnsupportedExtensionsBeforeWriting()
    {
        (TvUploadStore store, string root, _) = Build();
        string batch = Guid.NewGuid().ToString("N");

        await Assert.ThrowsAsync<TvUploadException>(async () =>
            await store.StageAsync(Content("not media"), "notes.txt", 9, batch, "auto", ""));

        await Assert.That(Directory.Exists(Path.Combine(root, TvUploadStore.StagingFolderName, batch))).IsFalse();
    }

    [Test]
    public async Task Stage_RejectsFilesOverTheConfiguredLimit()
    {
        (TvUploadStore store, _, _) = Build();
        string batch = Guid.NewGuid().ToString("N");

        await Assert.ThrowsAsync<TvUploadException>(async () =>
            await store.StageAsync(
                Content("small"),
                "Movie.mkv",
                (2L * 1024 * 1024 * 1024),
                batch,
                "movie",
                "movie"));
    }

    [Test]
    public async Task Stage_SanitisesTraversalAndKeepsTheExtension()
    {
        (TvUploadStore store, _, _) = Build();
        string batch = Guid.NewGuid().ToString("N");

        TvUploadRecord record = await store.StageAsync(
            Content("media"), "../../evil.MKV", 5, batch, "movie", "movie");

        await Assert.That(record.FileName).EndsWith(".MKV");
        await Assert.That(record.FileName.Contains("..", StringComparison.Ordinal)).IsFalse();
        await Assert.That(File.Exists(record.StoredPath)).IsTrue();
    }

    [Test]
    public async Task CancelBatch_RemovesFilesAndMarksRows()
    {
        (TvUploadStore store, _, _) = Build();
        string batch = Guid.NewGuid().ToString("N");
        TvUploadRecord record = await store.StageAsync(
            Content("media"), "Movie.mkv", 5, batch, "movie", "movie");

        await store.CancelBatchAsync(batch);

        List<TvUploadRecord> rows = await store.GetBatchAsync(batch);
        await Assert.That(rows.Single().Status).IsEqualTo(TvUploadStatus.Removed);
        await Assert.That(File.Exists(record.StoredPath)).IsFalse();
    }

    [Test]
    public async Task GetBatch_RejectsNonGuidBatchIds()
    {
        (TvUploadStore store, _, _) = Build();

        await Assert.ThrowsAsync<TvUploadException>(async () => await store.GetBatchAsync("../etc"));
    }

    //  Server-import registration

    static string WriteServerFile(string root, string relativePath, string content = "media")
    {
        string full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    [Test]
    public async Task RegisterServerFiles_RecordsInPlacePathsUnderDownloads()
    {
        (TvUploadStore store, string root, _) = Build();
        string batch = Guid.NewGuid().ToString("N");
        string full = WriteServerFile(root, "manual/Moana.2026.1080p.mkv");

        List<TvUploadRecord> records = await store.RegisterServerFilesAsync(
            batch, ["manual/Moana.2026.1080p.mkv"], "movie", "movie");

        TvUploadRecord record = records.Single();
        await Assert.That(record.Source).IsEqualTo(TvImportSource.Server);
        await Assert.That(record.Status).IsEqualTo(TvUploadStatus.Staged);
        await Assert.That(record.StoredPath).IsEqualTo(full);
        await Assert.That(record.ContainerPath).IsEqualTo("/downloads/manual/Moana.2026.1080p.mkv");
        await Assert.That(record.SizeBytes).IsEqualTo(5);

        List<TvUploadRecord> rows = await store.GetBatchAsync(batch);
        await Assert.That(rows.Count).IsEqualTo(1);
    }

    [Test]
    public async Task RegisterServerFiles_RejectsTraversalMissingAndUnsupportedPaths()
    {
        (TvUploadStore store, string root, _) = Build();
        string batch = Guid.NewGuid().ToString("N");
        WriteServerFile(root, "notes.txt", "text");
        WriteServerFile(root, "manual/Moana.2026.1080p.mkv");

        await Assert.ThrowsAsync<TvUploadException>(async () =>
            await store.RegisterServerFilesAsync(batch, ["../elsewhere.mkv"], "movie", "movie"));
        await Assert.ThrowsAsync<TvUploadException>(async () =>
            await store.RegisterServerFilesAsync(batch, ["ghost.mkv"], "movie", "movie"));
        await Assert.ThrowsAsync<TvUploadException>(async () =>
            await store.RegisterServerFilesAsync(batch, ["notes.txt"], "movie", "movie"));

        List<TvUploadRecord> rows = await store.GetBatchAsync(batch);
        await Assert.That(rows.Count).IsEqualTo(0);
    }

    [Test]
    public async Task RegisterServerFiles_RejectsFilesFromTheStagingArea()
    {
        (TvUploadStore store, string root, _) = Build();
        string batch = Guid.NewGuid().ToString("N");
        string stagingRelative = $"stackarr-uploads/{Guid.NewGuid():N}/Moana.mkv";
        WriteServerFile(root, stagingRelative);

        await Assert.ThrowsAsync<TvUploadException>(async () =>
            await store.RegisterServerFilesAsync(batch, [stagingRelative], "movie", "movie"));
    }

    [Test]
    public async Task RegisterServerFiles_IgnoresDuplicatesWithinTheBatch()
    {
        (TvUploadStore store, string root, _) = Build();
        string batch = Guid.NewGuid().ToString("N");
        WriteServerFile(root, "manual/Moana.2026.1080p.mkv");

        List<TvUploadRecord> records = await store.RegisterServerFilesAsync(
            batch, ["manual/Moana.2026.1080p.mkv", "manual/Moana.2026.1080p.mkv"], "movie", "movie");

        await Assert.That(records.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CancelBatch_KeepsServerFilesAndRemovesStagedOnes()
    {
        (TvUploadStore store, string root, _) = Build();
        string batch = Guid.NewGuid().ToString("N");
        TvUploadRecord staged = await store.StageAsync(
            Content("media"), "Movie.mkv", 5, batch, "movie", "movie");
        string serverFile = WriteServerFile(root, "manual/Movie.mkv");
        await store.RegisterServerFilesAsync(batch, ["manual/Movie.mkv"], "movie", "movie");

        await store.CancelBatchAsync(batch);

        List<TvUploadRecord> rows = await store.GetBatchAsync(batch);
        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That(rows.All(row => row.Status == TvUploadStatus.Removed)).IsTrue();
        await Assert.That(File.Exists(staged.StoredPath)).IsFalse();
        await Assert.That(File.Exists(serverFile)).IsTrue();
    }

    [Test]
    public async Task CleanupExpired_KeepsServerFilesAndRemovesStagedOnes()
    {
        (TvUploadStore store, string root, TestDbContextFactory dbFactory) = Build();
        string batch = Guid.NewGuid().ToString("N");
        TvUploadRecord staged = await store.StageAsync(
            Content("media"), "Movie.mkv", 5, batch, "movie", "movie");
        string serverFile = WriteServerFile(root, "manual/Movie.mkv");
        await store.RegisterServerFilesAsync(batch, ["manual/Movie.mkv"], "movie", "movie");

        await using (ArrkDbContext db = dbFactory.CreateDbContext())
        {
            foreach (TvUploadRecord row in db.Set<TvUploadRecord>().Where(record => record.BatchId == batch))
                row.UpdatedAt = DateTime.UtcNow.AddHours(-3);
            await db.SaveChangesAsync();
        }

        await store.CleanupExpiredAsync();

        await Assert.That(File.Exists(staged.StoredPath)).IsFalse();
        await Assert.That(File.Exists(serverFile)).IsTrue();
        List<TvUploadRecord> rows = await store.GetBatchAsync(batch);
        await Assert.That(rows.All(row => row.Status == TvUploadStatus.Removed)).IsTrue();
    }

    [Test]
    public async Task RemoveImportedFiles_OnlyDeletesServerFilesWhenAsked()
    {
        (TvUploadStore store, string root, _) = Build();
        string batch = Guid.NewGuid().ToString("N");
        TvUploadRecord staged = await store.StageAsync(
            Content("media"), "Movie.mkv", 5, batch, "movie", "movie");
        string serverFile = WriteServerFile(root, "manual/Movie.mkv");
        List<TvUploadRecord> serverRecords = await store.RegisterServerFilesAsync(
            batch, ["manual/Movie.mkv"], "movie", "movie");

        store.RemoveImportedFiles([staged, .. serverRecords], deleteServerFiles: false);
        await Assert.That(File.Exists(staged.StoredPath)).IsFalse();
        await Assert.That(File.Exists(serverFile)).IsTrue();

        store.RemoveImportedFiles(serverRecords, deleteServerFiles: true);
        await Assert.That(File.Exists(serverFile)).IsFalse();
    }

    [Test]
    public async Task SupportedFormats_AcceptCommonVideoAndSubtitleTypes()
    {
        await Assert.That(TvUploadFormats.IsVideo("movie.mkv")).IsTrue();
        await Assert.That(TvUploadFormats.IsVideo("episode.MP4")).IsTrue();
        await Assert.That(TvUploadFormats.IsSubtitle("movie.en.srt")).IsTrue();
        await Assert.That(TvUploadFormats.IsSupported("movie.exe")).IsFalse();
        await Assert.That(TvUploadFormats.Accept).Contains("mkv");
        await Assert.That(TvUploadFormats.Accept).Contains("srt");
    }
}
