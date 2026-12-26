using Hangfire;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Arrk.Core.Services;
using Arrk.Tvarr.Services;

namespace Arrk.Tvarr.Jobs;

/// <summary>
/// Runs the episode download ordering pass every minute. The pass is a converging reconciler: it
/// only sends priority changes, so an extra run is cheap and a failed one is simply retried next
/// minute. Ordering is skipped entirely while TV is disabled or unhealthy.
/// </summary>
public class EpisodeOrderJob(
    ServiceRegistry serviceRegistry,
    EpisodeOrderService episodeOrder,
    IOptionsMonitor<TvConfig> config,
    ILogger<EpisodeOrderJob> logger)
{
    public const string DefaultCron = "* * * * *";

    [JobDisplayName("Episode Download Order")]
    public async Task Execute(CancellationToken ct)
    {
        if (!config.CurrentValue.EpisodeOrder.Enabled)
            return;

        Service? tvService = serviceRegistry.Get(TvServiceDefinition.StaticKey);
        if (tvService?.State.IsHealthy != true)
            return;

        try
        {
            await episodeOrder.ApplyEpisodeOrderAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Episode download ordering failed");
        }
    }
}
