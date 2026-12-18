using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Ledger;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MassTransit;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Webhooks;

public enum WebhookProcessingOutcome { Processed, Duplicate, Failed, Skipped }

public sealed record VerifiedProviderWebhook(
    Guid? ProviderAccountId,
    string ExternalEventId,
    string EventType,
    string? ExternalObjectId,
    ProviderEnvironment Environment,
    bool? Livemode,
    IReadOnlyList<Guid>? ProviderAccountIds = null,
    bool IsBatch = false);

public sealed record StoredProviderWebhook(
    Guid EventId,
    string ProviderName,
    Guid? ProviderAccountId,
    string ExternalEventId,
    string EventType,
    string? ExternalObjectId,
    ProviderEnvironment Environment,
    bool? Livemode,
    int DeliveryCount,
    DateTime ReceivedAt,
    DateTime? ProcessedAt,
    WebhookProcessingOutcome? ProcessingOutcome,
    string PayloadJson);

public abstract record NormalizedWebhookAction
{
    private NormalizedWebhookAction() { }

    public sealed record ExactCapture(
        Guid CheckoutSessionId,
        Guid ProviderAccountId,
        string ExternalTransactionId,
        string? ExternalPaymentId,
        string? ExternalObjectId,
        decimal SettlementGross,
        string SettlementCurrency,
        decimal ProviderFee,
        decimal PresentmentAmount,
        string PresentmentCurrency,
        decimal? FxRate,
        DateTime OccurredAt,
        bool VerifiedLatePayment) : NormalizedWebhookAction;

    public sealed record UnappliedReceipt(
        Guid ProviderAccountId,
        string ExternalTransactionId,
        string? ExternalPaymentId,
        string? ExternalObjectId,
        ProviderTransactionType TransactionType,
        decimal Amount,
        string Currency,
        decimal ProviderFee,
        DateTime OccurredAt,
        string Description,
        string Reason,
        Guid? CheckoutSessionId = null,
        bool ExpireLinkedSession = false) : NormalizedWebhookAction;

    public sealed record CheckoutExpired(
        Guid CheckoutSessionId,
        Guid ProviderAccountId,
        string? ExternalObjectId,
        DateTime OccurredAt) : NormalizedWebhookAction;

    public sealed record OutgoingTransfer(
        Guid ProviderAccountId,
        string ExternalTransactionId,
        string? ExternalPaymentId,
        string? ExternalObjectId,
        decimal Amount,
        string Currency,
        decimal ProviderFee,
        DateTime OccurredAt,
        string? Description = null) : NormalizedWebhookAction;

    public sealed record Ignored(string? Reason = null) : NormalizedWebhookAction;
}

public interface IProviderEventNormalizer
{
    string ProviderName { get; }
    Task<ErrorOr<VerifiedProviderWebhook>> VerifyAsync(
        IReadOnlyDictionary<string, string> headers,
        ReadOnlyMemory<byte> rawBody,
        string? callbackEventType,
        CancellationToken cancellationToken);
    Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeAsync(
        StoredProviderWebhook webhook,
        CancellationToken cancellationToken);
}

public sealed record WebhookIngestResult(Guid EventId, bool IsNew);

