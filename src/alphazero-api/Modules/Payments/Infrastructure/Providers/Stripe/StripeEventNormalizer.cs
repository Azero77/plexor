using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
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

internal sealed class StripeEventNormalizer(
    IStripeWebhookLookup lookup,
    IPaymentSecretResolver secretResolver,
    IStripeClientFactory clientFactory,
    StripeOptions options,
    IClock clock,
    ILogger<StripeEventNormalizer> logger) : IProviderEventNormalizer
{
    private const string SignatureHeaderName = "Stripe-Signature";

    public string ProviderName => "stripe";

    public async Task<ErrorOr<VerifiedProviderWebhook>> VerifyAsync(
        IReadOnlyDictionary<string, string> headers,
        ReadOnlyMemory<byte> rawBody,
        string? callbackEventType,
        CancellationToken cancellationToken)
    {
        if (!TryGetHeader(headers, SignatureHeaderName, out var sigHeader) || string.IsNullOrWhiteSpace(sigHeader))
        {
            return Error.Unauthorized("Webhook.MissingSignature", "Missing Stripe-Signature header.");
        }

        string rawJson;
        bool? payloadLivemode;
        try
        {
            rawJson = Encoding.UTF8.GetString(rawBody.Span);
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return Error.Validation("Webhook.Payload", "Stripe webhook payload must be a JSON object.");

            payloadLivemode = doc.RootElement.TryGetProperty("livemode", out var livemodeEl)
                              && livemodeEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? livemodeEl.GetBoolean()
                : null;
        }
        catch (JsonException)
        {
            return Error.Validation("Webhook.Payload", "Stripe webhook payload must be valid UTF-8 JSON.");
        }

        var accounts = await lookup.GetStripeAccountsAsync(cancellationToken);
        var candidateAccounts = accounts
            .Where(a => a.Status != ProviderAccountStatus.Disabled)
            .Where(a => payloadLivemode is null || (a.Environment == ProviderEnvironment.Live) == payloadLivemode.Value)
            .ToArray();

        if (candidateAccounts.Length == 0)
        {
            return Error.Unauthorized("Webhook.InvalidSignature",
                "No matching active or degraded Stripe Provider Account is configured for this webhook.");
        }

        var utcNowUnix = new DateTimeOffset(PaymentTimestamps.NormalizeUtc(clock.Now), TimeSpan.Zero).ToUnixTimeSeconds();
        var tolerance = Math.Max(1, options.WebhookToleranceSeconds);

        var (verifiedEvent, matchedAccount, sawStaleValidSignature) = await TryVerifyWithAccountsAsync(
            candidateAccounts, rawJson, sigHeader, tolerance, utcNowUnix, bypassCache: false, cancellationToken);

        if (verifiedEvent is null && !sawStaleValidSignature)
        {
            (verifiedEvent, matchedAccount, sawStaleValidSignature) = await TryVerifyWithAccountsAsync(
                candidateAccounts, rawJson, sigHeader, tolerance, utcNowUnix, bypassCache: true, cancellationToken);
        }

        if (sawStaleValidSignature)
        {
            return Error.Unauthorized("Webhook.StaleSignature",
                "Stripe webhook signature timestamp is outside the allowed tolerance window.");
        }

        if (verifiedEvent is null || matchedAccount is null)
        {
            return Error.Unauthorized("Webhook.InvalidSignature",
                "Stripe webhook signature verification failed.");
        }

        var eventType = verifiedEvent.Type.Length > 64 ? verifiedEvent.Type[..64] : verifiedEvent.Type;
        var externalObjectId = ExtractExternalObjectId(verifiedEvent);

        return new VerifiedProviderWebhook(
            matchedAccount.ProviderAccountId,
            verifiedEvent.Id,
            eventType,
            externalObjectId,
            matchedAccount.Environment,
            verifiedEvent.Livemode,
            IsBatch: false);
    }

    public async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeAsync(
        StoredProviderWebhook webhook,
        CancellationToken cancellationToken)
    {
        Event stripeEvent;
        try
        {
            stripeEvent = EventUtility.ConstructEventWithoutVerification(
                webhook.PayloadJson,
                throwOnApiVersionMismatch: false);
        }
        catch (Exception ex) when (ex is StripeException or JsonException)
        {
            logger.LogWarning(ex, "Failed to parse Stripe webhook payload for EventId {EventId}.", webhook.EventId);
            return Error.Validation("Webhook.Payload", "Invalid Stripe webhook payload JSON.");
        }

        var accounts = await lookup.GetStripeAccountsAsync(cancellationToken);
        var account = accounts.FirstOrDefault(a =>
            a.ProviderAccountId == webhook.ProviderAccountId && a.Environment == webhook.Environment);
        if (account is null)
        {
            return Error.Conflict("Webhook.ProviderAccount",
                "Stripe webhook references an unknown or environment-mismatched Provider Account.");
        }

        if (stripeEvent.Livemode != (account.Environment == ProviderEnvironment.Live))
        {
            return Error.Conflict("Webhook.EnvironmentMismatch",
                "Stripe event livemode does not match the Provider Account environment.");
        }

        return stripeEvent.Type switch
        {
            "checkout.session.completed" or "checkout.session.async_payment_succeeded" =>
                await NormalizeCheckoutPaidAsync(stripeEvent, account, cancellationToken),

            "checkout.session.expired" or "checkout.session.async_payment_failed" =>
                await NormalizeCheckoutExpiredAsync(stripeEvent, account, cancellationToken),

            "refund.created" or "refund.updated" or "refund.failed" or "charge.refund.updated" =>
                await NormalizeRefundEventAsync(stripeEvent, account, cancellationToken),

            "charge.refunded" =>
                await NormalizeChargeRefundedAsync(stripeEvent, account, cancellationToken),

            "charge.dispute.created" =>
                await NormalizeDisputeCreatedAsync(stripeEvent, account, cancellationToken),

            "charge.dispute.funds_withdrawn" =>
                await NormalizeDisputeFundsWithdrawnAsync(stripeEvent, account, cancellationToken),

            "charge.dispute.funds_reinstated" =>
                await NormalizeDisputeFundsReinstatedAsync(stripeEvent, account, cancellationToken),

            "charge.dispute.closed" =>
                await NormalizeDisputeClosedAsync(stripeEvent, account, cancellationToken),

            "payout.paid" =>
                await NormalizePayoutPaidEventAsync(stripeEvent, account, cancellationToken),

            "payout.failed" or "payout.canceled" =>
                NormalizePayoutFailureOrCancelEvent(stripeEvent, account),

            _ => new NormalizedWebhookAction[]
            {
                new NormalizedWebhookAction.Ignored($"Ignored non-actionable Stripe event '{stripeEvent.Type}'.")
            }
        };
    }

    private async Task<(Event? VerifiedEvent, StripeAccountSnapshot? Account, bool SawStaleValidSignature)>
        TryVerifyWithAccountsAsync(
            IReadOnlyList<StripeAccountSnapshot> accounts,
            string rawJson,
            string sigHeader,
            long tolerance,
            long utcNowUnix,
            bool bypassCache,
            CancellationToken cancellationToken)
    {
        var sawStale = false;

        foreach (var account in accounts)
        {
            var secretResult = await secretResolver.ResolveAsync(
                account.WebhookSecretName,
                bypassCache: bypassCache,
                cancellationToken: cancellationToken);
            if (secretResult.IsError)
                continue;

            try
            {
                var evt = EventUtility.ConstructEvent(
                    rawJson,
                    sigHeader,
                    secretResult.Value,
                    tolerance,
                    utcNowUnix,
                    throwOnApiVersionMismatch: false);

                if (evt.Livemode != (account.Environment == ProviderEnvironment.Live))
                    continue;

                return (evt, account, false);
            }
            catch (StripeException)
            {
                // Distinguish a valid-but-stale signature from a forged signature.
                try
                {
                    var staleCandidate = EventUtility.ConstructEvent(
                        rawJson,
                        sigHeader,
                        secretResult.Value,
                        long.MaxValue,
                        utcNowUnix,
                        throwOnApiVersionMismatch: false);

                    if (staleCandidate.Livemode == (account.Environment == ProviderEnvironment.Live))
                        sawStale = true;
                }
                catch (StripeException)
                {
                    // Not valid for this account secret.
                }
            }
        }

        return (null, null, sawStale);
    }

    private async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeCheckoutPaidAsync(
        Event stripeEvent,
        StripeAccountSnapshot account,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.Data?.Object is not Session session)
            return Error.Validation("Webhook.Payload", "Stripe checkout event payload is missing a Checkout Session.");

        var isAsyncEvent = string.Equals(stripeEvent.Type, "checkout.session.async_payment_succeeded", StringComparison.Ordinal);
        var action = await NormalizePaidCheckoutSessionAsync(
            account,
            session,
            isAsyncEvent,
            cancellationToken);
        if (action.IsError) return action.Errors;
        return new[] { action.Value };
    }

    internal async Task<ErrorOr<NormalizedWebhookAction>> NormalizePaidCheckoutSessionAsync(
        StripeAccountSnapshot account,
        Session session,
        bool isAsyncPaymentEvent,
        CancellationToken cancellationToken,
        IStripeClient? client = null,
        BalanceTransaction? preloadedBalanceTransaction = null)
    {
        if (string.Equals(session.PaymentStatus, "unpaid", StringComparison.OrdinalIgnoreCase))
            return new NormalizedWebhookAction.Ignored($"Stripe session {session.Id} has payment_status = unpaid.");

        BalanceTransaction? bt = preloadedBalanceTransaction;
        string? paymentIntentId = session.PaymentIntentId ?? session.PaymentIntent?.Id;

        if (bt is null)
        {
            if (client is null)
            {
                var apiKey = await secretResolver.ResolveAsync(
                    account.CredentialSecretName,
                    bypassCache: false,
                    cancellationToken: cancellationToken);
                if (apiKey.IsError)
                    return apiKey.Errors;

                client = clientFactory.Create(apiKey.Value);
            }

            try
            {
                (bt, paymentIntentId) = await FetchCheckoutBalanceTransactionAsync(client, session, cancellationToken);
            }
            catch (StripeException ex) when (!StripeMoneyConverter.IsDefinitiveClientError(ex))
            {
                logger.LogWarning(ex, "Transient Stripe API failure fetching BalanceTransaction for session {SessionId}.", session.Id);
                return Error.Conflict("Stripe.TransientApiFailure", ex.Message);
            }
            catch (StripeException ex)
            {
                logger.LogWarning(ex, "Stripe API error fetching BalanceTransaction for session {SessionId}.", session.Id);
                return Error.Conflict("Stripe.ApiFailure", ex.Message);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                logger.LogWarning(ex, "Transient network failure fetching BalanceTransaction for session {SessionId}.", session.Id);
                return Error.Conflict("Stripe.TransientApiFailure", "Transient failure retrieving Stripe BalanceTransaction.");
            }
        }

        if (bt is null || string.IsNullOrWhiteSpace(bt.Id))
        {
            return Error.Conflict(
                "Stripe.BalanceTransactionPending",
                $"Stripe BalanceTransaction is not yet available for session '{session.Id}'.");
        }

        var settlementCurrency = StripeMoneyConverter.NormalizeCurrency(bt.Currency);
        var settlementGross = StripeMoneyConverter.FromMinorUnits(bt.Amount, settlementCurrency);
        if (settlementGross.IsError) return settlementGross.Errors;

        var providerFee = StripeMoneyConverter.FromMinorUnits(bt.Fee, settlementCurrency);
        if (providerFee.IsError) return providerFee.Errors;

        var occurredAt = PaymentTimestamps.NormalizeUtc(bt.Created);

        var (presentmentAmount, presentmentCurrency, presentmentError) = ResolvePresentment(session, settlementGross.Value, settlementCurrency);
        if (presentmentError is not null)
            return presentmentError.Value;

        var fxRate = StripeMoneyConverter.ComputeFxRate(
            presentmentAmount,
            presentmentCurrency,
            settlementGross.Value,
            settlementCurrency);

        var parsedSessionId = ExtractCheckoutSessionId(session);
        var expectation = await lookup.GetSessionExpectationAsync(
            parsedSessionId,
            account.ProviderAccountId,
            session.Id,
            cancellationToken);

        if (expectation is null)
        {
            return new NormalizedWebhookAction.UnappliedReceipt(
                account.ProviderAccountId,
                bt.Id,
                paymentIntentId,
                session.Id,
                ProviderTransactionType.Capture,
                settlementGross.Value,
                settlementCurrency,
                providerFee.Value,
                occurredAt,
                $"Unmatched Stripe capture for session {session.Id} ({settlementGross.Value} {settlementCurrency}).",
                "StripeSessionNotFound",
                null,
                ExpireLinkedSession: false,
                Severity: "Critical");
        }

        if (!string.Equals(expectation.SettlementCurrency, settlementCurrency, StringComparison.Ordinal)
            || expectation.LockedAmount != settlementGross.Value)
        {
            return new NormalizedWebhookAction.UnappliedReceipt(
                account.ProviderAccountId,
                bt.Id,
                paymentIntentId,
                session.Id,
                ProviderTransactionType.Capture,
                settlementGross.Value,
                settlementCurrency,
                providerFee.Value,
                occurredAt,
                $"Stripe capture mismatch for session {expectation.CheckoutSessionId}: expected {expectation.LockedAmount} {expectation.SettlementCurrency}, observed {settlementGross.Value} {settlementCurrency}.",
                "StripeCaptureMismatch",
                expectation.CheckoutSessionId,
                ExpireLinkedSession: true,
                Severity: "Critical");
        }

        var isAsyncOrLate = isAsyncPaymentEvent || expectation.Status == CheckoutSessionStatus.Expired;

        return new NormalizedWebhookAction.ExactCapture(
            expectation.CheckoutSessionId,
            account.ProviderAccountId,
            bt.Id,
            paymentIntentId,
            session.Id,
            settlementGross.Value,
            settlementCurrency,
            providerFee.Value,
            presentmentAmount,
            presentmentCurrency,
            fxRate,
            occurredAt,
            VerifiedLatePayment: isAsyncOrLate);
    }

    private async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeCheckoutExpiredAsync(
        Event stripeEvent,
        StripeAccountSnapshot account,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.Data?.Object is not Session session)
            return Error.Validation("Webhook.Payload", "Stripe checkout expiry event payload is missing a Checkout Session.");

        var parsedSessionId = ExtractCheckoutSessionId(session);
        var expectation = await lookup.GetSessionExpectationAsync(
            parsedSessionId,
            account.ProviderAccountId,
            session.Id,
            cancellationToken);

        if (expectation is null)
        {
            return new NormalizedWebhookAction[]
            {
                new NormalizedWebhookAction.Ignored($"Stripe expired session '{session.Id}' was not found locally.")
            };
        }

        var failureReason = string.Equals(stripeEvent.Type, "checkout.session.async_payment_failed", StringComparison.Ordinal)
            ? "async_payment_failed"
            : null;

        return new NormalizedWebhookAction[]
        {
            new NormalizedWebhookAction.CheckoutExpired(
                expectation.CheckoutSessionId,
                account.ProviderAccountId,
                session.Id,
                PaymentTimestamps.NormalizeUtc(stripeEvent.Created),
                failureReason)
        };
    }

    private async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeRefundEventAsync(
        Event stripeEvent,
        StripeAccountSnapshot account,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.Data?.Object is not StripeRefund refund)
            return Error.Validation("Webhook.Payload", "Stripe refund event payload is missing a Refund object.");

        var action = await NormalizeSingleRefundAsync(
            account,
            refund,
            stripeEvent.Type,
            stripeEvent.Created,
            refund.PaymentIntentId,
            refund.ChargeId,
            cancellationToken);
        if (action.IsError)
            return action.Errors;

        return new[] { action.Value };
    }

    private async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeChargeRefundedAsync(
        Event stripeEvent,
        StripeAccountSnapshot account,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.Data?.Object is not Charge charge)
            return Error.Validation("Webhook.Payload", "Stripe charge.refunded payload is missing a Charge object.");

        var refunds = charge.Refunds?.Data;
        if (refunds is null || refunds.Count == 0)
        {
            return new NormalizedWebhookAction[]
            {
                new NormalizedWebhookAction.Ignored($"Stripe charge.refunded '{charge.Id}' contained no refund rows.")
            };
        }

        var actions = new List<NormalizedWebhookAction>(refunds.Count);
        foreach (var refund in refunds)
        {
            var action = await NormalizeSingleRefundAsync(
                account,
                refund,
                stripeEvent.Type,
                stripeEvent.Created,
                refund.PaymentIntentId ?? charge.PaymentIntentId,
                refund.ChargeId ?? charge.Id,
                cancellationToken);
            if (action.IsError)
                return action.Errors;
            actions.Add(action.Value);
        }

        return actions;
    }

    internal async Task<ErrorOr<NormalizedWebhookAction>> NormalizeSingleRefundAsync(
        StripeAccountSnapshot account,
        StripeRefund refund,
        string stripeEventType,
        DateTime eventCreated,
        string? paymentIntentId,
        string? chargeId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(refund.Id))
            return Error.Validation("Webhook.Payload", "Stripe refund payload is missing an id.");

        var purchase = await lookup.FindPurchaseByPaymentIntentOrChargeAsync(
            account.ProviderAccountId,
            paymentIntentId,
            chargeId,
            cancellationToken);

        if (purchase is null)
        {
            return new NormalizedWebhookAction.ProviderAnomaly(
                account.ProviderAccountId,
                "LedgerVsProvider",
                "Critical",
                "UnappliedCaptureRefund",
                null,
                $"Stripe refund '{refund.Id}' references payment '{paymentIntentId ?? chargeId ?? "<unknown>"}' with no matching Purchase row.");
        }

        var status = MapRefundStatus(stripeEventType, refund.Status);
        Guid? localRefundId = refund.Metadata is not null
            && refund.Metadata.TryGetValue("refund_id", out var rawRefundId)
            && Guid.TryParse(rawRefundId, out var parsedRefundId)
            && parsedRefundId != Guid.Empty
            ? parsedRefundId
            : null;

        var reasonCode = MapRefundReasonCode(refund.Reason);

        if (status == NormalizedRefundNoticeStatus.Succeeded)
        {
            var btResult = await FetchRefundBalanceTransactionAsync(account, refund, cancellationToken);
            if (btResult.IsError)
                return btResult.Errors;

            var bt = btResult.Value;
            var currency = StripeMoneyConverter.NormalizeCurrency(bt.Currency);
            var amount = StripeMoneyConverter.FromMinorUnits(Math.Abs(bt.Amount), currency);
            if (amount.IsError) return amount.Errors;

            var returnedFee = 0m;
            if (bt.Fee < 0)
            {
                var feeResult = StripeMoneyConverter.FromMinorUnits(-bt.Fee, currency);
                if (feeResult.IsError) return feeResult.Errors;
                returnedFee = feeResult.Value;
            }

            return new NormalizedWebhookAction.RefundNotice(
                account.ProviderAccountId,
                purchase.PurchaseId,
                localRefundId,
                refund.Id,
                bt.Id,
                paymentIntentId ?? chargeId,
                refund.Id,
                NormalizedRefundNoticeStatus.Succeeded,
                amount.Value,
                currency,
                returnedFee,
                reasonCode,
                refund.Reason,
                PaymentTimestamps.NormalizeUtc(bt.Created));
        }

        var pendingCurrency = StripeMoneyConverter.NormalizeCurrency(
            string.IsNullOrWhiteSpace(refund.Currency) ? purchase.SettlementCurrency : refund.Currency);
        var pendingAmount = StripeMoneyConverter.FromMinorUnits(refund.Amount, pendingCurrency);
        if (pendingAmount.IsError) return pendingAmount.Errors;

        var occurredAt = refund.Created != default ? refund.Created : eventCreated;
        return new NormalizedWebhookAction.RefundNotice(
            account.ProviderAccountId,
            purchase.PurchaseId,
            localRefundId,
            refund.Id,
            null,
            paymentIntentId ?? chargeId,
            refund.Id,
            status,
            pendingAmount.Value,
            pendingCurrency,
            0m,
            reasonCode,
            refund.Reason,
            PaymentTimestamps.NormalizeUtc(occurredAt),
            FailureReason: status == NormalizedRefundNoticeStatus.Failed ? refund.FailureReason : null);
    }

    private async Task<ErrorOr<BalanceTransaction>> FetchRefundBalanceTransactionAsync(
        StripeAccountSnapshot account,
        StripeRefund refund,
        CancellationToken cancellationToken)
    {
        if (refund.BalanceTransaction is { Id: not null } embeddedBt)
            return embeddedBt;

        var apiKey = await secretResolver.ResolveAsync(
            account.CredentialSecretName,
            bypassCache: false,
            cancellationToken: cancellationToken);
        if (apiKey.IsError)
            return apiKey.Errors;

        var client = clientFactory.Create(apiKey.Value);
        var refundService = new RefundService(client);
        try
        {
            var hydrated = await refundService.GetAsync(
                refund.Id,
                new RefundGetOptions { Expand = ["balance_transaction"] },
                cancellationToken: cancellationToken);

            if (hydrated.BalanceTransaction is null || string.IsNullOrWhiteSpace(hydrated.BalanceTransaction.Id))
            {
                return Error.Conflict(
                    "Stripe.BalanceTransactionPending",
                    $"Stripe BalanceTransaction is not yet available for refund '{refund.Id}'.");
            }

            return hydrated.BalanceTransaction;
        }
        catch (StripeException ex) when (!StripeMoneyConverter.IsDefinitiveClientError(ex))
        {
            logger.LogWarning(ex, "Transient Stripe API failure fetching BalanceTransaction for refund {RefundId}.", refund.Id);
            return Error.Conflict("Stripe.TransientApiFailure", ex.Message);
        }
        catch (StripeException ex)
        {
            logger.LogWarning(ex, "Stripe API error fetching BalanceTransaction for refund {RefundId}.", refund.Id);
            return Error.Conflict("Stripe.ApiFailure", ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Transient network failure fetching BalanceTransaction for refund {RefundId}.", refund.Id);
            return Error.Conflict("Stripe.TransientApiFailure", "Transient failure retrieving Stripe refund BalanceTransaction.");
        }
    }

    private async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizePayoutPaidEventAsync(
        Event stripeEvent,
        StripeAccountSnapshot account,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.Data?.Object is not StripePayout payout)
            return Error.Validation("Webhook.Payload", "Stripe payout.paid payload is missing a Payout object.");

        var action = await NormalizePaidPayoutAsync(account, payout, stripeEvent.Created, cancellationToken);
        if (action.IsError) return action.Errors;
        return new[] { action.Value };
    }

    private ErrorOr<IReadOnlyList<NormalizedWebhookAction>> NormalizePayoutFailureOrCancelEvent(
        Event stripeEvent,
        StripeAccountSnapshot account)
    {
        if (stripeEvent.Data?.Object is not StripePayout payout || string.IsNullOrWhiteSpace(payout.Id))
            return Error.Validation("Webhook.Payload", "Stripe payout payload is missing a Payout object.");

        return new[]
        {
            NormalizeFailedOrCanceledPayout(account, payout, stripeEvent.Type)
        };
    }

    internal async Task<ErrorOr<NormalizedWebhookAction>> NormalizePaidPayoutAsync(
        StripeAccountSnapshot account,
        StripePayout payout,
        DateTime eventCreated,
        CancellationToken cancellationToken,
        IStripeClient? client = null)
    {
        if (string.IsNullOrWhiteSpace(payout.Id))
            return Error.Validation("Webhook.Payload", "Stripe payout payload is missing an id.");

        if (!string.Equals(payout.Status, "paid", StringComparison.OrdinalIgnoreCase))
            return new NormalizedWebhookAction.Ignored($"Stripe payout '{payout.Id}' has non-paid status '{payout.Status}'.");

        BalanceTransaction? bt = payout.BalanceTransaction is { Id: not null } embeddedBt ? embeddedBt : null;
        if (bt is null)
        {
            var btResult = await FetchPayoutBalanceTransactionAsync(account, payout, client, cancellationToken);
            if (btResult.IsError)
                return btResult.Errors;
            bt = btResult.Value;
        }

        var currency = StripeMoneyConverter.NormalizeCurrency(
            !string.IsNullOrWhiteSpace(payout.Currency) ? payout.Currency : bt.Currency);
        var payoutAmount = StripeMoneyConverter.FromMinorUnits(payout.Amount > 0 ? payout.Amount : Math.Abs(bt.Amount), currency);
        if (payoutAmount.IsError) return payoutAmount.Errors;

        var feeAmount = 0m;
        if (bt.Fee > 0)
        {
            var feeResult = StripeMoneyConverter.FromMinorUnits(bt.Fee, currency);
            if (feeResult.IsError) return feeResult.Errors;
            feeAmount = feeResult.Value;
        }

        var occurredAt = bt.Created != default
            ? PaymentTimestamps.NormalizeUtc(bt.Created)
            : payout.ArrivalDate != default
                ? PaymentTimestamps.NormalizeUtc(payout.ArrivalDate)
                : PaymentTimestamps.NormalizeUtc(payout.Created != default ? payout.Created : eventCreated);

        return new NormalizedWebhookAction.ProviderPayoutPaid(
            account.ProviderAccountId,
            bt.Id,
            payout.Id,
            payoutAmount.Value,
            currency,
            feeAmount,
            occurredAt,
            $"Stripe payout {payout.Id}");
    }

    internal static NormalizedWebhookAction NormalizeFailedOrCanceledPayout(
        StripeAccountSnapshot account,
        StripePayout payout,
        string eventType)
    {
        var isFailed = string.Equals(eventType, "payout.failed", StringComparison.Ordinal)
                       || string.Equals(payout.Status, "failed", StringComparison.OrdinalIgnoreCase);

        var severity = isFailed ? "Critical" : "Warning";
        var kind = isFailed ? "ProviderPayoutFailed" : "ProviderPayoutCanceled";
        var currency = string.IsNullOrWhiteSpace(payout.Currency) ? "UNK" : StripeMoneyConverter.NormalizeCurrency(payout.Currency);
        var amountText = $"{payout.Amount} {currency} (minor)";
        if (Money.TryGetExponent(currency, out _))
        {
            var major = StripeMoneyConverter.FromMinorUnits(payout.Amount, currency);
            if (!major.IsError)
                amountText = $"{major.Value} {currency}";
        }

        var failureInfo = string.IsNullOrWhiteSpace(payout.FailureCode) && string.IsNullOrWhiteSpace(payout.FailureMessage)
            ? "none"
            : $"{payout.FailureCode}: {payout.FailureMessage}".Trim(' ', ':');

        return new NormalizedWebhookAction.ProviderPayoutAnomaly(
            account.ProviderAccountId,
            payout.Id,
            severity,
            kind,
            $"Stripe payout '{payout.Id}' ({amountText}) {payout.Status ?? eventType}; failure={failureInfo}. Zero Bank Ledger write posted.");
    }

    private async Task<ErrorOr<BalanceTransaction>> FetchPayoutBalanceTransactionAsync(
        StripeAccountSnapshot account,
        StripePayout payout,
        IStripeClient? existingClient,
        CancellationToken cancellationToken)
    {
        if (existingClient is null)
        {
            var apiKey = await secretResolver.ResolveAsync(
                account.CredentialSecretName,
                bypassCache: false,
                cancellationToken: cancellationToken);
            if (apiKey.IsError)
                return apiKey.Errors;

            existingClient = clientFactory.Create(apiKey.Value);
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(payout.BalanceTransactionId))
            {
                var btService = new BalanceTransactionService(existingClient);
                var fetchedBt = await btService.GetAsync(payout.BalanceTransactionId, cancellationToken: cancellationToken);
                if (fetchedBt is not null && !string.IsNullOrWhiteSpace(fetchedBt.Id))
                    return fetchedBt;
            }

            var payoutService = new PayoutService(existingClient);
            var hydrated = await payoutService.GetAsync(
                payout.Id,
                new PayoutGetOptions { Expand = ["balance_transaction"] },
                cancellationToken: cancellationToken);

            if (hydrated.BalanceTransaction is null || string.IsNullOrWhiteSpace(hydrated.BalanceTransaction.Id))
            {
                return Error.Conflict(
                    "Stripe.BalanceTransactionPending",
                    $"Stripe BalanceTransaction is not yet available for payout '{payout.Id}'.");
            }

            return hydrated.BalanceTransaction;
        }
        catch (StripeException ex) when (!StripeMoneyConverter.IsDefinitiveClientError(ex))
        {
            logger.LogWarning(ex, "Transient Stripe API failure fetching BalanceTransaction for payout {PayoutId}.", payout.Id);
            return Error.Conflict("Stripe.TransientApiFailure", ex.Message);
        }
        catch (StripeException ex)
        {
            logger.LogWarning(ex, "Stripe API error fetching BalanceTransaction for payout {PayoutId}.", payout.Id);
            return Error.Conflict("Stripe.ApiFailure", ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Transient network failure fetching BalanceTransaction for payout {PayoutId}.", payout.Id);
            return Error.Conflict("Stripe.TransientApiFailure", "Transient failure retrieving Stripe payout BalanceTransaction.");
        }
    }

    internal async Task<ErrorOr<NormalizedWebhookAction>> NormalizeDisputeObjectAsync(
        StripeAccountSnapshot account,
        StripeDispute dispute,
        string eventType,
        DateTime eventCreated,
        CancellationToken cancellationToken) =>
        eventType switch
        {
            "charge.dispute.created" => (await NormalizeDisputeCreatedAsync(new Event { Created = eventCreated, Data = new EventData { Object = dispute } }, account, cancellationToken))
                .Then(list => list[0]),
            "charge.dispute.funds_withdrawn" => (await NormalizeDisputeFundsWithdrawnAsync(new Event { Created = eventCreated, Data = new EventData { Object = dispute } }, account, cancellationToken))
                .Then(list => list[0]),
            "charge.dispute.funds_reinstated" => (await NormalizeDisputeFundsReinstatedAsync(new Event { Created = eventCreated, Data = new EventData { Object = dispute } }, account, cancellationToken))
                .Then(list => list[0]),
            "charge.dispute.closed" => (await NormalizeDisputeClosedAsync(new Event { Created = eventCreated, Data = new EventData { Object = dispute } }, account, cancellationToken))
                .Then(list => list[0]),
            _ => new NormalizedWebhookAction.Ignored($"Ignored dispute event '{eventType}'.")
        };

    private async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeDisputeCreatedAsync(
        Event stripeEvent,
        StripeAccountSnapshot account,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.Data?.Object is not StripeDispute dispute)
            return Error.Validation("Webhook.Payload", "Stripe charge.dispute.created payload is missing a Dispute object.");

        var resolved = await ResolveDisputePurchaseAndAmountAsync(account, dispute, cancellationToken);
        if (resolved.IsError) return resolved.Errors;
        if (resolved.Value.Anomaly is { } anomaly) return new NormalizedWebhookAction[] { anomaly };

        var info = resolved.Value.Info!;
        var openedAt = PaymentTimestamps.NormalizeUtc(dispute.Created != default ? dispute.Created : stripeEvent.Created);

        return new NormalizedWebhookAction[]
        {
            new NormalizedWebhookAction.DisputeOpened(
                account.ProviderAccountId,
                info.PurchaseId,
                dispute.Id,
                info.Reason,
                info.Amount,
                info.Currency,
                openedAt)
        };
    }

    private async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeDisputeFundsWithdrawnAsync(
        Event stripeEvent,
        StripeAccountSnapshot account,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.Data?.Object is not StripeDispute dispute)
            return Error.Validation("Webhook.Payload", "Stripe charge.dispute.funds_withdrawn payload is missing a Dispute object.");

        var resolved = await ResolveDisputePurchaseAndAmountAsync(account, dispute, cancellationToken);
        if (resolved.IsError) return resolved.Errors;
        if (resolved.Value.Anomaly is { } anomaly) return new NormalizedWebhookAction[] { anomaly };

        var info = resolved.Value.Info!;
        var bt = FindDisputeWithdrawalBalanceTransaction(dispute);
        if (bt is null)
        {
            var hydrated = await FetchDisputeWithBalanceTransactionsAsync(account, dispute.Id, cancellationToken);
            if (hydrated.IsError) return hydrated.Errors;
            dispute = hydrated.Value;
            bt = FindDisputeWithdrawalBalanceTransaction(dispute);
        }

        if (bt is null || string.IsNullOrWhiteSpace(bt.Id))
        {
            return Error.Conflict(
                "Stripe.BalanceTransactionPending",
                $"Stripe withdrawal BalanceTransaction is not yet available for dispute '{dispute.Id}'.");
        }

        if (bt.Amount == 0)
            return Error.Validation("Webhook.Payload", $"Stripe dispute '{dispute.Id}' withdrawal BalanceTransaction has zero amount.");

        var btCurrency = StripeMoneyConverter.NormalizeCurrency(bt.Currency);
        if (!string.Equals(btCurrency, info.Currency, StringComparison.Ordinal))
        {
            return new NormalizedWebhookAction[]
            {
                new NormalizedWebhookAction.ProviderAnomaly(
                    account.ProviderAccountId,
                    "LedgerVsProvider",
                    "Critical",
                    "DisputeCurrencyMismatch",
                    info.PurchaseId,
                    $"Stripe dispute '{dispute.Id}' withdrawal BalanceTransaction currency '{btCurrency}' does not match Purchase settlement currency '{info.Currency}'.")
            };
        }

        var withdrawnAmount = StripeMoneyConverter.FromMinorUnits(Math.Abs(bt.Amount), btCurrency);
        if (withdrawnAmount.IsError) return withdrawnAmount.Errors;

        var disputeFee = 0m;
        if (bt.Fee > 0)
        {
            var feeResult = StripeMoneyConverter.FromMinorUnits(bt.Fee, btCurrency);
            if (feeResult.IsError) return feeResult.Errors;
            disputeFee = feeResult.Value;
        }

        var openedAt = PaymentTimestamps.NormalizeUtc(dispute.Created != default ? dispute.Created : stripeEvent.Created);
        var occurredAt = PaymentTimestamps.NormalizeUtc(bt.Created != default ? bt.Created : stripeEvent.Created);

        return new NormalizedWebhookAction[]
        {
            new NormalizedWebhookAction.DisputeFundsWithdrawn(
                account.ProviderAccountId,
                info.PurchaseId,
                dispute.Id,
                info.Reason,
                bt.Id,
                dispute.PaymentIntentId ?? dispute.ChargeId,
                dispute.Id,
                withdrawnAmount.Value,
                btCurrency,
                disputeFee,
                openedAt,
                occurredAt)
        };
    }

    private async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeDisputeFundsReinstatedAsync(
        Event stripeEvent,
        StripeAccountSnapshot account,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.Data?.Object is not StripeDispute dispute)
            return Error.Validation("Webhook.Payload", "Stripe charge.dispute.funds_reinstated payload is missing a Dispute object.");

        var resolved = await ResolveDisputePurchaseAndAmountAsync(account, dispute, cancellationToken);
        if (resolved.IsError) return resolved.Errors;
        if (resolved.Value.Anomaly is { } anomaly) return new NormalizedWebhookAction[] { anomaly };

        var info = resolved.Value.Info!;
        var bt = FindDisputeReinstatementBalanceTransaction(dispute);
        if (bt is null)
        {
            var hydrated = await FetchDisputeWithBalanceTransactionsAsync(account, dispute.Id, cancellationToken);
            if (hydrated.IsError) return hydrated.Errors;
            dispute = hydrated.Value;
            bt = FindDisputeReinstatementBalanceTransaction(dispute);
        }

        if (bt is null || string.IsNullOrWhiteSpace(bt.Id))
        {
            return Error.Conflict(
                "Stripe.BalanceTransactionPending",
                $"Stripe reinstatement BalanceTransaction is not yet available for dispute '{dispute.Id}'.");
        }

        if (bt.Amount == 0)
            return Error.Validation("Webhook.Payload", $"Stripe dispute '{dispute.Id}' reinstatement BalanceTransaction has zero amount.");

        var btCurrency = StripeMoneyConverter.NormalizeCurrency(bt.Currency);
        if (!string.Equals(btCurrency, info.Currency, StringComparison.Ordinal))
        {
            return new NormalizedWebhookAction[]
            {
                new NormalizedWebhookAction.ProviderAnomaly(
                    account.ProviderAccountId,
                    "LedgerVsProvider",
                    "Critical",
                    "DisputeCurrencyMismatch",
                    info.PurchaseId,
                    $"Stripe dispute '{dispute.Id}' reinstatement BalanceTransaction currency '{btCurrency}' does not match Purchase settlement currency '{info.Currency}'.")
            };
        }

        var reinstatedAmount = StripeMoneyConverter.FromMinorUnits(Math.Abs(bt.Amount), btCurrency);
        if (reinstatedAmount.IsError) return reinstatedAmount.Errors;

        var refundedFee = 0m;
        if (bt.Fee < 0)
        {
            var feeResult = StripeMoneyConverter.FromMinorUnits(-bt.Fee, btCurrency);
            if (feeResult.IsError) return feeResult.Errors;
            refundedFee = feeResult.Value;
        }

        var occurredAt = PaymentTimestamps.NormalizeUtc(bt.Created != default ? bt.Created : stripeEvent.Created);

        return new NormalizedWebhookAction[]
        {
            new NormalizedWebhookAction.DisputeFundsReinstated(
                account.ProviderAccountId,
                info.PurchaseId,
                dispute.Id,
                bt.Id,
                dispute.PaymentIntentId ?? dispute.ChargeId,
                dispute.Id,
                reinstatedAmount.Value,
                btCurrency,
                refundedFee,
                occurredAt)
        };
    }

    private async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeDisputeClosedAsync(
        Event stripeEvent,
        StripeAccountSnapshot account,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.Data?.Object is not StripeDispute dispute)
            return Error.Validation("Webhook.Payload", "Stripe charge.dispute.closed payload is missing a Dispute object.");

        var resolved = await ResolveDisputePurchaseAndAmountAsync(account, dispute, cancellationToken);
        if (resolved.IsError) return resolved.Errors;
        if (resolved.Value.Anomaly is { } anomaly) return new NormalizedWebhookAction[] { anomaly };

        DisputeStatus? outcome = dispute.Status?.Trim().ToLowerInvariant() switch
        {
            "won" or "warning_closed" => DisputeStatus.Won,
            "lost" => DisputeStatus.Lost,
            _ => null
        };

        if (outcome is null)
        {
            return new NormalizedWebhookAction[]
            {
                new NormalizedWebhookAction.Ignored($"Ignored non-terminal Stripe dispute.closed status '{dispute.Status}'.")
            };
        }

        var info = resolved.Value.Info!;
        var openedAt = PaymentTimestamps.NormalizeUtc(dispute.Created != default ? dispute.Created : stripeEvent.Created);
        var closedAt = PaymentTimestamps.NormalizeUtc(stripeEvent.Created);

        return new NormalizedWebhookAction[]
        {
            new NormalizedWebhookAction.DisputeClosed(
                account.ProviderAccountId,
                info.PurchaseId,
                dispute.Id,
                info.Reason,
                outcome.Value,
                info.Amount,
                info.Currency,
                openedAt,
                closedAt,
                $"stripe_status:{dispute.Status}")
        };
    }

    private async Task<ErrorOr<(DisputeResolvedInfo? Info, NormalizedWebhookAction.ProviderAnomaly? Anomaly)>>
        ResolveDisputePurchaseAndAmountAsync(
            StripeAccountSnapshot account,
            StripeDispute dispute,
            CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(dispute.Id))
            return Error.Validation("Webhook.Payload", "Stripe dispute payload is missing an id.");

        var purchase = await lookup.FindPurchaseByPaymentIntentOrChargeAsync(
            account.ProviderAccountId,
            dispute.PaymentIntentId,
            dispute.ChargeId,
            cancellationToken);

        if (purchase is null)
        {
            var paymentRef = dispute.PaymentIntentId ?? dispute.ChargeId ?? "<unknown>";
            return (null, new NormalizedWebhookAction.ProviderAnomaly(
                account.ProviderAccountId,
                "LedgerVsProvider",
                "Warning",
                UnappliedCaptureDisputeFinding.Kind,
                null,
                UnappliedCaptureDisputeFinding.FormatDetail(dispute.Id, paymentRef)));
        }

        var currency = StripeMoneyConverter.NormalizeCurrency(
            string.IsNullOrWhiteSpace(dispute.Currency) ? purchase.SettlementCurrency : dispute.Currency);
        if (!string.Equals(currency, purchase.SettlementCurrency, StringComparison.Ordinal))
        {
            return (null, new NormalizedWebhookAction.ProviderAnomaly(
                account.ProviderAccountId,
                "LedgerVsProvider",
                "Critical",
                "DisputeCurrencyMismatch",
                purchase.PurchaseId,
                $"Stripe dispute '{dispute.Id}' currency '{currency}' does not match Purchase '{purchase.PurchaseId}' settlement currency '{purchase.SettlementCurrency}'."));
        }

        var amount = StripeMoneyConverter.FromMinorUnits(dispute.Amount, currency);
        if (amount.IsError) return amount.Errors;

        var reason = string.IsNullOrWhiteSpace(dispute.Reason) ? "general" : dispute.Reason.Trim();
        if (reason.Length > 64) reason = reason[..64];

        return (new DisputeResolvedInfo(purchase.PurchaseId, amount.Value, currency, reason), null);
    }

    private async Task<ErrorOr<StripeDispute>> FetchDisputeWithBalanceTransactionsAsync(
        StripeAccountSnapshot account,
        string disputeId,
        CancellationToken cancellationToken)
    {
        var apiKey = await secretResolver.ResolveAsync(
            account.CredentialSecretName,
            bypassCache: false,
            cancellationToken: cancellationToken);
        if (apiKey.IsError)
            return apiKey.Errors;

        var client = clientFactory.Create(apiKey.Value);
        var disputeService = new DisputeService(client);
        try
        {
            return await disputeService.GetAsync(
                disputeId,
                new DisputeGetOptions { Expand = ["balance_transactions"] },
                cancellationToken: cancellationToken);
        }
        catch (StripeException ex) when (!StripeMoneyConverter.IsDefinitiveClientError(ex))
        {
            logger.LogWarning(ex, "Transient Stripe API failure fetching Dispute {DisputeId}.", disputeId);
            return Error.Conflict("Stripe.TransientApiFailure", ex.Message);
        }
        catch (StripeException ex)
        {
            logger.LogWarning(ex, "Stripe API error fetching Dispute {DisputeId}.", disputeId);
            return Error.Conflict("Stripe.ApiFailure", ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Transient network failure fetching Dispute {DisputeId}.", disputeId);
            return Error.Conflict("Stripe.TransientApiFailure", "Transient failure retrieving Stripe Dispute.");
        }
    }

    private static BalanceTransaction? FindDisputeWithdrawalBalanceTransaction(StripeDispute dispute) =>
        dispute.BalanceTransactions?.FirstOrDefault(bt =>
            !string.IsNullOrWhiteSpace(bt.Id)
            && (string.Equals(bt.ReportingCategory, "dispute", StringComparison.OrdinalIgnoreCase)
                || (bt.Amount < 0 && !string.Equals(bt.ReportingCategory, "dispute_reversal", StringComparison.OrdinalIgnoreCase))));

    private static BalanceTransaction? FindDisputeReinstatementBalanceTransaction(StripeDispute dispute) =>
        dispute.BalanceTransactions?.FirstOrDefault(bt =>
            !string.IsNullOrWhiteSpace(bt.Id)
            && (string.Equals(bt.ReportingCategory, "dispute_reversal", StringComparison.OrdinalIgnoreCase)
                || (bt.Amount > 0 && !string.Equals(bt.ReportingCategory, "dispute", StringComparison.OrdinalIgnoreCase))));

    private sealed record DisputeResolvedInfo(Guid PurchaseId, decimal Amount, string Currency, string Reason);

    private static NormalizedRefundNoticeStatus MapRefundStatus(string stripeEventType, string? status)
    {
        if (string.Equals(stripeEventType, "refund.failed", StringComparison.Ordinal)
            || string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizedRefundNoticeStatus.Failed;
        }

        if (string.Equals(status, "succeeded", StringComparison.OrdinalIgnoreCase))
            return NormalizedRefundNoticeStatus.Succeeded;

        return NormalizedRefundNoticeStatus.Pending;
    }

    private static RefundReasonCode MapRefundReasonCode(string? reason) => reason switch
    {
        "requested_by_customer" => RefundReasonCode.RequestedByCustomer,
        "duplicate" => RefundReasonCode.Duplicate,
        "fraudulent" => RefundReasonCode.Fraudulent,
        _ => RefundReasonCode.Other
    };

    private static async Task<(BalanceTransaction? BalanceTransaction, string? PaymentIntentId)>
        FetchCheckoutBalanceTransactionAsync(
            IStripeClient client,
            Session session,
            CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(session.PaymentIntentId))
        {
            var piService = new PaymentIntentService(client);
            var pi = await piService.GetAsync(
                session.PaymentIntentId,
                new PaymentIntentGetOptions
                {
                    Expand = ["latest_charge.balance_transaction"]
                },
                cancellationToken: cancellationToken);

            return (pi.LatestCharge?.BalanceTransaction, pi.Id);
        }

        var sessionService = new SessionService(client);
        var hydrated = await sessionService.GetAsync(
            session.Id,
            new SessionGetOptions
            {
                Expand = ["payment_intent.latest_charge.balance_transaction"]
            },
            cancellationToken: cancellationToken);

        return (hydrated.PaymentIntent?.LatestCharge?.BalanceTransaction, hydrated.PaymentIntentId ?? hydrated.PaymentIntent?.Id);
    }

    private static (decimal Amount, string Currency, Error? Error) ResolvePresentment(
        Session session,
        decimal fallbackSettlementAmount,
        string fallbackSettlementCurrency)
    {
        if (session.PresentmentDetails is { PresentmentAmount: > 0 } pd
            && !string.IsNullOrWhiteSpace(pd.PresentmentCurrency))
        {
            var currency = StripeMoneyConverter.NormalizeCurrency(pd.PresentmentCurrency);
            var converted = StripeMoneyConverter.FromMinorUnits(pd.PresentmentAmount, currency);
            return converted.IsError
                ? (0m, string.Empty, converted.FirstError)
                : (converted.Value, currency, null);
        }

        if (session.AmountTotal is > 0 && !string.IsNullOrWhiteSpace(session.Currency))
        {
            var currency = StripeMoneyConverter.NormalizeCurrency(session.Currency);
            var converted = StripeMoneyConverter.FromMinorUnits(session.AmountTotal.Value, currency);
            return converted.IsError
                ? (0m, string.Empty, converted.FirstError)
                : (converted.Value, currency, null);
        }

        return (fallbackSettlementAmount, fallbackSettlementCurrency, null);
    }

    private static Guid? ExtractCheckoutSessionId(Session session)
    {
        if (Guid.TryParse(session.ClientReferenceId, out var fromRef) && fromRef != Guid.Empty)
            return fromRef;

        if (session.Metadata is not null
            && session.Metadata.TryGetValue("checkout_session_id", out var raw)
            && Guid.TryParse(raw, out var fromMeta)
            && fromMeta != Guid.Empty)
        {
            return fromMeta;
        }

        return null;
    }

    private static string? ExtractExternalObjectId(Event evt) =>
        evt.Data?.Object switch
        {
            IHasId hasId when !string.IsNullOrWhiteSpace(hasId.Id) =>
                hasId.Id.Length > 255 ? hasId.Id[..255] : hasId.Id,
            _ => null
        };

    private static bool TryGetHeader(
        IReadOnlyDictionary<string, string> headers,
        string name,
        out string value)
    {
        if (headers.TryGetValue(name, out var exact))
        {
            value = exact;
            return true;
        }

        foreach (var pair in headers)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }
}
