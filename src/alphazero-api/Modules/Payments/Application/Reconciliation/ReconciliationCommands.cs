using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Reconciliation;

public sealed record RunProviderReconciliation(
    Guid? ProviderAccountId,
    string? Kind,
    string TriggeredBy) : ICommand<IReadOnlyList<ReconciliationRunDto>>;

public sealed class RunProviderReconciliationHandler(
    IReconciliationStore store,
    IProviderCapabilityRegistry capabilities,
    ISender sender)
    : IRequestHandler<RunProviderReconciliation, ErrorOr<IReadOnlyList<ReconciliationRunDto>>>
{
    public async Task<ErrorOr<IReadOnlyList<ReconciliationRunDto>>> Handle(
        RunProviderReconciliation request,
        CancellationToken cancellationToken)
    {
        var kind = ReconciliationRunKind.LedgerVsProvider;
        if (!string.IsNullOrWhiteSpace(request.Kind)
            && !Enum.TryParse(request.Kind.Trim(), ignoreCase: true, out kind))
        {
            return Error.Validation("Reconciliation.Kind", "Unsupported reconciliation run kind.");
        }

        if (NonProviderReconciliationEvaluator.IsNonProviderKind(kind))
        {
            var runResult = await sender.Send(
                new RunNonProviderReconciliation(kind, request.TriggeredBy, request.ProviderAccountId),
                cancellationToken);
            if (runResult.IsError)
                return runResult.Errors;
            return new[] { runResult.Value };
        }

        var targets = await store.ListActiveOrDegradedAccountsAsync(
            providerName: null,
            request.ProviderAccountId,
            cancellationToken);

        if (request.ProviderAccountId is { } requestedId && targets.Count == 0)
        {
            return Error.NotFound(
                "ProviderAccount.NotFound",
                $"No Active or Degraded Provider Account '{requestedId}' was found for reconciliation.");
        }

        var runs = new List<ReconciliationRunDto>(targets.Count);
        foreach (var target in targets)
        {
            var providerName = ProviderName.Create(target.ProviderName);
            if (providerName.IsError)
                continue;

            var reconciler = capabilities.ResolveReconciler(providerName.Value);
            if (reconciler.IsError)
            {
                if (request.ProviderAccountId.HasValue)
                    return reconciler.Errors;
                continue;
            }

            var runId = Guid.CreateVersion7();
            var started = await sender.Send(
                new StartReconciliationRun(runId, target.ProviderAccountId, kind, request.TriggeredBy),
                cancellationToken);
            if (started.IsError)
                return started.Errors;
            var runStartedAtUtc = started.Value;

            var outcome = await reconciler.Value.ReconcileAsync(
                target.ProviderAccountId,
                kind,
                cancellationToken);

            if (outcome.IsError)
            {
                var failureFindings = new[]
                {
                    new NewReconciliationFinding(
                        ReconciliationFindingSeverity.Critical,
                        "ReconciliationExecutionFailed",
                        target.ProviderAccountId,
                        string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Description}")))
                };

                var failedRun = await sender.Send(
                    new FinishReconciliationRun(
                        runId,
                        ReconciliationRunStatus.Failed,
                        null,
                        failureFindings),
                    cancellationToken);

                if (failedRun.IsError)
                    return failedRun.Errors;

                runs.Add(failedRun.Value);
                continue;
            }

            var result = outcome.Value;
            var findings = new List<NewReconciliationFinding>(result.Findings);
            var status = result.Status;
            var appliedCount = 0;
            var duplicateCount = 0;
            var capturedPayments = 0;
            var unappliedPayments = 0;
            var expiredSessions = 0;
            var applySucceeded = result.DiscoveredActions.Count == 0;
            IReadOnlyList<string>? appliedDisputeIds = null;

            if (result.DiscoveredActions.Count > 0)
            {
                var applyResult = await sender.Send(
                    new ApplyNormalizedProviderActions(result.DiscoveredActions),
                    cancellationToken);
                if (applyResult.IsError)
                {
                    status = ReconciliationRunStatus.Failed;
                    findings.Add(new NewReconciliationFinding(
                        ReconciliationFindingSeverity.Warning,
                        "TransactionIngestionFailed",
                        target.ProviderAccountId,
                        string.Join("; ", applyResult.Errors.Select(e => $"{e.Code}: {e.Description}"))));
                }
                else
                {
                    applySucceeded = true;
                    appliedCount = applyResult.Value.AppliedCount;
                    duplicateCount = applyResult.Value.DuplicateCount;
                    capturedPayments = result.DiscoveredActions.Count(a => a is NormalizedWebhookAction.ExactCapture);
                    unappliedPayments = result.DiscoveredActions.Count(a => a is NormalizedWebhookAction.UnappliedReceipt);
                    appliedDisputeIds = result.DiscoveredActions
                        .Select(a => a switch
                        {
                            NormalizedWebhookAction.DisputeOpened d => d.ExternalDisputeId,
                            NormalizedWebhookAction.DisputeFundsWithdrawn d => d.ExternalDisputeId,
                            NormalizedWebhookAction.DisputeFundsReinstated d => d.ExternalDisputeId,
                            NormalizedWebhookAction.DisputeClosed d => d.ExternalDisputeId,
                            _ => null
                        })
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Distinct(StringComparer.Ordinal)
                        .Cast<string>()
                        .ToArray();
                }
            }

            foreach (var sessionId in result.StaleExpiredSessionIds)
            {
                var expireResult = await sender.Send(new ExpireCheckoutSession(sessionId), cancellationToken);
                if (expireResult.IsError)
                {
                    findings.Add(new NewReconciliationFinding(
                        ReconciliationFindingSeverity.Warning,
                        "StaleSessionExpireFailed",
                        sessionId,
                        string.Join("; ", expireResult.Errors.Select(e => e.Description))));
                }
                else
                {
                    expiredSessions++;
                }
            }

            if (result.ObservedBalances is { } observedBalances)
            {
                var ledgerBalances = await store.GetLedgerProviderAssetBalancesAsync(
                    target.ProviderAccountId,
                    cancellationToken);
                findings.AddRange(ReconciliationBalanceDriftHelper.Evaluate(
                    target.ProviderAccountId,
                    target.ProviderName,
                    ledgerBalances,
                    observedBalances));
            }

            var hasCritical = findings.Any(f => f.Severity == ReconciliationFindingSeverity.Critical);
            var accountHealthy = result.AccountHealthy && !hasCritical;

            var countsJson = kind == ReconciliationRunKind.ProviderHealth
                ? JsonSerializer.Serialize(new
                {
                    accountHealthy,
                    findingsCount = findings.Count
                })
                : BuildLedgerCountsJson(
                    status,
                    result.SyncedUntilUtc,
                    result.TransactionsChecked,
                    appliedCount,
                    duplicateCount,
                    result.StaleInvoicesChecked,
                    expiredSessions,
                    capturedPayments,
                    unappliedPayments,
                    result.BalancesChecked,
                    findings.Count);

            var shouldEscalateStaleDisputes =
                kind == ReconciliationRunKind.LedgerVsProvider
                && status == ReconciliationRunStatus.Completed
                && result.SyncedUntilUtc.HasValue
                && applySucceeded;

            var completedRun = await sender.Send(
                new FinishReconciliationRun(
                    runId,
                    status,
                    countsJson,
                    findings,
                    target.ProviderAccountId,
                    appliedDisputeIds,
                    shouldEscalateStaleDisputes ? runStartedAtUtc : null),
                cancellationToken);
            if (completedRun.IsError)
                return completedRun.Errors;

            if (hasCritical || result.HealthAction == ProviderAccountHealthAction.AutoDegrade)
            {
                await sender.Send(new AutoDegradeProviderAccount(
                    target.ProviderAccountId,
                    [],
                    kind,
                    request.TriggeredBy), cancellationToken);
            }
            else if (result.HealthAction == ProviderAccountHealthAction.TryRecover && status == ReconciliationRunStatus.Completed)
            {
                await sender.Send(new TryRecoverProviderAccount(target.ProviderAccountId), cancellationToken);
            }

            runs.Add(completedRun.Value);
        }

        return runs;
    }

    private static string BuildLedgerCountsJson(
        ReconciliationRunStatus status,
        DateTime? syncedUntilUtc,
        int transactionsChecked,
        int appliedCount,
        int duplicateCount,
        int staleInvoicesChecked,
        int expiredSessions,
        int capturedPayments,
        int unappliedPayments,
        bool balancesChecked,
        int findingsCount)
    {
        if (status == ReconciliationRunStatus.Completed && syncedUntilUtc is { } syncedUntil)
        {
            return JsonSerializer.Serialize(new
            {
                syncedUntil = syncedUntil.ToString("O"),
                transactionsChecked,
                appliedCount,
                duplicateCount,
                staleInvoicesChecked,
                expiredSessions,
                capturedPayments,
                unappliedPayments,
                balancesChecked,
                findingsCount
            });
        }

        return JsonSerializer.Serialize(new
        {
            upstreamFailed = true,
            transactionsChecked,
            appliedCount,
            duplicateCount,
            staleInvoicesChecked,
            expiredSessions,
            capturedPayments,
            unappliedPayments,
            balancesChecked,
            findingsCount
        });
    }
}