public interface IWebhookStore
{
    Task<WebhookIngestResult> IngestAsync(Guid eventId, string providerName, VerifiedProviderWebhook verified,
        string payloadJson, DateTime receivedAt, CancellationToken cancellationToken);
    Task<StoredProviderWebhook?> GetAsync(Guid eventId, CancellationToken cancellationToken);
    Task<StoredProviderWebhook?> LockForProcessingAsync(Guid eventId, CancellationToken cancellationToken);
    Task MarkOutcomeAsync(Guid eventId, WebhookProcessingOutcome outcome, DateTime processedAt,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<Guid>> FindRedriveCandidatesAsync(DateTime staleBefore, int limit,
        CancellationToken cancellationToken);
    Task<bool> AccountsMatchEnvelopeAsync(string providerName, ProviderEnvironment environment,
        IReadOnlyCollection<Guid> providerAccountIds, CancellationToken cancellationToken);
}

public sealed record ReceiveProviderWebhook(
    string ProviderName,
    IReadOnlyDictionary<string, string> Headers,
    byte[] RawBody,
    string? CallbackEventType = null) : ICommand<WebhookIngestResult>;

/// <summary>Signature verification runs before the transactional ingest phase and before any write.</summary>
public sealed class ReceiveProviderWebhookHandler(
    IProviderCapabilityRegistry capabilities,
    IWebhookStore store,
    ISender sender,
    IClock clock)
    : IRequestHandler<ReceiveProviderWebhook, ErrorOr<WebhookIngestResult>>
{
    public async Task<ErrorOr<WebhookIngestResult>> Handle(ReceiveProviderWebhook request,
        CancellationToken cancellationToken)
    {
        var provider = ProviderName.Create(request.ProviderName);
        if (provider.IsError) return provider.Errors;
        var normalizer = capabilities.ResolveEventNormalizer(provider.Value);
        if (normalizer.IsError) return normalizer.Errors;

        var verified = await normalizer.Value.VerifyAsync(
            request.Headers, request.RawBody, request.CallbackEventType, cancellationToken);
        if (verified.IsError) return verified.Errors;
        if (!TryNormalizeEnvelope(verified.Value, out var normalizedEnvelope, out var accountIds))
            return Error.Validation("Webhook.Envelope", "Verified webhook identity fields are invalid.");

        if (!await store.AccountsMatchEnvelopeAsync(
                provider.Value.Value, normalizedEnvelope.Environment, accountIds, cancellationToken))
            return Error.Validation("Webhook.ProviderAccount",
                "Verified webhook account groups do not match configured Provider Accounts for this provider and environment.");

        string payloadJson;
        try
        {
            using var _ = JsonDocument.Parse(request.RawBody);
            payloadJson = Encoding.UTF8.GetString(request.RawBody);
        }
        catch (JsonException)
        {
            return Error.Validation("Webhook.Payload", "Webhook payload must be valid UTF-8 JSON.");
        }

        return await sender.Send(new IngestVerifiedProviderWebhook(Guid.CreateVersion7(), request.ProviderName,
            normalizedEnvelope, payloadJson, clock.Now), cancellationToken);
    }

    private static bool TryNormalizeEnvelope(
        VerifiedProviderWebhook webhook,
        out VerifiedProviderWebhook normalized,
        out Guid[] accountIds)
    {
        normalized = webhook;
        accountIds = [];

        if (string.IsNullOrWhiteSpace(webhook.ExternalEventId) || webhook.ExternalEventId.Length > 255
            || string.IsNullOrWhiteSpace(webhook.EventType) || webhook.EventType.Length > 64)
            return false;

        if (webhook.Livemode is { } livemode && livemode != (webhook.Environment == ProviderEnvironment.Live))
            return false;

        if (webhook.ProviderAccountIds is { } explicitIds)
        {
            if (explicitIds.Any(id => id == Guid.Empty)) return false;
            accountIds = explicitIds.Distinct().ToArray();
        }
        else if (webhook.ProviderAccountId is { } singleId)
        {
            if (singleId == Guid.Empty) return false;
            accountIds = [singleId];
        }

        if (!webhook.IsBatch)
        {
            if (webhook.ProviderAccountId is not { } accountId || accountId == Guid.Empty)
                return false;
            if (accountIds.Length != 1 || accountIds[0] != accountId)
                return false;
            if (webhook.ExternalObjectId is not null && webhook.ExternalObjectId.Length > 255)
                return false;
            return true;
        }

        if (webhook.ExternalObjectId is not null)
            return false;

        if (accountIds.Length == 1)
        {
            if (webhook.ProviderAccountId is { } singleAccount && singleAccount != accountIds[0])
                return false;
            normalized = webhook with { ProviderAccountId = accountIds[0] };
            return true;
        }

        if (webhook.ProviderAccountId is not null)
            return false;

        return true;
    }
}

public sealed record IngestVerifiedProviderWebhook(Guid EventId, string ProviderName,
    VerifiedProviderWebhook Verified, string PayloadJson, DateTime ReceivedAt)
    : ICommand<WebhookIngestResult>, ITransactionalCommand;

public sealed class IngestVerifiedProviderWebhookHandler(IWebhookStore store, IPublishEndpoint publisher)
    : IRequestHandler<IngestVerifiedProviderWebhook, ErrorOr<WebhookIngestResult>>
{
    public async Task<ErrorOr<WebhookIngestResult>> Handle(IngestVerifiedProviderWebhook request,
        CancellationToken cancellationToken)
    {
        var result = await store.IngestAsync(request.EventId, request.ProviderName, request.Verified,
            request.PayloadJson, request.ReceivedAt, cancellationToken);
        if (result.IsNew)
            await publisher.Publish(new ProcessWebhookEventRequested(result.EventId), cancellationToken);
        return result;
    }
}

/// <summary>Internal durable handoff written through the Payments EF outbox.</summary>
public sealed record ProcessWebhookEventRequested(Guid EventId);

public sealed record WebhookProcessingResult(WebhookProcessingOutcome Outcome, Guid? PurchaseId = null);

public sealed record ProcessWebhookEvent(Guid EventId) : ICommand<WebhookProcessingResult>;

public sealed class ProcessWebhookEventHandler(
    IWebhookStore store,
    IProviderCapabilityRegistry capabilities,
    ISender sender) : IRequestHandler<ProcessWebhookEvent, ErrorOr<WebhookProcessingResult>>
{
    public async Task<ErrorOr<WebhookProcessingResult>> Handle(ProcessWebhookEvent request,
        CancellationToken cancellationToken)
    {
        var webhook = await store.GetAsync(request.EventId, cancellationToken);
        if (webhook is null) return Error.NotFound("Webhook.NotFound", "Webhook event was not found.");
        if (webhook.ProcessingOutcome is WebhookProcessingOutcome.Processed
            or WebhookProcessingOutcome.Duplicate or WebhookProcessingOutcome.Skipped)
            return new WebhookProcessingResult(webhook.ProcessingOutcome.Value);

        var provider = ProviderName.Create(webhook.ProviderName);
        if (provider.IsError) return await FailAsync(request.EventId, provider.Errors, cancellationToken);
        var normalizer = capabilities.ResolveEventNormalizer(provider.Value);
        if (normalizer.IsError) return await FailAsync(request.EventId, normalizer.Errors, cancellationToken);

        var normalized = await normalizer.Value.NormalizeAsync(webhook, cancellationToken);
        if (normalized.IsError) return await FailAsync(request.EventId, normalized.Errors, cancellationToken);

        var accountValidation = await ValidateActionAccountsAsync(webhook, normalized.Value, cancellationToken);
        if (accountValidation.IsError) return await FailAsync(request.EventId, accountValidation.Errors, cancellationToken);

        var result = await sender.Send(new ProcessWebhookBatch(request.EventId, normalized.Value), cancellationToken);
        if (result.IsError)
        {
            if (result.FirstError.Code == "Webhook.AlreadyProcessed")
                return new WebhookProcessingResult(WebhookProcessingOutcome.Duplicate);
            return await FailAsync(request.EventId, result.Errors, cancellationToken);
        }

        return result.Value;
    }

    private async Task<ErrorOr<Success>> ValidateActionAccountsAsync(
        StoredProviderWebhook webhook,
        IReadOnlyList<NormalizedWebhookAction> actions,
        CancellationToken cancellationToken)
    {
        var actionAccounts = actions
            .Select(action => action switch
            {
                NormalizedWebhookAction.ExactCapture cap => (Guid?)cap.ProviderAccountId,
                NormalizedWebhookAction.UnappliedReceipt unapplied => unapplied.ProviderAccountId,
                NormalizedWebhookAction.CheckoutExpired expired => expired.ProviderAccountId,
                NormalizedWebhookAction.OutgoingTransfer outgoing => outgoing.ProviderAccountId,
                _ => null
            })
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        if (webhook.ProviderAccountId is { } pinnedAccountId && actionAccounts.Any(id => id != pinnedAccountId))
            return Error.Conflict("Webhook.ProviderAccount",
                "Normalized movement does not match the webhook Provider Account.");

        if (actionAccounts.Length > 0 && !await store.AccountsMatchEnvelopeAsync(
                webhook.ProviderName, webhook.Environment, actionAccounts, cancellationToken))
            return Error.Conflict("Webhook.ProviderAccount",
                "Normalized action Provider Account does not match the webhook provider and environment.");

        return Result.Success;
    }

    private async Task<ErrorOr<WebhookProcessingResult>> FailAsync(Guid eventId, List<Error> errors,
        CancellationToken cancellationToken)
    {
        await sender.Send(new MarkWebhookOutcome(eventId, WebhookProcessingOutcome.Failed), cancellationToken);
        return errors;
    }
}

public sealed record ApplyNormalizedActionsResult(
    int AppliedCount,
    int DuplicateCount,
    IReadOnlyList<Guid> PurchaseIds);

public sealed record ApplyNormalizedProviderActions(
    IReadOnlyList<NormalizedWebhookAction> Actions,
    Guid? WebhookEventId = null) : ICommand<ApplyNormalizedActionsResult>, ITransactionalCommand;

public sealed class ApplyNormalizedProviderActionsHandler(
    IPurchaseCaptureRepository repository,
    ILedgerWriter ledgerWriter,
    IPublishEndpoint publisher,
    IClock clock) : IRequestHandler<ApplyNormalizedProviderActions, ErrorOr<ApplyNormalizedActionsResult>>
{
    public async Task<ErrorOr<ApplyNormalizedActionsResult>> Handle(
        ApplyNormalizedProviderActions request,
        CancellationToken cancellationToken)
    {
        var executor = new NormalizedActionExecutor(repository, ledgerWriter, publisher, clock);
        return await executor.ExecuteBatchAsync(request.WebhookEventId, request.Actions, cancellationToken);
    }
}

internal sealed record ProcessWebhookBatch(
    Guid EventId,
    IReadOnlyList<NormalizedWebhookAction> Actions) : ICommand<WebhookProcessingResult>, ITransactionalCommand;

internal sealed class ProcessWebhookBatchHandler(
    IWebhookStore webhooks,
    IPurchaseCaptureRepository repository,
    ILedgerWriter ledgerWriter,
    IPublishEndpoint publisher,
    IClock clock) : IRequestHandler<ProcessWebhookBatch, ErrorOr<WebhookProcessingResult>>
{
    public async Task<ErrorOr<WebhookProcessingResult>> Handle(
        ProcessWebhookBatch request,
        CancellationToken cancellationToken)
    {
        var webhook = await webhooks.LockForProcessingAsync(request.EventId, cancellationToken);
        if (webhook is null) return Error.NotFound("Webhook.NotFound", "Webhook event was not found.");
        if (webhook.ProcessingOutcome is WebhookProcessingOutcome.Processed
            or WebhookProcessingOutcome.Duplicate or WebhookProcessingOutcome.Skipped)
            return new WebhookProcessingResult(WebhookProcessingOutcome.Duplicate);

        var executor = new NormalizedActionExecutor(repository, ledgerWriter, publisher, clock);
        var batchResult = await executor.ExecuteBatchAsync(request.EventId, request.Actions, cancellationToken);
        if (batchResult.IsError)
            return batchResult.Errors;

        var outcome = batchResult.Value.AppliedCount > 0
            ? WebhookProcessingOutcome.Processed
            : batchResult.Value.DuplicateCount > 0
                ? WebhookProcessingOutcome.Duplicate
                : WebhookProcessingOutcome.Skipped;

        await webhooks.MarkOutcomeAsync(request.EventId, outcome, clock.Now, cancellationToken);
        return new WebhookProcessingResult(outcome, batchResult.Value.PurchaseIds.FirstOrDefault() is var first && first != Guid.Empty ? first : null);
    }
}

internal sealed class NormalizedActionExecutor(
    IPurchaseCaptureRepository repository,
    ILedgerWriter ledgerWriter,
    IPublishEndpoint publisher,
    IClock clock)
{
    public async Task<ErrorOr<ApplyNormalizedActionsResult>> ExecuteBatchAsync(
        Guid? eventId,
        IReadOnlyList<NormalizedWebhookAction> actions,
        CancellationToken cancellationToken)
    {
        var appliedCount = 0;
        var duplicateCount = 0;
        var purchaseIds = new List<Guid>();

        foreach (var action in actions)
        {
            switch (action)
            {
                case NormalizedWebhookAction.ExactCapture capture:
                    var captureOutcome = await ApplyExactCaptureAsync(eventId, capture, cancellationToken);
                    if (captureOutcome.IsError) return captureOutcome.Errors;
                    purchaseIds.Add(captureOutcome.Value.Purchase.Id);
                    if (captureOutcome.Value.IsDuplicate) duplicateCount++;
                    else appliedCount++;
                    break;

                case NormalizedWebhookAction.UnappliedReceipt unapplied:
                    var unappliedOutcome = await ApplyUnappliedReceiptAsync(eventId, unapplied, cancellationToken);
                    if (unappliedOutcome.IsError) return unappliedOutcome.Errors;
                    if (unappliedOutcome.Value) appliedCount++;
                    else duplicateCount++;
                    break;

                case NormalizedWebhookAction.CheckoutExpired expired:
                    var expiredOutcome = await ApplyCheckoutExpiredAsync(expired, cancellationToken);
                    if (expiredOutcome.IsError) return expiredOutcome.Errors;
                    if (expiredOutcome.Value) appliedCount++;
                    break;

                case NormalizedWebhookAction.OutgoingTransfer outgoing:
                    var outgoingOutcome = await ApplyOutgoingTransferAsync(eventId, outgoing, cancellationToken);
                    if (outgoingOutcome.IsError) return outgoingOutcome.Errors;
                    if (outgoingOutcome.Value) appliedCount++;
                    else duplicateCount++;
                    break;

                case NormalizedWebhookAction.Ignored:
                    break;

                default:
                    return Error.Validation("Webhook.UnsupportedAction", $"Unsupported normalized action: {action.GetType().Name}.");
            }
        }

        return new ApplyNormalizedActionsResult(appliedCount, duplicateCount, purchaseIds);
    }

    private async Task<ErrorOr<CapturePurchaseResult>> ApplyExactCaptureAsync(
        Guid? eventId,
        NormalizedWebhookAction.ExactCapture capture,
        CancellationToken cancellationToken)
    {
        var gross = Money.Create(capture.SettlementGross, capture.SettlementCurrency);
        if (gross.IsError) return gross.Errors;
        var fee = Money.Create(capture.ProviderFee, capture.SettlementCurrency, allowZero: true);
        if (fee.IsError) return fee.Errors;
        var presentment = Money.Create(capture.PresentmentAmount, capture.PresentmentCurrency);
        if (presentment.IsError) return presentment.Errors;

        var movement = ProviderTransaction.Record(
            Guid.CreateVersion7(),
            capture.ProviderAccountId,
            eventId,
            capture.ExternalTransactionId,
            capture.ExternalPaymentId,
            capture.ExternalObjectId,
            ProviderTransactionType.Capture,
            ProviderTransactionDirection.Incoming,
            gross.Value,
            fee.Value,
            capture.OccurredAt,
            clock.Now);
        if (movement.IsError) return movement.Errors;

        var captureRequest = new CapturePurchase(
            capture.CheckoutSessionId,
            capture.ProviderAccountId,
            capture.ExternalTransactionId,
            capture.ExternalPaymentId,
            capture.ExternalObjectId,
            capture.SettlementGross,
            capture.SettlementCurrency,
            capture.ProviderFee,
            capture.PresentmentAmount,
            capture.PresentmentCurrency,
            capture.FxRate,
            capture.OccurredAt,
            capture.VerifiedLatePayment,
            eventId);

        return await PurchaseCaptureExecutor.ExecuteAsync(
            repository, ledgerWriter, publisher, clock,
            captureRequest, movement.Value, gross.Value, fee.Value, presentment.Value,
            cancellationToken);
    }

    private async Task<ErrorOr<bool>> ApplyUnappliedReceiptAsync(
        Guid? eventId,
        NormalizedWebhookAction.UnappliedReceipt action,
        CancellationToken cancellationToken)
    {
        if (action.TransactionType is not (ProviderTransactionType.Capture or ProviderTransactionType.Transfer))
            return Error.Validation("Webhook.UnappliedTransactionType",
                "Unapplied receipts must originate from a Capture or Transfer movement.");
        if (string.IsNullOrWhiteSpace(action.Description))
            return Error.Validation("Webhook.UnappliedDescription",
                "Unapplied receipts require a non-empty description.");

        var amount = Money.Create(action.Amount, action.Currency);
        if (amount.IsError) return amount.Errors;
        var fee = Money.Create(action.ProviderFee, action.Currency, allowZero: true);
        if (fee.IsError) return fee.Errors;

        var movement = ProviderTransaction.Record(
            Guid.CreateVersion7(),
            action.ProviderAccountId,
            eventId,
            action.ExternalTransactionId,
            action.ExternalPaymentId,
            action.ExternalObjectId,
            action.TransactionType,
            ProviderTransactionDirection.Incoming,
            amount.Value,
            fee.Value,
            action.OccurredAt,
            clock.Now);
        if (movement.IsError) return movement.Errors;

        await repository.LockMovementIdentityAsync(action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);
        var existing = await repository.FindMovementAsync(action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);
        if (existing is not null)
        {
            if (!PurchaseCaptureExecutor.MovementMatches(existing, movement.Value))
                return Error.Conflict("Webhook.MovementDisagrees",
                    "A Provider Transaction with this identity has different immutable money facts.");

            if (action.CheckoutSessionId is { } existingSessionId && action.ExpireLinkedSession)
            {
                var sessionExpire = await TryExpirePendingSessionAsync(
                    existingSessionId, action.ProviderAccountId, clock.Now, "CheckoutSessionExpiredFromNonExactReceipt", cancellationToken);
                if (sessionExpire.IsError) return sessionExpire.Errors;
            }
            return false;
        }

        var accounts = await repository.GetUnappliedAccountsAsync(action.ProviderAccountId, amount.Value.Currency, cancellationToken);
        if (!accounts.ContainsKey(LedgerAccountRole.ProviderAsset) || !accounts.ContainsKey(LedgerAccountRole.UnappliedFunds))
            return Error.Conflict("Webhook.StructuralAccountsMissing",
                "Required structural Ledger accounts for UnappliedReceipt are not provisioned.");

        await repository.AddMovementAsync(movement.Value, cancellationToken);
        await repository.FlushPendingRowsAsync(cancellationToken);

        var posting = LedgerPostingFactory.UnappliedReceipt(
            Guid.CreateVersion7(),
            action.ProviderAccountId,
            movement.Value.Id,
            amount.Value,
            accounts[LedgerAccountRole.ProviderAsset],
            accounts[LedgerAccountRole.UnappliedFunds],
            action.OccurredAt,
            action.Description,
            action.ExternalObjectId);
        if (posting.IsError) return posting.Errors;

        var ledgerEntryId = await ledgerWriter.PostAsync(posting.Value, cancellationToken);
        await repository.AddAuditAsync(
            null,
            movement.Value.Id,
            "UnappliedReceiptRecorded",
            JsonSerializer.Serialize(new { ledgerEntryId, reason = action.Reason, description = action.Description }),
            action.OccurredAt,
            cancellationToken);
        await repository.AddReconciliationFindingAsync(
            action.ProviderAccountId,
            "UnappliedReceipts",
            "Warning",
            string.IsNullOrWhiteSpace(action.Reason) ? "UnappliedReceipt" : action.Reason,
            movement.Value.Id,
            action.Description,
            clock.Now,
            cancellationToken);

        if (action.CheckoutSessionId is { } sessionId && action.ExpireLinkedSession)
        {
            var sessionExpire = await TryExpirePendingSessionAsync(
                sessionId, action.ProviderAccountId, clock.Now, "CheckoutSessionExpiredFromNonExactReceipt", cancellationToken);
            if (sessionExpire.IsError) return sessionExpire.Errors;
        }

        await repository.FlushPendingRowsAsync(cancellationToken);
        return true;
    }

    private async Task<ErrorOr<bool>> ApplyCheckoutExpiredAsync(
        NormalizedWebhookAction.CheckoutExpired action,
        CancellationToken cancellationToken)
    {
        var session = await repository.GetCheckoutSessionAsync(action.CheckoutSessionId, cancellationToken);
        if (session is null)
            return Error.NotFound("CheckoutSession.NotFound", "Checkout Session was not found.");

        var expectedAccountId = await repository.GetProviderAccountForRouteAsync(session.ProviderCurrencyRouteId, cancellationToken);
        if (expectedAccountId != action.ProviderAccountId)
            return Error.Conflict("CheckoutSession.ProviderAccount",
                "Checkout expiration belongs to a different Provider Account.");

        if (session.Status is CheckoutSessionStatus.Expired or CheckoutSessionStatus.Completed)
            return false;

        var expired = session.Expire(action.OccurredAt);
        if (expired.IsError) return expired.Errors;

        await repository.UpdateCheckoutSessionAsync(session, cancellationToken);
        await repository.AddAuditAsync(
            session.TenantId,
            session.Id,
            "CheckoutSessionExpired",
            JsonSerializer.Serialize(new { externalObjectId = action.ExternalObjectId }),
            action.OccurredAt,
            cancellationToken);
        await repository.FlushPendingRowsAsync(cancellationToken);
        return true;
    }

    private async Task<ErrorOr<bool>> TryExpirePendingSessionAsync(
        Guid sessionId,
        Guid providerAccountId,
        DateTime occurredAt,
        string auditAction,
        CancellationToken cancellationToken)
    {
        var session = await repository.GetCheckoutSessionAsync(sessionId, cancellationToken);
        if (session is null) return true;

        var expectedAccountId = await repository.GetProviderAccountForRouteAsync(session.ProviderCurrencyRouteId, cancellationToken);
        if (expectedAccountId != providerAccountId)
            return Error.Conflict("CheckoutSession.ProviderAccount",
                "Checkout session belongs to a different Provider Account.");

        if (session.Status != CheckoutSessionStatus.Pending)
            return true;

        var expired = session.Expire(occurredAt);
        if (expired.IsError) return expired.Errors;

        await repository.UpdateCheckoutSessionAsync(session, cancellationToken);
        await repository.AddAuditAsync(
            session.TenantId,
            session.Id,
            auditAction,
            JsonSerializer.Serialize(new { providerAccountId }),
            occurredAt,
            cancellationToken);
        return true;
    }

    private async Task<ErrorOr<bool>> ApplyOutgoingTransferAsync(
        Guid? eventId,
        NormalizedWebhookAction.OutgoingTransfer action,
        CancellationToken cancellationToken)
    {
        var amount = Money.Create(action.Amount, action.Currency);
        if (amount.IsError) return amount.Errors;
        var fee = Money.Create(action.ProviderFee, action.Currency, allowZero: true);
        if (fee.IsError) return fee.Errors;

        var movement = ProviderTransaction.Record(
            Guid.CreateVersion7(),
            action.ProviderAccountId,
            eventId,
            action.ExternalTransactionId,
            action.ExternalPaymentId,
            action.ExternalObjectId,
            ProviderTransactionType.Transfer,
            ProviderTransactionDirection.Outgoing,
            amount.Value,
            fee.Value,
            action.OccurredAt,
            clock.Now);
        if (movement.IsError) return movement.Errors;

        await repository.LockMovementIdentityAsync(action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);
        var existing = await repository.FindMovementAsync(action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);
        if (existing is not null)
        {
            if (PurchaseCaptureExecutor.MovementMatches(existing, movement.Value))
                return false;

            if (existing.Direction == ProviderTransactionDirection.Outgoing
                && existing.Type == ProviderTransactionType.Refund
                && existing.Amount == movement.Value.Amount
                && existing.Fee == movement.Value.Fee
                && Math.Abs((existing.OccurredAt - movement.Value.OccurredAt).Ticks) < TimeSpan.TicksPerMicrosecond
                && await repository.IsMovementLinkedToApprovedCaseOrSettlementAsync(existing.Id, cancellationToken))
            {
                return false;
            }

            return Error.Conflict("Webhook.MovementDisagrees",
                "A Provider Transaction with this identity has different immutable money facts.");
        }

        await repository.AddMovementAsync(movement.Value, cancellationToken);
        await repository.FlushPendingRowsAsync(cancellationToken);

        if (!await repository.IsMovementLinkedToApprovedCaseOrSettlementAsync(movement.Value.Id, cancellationToken))
        {
            var detail = string.IsNullOrWhiteSpace(action.Description)
                ? $"Unlinked outgoing transfer {action.ExternalTransactionId}"
                : action.Description;
            await repository.AddReconciliationFindingAsync(
                action.ProviderAccountId,
                "LedgerVsProvider",
                "Warning",
                "UnlinkedOutgoingTransfer",
                movement.Value.Id,
                detail,
                clock.Now,
                cancellationToken);
        }

        await repository.FlushPendingRowsAsync(cancellationToken);
        return true;
    }
}

public sealed record MarkWebhookOutcome(Guid EventId, WebhookProcessingOutcome Outcome)
    : ICommand<Success>, ITransactionalCommand;

public sealed class MarkWebhookOutcomeHandler(IWebhookStore store, IClock clock)
    : IRequestHandler<MarkWebhookOutcome, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(MarkWebhookOutcome request, CancellationToken cancellationToken)
    {
        if (await store.LockForProcessingAsync(request.EventId, cancellationToken) is null)
            return Error.NotFound("Webhook.NotFound", "Webhook event was not found.");
        await store.MarkOutcomeAsync(request.EventId, request.Outcome, clock.Now, cancellationToken);
        return Result.Success;
    }
}

