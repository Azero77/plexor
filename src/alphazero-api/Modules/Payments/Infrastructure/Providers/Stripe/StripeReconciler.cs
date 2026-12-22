using System.Net;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Domain;
using ErrorOr;
using Microsoft.Extensions.Logging;
using Stripe;
using Stripe.Checkout;
using StripeDispute = Stripe.Dispute;
using StripePayout = Stripe.Payout;
using StripeRefund = Stripe.Refund;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;

internal sealed class StripeReconciler(
    IStripeWebhookLookup lookup,
    IPaymentSecretResolver secretResolver,
    IStripeClientFactory clientFactory,
    StripeEventNormalizer normalizer,
    IReconciliationStore reconciliationStore,
    StripeOptions options,
    IClock clock,
    ILogger<StripeReconciler> logger) : IProviderReconciler
{
    private const int MaxReconciliationPages = 20;
    private static readonly string[] FailedOrCanceledPayoutStatuses = ["failed", "canceled"];

    public string ProviderName => "stripe";

    public async Task<ErrorOr<ProviderReconciliationOutcome>> ReconcileAsync(
        Guid providerAccountId,
        ReconciliationRunKind kind,
        CancellationToken cancellationToken)
    {
        var accounts = await lookup.GetStripeAccountsAsync(cancellationToken);
        var account = accounts.FirstOrDefault(a => a.ProviderAccountId == providerAccountId);
        if (account is null || account.Status == ProviderAccountStatus.Disabled)
        {
            logger.LogInformation("Skipping Stripe reconciliation for account {ProviderAccountId}: account is missing or Disabled.", providerAccountId);
            return new ProviderReconciliationOutcome(
                ReconciliationRunStatus.Completed,
                [],
                [],
                [],
                ProviderAccountHealthAction.None,
                AccountHealthy: true,
                BalancesChecked: false,
                RateLimited: false);
        }

        var utcNow = PaymentTimestamps.NormalizeUtc(clock.Now);
        var apiKeyResult = await secretResolver.ResolveAsync(
            account.CredentialSecretName,
            bypassCache: false,
            cancellationToken: cancellationToken);

        if (apiKeyResult.IsError)
        {
            var findings = new[]
            {
                new NewReconciliationFinding(
                    ReconciliationFindingSeverity.Critical,
                    "ProviderCredentialUnavailable",
                    providerAccountId,
                    $"Unable to resolve Stripe API credential secret '{account.CredentialSecretName}': {apiKeyResult.FirstError.Description}")
            };

            return new ProviderReconciliationOutcome(
                ReconciliationRunStatus.Failed,
                findings,
                [],
                [],
                ProviderAccountHealthAction.AutoDegrade,
                AccountHealthy: false,
                BalancesChecked: false,
                RateLimited: false);
        }

        var client = clientFactory.Create(apiKeyResult.Value);

        var (balance, balanceFailure) = await ProbeBalanceWithAuthRetryAsync(
            account,
            client,
            cancellationToken);
        if (balanceFailure is not null)
            return balanceFailure;

        if (balance is null)
        {
            return new ProviderReconciliationOutcome(
                ReconciliationRunStatus.Failed,
                [new NewReconciliationFinding(ReconciliationFindingSeverity.Warning, "BalanceProbeFailed", providerAccountId, "Stripe Balance probe returned null.")],
                [],
                [],
                ProviderAccountHealthAction.None,
                AccountHealthy: false,
                BalancesChecked: false);
        }

        var expectedLivemode = account.Environment == ProviderEnvironment.Live;
        if (balance.Livemode != expectedLivemode)
        {
            var mismatchFinding = new NewReconciliationFinding(
                ReconciliationFindingSeverity.Critical,
                "EnvironmentMismatch",
                providerAccountId,
                $"Stripe account '{account.IdString}' expected livemode={expectedLivemode} for environment '{account.Environment}', but Stripe Balance reported livemode={balance.Livemode}.");

            return new ProviderReconciliationOutcome(
                ReconciliationRunStatus.Failed,
                [mismatchFinding],
                [],
                [],
                ProviderAccountHealthAction.AutoDegrade,
                AccountHealthy: false,
                BalancesChecked: false);
        }

        var inTransitResult = await FetchInTransitOutboundPayoutTotalsAsync(account.ProviderAccountId, client, cancellationToken);
        if (inTransitResult.Failure is not null)
            return inTransitResult.Failure;

        var routeCurrencies = await reconciliationStore.ListEnabledRouteCurrenciesAsync(providerAccountId, cancellationToken);
        var observedBalances = BuildObservedBalances(balance, inTransitResult.TotalsByCurrency, routeCurrencies);

        if (kind == ReconciliationRunKind.ProviderHealth)
        {
            var healthAction = account.Status == ProviderAccountStatus.Degraded
                ? ProviderAccountHealthAction.TryRecover
                : ProviderAccountHealthAction.None;

            return new ProviderReconciliationOutcome(
                ReconciliationRunStatus.Completed,
                [],
                [],
                [],
                healthAction,
                SyncedUntilUtc: null,
                ObservedBalances: observedBalances,
                TransactionsChecked: 0,
                StaleInvoicesChecked: 0,
                AccountHealthy: true,
                BalancesChecked: true,
                RateLimited: false);
        }

        return await RunLedgerVsProviderAsync(
            account,
            client,
            observedBalances,
            utcNow,
            cancellationToken);
    }

    private async Task<ErrorOr<ProviderReconciliationOutcome>> RunLedgerVsProviderAsync(
        StripeAccountSnapshot account,
        IStripeClient client,
        IReadOnlyList<ObservedProviderBalance> observedBalances,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        var lastSyncedUntil = await reconciliationStore.GetLastSyncedUntilAsync(account.ProviderAccountId, cancellationToken);
        var overlap = options.ReconciliationOverlapWindow > TimeSpan.Zero ? options.ReconciliationOverlapWindow : TimeSpan.Zero;
        var lookback = options.InitialReconciliationLookback > TimeSpan.Zero ? options.InitialReconciliationLookback : TimeSpan.FromHours(24);
        var anchor = lastSyncedUntil ?? utcNow.Subtract(lookback);
        var startAtUtc = PaymentTimestamps.NormalizeUtc(anchor).Subtract(overlap);
        var pageLimit = Math.Clamp(options.ReconciliationPageLimit, 1, 100);

        List<BalanceTransaction> btList;
        List<Session> sessionList;
        List<StripeRefund> refundList;
        List<StripeDispute> disputeList;
        List<StripePayout> payoutList;
        IReadOnlyList<StalePendingCheckoutSnapshot> staleCandidates;

        try
        {
            var dateFilter = new DateRangeOptions { GreaterThanOrEqual = startAtUtc };
            var btService = new BalanceTransactionService(client);
            btList = await ListAllAsync(
                startingAfter => btService.ListAsync(
                    new BalanceTransactionListOptions
                    {
                        Created = dateFilter,
                        Limit = pageLimit,
                        StartingAfter = startingAfter
                    }, cancellationToken: cancellationToken),
                cancellationToken);

            var sessionServiceList = new SessionService(client);
            sessionList = await ListAllAsync(
                startingAfter => sessionServiceList.ListAsync(
                    new SessionListOptions
                    {
                        Created = dateFilter,
                        Limit = pageLimit,
                        StartingAfter = startingAfter,
                        Expand = ["data.payment_intent.latest_charge.balance_transaction"]
                    }, cancellationToken: cancellationToken),
                cancellationToken);

            var refundService = new RefundService(client);
            refundList = await ListAllAsync(
                startingAfter => refundService.ListAsync(
                    new RefundListOptions
                    {
                        Created = dateFilter,
                        Limit = pageLimit,
                        StartingAfter = startingAfter,
                        Expand = ["data.balance_transaction"]
                    }, cancellationToken: cancellationToken),
                cancellationToken);

            var disputeServiceList = new DisputeService(client);
            disputeList = await ListAllAsync(
                startingAfter => disputeServiceList.ListAsync(
                    new DisputeListOptions
                    {
                        Created = dateFilter,
                        Limit = pageLimit,
                        StartingAfter = startingAfter
                    }, cancellationToken: cancellationToken),
                cancellationToken);

            var payoutServiceList = new PayoutService(client);
            payoutList = await ListAllAsync(
                startingAfter => payoutServiceList.ListAsync(
                    new PayoutListOptions
                    {
                        Created = dateFilter,
                        Limit = pageLimit,
                        StartingAfter = startingAfter,
                        Expand = ["data.balance_transaction"]
                    }, cancellationToken: cancellationToken),
                cancellationToken);

            staleCandidates = await reconciliationStore.ListPendingCheckoutSessionsForProviderAsync(
                account.ProviderAccountId,
                utcNow.AddMinutes(-30),
                options.MaxStaleSessionChecks,
                cancellationToken);
        }
        catch (Exception ex) when (IsStripeUpstreamException(ex, cancellationToken))
        {
            return MapUpstreamFailureOutcome(account.ProviderAccountId, ex);
        }

        var findings = new List<NewReconciliationFinding>();
        var discoveredActions = new List<NormalizedWebhookAction>();
        var staleExpiredSessionIds = new List<Guid>();
        var discoveredTxIds = new HashSet<string>(StringComparer.Ordinal);
        var coveredBtIds = new HashSet<string>(StringComparer.Ordinal);
        var hydratedDisputes = new List<StripeDispute>(disputeList.Count);

        // Pre-fetch disputes needing balance_transactions whenever the list payload lacked them.
        if (disputeList.Count > 0)
        {
            var disputeService = new DisputeService(client);
            foreach (var d in disputeList)
            {
                if (d.BalanceTransactions is null || d.BalanceTransactions.Count == 0)
                {
                    try
                    {
                        var hydrated = await disputeService.GetAsync(
                            d.Id,
                            new DisputeGetOptions { Expand = ["balance_transactions"] },
                            cancellationToken: cancellationToken);
                        hydratedDisputes.Add(hydrated);
                        continue;
                    }
                    catch (Exception ex) when (IsStripeUpstreamException(ex, cancellationToken))
                    {
                        return MapUpstreamFailureOutcome(account.ProviderAccountId, ex);
                    }
                }
                hydratedDisputes.Add(d);
            }
        }

        var allCandidateBtIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bt in btList)
        {
            if (!string.IsNullOrWhiteSpace(bt.Id))
                allCandidateBtIds.Add(bt.Id);
        }
        foreach (var r in refundList)
        {
            if (!string.IsNullOrWhiteSpace(r.BalanceTransactionId))
                allCandidateBtIds.Add(r.BalanceTransactionId);
            if (r.BalanceTransaction is { Id: not null } rbt)
                allCandidateBtIds.Add(rbt.Id);
        }
        foreach (var d in hydratedDisputes)
        {
            if (d.BalanceTransactions is null) continue;
            foreach (var bt in d.BalanceTransactions)
            {
                if (!string.IsNullOrWhiteSpace(bt.Id))
                    allCandidateBtIds.Add(bt.Id);
            }
        }
        foreach (var p in payoutList)
        {
            if (!string.IsNullOrWhiteSpace(p.BalanceTransactionId))
                allCandidateBtIds.Add(p.BalanceTransactionId);
            if (p.BalanceTransaction is { Id: not null } pbt)
                allCandidateBtIds.Add(pbt.Id);
        }

        var existingMovements = await reconciliationStore.FindMovementsByExternalIdsAsync(
            account.ProviderAccountId,
            allCandidateBtIds,
            cancellationToken);

        // 1. Check BalanceTransactions against existing ProviderTransactions for immutable field disagreements.
        var btById = btList
            .Where(bt => !string.IsNullOrWhiteSpace(bt.Id))
            .GroupBy(bt => bt.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var bt in btById.Values)
        {
            if (!existingMovements.TryGetValue(bt.Id, out var existing))
                continue;

            var btCurrency = StripeMoneyConverter.NormalizeCurrency(bt.Currency);
            var btAmount = StripeMoneyConverter.FromMinorUnits(Math.Abs(bt.Amount), btCurrency);
            var btFeeMinor = bt.Fee >= 0 ? bt.Fee : 0L;
            var btFee = StripeMoneyConverter.FromMinorUnits(btFeeMinor, btCurrency);
            if (!btAmount.IsError && !btFee.IsError)
            {
                if (!string.Equals(existing.Currency, btCurrency, StringComparison.Ordinal)
                    || existing.Amount != btAmount.Value
                    || (existing.Direction == ProviderTransactionDirection.Incoming
                        && existing.Type == ProviderTransactionType.Capture
                        && existing.FeeAmount != btFee.Value))
                {
                    findings.Add(new NewReconciliationFinding(
                        ReconciliationFindingSeverity.Critical,
                        "ImmutableFieldDisagreement",
                        existing.Id,
                        $"Stripe BalanceTransaction '{bt.Id}' disagrees with existing ProviderTransaction '{existing.Id}': DB=({existing.Amount} {existing.Currency}, fee={existing.FeeAmount}), Stripe=({btAmount.Value} {btCurrency}, fee={btFee.Value})."));
                }
            }
        }

        // 2. Reconcile paid Checkout Sessions.
        var handledSessionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in sessionList)
        {
                if (!string.IsNullOrWhiteSpace(session.Id))
                    handledSessionIds.Add(session.Id);

                if (!string.Equals(session.PaymentStatus, "paid", StringComparison.OrdinalIgnoreCase))
                    continue;

                var preloadedBt = session.PaymentIntent?.LatestCharge?.BalanceTransaction;
                if (preloadedBt is null
                    && session.PaymentIntent?.LatestCharge?.BalanceTransactionId is { } btIdFromCharge
                    && btById.TryGetValue(btIdFromCharge, out var resolvedBt))
                {
                    preloadedBt = resolvedBt;
                }

                var actionResult = await normalizer.NormalizePaidCheckoutSessionAsync(
                    account,
                    session,
                    isAsyncPaymentEvent: false,
                    cancellationToken,
                    client,
                    preloadedBt);
                if (actionResult.IsError)
                {
                    findings.Add(new NewReconciliationFinding(
                        ReconciliationFindingSeverity.Warning,
                        "SessionNormalizationDeferred",
                        account.ProviderAccountId,
                        $"Could not normalize Stripe Checkout Session '{session.Id}': {actionResult.FirstError.Description}"));
                    continue;
                }

                TrackDiscoveredBtAction(actionResult.Value, existingMovements, coveredBtIds, discoveredTxIds, discoveredActions, findings);
        }

        // 3. Reconcile Refunds.
        foreach (var refund in refundList)
        {
                var statusLower = refund.Status?.Trim().ToLowerInvariant();
                if (statusLower is not ("succeeded" or "failed" or "canceled"))
                    continue;

                var syntheticType = statusLower == "succeeded" ? "refund.updated" : "refund.failed";
                var actionResult = await normalizer.NormalizeSingleRefundAsync(
                    account,
                    refund,
                    syntheticType,
                    refund.Created != default ? refund.Created : utcNow,
                    refund.PaymentIntentId,
                    refund.ChargeId,
                    cancellationToken);
                if (actionResult.IsError)
                {
                    findings.Add(new NewReconciliationFinding(
                        ReconciliationFindingSeverity.Warning,
                        "RefundNormalizationDeferred",
                        account.ProviderAccountId,
                        $"Could not normalize Stripe Refund '{refund.Id}': {actionResult.FirstError.Description}"));
                    continue;
                }

                TrackDiscoveredBtAction(actionResult.Value, existingMovements, coveredBtIds, discoveredTxIds, discoveredActions, findings);
        }

        // 4. Reconcile Disputes.
        HashSet<string>? knownUnappliedDisputeIds = null;
        async Task AddDisputeActionAsync(NormalizedWebhookAction action)
        {
            if (action is NormalizedWebhookAction.ProviderAnomaly anomaly
                && string.Equals(anomaly.FindingKind, UnappliedCaptureDisputeFinding.Kind, StringComparison.Ordinal)
                && UnappliedCaptureDisputeFinding.TryExtractDisputeId(anomaly.Detail, out var disputeId))
            {
                knownUnappliedDisputeIds ??= new HashSet<string>(
                    await reconciliationStore.ListUnresolvedUnappliedCaptureDisputeIdsAsync(account.ProviderAccountId, cancellationToken),
                    StringComparer.Ordinal);
                if (!knownUnappliedDisputeIds.Add(disputeId))
                    return;
            }

            discoveredActions.Add(action);
        }

        foreach (var dispute in hydratedDisputes)
        {
            var openResult = await normalizer.NormalizeDisputeObjectAsync(
                account,
                dispute,
                "charge.dispute.created",
                dispute.Created != default ? dispute.Created : utcNow,
                cancellationToken);
            if (!openResult.IsError)
                await AddDisputeActionAsync(openResult.Value);

            if (dispute.BalanceTransactions is not null)
            {
                var withdrawalBt = dispute.BalanceTransactions.FirstOrDefault(bt =>
                    !string.IsNullOrWhiteSpace(bt.Id)
                    && (string.Equals(bt.ReportingCategory, "dispute", StringComparison.OrdinalIgnoreCase)
                        || (bt.Amount < 0 && !string.Equals(bt.ReportingCategory, "dispute_reversal", StringComparison.OrdinalIgnoreCase))));
                if (withdrawalBt is not null)
                {
                    var wResult = await normalizer.NormalizeDisputeObjectAsync(
                        account, dispute, "charge.dispute.funds_withdrawn", withdrawalBt.Created, cancellationToken);
                    if (!wResult.IsError)
                    {
                        if (wResult.Value is NormalizedWebhookAction.ProviderAnomaly)
                            await AddDisputeActionAsync(wResult.Value);
                        else
                            TrackDiscoveredBtAction(wResult.Value, existingMovements, coveredBtIds, discoveredTxIds, discoveredActions, findings);
                    }
                }

                var reinstatementBt = dispute.BalanceTransactions.FirstOrDefault(bt =>
                    !string.IsNullOrWhiteSpace(bt.Id)
                    && (string.Equals(bt.ReportingCategory, "dispute_reversal", StringComparison.OrdinalIgnoreCase)
                        || (bt.Amount > 0 && !string.Equals(bt.ReportingCategory, "dispute", StringComparison.OrdinalIgnoreCase))));
                if (reinstatementBt is not null)
                {
                    var rResult = await normalizer.NormalizeDisputeObjectAsync(
                        account, dispute, "charge.dispute.funds_reinstated", reinstatementBt.Created, cancellationToken);
                    if (!rResult.IsError)
                    {
                        if (rResult.Value is NormalizedWebhookAction.ProviderAnomaly)
                            await AddDisputeActionAsync(rResult.Value);
                        else
                            TrackDiscoveredBtAction(rResult.Value, existingMovements, coveredBtIds, discoveredTxIds, discoveredActions, findings);
                    }
                }
            }

            if (dispute.Status?.Trim().ToLowerInvariant() is "won" or "warning_closed" or "lost")
            {
                var closeResult = await normalizer.NormalizeDisputeObjectAsync(
                    account,
                    dispute,
                    "charge.dispute.closed",
                    dispute.Created != default ? dispute.Created : utcNow,
                    cancellationToken);
                if (!closeResult.IsError)
                    await AddDisputeActionAsync(closeResult.Value);
            }
        }

        // 5. Reconcile Payouts.
        foreach (var payout in payoutList)
        {
                if (string.Equals(payout.Status, "paid", StringComparison.OrdinalIgnoreCase))
                {
                    var payoutResult = await normalizer.NormalizePaidPayoutAsync(
                        account, payout, payout.Created != default ? payout.Created : utcNow, cancellationToken, client);
                    if (payoutResult.IsError)
                    {
                        findings.Add(new NewReconciliationFinding(
                            ReconciliationFindingSeverity.Warning,
                            "PayoutNormalizationDeferred",
                            account.ProviderAccountId,
                            $"Could not normalize Stripe Payout '{payout.Id}': {payoutResult.FirstError.Description}"));
                        continue;
                    }

                    TrackDiscoveredBtAction(payoutResult.Value, existingMovements, coveredBtIds, discoveredTxIds, discoveredActions, findings);
                }
                else if (FailedOrCanceledPayoutStatuses.Contains(payout.Status?.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    var anomaly = StripeEventNormalizer.NormalizeFailedOrCanceledPayout(
                        account,
                        payout,
                        string.Equals(payout.Status, "failed", StringComparison.OrdinalIgnoreCase)
                            ? "payout.failed"
                            : "payout.canceled");
                    if (anomaly is NormalizedWebhookAction.ProviderPayoutAnomaly pa)
                    {
                        findings.Add(new NewReconciliationFinding(
                            Enum.TryParse<ReconciliationFindingSeverity>(pa.Severity, out var sev) ? sev : ReconciliationFindingSeverity.Warning,
                            pa.FindingKind,
                            account.ProviderAccountId,
                            pa.Detail));
                    }
                }
        }

        // 6. Check any remaining Charge/Payment BalanceTransactions not covered by Checkout Sessions -> UnappliedReceipt.
        foreach (var bt in btById.Values)
        {
            if (existingMovements.ContainsKey(bt.Id) || coveredBtIds.Contains(bt.Id) || discoveredTxIds.Contains(bt.Id))
                continue;

            if (string.Equals(bt.Type, "charge", StringComparison.OrdinalIgnoreCase)
                || string.Equals(bt.Type, "payment", StringComparison.OrdinalIgnoreCase))
            {
                var currency = StripeMoneyConverter.NormalizeCurrency(bt.Currency);
                var amount = StripeMoneyConverter.FromMinorUnits(Math.Abs(bt.Amount), currency);
                var fee = StripeMoneyConverter.FromMinorUnits(bt.Fee >= 0 ? bt.Fee : 0L, currency);
                if (!amount.IsError && !fee.IsError && amount.Value > 0m)
                {
                    discoveredTxIds.Add(bt.Id);
                    discoveredActions.Add(new NormalizedWebhookAction.UnappliedReceipt(
                        account.ProviderAccountId,
                        bt.Id,
                        bt.SourceId,
                        bt.Id,
                        ProviderTransactionType.Capture,
                        amount.Value,
                        currency,
                        fee.Value,
                        PaymentTimestamps.NormalizeUtc(bt.Created),
                        $"Unlinked Stripe balance transaction '{bt.Id}' ({bt.Type}, {amount.Value} {currency}).",
                        "StripeBalanceTransactionUnlinked",
                        null,
                        ExpireLinkedSession: false,
                        Severity: "Warning"));
                }
            }
        }

        // 7. Inspect Stale Pending Local Checkout Sessions.
        var sessionService = new SessionService(client);
        var staleChecked = 0;
        foreach (var candidate in staleCandidates)
        {
            staleChecked++;
            if (string.IsNullOrWhiteSpace(candidate.ExternalCheckoutId))
            {
                staleExpiredSessionIds.Add(candidate.SessionId);
                continue;
            }

            if (handledSessionIds.Contains(candidate.ExternalCheckoutId))
                continue;

            try
            {
                var remote = await sessionService.GetAsync(
                    candidate.ExternalCheckoutId,
                    new SessionGetOptions { Expand = ["payment_intent.latest_charge.balance_transaction"] },
                    cancellationToken: cancellationToken);

                if (string.Equals(remote.Status, "expired", StringComparison.OrdinalIgnoreCase))
                {
                    staleExpiredSessionIds.Add(candidate.SessionId);
                }
                else if (string.Equals(remote.Status, "complete", StringComparison.OrdinalIgnoreCase)
                         && string.Equals(remote.PaymentStatus, "paid", StringComparison.OrdinalIgnoreCase))
                {
                    var captureAction = await normalizer.NormalizePaidCheckoutSessionAsync(
                        account,
                        remote,
                        isAsyncPaymentEvent: true,
                        cancellationToken,
                        client,
                        remote.PaymentIntent?.LatestCharge?.BalanceTransaction);
                    if (!captureAction.IsError)
                        TrackDiscoveredBtAction(captureAction.Value, existingMovements, coveredBtIds, discoveredTxIds, discoveredActions, findings);
                }
            }
            catch (StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                staleExpiredSessionIds.Add(candidate.SessionId);
            }
            catch (Exception ex) when (IsStripeUpstreamException(ex, cancellationToken))
            {
                findings.Add(new NewReconciliationFinding(
                    ReconciliationFindingSeverity.Warning,
                    "StaleSessionCheckFailed",
                    candidate.SessionId,
                    $"Could not inspect Stripe session '{candidate.ExternalCheckoutId}': {ex.Message}"));
            }
        }

        var healthAction = findings.Any(f => f.Severity == ReconciliationFindingSeverity.Critical)
            ? ProviderAccountHealthAction.AutoDegrade
            : account.Status == ProviderAccountStatus.Degraded && findings.Count == 0
                ? ProviderAccountHealthAction.TryRecover
                : ProviderAccountHealthAction.None;

        var transactionsChecked = btList.Count;

        return new ProviderReconciliationOutcome(
            ReconciliationRunStatus.Completed,
            findings,
            discoveredActions,
            staleExpiredSessionIds,
            healthAction,
            SyncedUntilUtc: utcNow,
            ObservedBalances: observedBalances,
            TransactionsChecked: transactionsChecked,
            StaleInvoicesChecked: staleChecked,
            AccountHealthy: findings.All(f => f.Severity != ReconciliationFindingSeverity.Critical),
            BalancesChecked: true,
            RateLimited: false);
    }

    private void TrackDiscoveredBtAction(
        NormalizedWebhookAction action,
        IReadOnlyDictionary<string, StoredMovementSnapshot> existingMovements,
        HashSet<string> coveredBtIds,
        HashSet<string> discoveredTxIds,
        List<NormalizedWebhookAction> discoveredActions,
        List<NewReconciliationFinding> findings)
    {
        var info = action switch
        {
            NormalizedWebhookAction.ExactCapture cap => (TxId: cap.ExternalTransactionId, Type: ProviderTransactionType.Capture, Direction: ProviderTransactionDirection.Incoming, Amount: cap.SettlementGross, Currency: cap.SettlementCurrency, Fee: cap.ProviderFee, ObjectId: cap.ExternalObjectId),
            NormalizedWebhookAction.UnappliedReceipt un => (TxId: un.ExternalTransactionId, Type: un.TransactionType, Direction: ProviderTransactionDirection.Incoming, Amount: un.Amount, Currency: un.Currency, Fee: un.ProviderFee, ObjectId: un.ExternalObjectId),
            NormalizedWebhookAction.RefundNotice rn when !string.IsNullOrWhiteSpace(rn.ExternalTransactionId) => (TxId: rn.ExternalTransactionId!, Type: ProviderTransactionType.Refund, Direction: ProviderTransactionDirection.Outgoing, Amount: rn.Amount, Currency: rn.Currency, Fee: rn.ProviderFeeRefunded, ObjectId: rn.ExternalObjectId),
            NormalizedWebhookAction.DisputeFundsWithdrawn dw => (TxId: dw.ExternalTransactionId, Type: ProviderTransactionType.DisputeWithdrawal, Direction: ProviderTransactionDirection.Outgoing, Amount: dw.Amount, Currency: dw.Currency, Fee: dw.ProviderDisputeFee, ObjectId: dw.ExternalObjectId),
            NormalizedWebhookAction.DisputeFundsReinstated dr => (TxId: dr.ExternalTransactionId, Type: ProviderTransactionType.DisputeReinstatement, Direction: ProviderTransactionDirection.Incoming, Amount: dr.Amount, Currency: dr.Currency, Fee: dr.ProviderFeeRefunded, ObjectId: dr.ExternalObjectId),
            NormalizedWebhookAction.ProviderPayoutPaid pp => (TxId: pp.ExternalTransactionId, Type: ProviderTransactionType.Payout, Direction: ProviderTransactionDirection.Outgoing, Amount: pp.Amount, Currency: pp.Currency, Fee: pp.ProviderFee, ObjectId: (string?)pp.ExternalPayoutId),
            _ => default
        };

        if (string.IsNullOrWhiteSpace(info.TxId))
        {
            // Non-movement actions such as Failed RefundNotice or ProviderAnomaly fallback.
            discoveredActions.Add(action);
            return;
        }

        coveredBtIds.Add(info.TxId);

        if (existingMovements.TryGetValue(info.TxId, out var existing))
        {
            if (existing.Type != info.Type
                || existing.Direction != info.Direction
                || existing.Amount != info.Amount
                || !string.Equals(existing.Currency, info.Currency, StringComparison.Ordinal)
                || existing.FeeAmount != info.Fee)
            {
                findings.Add(new NewReconciliationFinding(
                    ReconciliationFindingSeverity.Critical,
                    "ImmutableFieldDisagreement",
                    existing.Id,
                    $"Stripe movement '{info.TxId}' disagrees with stored ProviderTransaction '{existing.Id}': DB=({existing.Type}/{existing.Direction} {existing.Amount} {existing.Currency}, fee={existing.FeeAmount}), Stripe=({info.Type}/{info.Direction} {info.Amount} {info.Currency}, fee={info.Fee})."));
            }

            return;
        }

        if (discoveredTxIds.Add(info.TxId))
            discoveredActions.Add(action);
    }

    private async Task<(Balance? Balance, ProviderReconciliationOutcome? Failure)> ProbeBalanceWithAuthRetryAsync(
        StripeAccountSnapshot account,
        IStripeClient initialClient,
        CancellationToken cancellationToken)
    {
        try
        {
            var balance = await new BalanceService(initialClient).GetAsync(cancellationToken: cancellationToken);
            return (balance, null);
        }
        catch (StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.Unauthorized)
        {
            var refreshedKey = await secretResolver.ResolveAsync(
                account.CredentialSecretName,
                bypassCache: true,
                cancellationToken: cancellationToken);
            if (!refreshedKey.IsError)
            {
                try
                {
                    var retryBalance = await new BalanceService(clientFactory.Create(refreshedKey.Value))
                        .GetAsync(cancellationToken: cancellationToken);
                    return (retryBalance, null);
                }
                catch (Exception retryEx) when (IsStripeUpstreamException(retryEx, cancellationToken))
                {
                    return (null, MapUpstreamFailureOutcome(account.ProviderAccountId, retryEx));
                }
            }

            return (null, MapUpstreamFailureOutcome(account.ProviderAccountId, ex));
        }
        catch (Exception ex) when (IsStripeUpstreamException(ex, cancellationToken))
        {
            return (null, MapUpstreamFailureOutcome(account.ProviderAccountId, ex));
        }
    }

    private async Task<(Dictionary<string, decimal> TotalsByCurrency, ProviderReconciliationOutcome? Failure)>
        FetchInTransitOutboundPayoutTotalsAsync(
            Guid providerAccountId,
            IStripeClient client,
            CancellationToken cancellationToken)
    {
        var totals = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var payoutService = new PayoutService(client);
        var limit = Math.Clamp(options.ReconciliationPageLimit, 1, 100);

        foreach (var status in new[] { "pending", "in_transit" })
        {
            List<StripePayout> payouts;
            try
            {
                payouts = await ListAllAsync(
                    startingAfter => payoutService.ListAsync(
                        new PayoutListOptions
                        {
                            Status = status,
                            Limit = limit,
                            StartingAfter = startingAfter
                        },
                        cancellationToken: cancellationToken),
                    cancellationToken);
            }
            catch (Exception ex) when (IsStripeUpstreamException(ex, cancellationToken))
            {
                return (totals, MapUpstreamFailureOutcome(providerAccountId, ex));
            }

            foreach (var payout in payouts)
            {
                if (payout.Amount <= 0 || string.IsNullOrWhiteSpace(payout.Currency))
                    continue;

                var currency = StripeMoneyConverter.NormalizeCurrency(payout.Currency);
                var amount = StripeMoneyConverter.FromMinorUnits(payout.Amount, currency);
                if (amount.IsError)
                    continue;

                totals[currency] = totals.GetValueOrDefault(currency, 0m) + amount.Value;
            }
        }

        return (totals, null);
    }

    private static IReadOnlyList<ObservedProviderBalance> BuildObservedBalances(
        Balance balance,
        IReadOnlyDictionary<string, decimal> inTransitByCurrency,
        IReadOnlyList<string> routeCurrencies)
    {
        var availableByCurrency = (balance.Available ?? [])
            .Where(b => !string.IsNullOrWhiteSpace(b.Currency))
            .GroupBy(b => StripeMoneyConverter.NormalizeCurrency(b.Currency), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Sum(x => StripeMoneyConverter.FromMinorUnits(x.Amount, g.Key).Match(v => v, _ => 0m)),
                StringComparer.OrdinalIgnoreCase);

        var pendingByCurrency = (balance.Pending ?? [])
            .Where(b => !string.IsNullOrWhiteSpace(b.Currency))
            .GroupBy(b => StripeMoneyConverter.NormalizeCurrency(b.Currency), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Sum(x => StripeMoneyConverter.FromMinorUnits(x.Amount, g.Key).Match(v => v, _ => 0m)),
                StringComparer.OrdinalIgnoreCase);

        var currencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in routeCurrencies) currencies.Add(c.ToUpperInvariant());
        foreach (var c in availableByCurrency.Keys) currencies.Add(c.ToUpperInvariant());
        foreach (var c in pendingByCurrency.Keys) currencies.Add(c.ToUpperInvariant());
        foreach (var c in inTransitByCurrency.Keys) currencies.Add(c.ToUpperInvariant());

        return currencies
            .OrderBy(c => c, StringComparer.Ordinal)
            .Select(c => new ObservedProviderBalance(
                c,
                availableByCurrency.GetValueOrDefault(c, 0m),
                pendingByCurrency.GetValueOrDefault(c, 0m),
                inTransitByCurrency.GetValueOrDefault(c, 0m)))
            .ToArray();
    }

    private static async Task<List<T>> ListAllAsync<T>(
        Func<string?, Task<StripeList<T>>> fetchPage,
        CancellationToken cancellationToken) where T : IHasId
    {
        var results = new List<T>();
        string? startingAfter = null;

        for (var pageIndex = 0; pageIndex < MaxReconciliationPages; pageIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await fetchPage(startingAfter);
            if (page.Data is null || page.Data.Count == 0)
                break;

            results.AddRange(page.Data);

            if (!page.HasMore)
                break;

            var lastId = page.Data[^1].Id;
            if (string.IsNullOrWhiteSpace(lastId) || string.Equals(lastId, startingAfter, StringComparison.Ordinal))
                break;

            startingAfter = lastId;
        }

        return results;
    }

    private static bool IsStripeUpstreamException(Exception ex, CancellationToken cancellationToken) =>
        ex is StripeException or HttpRequestException
        || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    private static ProviderReconciliationOutcome MapUpstreamFailureOutcome(Guid providerAccountId, Exception ex)
    {
        var aggregateId = providerAccountId == Guid.Empty ? (Guid?)null : providerAccountId;
        if (ex is StripeException sx)
        {
            if (sx.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new ProviderReconciliationOutcome(
                    ReconciliationRunStatus.Failed,
                    [new NewReconciliationFinding(ReconciliationFindingSeverity.Critical, "ProviderAuthenticationFailed", aggregateId, $"Stripe authentication failed ({(int)sx.HttpStatusCode}): {sx.Message}")],
                    [],
                    [],
                    ProviderAccountHealthAction.AutoDegrade,
                    AccountHealthy: false,
                    BalancesChecked: false,
                    RateLimited: false);
            }

            if (sx.HttpStatusCode == HttpStatusCode.TooManyRequests)
            {
                return new ProviderReconciliationOutcome(
                    ReconciliationRunStatus.Failed,
                    [new NewReconciliationFinding(ReconciliationFindingSeverity.Warning, "ProviderRateLimited", aggregateId, $"Stripe API rate limit exceeded (429): {sx.Message}")],
                    [],
                    [],
                    ProviderAccountHealthAction.None,
                    AccountHealthy: true,
                    BalancesChecked: false,
                    RateLimited: true);
            }

            return new ProviderReconciliationOutcome(
                ReconciliationRunStatus.Failed,
                [new NewReconciliationFinding(ReconciliationFindingSeverity.Warning, "ProviderUnavailable", aggregateId, $"Stripe API failure: {sx.Message}")],
                [],
                [],
                ProviderAccountHealthAction.None,
                AccountHealthy: false,
                BalancesChecked: false,
                RateLimited: false);
        }

        return new ProviderReconciliationOutcome(
            ReconciliationRunStatus.Failed,
            [new NewReconciliationFinding(ReconciliationFindingSeverity.Warning, "ProviderUnavailable", aggregateId, $"Stripe upstream failure: {ex.Message}")],
            [],
            [],
            ProviderAccountHealthAction.None,
            AccountHealthy: false,
            BalancesChecked: false,
            RateLimited: false);
    }
}

file static class StripeAccountSnapshotExtensions
{
    public static string IdString(this StripeAccountSnapshot snapshot) => snapshot.ProviderAccountId.ToString("D");
}
