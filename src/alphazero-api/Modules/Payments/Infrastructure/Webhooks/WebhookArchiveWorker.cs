using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Webhooks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Webhooks;

public sealed class WebhookArchiveWorker(
    IPaymentsModule paymentsModule,
    WebhookArchiveOptions options,
    ILogger<WebhookArchiveWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            logger.LogInformation("Webhook archive worker is disabled (Payments:Archive:Enabled=false).");
            return;
        }

        var interval = TimeSpan.FromMinutes(Math.Max(1, options.PollIntervalMinutes));
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var result = await paymentsModule.Send(new ArchiveEligibleWebhookPayloads(), stoppingToken);
                if (result.IsError)
                {
                    logger.LogError("Webhook archive pass failed: {Errors}",
                        string.Join("; ", result.Errors.Select(error => error.Description)));
                }
                else if (result.Value.ArchivedCount > 0 || result.Value.FailedCount > 0)
                {
                    logger.LogInformation(
                        "Webhook archive pass completed: scanned={Scanned}, archived={Archived}, failed={Failed}.",
                        result.Value.ScannedCount, result.Value.ArchivedCount, result.Value.FailedCount);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Webhook archive pass threw; the next pass will retry.");
            }
        }
    }
}
