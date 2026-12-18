using System.Collections.Concurrent;
using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public sealed class ShamCashSyncWorker(
    IPaymentsModule paymentsModule,
    ShamCashOptions options,
    IClock clock,
    ILogger<ShamCashSyncWorker> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, DateTime> _watermarks = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _lastTransactionsSyncUtc = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _lastStaleCheckUtc = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _lastHealthProbeUtc = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _lastDailyRunUtc = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.EnableBackgroundSync)
            return;

        var tickInterval = options.WorkerTickInterval > TimeSpan.Zero
            ? options.WorkerTickInterval
            : TimeSpan.FromMinutes(1);

        using var timer = new PeriodicTimer(tickInterval);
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
                logger.LogError(ex, "ShamCash sync worker pass failed; next pass will retry.");
            }
        }
    }

    public async Task RunPassAsync(CancellationToken cancellationToken)
    {
        var targetsResult = await paymentsModule.Send(new ListActiveShamCashSyncTargets(), cancellationToken);
        if (targetsResult.IsError)
        {
            logger.LogWarning("ShamCash sync worker could not list target accounts: {Errors}",
                string.Join("; ", targetsResult.Errors.Select(e => e.Description)));
            return;
        }

        var targets = targetsResult.Value;
        if (targets.Count == 0)
            return;

        var utcNow = PaymentTimestamps.NormalizeUtc(clock.Now);

        foreach (var accountId in targets)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            var dueTransactions = !_lastTransactionsSyncUtc.TryGetValue(accountId, out var lastTxSync)
                                  || utcNow - lastTxSync >= options.TransactionsSyncInterval;

            var dueStale = !_lastStaleCheckUtc.TryGetValue(accountId, out var lastStale)
                           || utcNow - lastStale >= options.StaleInvoiceCheckInterval;

            var dueHealth = !_lastHealthProbeUtc.TryGetValue(accountId, out var lastHealth)
                            || utcNow - lastHealth >= options.HealthProbeInterval;

            var dueDaily = !_lastDailyRunUtc.TryGetValue(accountId, out var lastDaily)
                           || utcNow - lastDaily >= options.DailyReconciliationInterval;

            if (dueDaily)
            {
                var ledgerRun = await paymentsModule.Send(
                    new RunProviderReconciliation(accountId, nameof(ReconciliationRunKind.LedgerVsProvider), "ShamCashSyncWorker"),
                    cancellationToken);
                if (!ledgerRun.IsError && ledgerRun.Value.All(r => r.Status == nameof(ReconciliationRunStatus.Completed)))
                {
                    _lastDailyRunUtc[accountId] = utcNow;
                    _lastTransactionsSyncUtc[accountId] = utcNow;
                    _lastStaleCheckUtc[accountId] = utcNow;
                    _lastHealthProbeUtc[accountId] = utcNow;
                }

                await paymentsModule.Send(
                    new RunProviderReconciliation(accountId, nameof(ReconciliationRunKind.ProviderHealth), "ShamCashSyncWorker"),
                    cancellationToken);
                continue;
            }

            if (!dueTransactions && !dueStale && !dueHealth)
                continue;

            _watermarks.TryGetValue(accountId, out var currentWatermark);
            var tickResult = await paymentsModule.Send(new ExecuteShamCashSyncTick(
                accountId,
                currentWatermark == default ? null : currentWatermark,
                SyncTransactions: dueTransactions,
                CheckStaleInvoices: dueStale,
                ProbeHealthAndBalances: dueHealth), cancellationToken);

            if (!tickResult.IsError && tickResult.Value is { } nextWatermark)
                _watermarks[accountId] = nextWatermark;

            if (dueTransactions)
                _lastTransactionsSyncUtc[accountId] = utcNow;
            if (dueStale)
                _lastStaleCheckUtc[accountId] = utcNow;
            if (dueHealth)
                _lastHealthProbeUtc[accountId] = utcNow;
        }
    }
}