internal sealed record StartReconciliationRun(
    Guid RunId,
    Guid? ProviderAccountId,
    ReconciliationRunKind Kind,
    string TriggeredBy) : ICommand<DateTime>, ITransactionalCommand;

internal sealed class StartReconciliationRunHandler(IReconciliationStore store, IClock clock)
    : IRequestHandler<StartReconciliationRun, ErrorOr<DateTime>>
{
    public async Task<ErrorOr<DateTime>> Handle(StartReconciliationRun request, CancellationToken cancellationToken)
    {
        var startedAt = AlphaZero.Modules.Payments.Domain.PaymentTimestamps.NormalizeUtc(clock.Now);
        await store.CreateRunAsync(
            request.RunId,
            request.ProviderAccountId,
            request.Kind,
            startedAt,
            request.TriggeredBy,
            cancellationToken);
        return startedAt;
    }
}

internal sealed record FinishReconciliationRun(
    Guid RunId,
    ReconciliationRunStatus Status,
    string? CountsJson,
    IReadOnlyList<NewReconciliationFinding> Findings,
    Guid? ProviderAccountId = null,
    IReadOnlyList<string>? AppliedDisputeIds = null,
    DateTime? EscalateStaleUnappliedDisputesBeforeUtc = null) : ICommand<ReconciliationRunDto>, ITransactionalCommand;

