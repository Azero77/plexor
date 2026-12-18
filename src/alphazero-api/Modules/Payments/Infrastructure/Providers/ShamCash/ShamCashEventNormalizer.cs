using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Shared.Domain;
using ErrorOr;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public sealed class ShamCashEventNormalizer(
    IShamCashSessionLookup lookup,
    ShamCashApiClient apiClient,
    IPaymentSecretResolver secretResolver,
    ShamCashOptions options,
    IClock clock,
    ILogger<ShamCashEventNormalizer> logger) : IProviderEventNormalizer
{
    private const int CorrelationLookbackMinutes = 65;
    private const int CorrelationFallbackLookbackHours = 48;
    private const int CorrelationLookaheadMinutes = 5;

    public string ProviderName => "sham-cash";

    public async Task<ErrorOr<VerifiedProviderWebhook>> VerifyAsync(
        IReadOnlyDictionary<string, string> headers,
        ReadOnlyMemory<byte> rawBody,
        string? callbackEventType,
        CancellationToken cancellationToken)
    {
        if (!TryGetHeader(headers, ShamCashSignatureVerifier.EventIdHeaderName, out var eventId)
            || string.IsNullOrWhiteSpace(eventId)
            || eventId.Length > 255)
        {
            return Error.Unauthorized("Webhook.MissingEventId", "Missing or invalid X-ShamCash-Event-ID header.");
        }

        TryGetHeader(headers, ShamCashSignatureVerifier.SignatureHeaderName, out var signatureHeader);
        var parsedSig = ShamCashSignatureVerifier.ParseAndValidateTimestamp(signatureHeader, clock.Now);
        if (parsedSig.IsError)
            return parsedSig.Errors;

        var accounts = await lookup.GetShamCashAccountsAsync(cancellationToken);
        if (accounts.Count == 0)
        {
            return Error.Unauthorized("Webhook.InvalidSignature",
                "No ShamCash Provider Accounts are configured to verify webhook signatures.");
        }

        var verifiedSecrets = await VerifyAgainstConfiguredSecretsAsync(
            parsedSig.Value, rawBody, accounts, cancellationToken);
        if (verifiedSecrets.Count == 0)
        {
            return Error.Unauthorized("Webhook.InvalidSignature",
                "ShamCash webhook signature verification failed.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(rawBody);
        }
        catch (JsonException)
        {
            return Error.Validation("Webhook.Payload", "ShamCash webhook payload must be valid UTF-8 JSON.");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return Error.Validation("Webhook.Payload", "ShamCash webhook payload must be a JSON batch array.");

            var accountsByExternalId = accounts.ToDictionary(a => a.ExternalAccountId, StringComparer.Ordinal);
            var matchedAccounts = new List<ShamCashAccountSnapshot>();
            string? inferredEventType = null;

            foreach (var group in document.RootElement.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object
                    || !group.TryGetProperty("account_id", out var accountIdEl)
                    || accountIdEl.ValueKind != JsonValueKind.String)
                {
                    return Error.Validation("Webhook.Payload", "Each ShamCash batch item must contain an account_id.");
                }

                var externalAccountId = accountIdEl.GetString();
                if (string.IsNullOrWhiteSpace(externalAccountId)
                    || !accountsByExternalId.TryGetValue(externalAccountId, out var account))
                {
                    return Error.Validation("Webhook.ProviderAccount",
                        $"ShamCash batch references unknown account_id '{externalAccountId}'.");
                }

                if (!verifiedSecrets.Contains(account.WebhookSecretName))
                {
                    return Error.Unauthorized("Webhook.InvalidSignature",
                        $"Webhook signature did not verify against account '{externalAccountId}'.");
                }

                matchedAccounts.Add(account);

                if (inferredEventType is null)
                {
                    if (group.TryGetProperty("invoices", out _))
                        inferredEventType = "invoice";
                    else if (group.TryGetProperty("transactions", out _))
                        inferredEventType = "transactions";
                }
            }

            var effectiveAccounts = matchedAccounts.Count > 0
                ? matchedAccounts
                : accounts.Where(a => verifiedSecrets.Contains(a.WebhookSecretName)).ToList();

            var environments = effectiveAccounts.Select(a => a.Environment).Distinct().ToArray();
            if (environments.Length != 1)
            {
                return Error.Validation("Webhook.ProviderAccount",
                    "ShamCash webhook batch cannot mix Test and Live Provider Accounts.");
            }

            var environment = environments[0];
            var matchedAccountIds = matchedAccounts
                .Select(a => a.ProviderAccountId)
                .Distinct()
                .ToArray();

            Guid? singleAccountId = matchedAccountIds.Length == 1 ? matchedAccountIds[0] : null;
            var eventType = !string.IsNullOrWhiteSpace(callbackEventType)
                ? callbackEventType
                : inferredEventType ?? "sham-cash";

            return new VerifiedProviderWebhook(
                singleAccountId,
                eventId.Trim(),
                eventType,
                null,
                environment,
                environment == ProviderEnvironment.Live,
                matchedAccountIds,
                IsBatch: true);
        }
    }

    public async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeAsync(
        StoredProviderWebhook webhook,
        CancellationToken cancellationToken)
    {
        var accounts = await lookup.GetShamCashAccountsAsync(cancellationToken);
        var accountsByExternalId = accounts
            .Where(a => a.Environment == webhook.Environment)
            .ToDictionary(a => a.ExternalAccountId, StringComparer.Ordinal);

        if (string.Equals(webhook.EventType, "invoice", StringComparison.OrdinalIgnoreCase))
            return await NormalizeInvoiceWebhookAsync(webhook, accountsByExternalId, cancellationToken);

        if (string.Equals(webhook.EventType, "transactions", StringComparison.OrdinalIgnoreCase))
            return await NormalizeTransactionsWebhookAsync(webhook, accountsByExternalId, cancellationToken);

        return Error.Validation("Webhook.UnsupportedEventType",
            $"Unsupported ShamCash webhook event type '{webhook.EventType}'.");
    }

    private async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeInvoiceWebhookAsync(
        StoredProviderWebhook webhook,
        IReadOnlyDictionary<string, ShamCashAccountSnapshot> accountsByExternalId,
        CancellationToken cancellationToken)
    {
        List<ShamCashWebhookInvoiceBatchDto>? batches;
        try
        {
            batches = JsonSerializer.Deserialize<List<ShamCashWebhookInvoiceBatchDto>>(
                webhook.PayloadJson, ShamCashJson.Options);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid ShamCash /invoice batch JSON for webhook {EventId}.", webhook.EventId);
            return Error.Validation("Webhook.Payload", "Invalid ShamCash /invoice webhook payload.");
        }

        if (batches is null || batches.Count == 0)
            return Array.Empty<NormalizedWebhookAction>();

        var actions = new List<NormalizedWebhookAction>();
        foreach (var batch in batches)
        {
            if (!accountsByExternalId.TryGetValue(batch.AccountId, out var account))
            {
                return Error.Conflict("Webhook.ProviderAccount",
                    $"ShamCash /invoice batch references unknown account_id '{batch.AccountId}'.");
            }

            foreach (var invoice in batch.Invoices)
            {
                var action = await NormalizeSingleInvoiceAsync(
                    account, invoice, NormalizeUtc(webhook.ReceivedAt), cancellationToken);
                actions.Add(action);
            }
        }

        return actions;
    }

    internal async Task<NormalizedWebhookAction> NormalizeSingleInvoiceAsync(
        ShamCashAccountSnapshot account,
        ShamCashInvoiceDto invoice,
        DateTime receivedAtUtc,
        CancellationToken cancellationToken)
    {
        Guid? orderSessionId = Guid.TryParse(invoice.OrderId, out var parsedOrderId) ? parsedOrderId : null;
        var candidate = await lookup.FindSessionByOrderOrExternalIdAsync(
            account.ProviderAccountId, orderSessionId, invoice.InvoiceId, cancellationToken);

        if (invoice.Payment is null)
        {
            if (invoice.Status.Equals("expired", StringComparison.OrdinalIgnoreCase)
                || invoice.Status.Equals("cancelled", StringComparison.OrdinalIgnoreCase))
            {
                if (candidate is not null
                    && (candidate.ExternalCheckoutId is null || candidate.ExternalCheckoutId == invoice.InvoiceId))
                {
                    logger.LogInformation(
                        "ShamCash invoice {InvoiceId} normalized as CheckoutExpired for session {SessionId} (status={Status}).",
                        invoice.InvoiceId, candidate.SessionId, invoice.Status);
                    return new NormalizedWebhookAction.CheckoutExpired(
                        candidate.SessionId,
                        account.ProviderAccountId,
                        invoice.InvoiceId,
                        NormalizeUtc(invoice.ExpiresAt));
                }

                return new NormalizedWebhookAction.Ignored(
                    $"Closed unpaid ShamCash invoice '{invoice.InvoiceId}' has no matching local session.");
            }

            return new NormalizedWebhookAction.Ignored(
                $"ShamCash invoice '{invoice.InvoiceId}' has status '{invoice.Status}' with no payment.");
        }

        var action = EvaluateInvoicePayment(account, invoice, invoice.Payment, candidate, receivedAtUtc);
        LogNormalizedAction("invoice", invoice.Payment.TransactionId, invoice.InvoiceId, action);
        return action;
    }

    private async Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeTransactionsWebhookAsync(
        StoredProviderWebhook webhook,
        IReadOnlyDictionary<string, ShamCashAccountSnapshot> accountsByExternalId,
        CancellationToken cancellationToken)
    {
        List<ShamCashWebhookTransactionsBatchDto>? batches;
        try
        {
            batches = JsonSerializer.Deserialize<List<ShamCashWebhookTransactionsBatchDto>>(
                webhook.PayloadJson, ShamCashJson.Options);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid ShamCash /transactions batch JSON for webhook {EventId}.", webhook.EventId);
            return Error.Validation("Webhook.Payload", "Invalid ShamCash /transactions webhook payload.");
        }

        if (batches is null || batches.Count == 0)
            return Array.Empty<NormalizedWebhookAction>();

        var actions = new List<NormalizedWebhookAction>();
        var receivedAtUtc = NormalizeUtc(webhook.ReceivedAt);

        foreach (var batch in batches)
        {
            if (!accountsByExternalId.TryGetValue(batch.AccountId, out var account))
            {
                return Error.Conflict("Webhook.ProviderAccount",
                    $"ShamCash /transactions batch references unknown account_id '{batch.AccountId}'.");
            }

            foreach (var tx in batch.Transactions)
            {
                if (tx.Direction.Equals("outgoing", StringComparison.OrdinalIgnoreCase))
                {
                    actions.Add(new NormalizedWebhookAction.OutgoingTransfer(
                        account.ProviderAccountId,
                        tx.TransactionId,
                        null,
                        null,
                        tx.Amount,
                        tx.Currency,
                        0m,
                        NormalizeUtc(tx.OccurredAt),
                        $"Outgoing ShamCash transfer {tx.TransactionId} to {tx.PeerAddress ?? "unknown"}"));
                    continue;
                }

                if (!tx.Direction.Equals("incoming", StringComparison.OrdinalIgnoreCase))
                {
                    actions.Add(new NormalizedWebhookAction.Ignored(
                        $"Unsupported ShamCash transaction direction '{tx.Direction}'."));
                    continue;
                }

                var actionResult = await NormalizeIncomingTransactionAsync(
                    account, tx, receivedAtUtc, cancellationToken);
                if (actionResult.IsError)
                    return actionResult.Errors;

                actions.Add(actionResult.Value);
            }
        }

        return actions;
    }

    internal async Task<ErrorOr<NormalizedWebhookAction>> NormalizeIncomingTransactionAsync(
        ShamCashAccountSnapshot account,
        ShamCashWebhookTransactionDto tx,
        DateTime receivedAtUtc,
        CancellationToken cancellationToken)
    {
        var occurredAtUtc = NormalizeUtc(tx.OccurredAt);

        if (string.IsNullOrWhiteSpace(tx.PaymentNote)
            || !tx.PaymentNote.StartsWith("AZ1-", StringComparison.Ordinal))
        {
            return new NormalizedWebhookAction.UnappliedReceipt(
                account.ProviderAccountId,
                tx.TransactionId,
                null,
                null,
                ProviderTransactionType.Transfer,
                tx.Amount,
                tx.Currency,
                0m,
                occurredAtUtc,
                $"Unmatched incoming ShamCash transfer {tx.TransactionId}",
                "UnmatchedTransfer");
        }

        var noteSecretName = options.ResolveNoteHmacSecretName(account.ProviderAccountId, account.ExternalAccountId);
        if (string.IsNullOrWhiteSpace(noteSecretName))
        {
            return Error.Conflict(ShamCashErrorCodes.NoteHmacSecretMissing,
                "ShamCash payment note HMAC secret is not configured.");
        }

        if (string.Equals(noteSecretName, account.CredentialSecretName, StringComparison.Ordinal)
            || string.Equals(noteSecretName, account.WebhookSecretName, StringComparison.Ordinal))
        {
            return Error.Conflict(ShamCashErrorCodes.NoteHmacSecretNotIsolated,
                "ShamCash payment note HMAC secret must be isolated from credential and webhook secrets.");
        }

        var noteKey = await secretResolver.ResolveAsync(noteSecretName, bypassCache: false, cancellationToken);
        if (noteKey.IsError)
            return noteKey.Errors;

        var candidates = await lookup.FindCandidateSessionsInWindowAsync(
            account.ProviderAccountId,
            occurredAtUtc.AddMinutes(-CorrelationLookbackMinutes),
            occurredAtUtc.AddMinutes(CorrelationLookaheadMinutes),
            cancellationToken);

        ShamCashSessionCandidate? matched = null;
        foreach (var candidate in candidates)
        {
            var expectedNote = ShamCashPaymentNoteGenerator.Generate(noteKey.Value, candidate.SessionId);
            if (string.Equals(expectedNote, tx.PaymentNote, StringComparison.Ordinal))
            {
                matched = candidate;
                break;
            }
        }

        if (matched is null && tx.PaymentNote.StartsWith("AZ1-", StringComparison.Ordinal))
        {
            var fallbackCandidates = await lookup.FindCandidateSessionsInWindowAsync(
                account.ProviderAccountId,
                occurredAtUtc.AddHours(-CorrelationFallbackLookbackHours),
                occurredAtUtc.AddMinutes(-CorrelationLookbackMinutes),
                cancellationToken);

            foreach (var candidate in fallbackCandidates)
            {
                var expectedNote = ShamCashPaymentNoteGenerator.Generate(noteKey.Value, candidate.SessionId);
                if (string.Equals(expectedNote, tx.PaymentNote, StringComparison.Ordinal))
                {
                    matched = candidate;
                    logger.LogInformation(
                        "ShamCash transaction {TransactionId} matched session {SessionId} via {FallbackHours}h fallback window.",
                        tx.TransactionId, candidate.SessionId, CorrelationFallbackLookbackHours);
                    break;
                }
            }
        }

        if (matched is null)
        {
            logger.LogInformation(
                "ShamCash incoming transaction {TransactionId} for account {ProviderAccountId} normalized as UnappliedReceipt (UnmatchedPaymentNote).",
                tx.TransactionId, account.ProviderAccountId);
            return new NormalizedWebhookAction.UnappliedReceipt(
                account.ProviderAccountId,
                tx.TransactionId,
                null,
                null,
                ProviderTransactionType.Transfer,
                tx.Amount,
                tx.Currency,
                0m,
                occurredAtUtc,
                $"Unmatched incoming ShamCash transfer {tx.TransactionId} with note {tx.PaymentNote}",
                "UnmatchedPaymentNote");
        }

        // Enrich outside any DB transaction via GET /invoices/{id} or idempotent POST /invoices replay.
        ErrorOr<ShamCashInvoiceDto> invoiceResult;
        if (!string.IsNullOrWhiteSpace(matched.ExternalCheckoutId))
        {
            invoiceResult = await apiClient.GetInvoiceAsync(
                account.CredentialSecretName,
                account.ExternalAccountId,
                matched.ExternalCheckoutId,
                cancellationToken);
        }
        else
        {
            var replayPayload = new ShamCashCreateInvoiceRequest
            {
                AccountId = account.ExternalAccountId,
                PaymentNote = tx.PaymentNote,
                Amount = ShamCashJson.FormatAmount(matched.LockedAmount),
                Currency = matched.LockedCurrency,
                ExpiresInMinutes = ShamCashCheckoutProvider.InvoiceExpiryMinutes,
                Hosted = true,
                OrderId = matched.SessionId.ToString("D")
            };

            invoiceResult = await apiClient.CreateInvoiceAsync(
                account.CredentialSecretName,
                account.ExternalAccountId,
                replayPayload,
                matched.SessionId,
                cancellationToken);
        }

        if (invoiceResult.IsError)
            return invoiceResult.Errors;

        var invoice = invoiceResult.Value;
        if (invoice.Payment is not null
            && string.Equals(invoice.Payment.TransactionId, tx.TransactionId, StringComparison.Ordinal))
        {
            var enrichedAction = EvaluateInvoicePayment(account, invoice, invoice.Payment, matched, receivedAtUtc);
            LogNormalizedAction("transactions", tx.TransactionId, invoice.InvoiceId, enrichedAction);
            return enrichedAction;
        }

        var invoiceExpiresAtUtc = NormalizeUtc(invoice.ExpiresAt);
        var reason = invoice.Payment is not null || matched.Status == "Completed"
            ? "DuplicateSessionReceipt"
            : invoice.Status.Equals("expired", StringComparison.OrdinalIgnoreCase)
              || occurredAtUtc >= invoiceExpiresAtUtc
                ? "AfterWindowPayment"
                : "InvoicePaymentMismatch";

        var expireSession = matched.Status == "Pending"
                            && (!invoice.Active
                                || invoice.Status.Equals("expired", StringComparison.OrdinalIgnoreCase)
                                || invoice.Status.Equals("cancelled", StringComparison.OrdinalIgnoreCase));

        logger.LogInformation(
            "ShamCash transaction {TransactionId} for invoice {InvoiceId} and session {SessionId} normalized as UnappliedReceipt ({Reason}).",
            tx.TransactionId, invoice.InvoiceId, matched.SessionId, reason);

        return new NormalizedWebhookAction.UnappliedReceipt(
            account.ProviderAccountId,
            tx.TransactionId,
            invoice.InvoiceId,
            invoice.InvoiceId,
            ProviderTransactionType.Capture,
            tx.Amount,
            tx.Currency,
            0m,
            occurredAtUtc,
            $"Incoming ShamCash transfer {tx.TransactionId} for invoice {invoice.InvoiceId} ({reason})",
            reason,
            matched.SessionId,
            expireSession);
    }

    private static NormalizedWebhookAction EvaluateInvoicePayment(
        ShamCashAccountSnapshot account,
        ShamCashInvoiceDto invoice,
        ShamCashInvoicePaymentDto payment,
        ShamCashSessionCandidate? candidate,
        DateTime receivedAtUtc)
    {
        var occurredAtUtc = NormalizeUtc(payment.OccurredAt);
        var createdAtUtc = NormalizeUtc(invoice.CreatedAt);
        var expiresAtUtc = NormalizeUtc(invoice.ExpiresAt);

        if (candidate is null
            || (candidate.ExternalCheckoutId is not null && candidate.ExternalCheckoutId != invoice.InvoiceId))
        {
            return new NormalizedWebhookAction.UnappliedReceipt(
                account.ProviderAccountId,
                payment.TransactionId,
                invoice.InvoiceId,
                invoice.InvoiceId,
                ProviderTransactionType.Capture,
                payment.Amount,
                payment.Currency,
                0m,
                occurredAtUtc,
                $"Unmatched ShamCash invoice payment {payment.TransactionId} for invoice {invoice.InvoiceId}",
                "UnmatchedInvoice");
        }

        if (candidate.Status == "Completed"
            && !string.IsNullOrWhiteSpace(candidate.FundingExternalTransactionId)
            && !string.Equals(candidate.FundingExternalTransactionId, payment.TransactionId, StringComparison.Ordinal))
        {
            return new NormalizedWebhookAction.UnappliedReceipt(
                account.ProviderAccountId,
                payment.TransactionId,
                invoice.InvoiceId,
                invoice.InvoiceId,
                ProviderTransactionType.Capture,
                payment.Amount,
                payment.Currency,
                0m,
                occurredAtUtc,
                $"Duplicate payment {payment.TransactionId} for completed CheckoutSession {candidate.SessionId}",
                "DuplicateSessionReceipt",
                candidate.SessionId,
                ExpireLinkedSession: false);
        }

        var currencyMatches = string.Equals(payment.Currency, candidate.RouteIntegrationCurrency, StringComparison.Ordinal)
                              && string.Equals(candidate.RouteIntegrationCurrency, candidate.EffectiveSettlementCurrency, StringComparison.Ordinal)
                              && string.Equals(payment.Currency, candidate.LockedCurrency, StringComparison.Ordinal);

        var amountMatches = payment.Amount == candidate.LockedAmount
                            && (!invoice.Amount.HasValue || invoice.Amount.Value == candidate.LockedAmount);

        var inWindow = occurredAtUtc >= createdAtUtc && occurredAtUtc < expiresAtUtc;
        var isExactResult = string.Equals(invoice.PaymentResult, "exact", StringComparison.OrdinalIgnoreCase);

        if (isExactResult
            && candidate.PresentmentMode == PresentmentMode.Exact
            && currencyMatches
            && amountMatches
            && inWindow)
        {
            var verifiedLatePayment = candidate.Status == "Expired" || receivedAtUtc >= expiresAtUtc;
            return new NormalizedWebhookAction.ExactCapture(
                candidate.SessionId,
                account.ProviderAccountId,
                payment.TransactionId,
                invoice.InvoiceId,
                invoice.InvoiceId,
                payment.Amount,
                candidate.EffectiveSettlementCurrency,
                0m,
                payment.Amount,
                payment.Currency,
                null,
                occurredAtUtc,
                verifiedLatePayment);
        }

        var reason = !currencyMatches
            ? "CurrencyMismatch"
            : !inWindow
                ? "AfterWindowPayment"
                : string.Equals(invoice.PaymentResult, "partial", StringComparison.OrdinalIgnoreCase)
                  || payment.Amount < candidate.LockedAmount
                    ? "PartialPayment"
                    : string.Equals(invoice.PaymentResult, "overpaid", StringComparison.OrdinalIgnoreCase)
                      || payment.Amount > candidate.LockedAmount
                        ? "Overpayment"
                        : string.Equals(invoice.PaymentResult, "received", StringComparison.OrdinalIgnoreCase)
                            ? "ReceivedPayment"
                            : "NonExactPayment";

        return new NormalizedWebhookAction.UnappliedReceipt(
            account.ProviderAccountId,
            payment.TransactionId,
            invoice.InvoiceId,
            invoice.InvoiceId,
            ProviderTransactionType.Capture,
            payment.Amount,
            payment.Currency,
            0m,
            occurredAtUtc,
            $"Non-exact ShamCash payment {payment.TransactionId} ({reason}) for invoice {invoice.InvoiceId}",
            reason,
            candidate.SessionId,
            ExpireLinkedSession: candidate.Status == "Pending" && !invoice.Active);
    }

    private async Task<HashSet<string>> VerifyAgainstConfiguredSecretsAsync(
        ShamCashSignatureVerifier.ParsedSignature parsedSignature,
        ReadOnlyMemory<byte> rawBody,
        IReadOnlyList<ShamCashAccountSnapshot> accounts,
        CancellationToken cancellationToken)
    {
        var distinctSecretNames = accounts
            .Select(a => a.WebhookSecretName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var verified = new HashSet<string>(StringComparer.Ordinal);
        foreach (var secretName in distinctSecretNames)
        {
            var resolved = await secretResolver.ResolveAsync(secretName, bypassCache: false, cancellationToken);
            if (!resolved.IsError && ShamCashSignatureVerifier.VerifyParsed(parsedSignature, rawBody.Span, resolved.Value))
                verified.Add(secretName);
        }

        if (verified.Count > 0)
            return verified;

        foreach (var secretName in distinctSecretNames)
        {
            var refreshed = await secretResolver.ResolveAsync(secretName, bypassCache: true, cancellationToken);
            if (!refreshed.IsError && ShamCashSignatureVerifier.VerifyParsed(parsedSignature, rawBody.Span, refreshed.Value))
                verified.Add(secretName);
        }

        return verified;
    }

    private static bool TryGetHeader(IReadOnlyDictionary<string, string> headers, string name, out string value)
    {
        if (headers.TryGetValue(name, out var direct))
        {
            value = direct;
            return true;
        }

        foreach (var kvp in headers)
        {
            if (string.Equals(kvp.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = kvp.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private void LogNormalizedAction(
        string webhookType,
        string transactionId,
        string? invoiceId,
        NormalizedWebhookAction action)
    {
        switch (action)
        {
            case NormalizedWebhookAction.ExactCapture capture:
                logger.LogInformation(
                    "ShamCash {WebhookType} transaction {TransactionId} (invoice {InvoiceId}) normalized as ExactCapture for session {SessionId} (late={VerifiedLatePayment}).",
                    webhookType, transactionId, invoiceId, capture.CheckoutSessionId, capture.VerifiedLatePayment);
                break;
            case NormalizedWebhookAction.UnappliedReceipt unapplied:
                logger.LogInformation(
                    "ShamCash {WebhookType} transaction {TransactionId} (invoice {InvoiceId}) normalized as UnappliedReceipt ({Reason}, session={SessionId}).",
                    webhookType, transactionId, invoiceId, unapplied.Reason, unapplied.CheckoutSessionId);
                break;
        }
    }

    private static DateTime NormalizeUtc(DateTimeOffset timestamp) =>
        PaymentTimestamps.NormalizeUtc(timestamp);

    private static DateTime NormalizeUtc(DateTime timestamp) =>
        PaymentTimestamps.NormalizeUtc(timestamp);
}
