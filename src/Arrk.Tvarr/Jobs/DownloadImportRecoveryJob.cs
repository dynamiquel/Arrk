using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Arrk.Tvarr.Services;

namespace Arrk.Tvarr.Jobs;

/// <summary>
/// Runs the download import recovery monitor every minute so completed downloads the arrs refuse
/// to re-import (their download history already marks the torrent as imported) still land in the
/// library instead of seeding forever in the download folder.
/// </summary>
public class DownloadImportRecoveryJob(IServiceScopeFactory scopeFactory)
{
    public const string DefaultCron = "* * * * *";

    [JobDisplayName("Download Import Recovery")]
    public async Task Execute(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        DownloadImportRecoveryService recovery =
            scope.ServiceProvider.GetRequiredService<DownloadImportRecoveryService>();
        await recovery.PollAsync(ct);
    }
}