internal sealed class FinishReconciliationRunHandler(IReconciliationStore store, IClock clock)
    : IRequestHandler<FinishReconciliationRun, ErrorOr<ReconciliationRunDto>>
{
    public async Task<ErrorOr<ReconciliationRunDto>> Handle(
        FinishReconciliationRun request,
        CancellationToken cancellationToken)
    {
        var now = clock.Now;
        if (request.Findings.Count > 0)
            await store.AddFindingsAsync(request.RunId, request.Findings, cancellationToken);

        if (request.ProviderAccountId is { } accountId)
        {
            if (request.AppliedDisputeIds is { Count: > 0 })
            {
                await store.AutoResolveUnappliedCaptureDisputeFindingsAsync(
                    accountId,
                    request.AppliedDisputeIds,
                    now,
                    cancellationToken);
            }

            if (request.EscalateStaleUnappliedDisputesBeforeUtc is { } cycleStartedAtUtc)
            {
                await store.EscalateStaleUnappliedCaptureDisputeFindingsAsync(
                    accountId,
                    request.RunId,
                    cycleStartedAtUtc,
                    now,
                    cancellationToken);
            }
        }

        await store.CompleteRunAsync(
            request.RunId,
            request.Status,
            now,
            request.CountsJson,
            cancellationToken);

        var dto = await store.GetRunAsync(request.RunId, cancellationToken);
        return dto is not null
            ? dto
            : Error.NotFound("ReconciliationRun.NotFound", "Reconciliation run was not found after completion.");
    }
}

public sealed record ResolveReconciliationFinding(
    Guid FindingId,
    Guid ResolvedByUserId) : ICommand<ReconciliationFindingDto>, ITransactionalCommand;

public sealed class ResolveReconciliationFindingHandler(IReconciliationStore store, IClock clock)
    : IRequestHandler<ResolveReconciliationFinding, ErrorOr<ReconciliationFindingDto>>
{
    public async Task<ErrorOr<ReconciliationFindingDto>> Handle(
        ResolveReconciliationFinding request,
        CancellationToken cancellationToken)
    {
        var resolved = await store.ResolveFindingAsync(
            request.FindingId,
            request.ResolvedByUserId,
            clock.Now,
            cancellationToken);

        if (resolved is null)
            return Error.NotFound("ReconciliationFinding.NotFound", "Reconciliation finding was not found.");

        return resolved;
    }
}

