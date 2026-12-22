using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;

public sealed class StripeSyncWorker(
    IPaymentsModule paymentsModule,
    StripeOptions options,
    ILogger<StripeSyncWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim _runLock = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.EnableBackgroundSync)
            return;

        var interval = options.SyncInterval > TimeSpan.Zero
            ? options.SyncInterval
            : TimeSpan.FromMinutes(15);

        using var timer = new PeriodicTimer(interval);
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
                logger.LogError(ex, "Stripe sync worker pass failed; next pass will retry.");
            }
        }
    }

    public async Task RunPassAsync(CancellationToken cancellationToken)
    {
        if (!await _runLock.WaitAsync(0, cancellationToken))
        {
            logger.LogDebug("Skipping Stripe sync worker pass because a previous pass is still running.");
            return;
        }

        try
        {
            var targetsResult = await paymentsModule.Send(new ListActiveStripeSyncTargets(), cancellationToken);
            if (targetsResult.IsError)
            {
                logger.LogWarning("Stripe sync worker could not list target accounts: {Errors}",
                    string.Join("; ", targetsResult.Errors.Select(e => e.Description)));
                return;
            }

            var targets = targetsResult.Value;
            if (targets.Count == 0)
                return;

            foreach (var accountId in targets)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;

                var runResult = await paymentsModule.Send(
                    new RunProviderReconciliation(
                        accountId,
                        nameof(ReconciliationRunKind.LedgerVsProvider),
                        nameof(StripeSyncWorker)),
                    cancellationToken);

                if (runResult.IsError)
                {
                    logger.LogWarning(
                        "Stripe sync worker reconciliation failed for account {ProviderAccountId}: {Errors}",
                        accountId,
                        string.Join("; ", runResult.Errors.Select(e => e.Description)));
                }
            }
        }
        finally
        {
            _runLock.Release();
        }
    }
}
