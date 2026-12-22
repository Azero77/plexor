using System.Diagnostics;
using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Modules.Payments.Application.Observability;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Analytics;

/// <summary>
/// Dark-safe background worker that refreshes ProductDailyPurchases using a sliding UTC-day window
/// plus catch-up watermark for any unprojected or newly posted Ledger entries.
/// Disabled by default via Payments:Analytics:RefreshWorkerEnabled.
/// </summary>
public sealed class ProductDailyPurchasesRefreshWorker(
    IPaymentsModule paymentsModule,
    AnalyticsOptions options,
    ILogger<ProductDailyPurchasesRefreshWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim _runLock = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.RefreshWorkerEnabled)
            return;

        using var timer = new PeriodicTimer(options.GetEffectiveRefreshInterval());
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RunPassAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "ProductDailyPurchases refresh pass failed; next pass will retry.");
            }
        }
    }

    public async Task RunPassAsync(CancellationToken cancellationToken)
    {
        if (!await _runLock.WaitAsync(0, cancellationToken))
        {
            logger.LogDebug("Skipping ProductDailyPurchases refresh pass because a previous pass is still running.");
            return;
        }

        try
        {
            var sw = Stopwatch.StartNew();
            var result = await paymentsModule.Send(new RebuildProductDailyPurchases(), cancellationToken);
            sw.Stop();
            PaymentsTelemetry.AnalyticsRebuildDurationMs.Record(sw.Elapsed.TotalMilliseconds);

            if (result.IsError)
            {
                PaymentsTelemetry.AnalyticsRebuildFailures.Add(1);
                logger.LogWarning(
                    "ProductDailyPurchases refresh pass returned errors: {Errors}",
                    string.Join("; ", result.Errors.Select(e => e.Description)));
            }
            else if (result.Value.SlicesRebuilt > 0)
            {
                logger.LogInformation(
                    "Refreshed {SlicesRebuilt} ProductDailyPurchases slices ({RowsWritten} rows) covering {MinDay}..{MaxDay}.",
                    result.Value.SlicesRebuilt,
                    result.Value.RowsWritten,
                    result.Value.MinDay,
                    result.Value.MaxDay);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PaymentsTelemetry.AnalyticsRebuildFailures.Add(1);
            throw;
        }
        finally
        {
            _runLock.Release();
        }
    }
}