public sealed record RecordReconciliationAnomaly(
    Guid ProviderAccountId,
    ReconciliationRunKind Kind,
    string TriggeredBy,
    IReadOnlyList<NewReconciliationFinding> Findings) : ICommand<Guid>, ITransactionalCommand;

public sealed class RecordReconciliationAnomalyHandler(IReconciliationStore store, IClock clock)
    : IRequestHandler<RecordReconciliationAnomaly, ErrorOr<Guid>>
{
    public async Task<ErrorOr<Guid>> Handle(RecordReconciliationAnomaly request, CancellationToken cancellationToken)
    {
        if (request.Findings.Count == 0)
            return Guid.Empty;

        return await store.RecordAnomalyRunAsync(
            request.ProviderAccountId,
            request.Kind,
            request.TriggeredBy,
            request.Findings,
            clock.Now,
            cancellationToken);
    }
}

public sealed record AutoDegradeProviderAccount(
    Guid ProviderAccountId,
    IReadOnlyList<NewReconciliationFinding> Findings,
    ReconciliationRunKind RunKind = ReconciliationRunKind.ProviderHealth,
    string TriggeredBy = "ProviderHealthProbe") : ICommand<ProviderAccountStatus>, ITransactionalCommand;

public sealed class AutoDegradeProviderAccountHandler(
    IPaymentConfigurationRepository configRepository,
    IReconciliationStore reconciliationStore,
    IClock clock)
    : IRequestHandler<AutoDegradeProviderAccount, ErrorOr<ProviderAccountStatus>>
{
    public async Task<ErrorOr<ProviderAccountStatus>> Handle(
        AutoDegradeProviderAccount request,
        CancellationToken cancellationToken)
    {
        var configuration = await configRepository.GetProviderConfigurationAsync(
            request.ProviderAccountId, cancellationToken);
        if (configuration is null)
            return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        if (request.Findings.Count > 0)
        {
            await reconciliationStore.RecordAnomalyRunAsync(
                request.ProviderAccountId,
                request.RunKind,
                request.TriggeredBy,
                request.Findings,
                clock.Now,
                cancellationToken);
        }

        if (configuration.Status == ProviderAccountStatus.Disabled)
            return ProviderAccountStatus.Disabled;

        if (configuration.Status == ProviderAccountStatus.Active)
        {
            var degraded = configuration.SetAccountStatus(ProviderAccountStatus.Degraded, clock.Now);
            if (degraded.IsError)
                return degraded.Errors;

            await configRepository.UpdateProviderConfigurationAsync(configuration, cancellationToken);
        }

        return configuration.Status;
    }
}

public sealed record TryRecoverProviderAccount(Guid ProviderAccountId)
    : ICommand<ProviderAccountStatus>, ITransactionalCommand;

public sealed class TryRecoverProviderAccountHandler(
    IPaymentConfigurationRepository configRepository,
    IReconciliationStore reconciliationStore,
    IClock clock)
    : IRequestHandler<TryRecoverProviderAccount, ErrorOr<ProviderAccountStatus>>
{
    public async Task<ErrorOr<ProviderAccountStatus>> Handle(
        TryRecoverProviderAccount request,
        CancellationToken cancellationToken)
    {
        var configuration = await configRepository.GetProviderConfigurationAsync(
            request.ProviderAccountId, cancellationToken);
        if (configuration is null)
            return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        if (configuration.Status == ProviderAccountStatus.Disabled)
            return ProviderAccountStatus.Disabled;

        if (configuration.Status != ProviderAccountStatus.Degraded)
            return configuration.Status;

        var hasUnresolvedCritical = await reconciliationStore.HasUnresolvedCriticalHealthOrDriftFindingsAsync(
            request.ProviderAccountId, cancellationToken);
        if (hasUnresolvedCritical)
            return ProviderAccountStatus.Degraded;

        var activated = configuration.SetAccountStatus(
            ProviderAccountStatus.Active,
            clock.Now,
            hasUnresolvedCriticalHealthOrDriftFindings: false);
        if (activated.IsError)
            return activated.Errors;

        await configRepository.UpdateProviderConfigurationAsync(configuration, cancellationToken);
        return configuration.Status;
    }
}

