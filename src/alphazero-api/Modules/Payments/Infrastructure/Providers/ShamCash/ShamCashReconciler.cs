using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Domain;
using ErrorOr;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public sealed class ShamCashReconciler(
    ShamCashApiClient apiClient,
    ShamCashEventNormalizer normalizer,
    IShamCashSessionLookup sessionLookup,
    IReconciliationStore reconciliationStore,
    ShamCashOptions options,
    IClock clock,
    ILogger<ShamCashReconciler> logger) : IProviderReconciler, IProviderSyncRunner
{
    public string ProviderName => "sham-cash";

    public async Task<ErrorOr<ProviderSyncTickOutcome>> ExecuteSyncTickAsync(
        Guid providerAccountId,
        DateTime? inMemoryWatermarkUtc,
        bool syncTransactions,
        bool checkStaleInvoices,
        bool probeHealthAndBalances,
        CancellationToken cancellationToken)
    {
        var account = await ResolveActiveOrDegradedAccountAsync(providerAccountId, cancellationToken);
        if (account is null)
        {
            return new ProviderSyncTickOutcome(
                inMemoryWatermarkUtc,
                [],
                [],
                [],
                null,
                ProviderAccountHealthAction.None,
                ReconciliationRunKind.ProviderHealth,
                RateLimited: false);
        }

        var utcNow = PaymentTimestamps.NormalizeUtc(clock.Now);
        var findings = new List<NewReconciliationFinding>();
        var discoveredActions = new List<NormalizedWebhookAction>();
        var staleExpiredSessionIds = new List<Guid>();
        DateTime? updatedWatermark = inMemoryWatermarkUtc;
        IReadOnlyList<ObservedProviderBalance>? observedBalances = null;
        var upstreamFailed = false;
        var rateLimited = false;
        var anomalyKind = ReconciliationRunKind.ProviderHealth;

        if (syncTransactions)
        {
            var watermark = inMemoryWatermarkUtc ?? await reconciliationStore.GetLastSyncedUntilAsync(providerAccountId, cancellationToken);
            var startAtUtc = ShamCashHealthEvaluator.ComputeTransactionsStartAtUtc(
                watermark,
                maxOccurredAtUtc: null,
                utcNow,
                options.TransactionsOverlapWindow,
                options.InitialTransactionsLookback);

            var txSync = await FetchTransactionsAsync(account, startAtUtc, utcNow, cancellationToken);
            findings.AddRange(txSync.Findings);
            discoveredActions.AddRange(txSync.DiscoveredActions);
            upstreamFailed |= txSync.UpstreamFailed;
            rateLimited |= txSync.RateLimited;

            if (!txSync.UpstreamFailed && txSync.SyncedUntilUtc is { } nextWatermark)
                updatedWatermark = nextWatermark;

            if (txSync.Findings.Count > 0)
                anomalyKind = ReconciliationRunKind.LedgerVsProvider;
        }

        if (checkStaleInvoices)
        {
            var stale = await CheckStalePendingInvoicesAsync(account, utcNow, cancellationToken);
            findings.AddRange(stale.Findings);
            discoveredActions.AddRange(stale.DiscoveredActions);
            staleExpiredSessionIds.AddRange(stale.StaleExpiredSessionIds);
            upstreamFailed |= stale.UpstreamFailed;
            rateLimited |= stale.RateLimited;

            if (stale.Findings.Count > 0)
                anomalyKind = ReconciliationRunKind.StaleSessions;
        }

        if (probeHealthAndBalances)
        {
            var probe = await ProbeHealthAndBalancesAsync(account, checkBalances: true, utcNow, cancellationToken);
            findings.AddRange(probe.Findings);
            observedBalances = probe.ObservedBalances;
            upstreamFailed |= probe.UpstreamFailed;
            rateLimited |= probe.RateLimited;

            if (probe.Findings.Count > 0)
                anomalyKind = ReconciliationRunKind.LedgerVsProvider;
        }

        var healthAction = ResolveHealthAction(account.Status, findings, upstreamFailed);

        return new ProviderSyncTickOutcome(
            updatedWatermark,
            discoveredActions,
            staleExpiredSessionIds,
            findings,
            observedBalances,
            healthAction,
            anomalyKind,
            rateLimited);
    }

    public async Task<ErrorOr<ProviderReconciliationOutcome>> ReconcileAsync(
        Guid providerAccountId,
        ReconciliationRunKind kind,
        CancellationToken cancellationToken)
    {
        var accounts = await sessionLookup.GetShamCashAccountsAsync(cancellationToken);
        var account = accounts.SingleOrDefault(a => a.ProviderAccountId == providerAccountId);
        if (account is null)
        {
            return Error.NotFound(
                "ProviderAccount.NotFound",
                $"ShamCash Provider Account '{providerAccountId}' was not found.");
        }

        if (account.Status == ProviderAccountStatus.Disabled)
        {
            return Error.Conflict(
                "ProviderAccount.Disabled",
                $"ShamCash Provider Account '{providerAccountId}' is Disabled.");
        }

        var utcNow = PaymentTimestamps.NormalizeUtc(clock.Now);

        if (kind == ReconciliationRunKind.ProviderHealth)
        {
            var probe = await ProbeHealthAndBalancesAsync(account, checkBalances: false, utcNow, cancellationToken);
            var status = probe.UpstreamFailed ? ReconciliationRunStatus.Failed : ReconciliationRunStatus.Completed;
            var healthAction = ResolveHealthAction(account.Status, probe.Findings, probe.UpstreamFailed);

            return new ProviderReconciliationOutcome(
                status,
                probe.Findings,
                [],
                [],
                healthAction,
                SyncedUntilUtc: null,
                ObservedBalances: null,
                TransactionsChecked: 0,
                StaleInvoicesChecked: 0,
                AccountHealthy: probe.AccountHealthy,
                BalancesChecked: false,
                RateLimited: probe.RateLimited);
        }

        var lastSyncedUntil = await reconciliationStore.GetLastSyncedUntilAsync(providerAccountId, cancellationToken);
        var startAtUtc = ShamCashHealthEvaluator.ComputeTransactionsStartAtUtc(
            lastSyncedUntil,
            maxOccurredAtUtc: null,
            utcNow,
            options.TransactionsOverlapWindow,
            options.InitialTransactionsLookback);

        var txSync = await FetchTransactionsAsync(account, startAtUtc, utcNow, cancellationToken);
        var staleCheck = await CheckStalePendingInvoicesAsync(account, utcNow, cancellationToken);
        var healthAndBalance = await ProbeHealthAndBalancesAsync(account, checkBalances: true, utcNow, cancellationToken);

        var findings = new List<NewReconciliationFinding>(
            txSync.Findings.Count + staleCheck.Findings.Count + healthAndBalance.Findings.Count);
        findings.AddRange(txSync.Findings);
        findings.AddRange(staleCheck.Findings);
        findings.AddRange(healthAndBalance.Findings);

        var discoveredActions = new List<NormalizedWebhookAction>(
            txSync.DiscoveredActions.Count + staleCheck.DiscoveredActions.Count);
        discoveredActions.AddRange(txSync.DiscoveredActions);
        discoveredActions.AddRange(staleCheck.DiscoveredActions);

        var upstreamFailed = txSync.UpstreamFailed || staleCheck.UpstreamFailed || healthAndBalance.UpstreamFailed;
        var rateLimited = txSync.RateLimited || staleCheck.RateLimited || healthAndBalance.RateLimited;
        var runStatus = upstreamFailed ? ReconciliationRunStatus.Failed : ReconciliationRunStatus.Completed;
        var syncedUntilUtc = upstreamFailed ? (DateTime?)null : txSync.SyncedUntilUtc;
        var runHealthAction = ResolveHealthAction(account.Status, findings, upstreamFailed);

        return new ProviderReconciliationOutcome(
            runStatus,
            findings,
            discoveredActions,
            staleCheck.StaleExpiredSessionIds,
            runHealthAction,
            syncedUntilUtc,
            healthAndBalance.ObservedBalances,
            txSync.TransactionsChecked,
            staleCheck.CheckedCount,
            healthAndBalance.AccountHealthy,
            healthAndBalance.BalancesChecked,
            rateLimited);
    }

    private async Task<ShamCashAccountSnapshot?> ResolveActiveOrDegradedAccountAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken)
    {
        var accounts = await sessionLookup.GetShamCashAccountsAsync(cancellationToken);
        var account = accounts.SingleOrDefault(a => a.ProviderAccountId == providerAccountId);
        return account is not null && account.Status != ProviderAccountStatus.Disabled
            ? account
            : null;
    }

    private async Task<TransactionsFetchResult> FetchTransactionsAsync(
        ShamCashAccountSnapshot account,
        DateTime startAtUtc,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        var findings = new List<NewReconciliationFinding>();
        var actions = new List<NormalizedWebhookAction>();

        var txResult = await apiClient.GetTransactionsAsync(
            account.CredentialSecretName,
            account.ExternalAccountId,
            PaymentTimestamps.NormalizeUtc(startAtUtc),
            endAtUtc: null,
            coinId: null,
            limit: options.TransactionsPageLimit,
            cancellationToken);

        if (txResult.IsError)
        {
            var err = txResult.FirstError;
            var isRateLimited = err.Code == ShamCashErrorCodes.RateLimited;
            if (isRateLimited)
            {
                logger.LogInformation(
                    "ShamCash /transactions sync deferred due to rate limit/cooldown for account {ExternalAccountId}.",
                    account.ExternalAccountId);
            }

            findings.Add(MapUpstreamErrorFinding(account.ProviderAccountId, "TransactionsSyncFailed", err));
            return new TransactionsFetchResult(null, 0, actions, findings, UpstreamFailed: true, RateLimited: isRateLimited);
        }

        var transactions = txResult.Value.Transactions;
        DateTime? maxOccurredAt = null;
        var upstreamFailed = false;
        var rateLimited = false;

        foreach (var tx in transactions)
        {
            var occurredAtUtc = PaymentTimestamps.NormalizeUtc(tx.OccurredAt);
            if (maxOccurredAt is null || occurredAtUtc > maxOccurredAt.Value)
                maxOccurredAt = occurredAtUtc;

            var webhookTx = new ShamCashWebhookTransactionDto
            {
                TransactionId = tx.TransactionId,
                Direction = "incoming",
                Amount = tx.Amount,
                Currency = tx.Currency.Code,
                PaymentNote = tx.Note,
                PeerAddress = tx.SenderAddress,
                OccurredAt = tx.OccurredAt
            };

            var normalized = await normalizer.NormalizeIncomingTransactionAsync(
                account, webhookTx, utcNow, cancellationToken);
            if (normalized.IsError)
            {
                var normErr = normalized.FirstError;
                if (normErr.Code == ShamCashErrorCodes.RateLimited)
                {
                    rateLimited = true;
                    upstreamFailed = true;
                    findings.Add(MapUpstreamErrorFinding(account.ProviderAccountId, "TransactionsSyncRateLimited", normErr));
                    break;
                }

                var healthFinding = ShamCashHealthEvaluator.EvaluateUpstreamError(
                    ShamCashErrorCodes.ToUpstreamSignal(normErr.Code), normErr.Description);
                if (healthFinding is not null)
                {
                    upstreamFailed = true;
                    findings.Add(new NewReconciliationFinding(
                        healthFinding.Severity,
                        healthFinding.Kind,
                        account.ProviderAccountId,
                        healthFinding.Detail));
                    continue;
                }

                if (IsTransientOrContractUpstreamError(normErr.Code))
                    upstreamFailed = true;

                findings.Add(new NewReconciliationFinding(
                    ReconciliationFindingSeverity.Warning,
                    "TransactionNormalizationFailed",
                    account.ProviderAccountId,
                    $"Failed to normalize ShamCash transaction '{tx.TransactionId}': {normErr.Description}"));
                continue;
            }

            if (normalized.Value is not NormalizedWebhookAction.Ignored)
                actions.Add(normalized.Value);
        }

        var syncedUntil = upstreamFailed ? (DateTime?)null : (maxOccurredAt ?? utcNow);
        return new TransactionsFetchResult(syncedUntil, transactions.Count, actions, findings, upstreamFailed, rateLimited);
    }

    private async Task<StaleInvoicesFetchResult> CheckStalePendingInvoicesAsync(
        ShamCashAccountSnapshot account,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        var cutoff = utcNow.Subtract(options.StalePendingInvoiceAge);
        var staleSessions = await sessionLookup.FindStalePendingSessionsAsync(
            account.ProviderAccountId,
            cutoff,
            options.StaleInvoiceBatchLimit,
            cancellationToken);

        var checkedCount = 0;
        var expiredSessionIds = new List<Guid>();
        var discoveredActions = new List<NormalizedWebhookAction>();
        var findings = new List<NewReconciliationFinding>();
        var upstreamFailed = false;
        var rateLimited = false;

        foreach (var session in staleSessions)
        {
            if (string.IsNullOrWhiteSpace(session.ExternalCheckoutId))
                continue;

            var invoiceResult = await apiClient.GetInvoiceAsync(
                account.CredentialSecretName,
                account.ExternalAccountId,
                session.ExternalCheckoutId,
                cancellationToken);

            if (invoiceResult.IsError)
            {
                var err = invoiceResult.FirstError;
                if (err.Code == ShamCashErrorCodes.RateLimited)
                {
                    rateLimited = true;
                    upstreamFailed = true;
                    findings.Add(MapUpstreamErrorFinding(account.ProviderAccountId, "StaleInvoiceRateLimited", err));
                    break;
                }

                var healthFinding = ShamCashHealthEvaluator.EvaluateUpstreamError(
                    ShamCashErrorCodes.ToUpstreamSignal(err.Code), err.Description);
                if (healthFinding is not null)
                {
                    upstreamFailed = true;
                    findings.Add(new NewReconciliationFinding(
                        healthFinding.Severity,
                        healthFinding.Kind,
                        account.ProviderAccountId,
                        healthFinding.Detail));
                    break;
                }

                if (IsTransientOrContractUpstreamError(err.Code))
                    upstreamFailed = true;

                findings.Add(new NewReconciliationFinding(
                    ReconciliationFindingSeverity.Warning,
                    "StaleInvoiceLookupFailed",
                    session.SessionId,
                    $"Could not verify stale invoice '{session.ExternalCheckoutId}': {err.Description}"));
                continue;
            }

            checkedCount++;
            var invoice = invoiceResult.Value;
            var action = await normalizer.NormalizeSingleInvoiceAsync(account, invoice, utcNow, cancellationToken);

            switch (action)
            {
                case NormalizedWebhookAction.CheckoutExpired:
                    expiredSessionIds.Add(session.SessionId);
                    break;
                case NormalizedWebhookAction.ExactCapture:
                case NormalizedWebhookAction.UnappliedReceipt:
                    discoveredActions.Add(action);
                    break;
            }
        }

        return new StaleInvoicesFetchResult(
            checkedCount,
            expiredSessionIds,
            discoveredActions,
            findings,
            upstreamFailed,
            rateLimited);
    }

    private async Task<HealthProbeFetchResult> ProbeHealthAndBalancesAsync(
        ShamCashAccountSnapshot account,
        bool checkBalances,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        var findings = new List<NewReconciliationFinding>();
        var accountHealthy = true;
        var balancesChecked = false;
        var rateLimited = false;
        var upstreamFailed = false;
        IReadOnlyList<ObservedProviderBalance>? observedBalances = null;

        var accountResult = await apiClient.GetAccountAsync(
            account.CredentialSecretName,
            account.ExternalAccountId,
            cancellationToken);

        if (accountResult.IsError)
        {
            var err = accountResult.FirstError;
            upstreamFailed = true;
            if (err.Code == ShamCashErrorCodes.RateLimited)
            {
                rateLimited = true;
                findings.Add(MapUpstreamErrorFinding(account.ProviderAccountId, "ProviderAccountRateLimited", err));
            }
            else
            {
                accountHealthy = false;
                findings.Add(MapUpstreamErrorFinding(account.ProviderAccountId, "ProviderAccountProbeFailed", err));
            }
        }
        else
        {
            var dto = accountResult.Value;
            var snapshotFindings = ShamCashHealthEvaluator.EvaluateAccountSnapshot(
                dto.Status,
                dto.ProviderSessionStatus,
                dto.SubscriptionType,
                dto.SubscriptionExpiresAt?.UtcDateTime,
                dto.Address,
                utcNow);

            if (snapshotFindings.Count > 0)
            {
                accountHealthy = false;
                findings.AddRange(snapshotFindings.Select(f =>
                    new NewReconciliationFinding(f.Severity, f.Kind, account.ProviderAccountId, f.Detail)));
            }
        }

        if (checkBalances && !rateLimited && !upstreamFailed && accountHealthy)
        {
            var balancesResult = await apiClient.GetBalancesAsync(
                account.CredentialSecretName,
                account.ExternalAccountId,
                cancellationToken);

            if (balancesResult.IsError)
            {
                var err = balancesResult.FirstError;
                upstreamFailed = true;
                if (err.Code == ShamCashErrorCodes.RateLimited)
                {
                    rateLimited = true;
                    findings.Add(MapUpstreamErrorFinding(account.ProviderAccountId, "BalanceProbeRateLimited", err));
                }
                else
                {
                    findings.Add(MapUpstreamErrorFinding(account.ProviderAccountId, "BalanceProbeFailed", err));
                }
            }
            else
            {
                balancesChecked = true;
                var providerItems = balancesResult.Value.Balances
                    .Where(b => b.Currency is not null && !string.IsNullOrWhiteSpace(b.Currency.Code))
                    .GroupBy(b => b.Currency!.Code.ToUpperInvariant(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var currencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (account.EnabledCurrencies is not null)
                {
                    foreach (var c in account.EnabledCurrencies)
                        currencies.Add(c.ToUpperInvariant());
                }

                foreach (var c in providerItems.Keys)
                    currencies.Add(c.ToUpperInvariant());

                observedBalances = currencies
                    .Select(c => providerItems.TryGetValue(c, out var item)
                        ? new ObservedProviderBalance(c, item.EffectiveAvailable, item.Blocked ?? 0m)
                        : new ObservedProviderBalance(c, 0m, 0m))
                    .ToArray();
            }
        }

        var isHealthy = accountHealthy && findings.All(f => f.Severity != ReconciliationFindingSeverity.Critical);
        return new HealthProbeFetchResult(findings, observedBalances, isHealthy, balancesChecked, upstreamFailed, rateLimited);
    }

    private static NewReconciliationFinding MapUpstreamErrorFinding(
        Guid providerAccountId,
        string fallbackKind,
        Error error)
    {
        var healthFinding = ShamCashHealthEvaluator.EvaluateUpstreamError(
            ShamCashErrorCodes.ToUpstreamSignal(error.Code), error.Description);
        return healthFinding is not null
            ? new NewReconciliationFinding(healthFinding.Severity, healthFinding.Kind, providerAccountId, healthFinding.Detail)
            : new NewReconciliationFinding(ReconciliationFindingSeverity.Warning, fallbackKind, providerAccountId, error.Description);
    }

    private static bool IsTransientOrContractUpstreamError(string code) =>
        code is ShamCashErrorCodes.RateLimited
            or ShamCashErrorCodes.TransientUnavailable
            or ShamCashErrorCodes.Timeout
            or ShamCashErrorCodes.CircuitOpen
            or ShamCashErrorCodes.AuthenticationFailed
            or ShamCashErrorCodes.SessionExpired
            or ShamCashErrorCodes.SubscriptionUnavailable
            or ShamCashErrorCodes.PaidSubscriptionRequired
            or ShamCashErrorCodes.ReceiverAddressUnavailable
            or ShamCashErrorCodes.InvalidResponse
            or ShamCashErrorCodes.ProviderError;

    private static ProviderAccountHealthAction ResolveHealthAction(
        ProviderAccountStatus currentStatus,
        IReadOnlyList<NewReconciliationFinding> findings,
        bool upstreamFailed)
    {
        if (currentStatus == ProviderAccountStatus.Disabled)
            return ProviderAccountHealthAction.None;

        if (findings.Any(f => f.Severity == ReconciliationFindingSeverity.Critical))
            return ProviderAccountHealthAction.AutoDegrade;

        if (!upstreamFailed && findings.Count == 0 && currentStatus == ProviderAccountStatus.Degraded)
            return ProviderAccountHealthAction.TryRecover;

        return ProviderAccountHealthAction.None;
    }

    private sealed record TransactionsFetchResult(
        DateTime? SyncedUntilUtc,
        int TransactionsChecked,
        IReadOnlyList<NormalizedWebhookAction> DiscoveredActions,
        IReadOnlyList<NewReconciliationFinding> Findings,
        bool UpstreamFailed,
        bool RateLimited);

    private sealed record StaleInvoicesFetchResult(
        int CheckedCount,
        IReadOnlyList<Guid> StaleExpiredSessionIds,
        IReadOnlyList<NormalizedWebhookAction> DiscoveredActions,
        IReadOnlyList<NewReconciliationFinding> Findings,
        bool UpstreamFailed,
        bool RateLimited);

    private sealed record HealthProbeFetchResult(
        IReadOnlyList<NewReconciliationFinding> Findings,
        IReadOnlyList<ObservedProviderBalance>? ObservedBalances,
        bool AccountHealthy,
        bool BalancesChecked,
        bool UpstreamFailed,
        bool RateLimited);
}