public sealed record RedriveWebhookEvent(Guid EventId) : ICommand<bool>, ITransactionalCommand;

public sealed class RedriveWebhookEventHandler(IWebhookStore store, IPublishEndpoint publisher)
    : IRequestHandler<RedriveWebhookEvent, ErrorOr<bool>>
{
    public async Task<ErrorOr<bool>> Handle(RedriveWebhookEvent request, CancellationToken cancellationToken)
    {
        var webhook = await store.LockForProcessingAsync(request.EventId, cancellationToken);
        if (webhook is null) return Error.NotFound("Webhook.NotFound", "Webhook event was not found.");
        if (webhook.ProcessingOutcome is WebhookProcessingOutcome.Processed
            or WebhookProcessingOutcome.Duplicate or WebhookProcessingOutcome.Skipped)
            return false;
        await publisher.Publish(new ProcessWebhookEventRequested(request.EventId), cancellationToken);
        return true;
    }
}

public sealed record RedriveStaleWebhookEvents(DateTime StaleBefore, int Limit = 100)
    : ICommand<int>, ITransactionalCommand;

public sealed class RedriveStaleWebhookEventsHandler(IWebhookStore store, IPublishEndpoint publisher)
    : IRequestHandler<RedriveStaleWebhookEvents, ErrorOr<int>>
{
    public async Task<ErrorOr<int>> Handle(RedriveStaleWebhookEvents request, CancellationToken cancellationToken)
    {
        if (request.Limit is < 1 or > 500)
            return Error.Validation("Webhook.RedriveLimit", "Redrive limit must be from 1 to 500.");
        var eventIds = await store.FindRedriveCandidatesAsync(request.StaleBefore, request.Limit,
            cancellationToken);
        foreach (var eventId in eventIds)
            await publisher.Publish(new ProcessWebhookEventRequested(eventId), cancellationToken);
        return eventIds.Count;
    }
}