public sealed record ProviderSyncTickOutcome(
    DateTime? SyncedUntilUtc,
    IReadOnlyList<NormalizedWebhookAction> DiscoveredActions,
    IReadOnlyList<Guid> StaleExpiredSessionIds,
    IReadOnlyList<NewReconciliationFinding> Findings,
    IReadOnlyList<ObservedProviderBalance>? ObservedBalances,
    ProviderAccountHealthAction HealthAction,
    ReconciliationRunKind AnomalyRunKind,
    bool RateLimited);

public interface IProviderSyncRunner
{
    string ProviderName { get; }
    Task<ErrorOr<ProviderSyncTickOutcome>> ExecuteSyncTickAsync(
        Guid providerAccountId,
        DateTime? inMemoryWatermarkUtc,
        bool syncTransactions,
        bool checkStaleInvoices,
        bool probeHealthAndBalances,
        CancellationToken cancellationToken);
}

public sealed record ExecuteShamCashSyncTick(
    Guid ProviderAccountId,
    DateTime? TransactionsWatermarkUtc,
    bool SyncTransactions,
    bool CheckStaleInvoices,
    bool ProbeHealthAndBalances) : ICommand<DateTime?>;

public sealed class ExecuteShamCashSyncTickHandler(
    IEnumerable<IProviderSyncRunner> runners,
    IReconciliationStore store,
    ISender sender)
    : IRequestHandler<ExecuteShamCashSyncTick, ErrorOr<DateTime?>>
{
    public async Task<ErrorOr<DateTime?>> Handle(
        ExecuteShamCashSyncTick request,
        CancellationToken cancellationToken)
    {
        var runner = runners.FirstOrDefault(r => string.Equals(r.ProviderName, "sham-cash", StringComparison.Ordinal));
        if (runner is null)
            return Error.NotFound("Payments.ProviderCapabilityUnavailable", "ShamCash sync runner is not registered.");

        var tickResult = await runner.ExecuteSyncTickAsync(
            request.ProviderAccountId,
            request.TransactionsWatermarkUtc,
            request.SyncTransactions,
            request.CheckStaleInvoices,
            request.ProbeHealthAndBalances,
            cancellationToken);

        if (tickResult.IsError)
            return tickResult.Errors;

        var tick = tickResult.Value;
        var findings = new List<NewReconciliationFinding>(tick.Findings);

        if (tick.DiscoveredActions.Count > 0)
        {
            var applyResult = await sender.Send(
                new ApplyNormalizedProviderActions(tick.DiscoveredActions),
                cancellationToken);
            if (applyResult.IsError)
            {
                findings.Add(new NewReconciliationFinding(
                    ReconciliationFindingSeverity.Warning,
                    "TransactionIngestionFailed",
                    request.ProviderAccountId,
                    string.Join("; ", applyResult.Errors.Select(e => $"{e.Code}: {e.Description}"))));
            }
        }

        foreach (var sessionId in tick.StaleExpiredSessionIds)
        {
            var expireResult = await sender.Send(new ExpireCheckoutSession(sessionId), cancellationToken);
            if (expireResult.IsError)
            {
                findings.Add(new NewReconciliationFinding(
                    ReconciliationFindingSeverity.Warning,
                    "StaleSessionExpireFailed",
                    sessionId,
                    string.Join("; ", expireResult.Errors.Select(e => e.Description))));
            }
        }

        if (tick.ObservedBalances is { } observedBalances)
        {
            var ledgerBalances = await store.GetLedgerProviderAssetBalancesAsync(
                request.ProviderAccountId,
                cancellationToken);
            findings.AddRange(ReconciliationBalanceDriftHelper.Evaluate(
                request.ProviderAccountId,
                "sham-cash",
                ledgerBalances,
                observedBalances));
        }

        var hasCritical = findings.Any(f => f.Severity == ReconciliationFindingSeverity.Critical);
        if (hasCritical)
        {
            await sender.Send(new AutoDegradeProviderAccount(
                request.ProviderAccountId,
                findings,
                tick.AnomalyRunKind,
                "ShamCashSyncWorker"), cancellationToken);
        }
        else if (findings.Count > 0)
        {
            await sender.Send(new RecordReconciliationAnomaly(
                request.ProviderAccountId,
                tick.AnomalyRunKind,
                "ShamCashSyncWorker",
                findings), cancellationToken);
        }
        else if (!tick.RateLimited && tick.HealthAction == ProviderAccountHealthAction.TryRecover)
        {
            await sender.Send(new TryRecoverProviderAccount(request.ProviderAccountId), cancellationToken);
        }

        return tick.SyncedUntilUtc ?? request.TransactionsWatermarkUtc;
    }
}

