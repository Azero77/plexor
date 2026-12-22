using System.Collections.Concurrent;
using System.Diagnostics;
using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Observability;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Reconciliation;

/// <summary>
/// Dark-safe, non-overlapping background scheduler for the 5 non-provider reconciliation checks.
/// Matches the StripeSyncWorker SemaphoreSlim(1,1) + PeriodicTimer pattern.
/// </summary>
public sealed class ReconciliationSchedulerWorker(
    IPaymentsModule paymentsModule,
    ReconciliationSchedulerOptions options,
    IClock clock,
    ILogger<ReconciliationSchedulerWorker> logger) : BackgroundService
{
    public static readonly IReadOnlyList<ReconciliationRunKind> ScheduledKinds =
    [
        ReconciliationRunKind.LedgerInternal,
        ReconciliationRunKind.MirrorVsCourses,
        ReconciliationRunKind.StaleSessions,
        ReconciliationRunKind.UnappliedReceipts,
        ReconciliationRunKind.NegativePayables
    ];

    private readonly SemaphoreSlim _runLock = new(1, 1);
    private readonly ConcurrentDictionary<ReconciliationRunKind, DateTime> _lastAttemptByKind = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
            return;

        var tickInterval = options.TickInterval > TimeSpan.Zero
            ? options.TickInterval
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
                logger.LogError(ex, "Reconciliation scheduler pass failed; next pass will retry.");
            }
        }
    }

    public async Task RunPassAsync(CancellationToken cancellationToken)
    {
        if (!await _runLock.WaitAsync(0, cancellationToken))
        {
            logger.LogDebug("Skipping reconciliation scheduler pass because a previous pass is still running.");
            return;
        }

        try
        {
            var utcNow = PaymentTimestamps.NormalizeUtc(clock.Now);
            var thresholds = new NonProviderReconciliationThresholds(
                StaleSessionSla: options.StaleSessionSla > TimeSpan.Zero
                    ? options.StaleSessionSla
                    : NonProviderReconciliationThresholds.Default.StaleSessionSla,
                StaleSessionMissingExternalIdGrace: options.StaleSessionMissingExternalIdGrace > TimeSpan.Zero
                    ? options.StaleSessionMissingExternalIdGrace
                    : NonProviderReconciliationThresholds.Default.StaleSessionMissingExternalIdGrace,
                UnappliedAgingThreshold: options.UnappliedAgingThreshold > TimeSpan.Zero
                    ? options.UnappliedAgingThreshold
                    : NonProviderReconciliationThresholds.Default.UnappliedAgingThreshold);

            foreach (var kind in ScheduledKinds)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;

                var interval = GetIntervalForKind(kind);
                if (interval <= TimeSpan.Zero)
                    continue;

                if (_lastAttemptByKind.TryGetValue(kind, out var lastAttempt)
                    && utcNow - lastAttempt < interval)
                {
                    continue;
                }

                _lastAttemptByKind[kind] = utcNow;

                var sw = Stopwatch.StartNew();
                var result = await paymentsModule.Send(
                    new RunNonProviderReconciliation(
                        kind,
                        nameof(ReconciliationSchedulerWorker),
                        ProviderAccountId: null,
                        thresholds),
                    cancellationToken);
                sw.Stop();

                PaymentsTelemetry.RecordReconciliationRun(
                    kind.ToString(),
                    "internal",
                    sw.Elapsed.TotalMilliseconds,
                    !result.IsError && !string.Equals(result.Value.Status, "Failed", StringComparison.OrdinalIgnoreCase),
                    PaymentTimestamps.NormalizeUtc(clock.Now),
                    interval);

                if (result.IsError)
                {
                    logger.LogWarning(
                        "Scheduled reconciliation {Kind} failed: {Errors}",
                        kind,
                        string.Join("; ", result.Errors.Select(e => e.Description)));
                }
                else if (result.Value.FindingsCount > 0 && kind == ReconciliationRunKind.NegativePayables)
                {
                    PaymentsTelemetry.RecordCriticalFinding("NegativePayable", "internal");
                }
            }
        }
        finally
        {
            _runLock.Release();
        }
    }

    public TimeSpan GetIntervalForKind(ReconciliationRunKind kind) => kind switch
    {
        ReconciliationRunKind.LedgerInternal => options.LedgerInternalInterval,
        ReconciliationRunKind.MirrorVsCourses => options.MirrorVsCoursesInterval,
        ReconciliationRunKind.StaleSessions => options.StaleSessionsInterval,
        ReconciliationRunKind.UnappliedReceipts => options.UnappliedReceiptsInterval,
        ReconciliationRunKind.NegativePayables => options.NegativePayablesInterval,
        _ => TimeSpan.Zero
    };
}