public static class ReconciliationBalanceDriftHelper
{
    public static IReadOnlyList<NewReconciliationFinding> Evaluate(
        Guid providerAccountId,
        string providerName,
        IReadOnlyDictionary<string, decimal> ledgerBalances,
        IReadOnlyList<ObservedProviderBalance> observedBalances)
    {
        var providerItems = observedBalances
            .Where(b => !string.IsNullOrWhiteSpace(b.Currency))
            .GroupBy(b => b.Currency.ToUpperInvariant(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var currencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in ledgerBalances.Keys)
            currencies.Add(c.ToUpperInvariant());
        foreach (var c in providerItems.Keys)
            currencies.Add(c.ToUpperInvariant());

        var findings = new List<NewReconciliationFinding>();
        var isShamCash = string.Equals(providerName, "sham-cash", StringComparison.OrdinalIgnoreCase);
        foreach (var currency in currencies)
        {
            var ledgerBalance = ledgerBalances.TryGetValue(currency, out var lb) ? lb : 0m;
            var hasProviderItem = providerItems.TryGetValue(currency, out var item);
            var available = hasProviderItem ? item!.Available : 0m;
            var blocked = hasProviderItem ? item!.Blocked : 0m;
            var inTransitOutbound = hasProviderItem ? item!.InTransitOutbound : 0m;

            if (isShamCash)
            {
                var drift = ShamCashHealthEvaluator.EvaluateBalanceDrift(
                    currency,
                    ledgerBalance,
                    available,
                    blocked);
                if (drift is not null)
                {
                    findings.Add(new NewReconciliationFinding(
                        drift.Severity,
                        drift.Kind,
                        providerAccountId,
                        drift.Detail));
                }
            }
            else
            {
                var expectedProviderBalance = ledgerBalance - inTransitOutbound;
                var providerTotal = available + blocked;
                if (expectedProviderBalance != providerTotal)
                {
                    var delta = providerTotal - expectedProviderBalance;
                    findings.Add(new NewReconciliationFinding(
                        ReconciliationFindingSeverity.Critical,
                        "BalanceDrift",
                        providerAccountId,
                        $"Provider balance drift for {currency}: expected ProviderAsset({ledgerBalance}) - in_transit_payouts({inTransitOutbound}) = {expectedProviderBalance}, observed Provider(available={available}, pending={blocked}, total={providerTotal}, delta={delta})."));
                }
            }
        }

        return findings;
    }
}

public sealed record ListActiveShamCashSyncTargets() : IQuery<IReadOnlyList<Guid>>;

public sealed class ListActiveShamCashSyncTargetsHandler(IReconciliationStore store)
    : IRequestHandler<ListActiveShamCashSyncTargets, ErrorOr<IReadOnlyList<Guid>>>
{
    public async Task<ErrorOr<IReadOnlyList<Guid>>> Handle(
        ListActiveShamCashSyncTargets request,
        CancellationToken cancellationToken)
    {
        var targets = await store.ListActiveOrDegradedAccountsAsync("sham-cash", null, cancellationToken);
        return targets.Select(t => t.ProviderAccountId).ToArray();
    }
}

public sealed record ListActiveStripeSyncTargets() : IQuery<IReadOnlyList<Guid>>;

public sealed class ListActiveStripeSyncTargetsHandler(IReconciliationStore store)
    : IRequestHandler<ListActiveStripeSyncTargets, ErrorOr<IReadOnlyList<Guid>>>
{
    public async Task<ErrorOr<IReadOnlyList<Guid>>> Handle(
        ListActiveStripeSyncTargets request,
        CancellationToken cancellationToken)
    {
        var targets = await store.ListActiveOrDegradedAccountsAsync("stripe", null, cancellationToken);
        return targets.Select(t => t.ProviderAccountId).ToArray();
    }
}
