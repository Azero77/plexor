using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Modules.Payments.Application.Ledger;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Modules.Payments.IntegrationEvents;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MassTransit;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Webhooks;

public enum WebhookProcessingOutcome { Processed, Duplicate, Failed, Skipped }
public enum NormalizedRefundNoticeStatus { Pending, Succeeded, Failed }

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
        bool ExpireLinkedSession = false,
        string Severity = "Warning") : NormalizedWebhookAction;

    public sealed record CheckoutExpired(
        Guid CheckoutSessionId,
        Guid ProviderAccountId,
        string? ExternalObjectId,
        DateTime OccurredAt,
        string? FailureReason = null) : NormalizedWebhookAction;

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

    public sealed record RefundNotice(
        Guid ProviderAccountId,
        Guid PurchaseId,
        Guid? RefundId,
        string ExternalRefundId,
        string? ExternalTransactionId,
        string? ExternalPaymentId,
        string? ExternalObjectId,
        NormalizedRefundNoticeStatus Status,
        decimal Amount,
        string Currency,
        decimal ProviderFeeRefunded,
        RefundReasonCode ReasonCode,
        string? Reason,
        DateTime OccurredAt,
        string? FailureReason = null) : NormalizedWebhookAction;

    public sealed record DisputeOpened(
        Guid ProviderAccountId,
        Guid PurchaseId,
        string ExternalDisputeId,
        string Reason,
        decimal Amount,
        string Currency,
        DateTime OpenedAt) : NormalizedWebhookAction;

    public sealed record DisputeFundsWithdrawn(
        Guid ProviderAccountId,
        Guid PurchaseId,
        string ExternalDisputeId,
        string Reason,
        string ExternalTransactionId,
        string? ExternalPaymentId,
        string? ExternalObjectId,
        decimal Amount,
        string Currency,
        decimal ProviderDisputeFee,
        DateTime OpenedAt,
        DateTime OccurredAt) : NormalizedWebhookAction;

    public sealed record DisputeFundsReinstated(
        Guid ProviderAccountId,
        Guid PurchaseId,
        string ExternalDisputeId,
        string ExternalTransactionId,
        string? ExternalPaymentId,
        string? ExternalObjectId,
        decimal Amount,
        string Currency,
        decimal ProviderFeeRefunded,
        DateTime OccurredAt) : NormalizedWebhookAction;

    public sealed record DisputeClosed(
        Guid ProviderAccountId,
        Guid PurchaseId,
        string ExternalDisputeId,
        string Reason,
        DisputeStatus Outcome,
        decimal Amount,
        string Currency,
        DateTime OpenedAt,
        DateTime ClosedAt,
        string? OutcomeNotes = null) : NormalizedWebhookAction;

    public sealed record ProviderPayoutPaid(
        Guid ProviderAccountId,
        string ExternalTransactionId,
        string ExternalPayoutId,
        decimal Amount,
        string Currency,
        decimal ProviderFee,
        DateTime OccurredAt,
        string? Description = null) : NormalizedWebhookAction;

    public sealed record ProviderPayoutAnomaly(
        Guid ProviderAccountId,
        string ExternalPayoutId,
        string Severity,
        string FindingKind,
        string Detail) : NormalizedWebhookAction;

    public sealed record ProviderAnomaly(
        Guid ProviderAccountId,
        string RunKind,
        string Severity,
        string FindingKind,
        Guid? AggregateId,
        string Detail) : NormalizedWebhookAction;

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
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = await store.IngestAsync(request.EventId, request.ProviderName, request.Verified,
                request.PayloadJson, request.ReceivedAt, cancellationToken);
            if (result.IsNew)
                await publisher.Publish(new ProcessWebhookEventRequested(result.EventId), cancellationToken);
            return result;
        }
        finally
        {
            sw.Stop();
            AlphaZero.Modules.Payments.Application.Observability.PaymentsTelemetry.WebhookIngestDurationMs.Record(
                sw.Elapsed.TotalMilliseconds,
                new KeyValuePair<string, object?>("provider", request.ProviderName));
        }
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
                NormalizedWebhookAction.RefundNotice refund => refund.ProviderAccountId,
                NormalizedWebhookAction.DisputeOpened disputeOpened => disputeOpened.ProviderAccountId,
                NormalizedWebhookAction.DisputeFundsWithdrawn disputeWithdrawn => disputeWithdrawn.ProviderAccountId,
                NormalizedWebhookAction.DisputeFundsReinstated disputeReinstated => disputeReinstated.ProviderAccountId,
                NormalizedWebhookAction.DisputeClosed disputeClosed => disputeClosed.ProviderAccountId,
                NormalizedWebhookAction.ProviderPayoutPaid payoutPaid => payoutPaid.ProviderAccountId,
                NormalizedWebhookAction.ProviderPayoutAnomaly payoutAnomaly => payoutAnomaly.ProviderAccountId,
                NormalizedWebhookAction.ProviderAnomaly anomaly => anomaly.ProviderAccountId,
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
    IAftercareStore aftercareStore,
    ILedgerWriter ledgerWriter,
    IPublishEndpoint publisher,
    IClock clock) : IRequestHandler<ApplyNormalizedProviderActions, ErrorOr<ApplyNormalizedActionsResult>>
{
    public async Task<ErrorOr<ApplyNormalizedActionsResult>> Handle(
        ApplyNormalizedProviderActions request,
        CancellationToken cancellationToken)
    {
        var executor = new NormalizedActionExecutor(repository, aftercareStore, ledgerWriter, publisher, clock);
        return await executor.ExecuteBatchAsync(request.WebhookEventId, request.Actions, cancellationToken);
    }
}

internal sealed record ProcessWebhookBatch(
    Guid EventId,
    IReadOnlyList<NormalizedWebhookAction> Actions) : ICommand<WebhookProcessingResult>, ITransactionalCommand;

internal sealed class ProcessWebhookBatchHandler(
    IWebhookStore webhooks,
    IPurchaseCaptureRepository repository,
    IAftercareStore aftercareStore,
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

        var executor = new NormalizedActionExecutor(repository, aftercareStore, ledgerWriter, publisher, clock);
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
    IAftercareStore aftercareStore,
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

                case NormalizedWebhookAction.RefundNotice refundNotice:
                    var refundOutcome = await ApplyRefundNoticeAsync(eventId, refundNotice, cancellationToken);
                    if (refundOutcome.IsError) return refundOutcome.Errors;
                    purchaseIds.Add(refundNotice.PurchaseId);
                    if (refundOutcome.Value) appliedCount++;
                    else duplicateCount++;
                    break;

                case NormalizedWebhookAction.DisputeOpened disputeOpened:
                    var openedOutcome = await ApplyDisputeOpenedAsync(disputeOpened, cancellationToken);
                    if (openedOutcome.IsError) return openedOutcome.Errors;
                    purchaseIds.Add(disputeOpened.PurchaseId);
                    if (openedOutcome.Value) appliedCount++;
                    else duplicateCount++;
                    break;

                case NormalizedWebhookAction.DisputeFundsWithdrawn disputeWithdrawn:
                    var withdrawnOutcome = await ApplyDisputeFundsWithdrawnAsync(eventId, disputeWithdrawn, cancellationToken);
                    if (withdrawnOutcome.IsError) return withdrawnOutcome.Errors;
                    purchaseIds.Add(disputeWithdrawn.PurchaseId);
                    if (withdrawnOutcome.Value) appliedCount++;
                    else duplicateCount++;
                    break;

                case NormalizedWebhookAction.DisputeFundsReinstated disputeReinstated:
                    var reinstatedOutcome = await ApplyDisputeFundsReinstatedAsync(eventId, disputeReinstated, cancellationToken);
                    if (reinstatedOutcome.IsError) return reinstatedOutcome.Errors;
                    purchaseIds.Add(disputeReinstated.PurchaseId);
                    if (reinstatedOutcome.Value) appliedCount++;
                    else duplicateCount++;
                    break;

                case NormalizedWebhookAction.DisputeClosed disputeClosed:
                    var closedOutcome = await ApplyDisputeClosedAsync(disputeClosed, cancellationToken);
                    if (closedOutcome.IsError) return closedOutcome.Errors;
                    purchaseIds.Add(disputeClosed.PurchaseId);
                    if (closedOutcome.Value) appliedCount++;
                    else duplicateCount++;
                    break;

                case NormalizedWebhookAction.ProviderPayoutPaid payoutPaid:
                    var payoutOutcome = await ApplyProviderPayoutPaidAsync(eventId, payoutPaid, cancellationToken);
                    if (payoutOutcome.IsError) return payoutOutcome.Errors;
                    if (payoutOutcome.Value) appliedCount++;
                    else duplicateCount++;
                    break;

                case NormalizedWebhookAction.ProviderPayoutAnomaly payoutAnomaly:
                    await repository.AddReconciliationFindingAsync(
                        payoutAnomaly.ProviderAccountId,
                        "ProviderHealth",
                        payoutAnomaly.Severity,
                        payoutAnomaly.FindingKind,
                        null,
                        payoutAnomaly.Detail,
                        clock.Now,
                        cancellationToken);
                    await repository.AddAuditAsync(
                        null,
                        payoutAnomaly.ProviderAccountId,
                        payoutAnomaly.FindingKind,
                        JsonSerializer.Serialize(new
                        {
                            externalPayoutId = payoutAnomaly.ExternalPayoutId,
                            severity = payoutAnomaly.Severity,
                            detail = payoutAnomaly.Detail
                        }),
                        clock.Now,
                        cancellationToken);
                    await repository.FlushPendingRowsAsync(cancellationToken);
                    appliedCount++;
                    break;

                case NormalizedWebhookAction.ProviderAnomaly anomaly:
                    await repository.AddReconciliationFindingAsync(
                        anomaly.ProviderAccountId,
                        anomaly.RunKind,
                        anomaly.Severity,
                        anomaly.FindingKind,
                        anomaly.AggregateId,
                        anomaly.Detail,
                        clock.Now,
                        cancellationToken);
                    await repository.FlushPendingRowsAsync(cancellationToken);
                    appliedCount++;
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
        if (!accounts.ContainsKey(LedgerAccountRole.ProviderAsset)
            || !accounts.ContainsKey(LedgerAccountRole.UnappliedFunds)
            || (fee.Value.Amount > 0 && !accounts.ContainsKey(LedgerAccountRole.ProviderFees)))
            return Error.Conflict("Webhook.StructuralAccountsMissing",
                "Required structural Ledger accounts for UnappliedReceipt are not provisioned.");

        await repository.AddMovementAsync(movement.Value, cancellationToken);
        await repository.FlushPendingRowsAsync(cancellationToken);

        accounts.TryGetValue(LedgerAccountRole.ProviderFees, out var feeAccountId);
        var posting = LedgerPostingFactory.UnappliedReceipt(
            Guid.CreateVersion7(),
            action.ProviderAccountId,
            movement.Value.Id,
            amount.Value,
            accounts[LedgerAccountRole.ProviderAsset],
            accounts[LedgerAccountRole.UnappliedFunds],
            action.OccurredAt,
            action.Description,
            action.ExternalObjectId,
            fee.Value,
            fee.Value.Amount > 0 ? feeAccountId : null);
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
            string.IsNullOrWhiteSpace(action.Severity) ? "Warning" : action.Severity,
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
            JsonSerializer.Serialize(new { externalObjectId = action.ExternalObjectId, failureReason = action.FailureReason }),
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

    private async Task<ErrorOr<bool>> ApplyRefundNoticeAsync(
        Guid? eventId,
        NormalizedWebhookAction.RefundNotice action,
        CancellationToken cancellationToken)
    {
        var amount = Money.Create(action.Amount, action.Currency);
        if (amount.IsError) return amount.Errors;

        var returnedFee = Money.Create(action.ProviderFeeRefunded, action.Currency, allowZero: true);
        if (returnedFee.IsError) return returnedFee.Errors;

        var occurredAt = PaymentTimestamps.NormalizeUtc(action.OccurredAt);
        var now = PaymentTimestamps.NormalizeUtc(clock.Now);

        if (action.Status == NormalizedRefundNoticeStatus.Succeeded)
        {
            if (string.IsNullOrWhiteSpace(action.ExternalTransactionId))
                return Error.Validation("Webhook.RefundMovementMissing",
                    "Succeeded refund notice requires an ExternalTransactionId.");

            await repository.LockMovementIdentityAsync(
                action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);
        }

        // Global lock order: MovementIdentity -> Refund -> Purchase -> AcademyPayable
        Refund? refund = null;
        if (action.RefundId is { } localRefundId)
            refund = await aftercareStore.LockRefundAsync(localRefundId, cancellationToken);

        if (refund is null)
        {
            var existingByExternal = await aftercareStore.FindRefundByExternalIdAsync(
                action.ProviderAccountId, action.ExternalRefundId, cancellationToken);
            if (existingByExternal is not null)
            {
                refund = await aftercareStore.LockRefundAsync(existingByExternal.Id, cancellationToken);
            }
            else
            {
                await repository.LockMovementIdentityAsync(
                    action.ProviderAccountId, $"refund:{action.ExternalRefundId}", cancellationToken);
                existingByExternal = await aftercareStore.FindRefundByExternalIdAsync(
                    action.ProviderAccountId, action.ExternalRefundId, cancellationToken);
                if (existingByExternal is not null)
                    refund = await aftercareStore.LockRefundAsync(existingByExternal.Id, cancellationToken);
            }
        }

        if (refund is not null)
        {
            if (refund.PurchaseId != action.PurchaseId || refund.ProviderAccountId != action.ProviderAccountId)
            {
                return Error.Conflict("Refund.PurchaseMismatch",
                    "Refund notice does not match the linked Purchase or Provider Account.");
            }

            if (refund.Amount != amount.Value)
            {
                return Error.Conflict("Refund.AmountMismatch",
                    $"Refund notice amount ({amount.Value.Amount} {amount.Value.Currency}) disagrees with reserved Refund ({refund.Amount.Amount} {refund.Amount.Currency}).");
            }
        }

        var purchase = await aftercareStore.LockPurchaseAsync(action.PurchaseId, cancellationToken);
        if (purchase is null)
            return Error.NotFound("Purchase.NotFound", "Target Purchase was not found.");

        if (purchase.ProviderAccountId != action.ProviderAccountId)
        {
            return Error.Conflict("Refund.ProviderAccountMismatch",
                "Refund notice Provider Account does not match the target Purchase.");
        }

        if (purchase.SettlementAmount.Currency != amount.Value.Currency)
        {
            return Error.Conflict("Refund.CurrencyMismatch",
                "Refund notice currency must match the Purchase settlement currency.");
        }

        if (action.Status == NormalizedRefundNoticeStatus.Pending)
            return await ApplyPendingRefundNoticeAsync(refund, purchase, action, amount.Value, occurredAt, now, cancellationToken);

        if (action.Status == NormalizedRefundNoticeStatus.Failed)
            return await ApplyFailedRefundNoticeAsync(refund, purchase, action, amount.Value, occurredAt, now, cancellationToken);

        return await ApplySucceededRefundNoticeAsync(
            eventId, refund, purchase, action, amount.Value, returnedFee.Value, occurredAt, now, cancellationToken);
    }

    private async Task<ErrorOr<bool>> ApplyPendingRefundNoticeAsync(
        Refund? refund,
        Purchase purchase,
        NormalizedWebhookAction.RefundNotice action,
        Money amount,
        DateTime occurredAt,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (refund is not null)
        {
            if (refund.Status != RefundStatus.Pending)
                return false;

            if (refund.ExternalRefundId is null)
            {
                var stamp = refund.StampExternalRefundId(action.ExternalRefundId);
                if (stamp.IsError) return stamp.Errors;

                await aftercareStore.UpdateRefundAsync(refund, cancellationToken);
                await repository.AddAuditAsync(
                    purchase.TenantId,
                    refund.Id,
                    "RefundProviderAccepted",
                    JsonSerializer.Serialize(new
                    {
                        refundId = refund.Id,
                        purchaseId = purchase.Id,
                        externalRefundId = refund.ExternalRefundId
                    }),
                    now,
                    cancellationToken);
                await repository.FlushPendingRowsAsync(cancellationToken);
                return true;
            }

            return string.Equals(refund.ExternalRefundId, action.ExternalRefundId, StringComparison.Ordinal)
                ? false
                : Error.Conflict("Refund.ExternalIdConflict",
                    "Refund already carries a different ExternalRefundId.");
        }

        var preSnapshot = await aftercareStore.GetRefundabilitySnapshotAsync(purchase.Id, excludeRefundId: null, cancellationToken);
        var pendingAndSucceeded = Money.Create(
            preSnapshot.PendingAndSucceededRefunds, purchase.SettlementAmount.Currency, allowZero: true);
        if (pendingAndSucceeded.IsError) return pendingAndSucceeded.Errors;

        var disputeExposure = Money.Create(
            preSnapshot.WithdrawnUnreinstatedDisputeExposure, purchase.SettlementAmount.Currency, allowZero: true);
        if (disputeExposure.IsError) return disputeExposure.Errors;

        var rawRemainingBefore = RefundabilityPolicy.ComputeRawRemainingAmount(
            purchase.SettlementAmount, pendingAndSucceeded.Value, disputeExposure.Value);
        if (rawRemainingBefore.IsError) return rawRemainingBefore.Errors;

        var rawRemainingAfter = rawRemainingBefore.Value - amount.Amount;

        var created = Refund.CreateFromProviderNotice(
            Guid.CreateVersion7(),
            purchase.Id,
            purchase.TenantId,
            purchase.ProviderAccountId,
            action.ExternalRefundId,
            amount,
            action.ReasonCode,
            revokeAccess: false,
            action.Reason,
            occurredAt);
        if (created.IsError) return created.Errors;

        await aftercareStore.AddRefundAsync(created.Value, cancellationToken);
        await repository.AddAuditAsync(
            purchase.TenantId,
            created.Value.Id,
            "ProviderRefundCreated",
            JsonSerializer.Serialize(new
            {
                refundId = created.Value.Id,
                purchaseId = purchase.Id,
                externalRefundId = created.Value.ExternalRefundId,
                amount = amount.Amount,
                currency = amount.Currency,
                rawRemainingAfter
            }),
            now,
            cancellationToken);

        if (rawRemainingAfter < 0m)
        {
            await repository.AddReconciliationFindingAsync(
                action.ProviderAccountId,
                "LedgerVsProvider",
                "Critical",
                "ProviderRefundOverCapacity",
                created.Value.Id,
                $"Provider-originated refund '{action.ExternalRefundId}' ({amount.Amount} {amount.Currency}) pushed Remaining Refundable negative ({rawRemainingAfter} {amount.Currency}).",
                now,
                cancellationToken);
        }

        await repository.FlushPendingRowsAsync(cancellationToken);
        return true;
    }

    private async Task<ErrorOr<bool>> ApplyFailedRefundNoticeAsync(
        Refund? refund,
        Purchase purchase,
        NormalizedWebhookAction.RefundNotice action,
        Money amount,
        DateTime occurredAt,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (refund is not null)
        {
            if (refund.Status == RefundStatus.Failed)
                return false;
            if (refund.Status == RefundStatus.Succeeded)
                return Error.Conflict("Refund.InvalidTransition", "Cannot fail an already succeeded Refund.");

            var fail = refund.Fail(occurredAt, externalRefundId: action.ExternalRefundId);
            if (fail.IsError) return fail.Errors;

            await aftercareStore.UpdateRefundAsync(refund, cancellationToken);
            await repository.AddAuditAsync(
                purchase.TenantId,
                refund.Id,
                "RefundFailed",
                JsonSerializer.Serialize(new
                {
                    refundId = refund.Id,
                    purchaseId = purchase.Id,
                    externalRefundId = refund.ExternalRefundId,
                    failureReason = action.FailureReason
                }),
                now,
                cancellationToken);
            await repository.FlushPendingRowsAsync(cancellationToken);
            return true;
        }

        var created = Refund.CreateFromProviderNotice(
            Guid.CreateVersion7(),
            purchase.Id,
            purchase.TenantId,
            purchase.ProviderAccountId,
            action.ExternalRefundId,
            amount,
            action.ReasonCode,
            revokeAccess: false,
            action.Reason,
            occurredAt);
        if (created.IsError) return created.Errors;

        // TR_Refunds_InitialState requires INSERT as Pending + flush before transitioning to Failed.
        await aftercareStore.AddRefundAsync(created.Value, cancellationToken);
        await aftercareStore.FlushPendingRowsAsync(cancellationToken);

        var failCreated = created.Value.Fail(occurredAt, externalRefundId: action.ExternalRefundId);
        if (failCreated.IsError) return failCreated.Errors;

        await aftercareStore.UpdateRefundAsync(created.Value, cancellationToken);
        await repository.AddAuditAsync(
            purchase.TenantId,
            created.Value.Id,
            "ProviderRefundFailed",
            JsonSerializer.Serialize(new
            {
                refundId = created.Value.Id,
                purchaseId = purchase.Id,
                externalRefundId = created.Value.ExternalRefundId,
                failureReason = action.FailureReason
            }),
            now,
            cancellationToken);
        await repository.FlushPendingRowsAsync(cancellationToken);
        return true;
    }

    private async Task<ErrorOr<bool>> ApplySucceededRefundNoticeAsync(
        Guid? eventId,
        Refund? refund,
        Purchase purchase,
        NormalizedWebhookAction.RefundNotice action,
        Money amount,
        Money returnedFee,
        DateTime occurredAt,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (refund is not null && refund.Status == RefundStatus.Succeeded)
        {
            if (refund.ExternalRefundId is not null
                && !string.Equals(refund.ExternalRefundId, action.ExternalRefundId, StringComparison.Ordinal))
            {
                return Error.Conflict("Refund.ExternalIdConflict",
                    "Succeeded Refund already carries a different ExternalRefundId.");
            }

            return false;
        }

        if (refund is not null && refund.Status == RefundStatus.Failed)
            return Error.Conflict("Refund.InvalidTransition", "Cannot succeed an already failed Refund.");

        var recordedMovement = ProviderTransaction.Record(
            Guid.CreateVersion7(),
            action.ProviderAccountId,
            eventId,
            action.ExternalTransactionId!,
            action.ExternalPaymentId,
            action.ExternalObjectId,
            ProviderTransactionType.Refund,
            ProviderTransactionDirection.Outgoing,
            amount,
            returnedFee,
            occurredAt,
            now);
        if (recordedMovement.IsError) return recordedMovement.Errors;

        ProviderTransaction effectiveMovement;
        var existingMovement = await repository.FindMovementAsync(
            action.ProviderAccountId, action.ExternalTransactionId!, cancellationToken);
        if (existingMovement is not null)
        {
            if (!PurchaseCaptureExecutor.MovementMatches(existingMovement, recordedMovement.Value))
            {
                return Error.Conflict("Webhook.MovementDisagrees",
                    "A Provider Transaction with this identity has different immutable money facts.");
            }

            if (await repository.IsMovementLinkedToApprovedCaseOrSettlementAsync(existingMovement.Id, cancellationToken))
            {
                return Error.Conflict("Webhook.MovementAlreadyLinked",
                    "This outgoing Provider Transaction is already linked to another reversal or settlement.");
            }

            effectiveMovement = existingMovement;
        }
        else
        {
            effectiveMovement = recordedMovement.Value;
            await repository.AddMovementAsync(effectiveMovement, cancellationToken);
            await repository.FlushPendingRowsAsync(cancellationToken);
        }

        var isNewlyCreatedProviderRefund = refund is null;
        var rawRemainingAfter = 0m;
        if (isNewlyCreatedProviderRefund)
        {
            var preSnapshot = await aftercareStore.GetRefundabilitySnapshotAsync(purchase.Id, excludeRefundId: null, cancellationToken);
            rawRemainingAfter = purchase.SettlementAmount.Amount
                - (preSnapshot.PendingAndSucceededRefunds + preSnapshot.WithdrawnUnreinstatedDisputeExposure + amount.Amount);

            var created = Refund.CreateFromProviderNotice(
                Guid.CreateVersion7(),
                purchase.Id,
                purchase.TenantId,
                purchase.ProviderAccountId,
                action.ExternalRefundId,
                amount,
                action.ReasonCode,
                revokeAccess: false,
                action.Reason,
                occurredAt);
            if (created.IsError) return created.Errors;

            refund = created.Value;
            // TR_Refunds_InitialState requires INSERT as Pending + flush before updating to Succeeded.
            await aftercareStore.AddRefundAsync(refund, cancellationToken);
            await aftercareStore.FlushPendingRowsAsync(cancellationToken);
        }

        var succeed = refund!.Succeed(effectiveMovement.Id, occurredAt, action.ExternalRefundId, returnedFee);
        if (succeed.IsError) return succeed.Errors;

        var snapshot = await aftercareStore.GetRefundabilitySnapshotAsync(
            purchase.Id, excludeRefundId: refund.Id, cancellationToken);
        var confirmedReversalTotal = snapshot.SucceededRefundsExcludingCurrent
            + snapshot.LostDisputeWithdrawnTotal
            + refund.Amount.Amount;

        var purchaseTransition = purchase.RecordConfirmedRefund(
            refund.Amount, confirmedReversalTotal, effectiveMovement.OccurredAt);
        if (purchaseTransition.IsError) return purchaseTransition.Errors;

        await repository.EnsureAcademyPayableAccountAsync(
            purchase.TenantId, purchase.ProviderAccountId, purchase.SettlementAmount.Currency, now, cancellationToken);
        await aftercareStore.LockAcademyPayableAccountAsync(
            purchase.TenantId, purchase.ProviderAccountId, purchase.SettlementAmount.Currency, cancellationToken);

        await aftercareStore.UpdateRefundAsync(refund, cancellationToken);
        await aftercareStore.UpdatePurchaseAsync(purchase, cancellationToken);
        await aftercareStore.FlushPendingRowsAsync(cancellationToken);

        var accounts = await aftercareStore.GetReversalAccountsAsync(
            purchase.TenantId, purchase.ProviderAccountId, purchase.SettlementAmount.Currency, cancellationToken);
        if (!accounts.ContainsKey(LedgerAccountRole.ProviderAsset)
            || !accounts.ContainsKey(LedgerAccountRole.AcademyPayable)
            || !accounts.ContainsKey(LedgerAccountRole.PlatformRevenue)
            || !accounts.ContainsKey(LedgerAccountRole.ProviderFees))
        {
            return Error.Conflict("Refund.StructuralAccountsMissing",
                "Required structural Ledger accounts for RefundReversal are not provisioned.");
        }

        var posting = LedgerPostingFactory.RefundReversal(
            Guid.CreateVersion7(),
            purchase.TenantId,
            purchase.ProviderAccountId,
            effectiveMovement.Id,
            purchase.Id,
            refund.Id,
            refund.Amount,
            refund.ProviderFeeRefunded,
            purchase.CommissionShare,
            accounts[LedgerAccountRole.ProviderAsset],
            accounts[LedgerAccountRole.AcademyPayable],
            accounts[LedgerAccountRole.PlatformRevenue],
            accounts[LedgerAccountRole.ProviderFees],
            effectiveMovement.OccurredAt,
            string.IsNullOrWhiteSpace(action.Reason)
                ? $"Refund reversal {action.ExternalRefundId}"
                : action.Reason);
        if (posting.IsError) return posting.Errors;

        var ledgerEntryId = await ledgerWriter.PostAsync(posting.Value, cancellationToken);

        var shouldRevokeAccess = purchase.Status == PurchaseStatus.Refunded || refund.RevokeAccess;
        var auditId = await repository.AddAuditAsync(
            purchase.TenantId,
            refund.Id,
            "RefundSucceeded",
            JsonSerializer.Serialize(new
            {
                refundId = refund.Id,
                purchaseId = purchase.Id,
                externalRefundId = refund.ExternalRefundId,
                outgoingProviderTransactionId = effectiveMovement.Id,
                ledgerEntryId,
                amount = refund.Amount.Amount,
                currency = refund.Amount.Currency,
                providerFeeRefunded = refund.ProviderFeeRefunded.Amount,
                purchaseStatus = purchase.Status.ToString(),
                revokeAccess = shouldRevokeAccess,
                source = refund.Source.ToString()
            }),
            now,
            cancellationToken);

        if (isNewlyCreatedProviderRefund && rawRemainingAfter < 0m)
        {
            await repository.AddReconciliationFindingAsync(
                action.ProviderAccountId,
                "LedgerVsProvider",
                "Critical",
                "ProviderRefundOverCapacity",
                refund.Id,
                $"Provider-originated refund '{action.ExternalRefundId}' ({refund.Amount.Amount} {refund.Amount.Currency}) exceeded local Q41 capacity (raw remaining {rawRemainingAfter} {refund.Amount.Currency}).",
                now,
                cancellationToken);
        }

        if (shouldRevokeAccess)
        {
            var productArn = await aftercareStore.GetPurchaseProductArnAsync(purchase.ProductId, cancellationToken);
            if (string.IsNullOrWhiteSpace(productArn))
                return Error.NotFound("Product.NotFound", "Target Product mirror was not found.");

            await publisher.Publish(
                new PurchaseAccessRevocationRequestedIntegrationEvent(
                    Guid.NewGuid(),
                    purchase.TenantId,
                    purchase.Id,
                    purchase.UserId,
                    productArn,
                    "Refund",
                    refund.Id,
                    auditId),
                cancellationToken);
        }

        await repository.FlushPendingRowsAsync(cancellationToken);
        return true;
    }

    private async Task<ErrorOr<bool>> ApplyDisputeOpenedAsync(
        NormalizedWebhookAction.DisputeOpened action,
        CancellationToken cancellationToken)
    {
        var amount = Money.Create(action.Amount, action.Currency);
        if (amount.IsError) return amount.Errors;

        await repository.LockMovementIdentityAsync(
            action.ProviderAccountId, $"dispute:{action.ExternalDisputeId}", cancellationToken);

        var existing = await aftercareStore.FindDisputeByExternalIdAsync(
            action.ProviderAccountId, action.ExternalDisputeId, cancellationToken);
        if (existing is not null)
        {
            var locked = await aftercareStore.LockDisputeAsync(existing.Id, cancellationToken);
            if (locked is not null)
            {
                if (locked.PurchaseId != action.PurchaseId || locked.ProviderAccountId != action.ProviderAccountId)
                    return Error.Conflict("Dispute.PurchaseMismatch", "Dispute does not match the target Purchase.");
                if (locked.Amount != amount.Value)
                    return Error.Conflict("Dispute.AmountMismatch", "Dispute amount disagrees with existing Dispute record.");
            }
            return false;
        }

        var purchase = await aftercareStore.LockPurchaseAsync(action.PurchaseId, cancellationToken);
        if (purchase is null)
            return Error.NotFound("Purchase.NotFound", "Target Purchase was not found.");
        if (purchase.ProviderAccountId != action.ProviderAccountId)
            return Error.Conflict("Dispute.ProviderAccountMismatch", "Dispute Provider Account does not match the Purchase.");
        if (purchase.SettlementAmount.Currency != amount.Value.Currency)
            return Error.Conflict("Dispute.CurrencyMismatch", "Dispute currency must match the Purchase settlement currency.");

        var opened = Dispute.OpenFromProvider(
            Guid.CreateVersion7(),
            purchase.Id,
            purchase.TenantId,
            action.ProviderAccountId,
            action.ExternalDisputeId,
            action.Reason,
            amount.Value,
            action.OpenedAt);
        if (opened.IsError) return opened.Errors;

        await aftercareStore.AddDisputeAsync(opened.Value, cancellationToken);
        await repository.AddAuditAsync(
            purchase.TenantId,
            opened.Value.Id,
            "DisputeOpened",
            JsonSerializer.Serialize(new
            {
                disputeId = opened.Value.Id,
                purchaseId = purchase.Id,
                externalDisputeId = opened.Value.ExternalDisputeId,
                reason = opened.Value.Reason,
                amount = opened.Value.Amount.Amount,
                currency = opened.Value.Amount.Currency
            }),
            PaymentTimestamps.NormalizeUtc(clock.Now),
            cancellationToken);
        await aftercareStore.FlushPendingRowsAsync(cancellationToken);
        return true;
    }

    private async Task<ErrorOr<bool>> ApplyDisputeFundsWithdrawnAsync(
        Guid? eventId,
        NormalizedWebhookAction.DisputeFundsWithdrawn action,
        CancellationToken cancellationToken)
    {
        var amount = Money.Create(action.Amount, action.Currency);
        if (amount.IsError) return amount.Errors;
        var disputeFee = Money.Create(action.ProviderDisputeFee, action.Currency, allowZero: true);
        if (disputeFee.IsError) return disputeFee.Errors;

        var occurredAt = PaymentTimestamps.NormalizeUtc(action.OccurredAt);
        var now = PaymentTimestamps.NormalizeUtc(clock.Now);

        // Global lock order: MovementIdentity -> DisputeIdentity -> Dispute -> Purchase -> AcademyPayable
        await repository.LockMovementIdentityAsync(
            action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);
        await repository.LockMovementIdentityAsync(
            action.ProviderAccountId, $"dispute:{action.ExternalDisputeId}", cancellationToken);

        var existingDispute = await aftercareStore.FindDisputeByExternalIdAsync(
            action.ProviderAccountId, action.ExternalDisputeId, cancellationToken);
        var dispute = existingDispute is not null
            ? await aftercareStore.LockDisputeAsync(existingDispute.Id, cancellationToken)
            : null;

        var recordedMovement = ProviderTransaction.Record(
            Guid.CreateVersion7(),
            action.ProviderAccountId,
            eventId,
            action.ExternalTransactionId,
            action.ExternalPaymentId,
            action.ExternalObjectId,
            ProviderTransactionType.DisputeWithdrawal,
            ProviderTransactionDirection.Outgoing,
            amount.Value,
            disputeFee.Value,
            occurredAt,
            now);
        if (recordedMovement.IsError) return recordedMovement.Errors;

        if (dispute is not null)
        {
            if (dispute.PurchaseId != action.PurchaseId || dispute.ProviderAccountId != action.ProviderAccountId)
                return Error.Conflict("Dispute.PurchaseMismatch", "Dispute does not match the target Purchase.");
            if (dispute.Amount != amount.Value)
                return Error.Conflict("Dispute.AmountMismatch", "Dispute withdrawal amount disagrees with existing Dispute.");

            var existingLossId = await aftercareStore.FindLedgerEntryIdByDisputeAndTypeAsync(
                dispute.Id, LedgerEntryType.DisputeLoss, cancellationToken);
            if (existingLossId is not null)
            {
                var dupMovement = await repository.FindMovementAsync(
                    action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);
                if (dupMovement is not null && !PurchaseCaptureExecutor.MovementMatches(dupMovement, recordedMovement.Value))
                {
                    return Error.Conflict("Webhook.MovementDisagrees",
                        "A Provider Transaction with this identity has different immutable money facts.");
                }

                if (dispute.ProviderDisputeFee.Amount > 0m && dispute.ProviderDisputeFee != disputeFee.Value)
                {
                    return Error.Conflict("Dispute.FeeImmutable",
                        "Dispute fee is already set with a different amount.");
                }

                return false;
            }
        }

        var purchase = await aftercareStore.LockPurchaseAsync(action.PurchaseId, cancellationToken);
        if (purchase is null)
            return Error.NotFound("Purchase.NotFound", "Target Purchase was not found.");
        if (purchase.ProviderAccountId != action.ProviderAccountId)
            return Error.Conflict("Dispute.ProviderAccountMismatch", "Dispute Provider Account does not match the Purchase.");
        if (purchase.SettlementAmount.Currency != amount.Value.Currency)
            return Error.Conflict("Dispute.CurrencyMismatch", "Dispute currency must match the Purchase settlement currency.");

        ProviderTransaction effectiveMovement;
        var existingMovement = await repository.FindMovementAsync(
            action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);
        if (existingMovement is not null)
        {
            if (!PurchaseCaptureExecutor.MovementMatches(existingMovement, recordedMovement.Value))
            {
                return Error.Conflict("Webhook.MovementDisagrees",
                    "A Provider Transaction with this identity has different immutable money facts.");
            }
            effectiveMovement = existingMovement;
        }
        else
        {
            effectiveMovement = recordedMovement.Value;
            await repository.AddMovementAsync(effectiveMovement, cancellationToken);
            await repository.FlushPendingRowsAsync(cancellationToken);
        }

        if (dispute is null)
        {
            var opened = Dispute.OpenFromProvider(
                Guid.CreateVersion7(),
                purchase.Id,
                purchase.TenantId,
                action.ProviderAccountId,
                action.ExternalDisputeId,
                action.Reason,
                amount.Value,
                action.OpenedAt);
            if (opened.IsError) return opened.Errors;

            dispute = opened.Value;
            // TR_Disputes_InitialState requires INSERT as Open before stamping fee on UPDATE.
            await aftercareStore.AddDisputeAsync(dispute, cancellationToken);
            await aftercareStore.FlushPendingRowsAsync(cancellationToken);
        }

        var withdrawResult = dispute.RecordFundsWithdrawn(disputeFee.Value, occurredAt);
        if (withdrawResult.IsError) return withdrawResult.Errors;
        await aftercareStore.UpdateDisputeAsync(dispute, cancellationToken);

        var preSnapshot = await aftercareStore.GetRefundabilitySnapshotAsync(
            purchase.Id, excludeRefundId: null, cancellationToken);
        var rawRemainingAfter = purchase.SettlementAmount.Amount
            - (preSnapshot.PendingAndSucceededRefunds
               + preSnapshot.WithdrawnUnreinstatedDisputeExposure
               + dispute.Amount.Amount);

        await repository.EnsureAcademyPayableAccountAsync(
            purchase.TenantId, purchase.ProviderAccountId, purchase.SettlementAmount.Currency, now, cancellationToken);
        await aftercareStore.LockAcademyPayableAccountAsync(
            purchase.TenantId, purchase.ProviderAccountId, purchase.SettlementAmount.Currency, cancellationToken);

        if (dispute.Status == DisputeStatus.Lost)
        {
            var confirmedReversalTotal = preSnapshot.SucceededRefundsExcludingCurrent
                + preSnapshot.LostDisputeWithdrawnTotal
                + dispute.Amount.Amount;
            var purchaseTransition = purchase.RecordLostDispute(
                dispute.Amount, confirmedReversalTotal, effectiveMovement.OccurredAt);
            if (purchaseTransition.IsError) return purchaseTransition.Errors;
            await aftercareStore.UpdatePurchaseAsync(purchase, cancellationToken);
        }

        await aftercareStore.FlushPendingRowsAsync(cancellationToken);

        var accounts = await aftercareStore.GetReversalAccountsAsync(
            purchase.TenantId, purchase.ProviderAccountId, purchase.SettlementAmount.Currency, cancellationToken);
        if (!accounts.ContainsKey(LedgerAccountRole.ProviderAsset)
            || !accounts.ContainsKey(LedgerAccountRole.AcademyPayable)
            || !accounts.ContainsKey(LedgerAccountRole.PlatformRevenue)
            || !accounts.ContainsKey(LedgerAccountRole.ProviderFees))
        {
            return Error.Conflict("Dispute.StructuralAccountsMissing",
                "Required structural Ledger accounts for DisputeLoss are not provisioned.");
        }

        var posting = LedgerPostingFactory.DisputeLoss(
            Guid.CreateVersion7(),
            purchase.TenantId,
            purchase.ProviderAccountId,
            effectiveMovement.Id,
            purchase.Id,
            dispute.Id,
            dispute.Amount,
            disputeFee.Value,
            purchase.CommissionShare,
            accounts[LedgerAccountRole.ProviderAsset],
            accounts[LedgerAccountRole.AcademyPayable],
            accounts[LedgerAccountRole.PlatformRevenue],
            accounts[LedgerAccountRole.ProviderFees],
            effectiveMovement.OccurredAt,
            $"Dispute loss {dispute.ExternalDisputeId}");
        if (posting.IsError) return posting.Errors;

        var ledgerEntryId = await ledgerWriter.PostAsync(posting.Value, cancellationToken);

        await repository.AddAuditAsync(
            purchase.TenantId,
            dispute.Id,
            "DisputeFundsWithdrawn",
            JsonSerializer.Serialize(new
            {
                disputeId = dispute.Id,
                purchaseId = purchase.Id,
                externalDisputeId = dispute.ExternalDisputeId,
                outgoingProviderTransactionId = effectiveMovement.Id,
                ledgerEntryId,
                amount = dispute.Amount.Amount,
                currency = dispute.Amount.Currency,
                providerDisputeFee = disputeFee.Value.Amount,
                disputeStatus = dispute.Status.ToString(),
                purchaseStatus = purchase.Status.ToString(),
                rawRemainingAfter
            }),
            now,
            cancellationToken);

        if (rawRemainingAfter < 0m)
        {
            await repository.AddReconciliationFindingAsync(
                action.ProviderAccountId,
                "LedgerVsProvider",
                "Critical",
                "DisputeOverCapacity",
                dispute.Id,
                $"Dispute withdrawal '{dispute.ExternalDisputeId}' ({dispute.Amount.Amount} {dispute.Amount.Currency}) pushed Remaining Refundable / Academy Payable negative ({rawRemainingAfter} {dispute.Amount.Currency}).",
                now,
                cancellationToken);
        }

        await repository.FlushPendingRowsAsync(cancellationToken);
        return true;
    }

    private async Task<ErrorOr<bool>> ApplyDisputeFundsReinstatedAsync(
        Guid? eventId,
        NormalizedWebhookAction.DisputeFundsReinstated action,
        CancellationToken cancellationToken)
    {
        var amount = Money.Create(action.Amount, action.Currency);
        if (amount.IsError) return amount.Errors;
        var refundedFee = Money.Create(action.ProviderFeeRefunded, action.Currency, allowZero: true);
        if (refundedFee.IsError) return refundedFee.Errors;

        var occurredAt = PaymentTimestamps.NormalizeUtc(action.OccurredAt);
        var now = PaymentTimestamps.NormalizeUtc(clock.Now);

        // Global lock order: MovementIdentity -> DisputeIdentity -> Dispute -> Purchase -> AcademyPayable
        await repository.LockMovementIdentityAsync(
            action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);
        await repository.LockMovementIdentityAsync(
            action.ProviderAccountId, $"dispute:{action.ExternalDisputeId}", cancellationToken);

        var existingDispute = await aftercareStore.FindDisputeByExternalIdAsync(
            action.ProviderAccountId, action.ExternalDisputeId, cancellationToken);
        if (existingDispute is null)
        {
            return Error.Conflict("Dispute.WithdrawalNotYetProcessed",
                $"Dispute '{action.ExternalDisputeId}' has not yet recorded funds_withdrawn.");
        }

        var dispute = await aftercareStore.LockDisputeAsync(existingDispute.Id, cancellationToken);
        if (dispute is null)
            return Error.Conflict("Dispute.WithdrawalNotYetProcessed", "Dispute was not found after lock.");

        if (dispute.PurchaseId != action.PurchaseId || dispute.ProviderAccountId != action.ProviderAccountId)
            return Error.Conflict("Dispute.PurchaseMismatch", "Dispute does not match the target Purchase.");
        if (dispute.Amount != amount.Value)
            return Error.Conflict("Dispute.AmountMismatch", "Dispute reinstatement amount disagrees with Dispute.");

        var lossEntryId = await aftercareStore.FindLedgerEntryIdByDisputeAndTypeAsync(
            dispute.Id, LedgerEntryType.DisputeLoss, cancellationToken);
        if (lossEntryId is null)
        {
            return Error.Conflict("Dispute.WithdrawalNotYetProcessed",
                $"Dispute '{dispute.Id}' does not have a DisputeLoss entry yet.");
        }

        var recordedMovement = ProviderTransaction.Record(
            Guid.CreateVersion7(),
            action.ProviderAccountId,
            eventId,
            action.ExternalTransactionId,
            action.ExternalPaymentId,
            action.ExternalObjectId,
            ProviderTransactionType.DisputeReinstatement,
            ProviderTransactionDirection.Incoming,
            amount.Value,
            refundedFee.Value,
            occurredAt,
            now);
        if (recordedMovement.IsError) return recordedMovement.Errors;

        var existingWonId = await aftercareStore.FindLedgerEntryIdByDisputeAndTypeAsync(
            dispute.Id, LedgerEntryType.DisputeWon, cancellationToken);
        if (existingWonId is not null)
        {
            var dupMovement = await repository.FindMovementAsync(
                action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);
            if (dupMovement is not null && !PurchaseCaptureExecutor.MovementMatches(dupMovement, recordedMovement.Value))
            {
                return Error.Conflict("Webhook.MovementDisagrees",
                    "A Provider Transaction with this identity has different immutable money facts.");
            }
            return false;
        }

        var purchase = await aftercareStore.LockPurchaseAsync(action.PurchaseId, cancellationToken);
        if (purchase is null)
            return Error.NotFound("Purchase.NotFound", "Target Purchase was not found.");
        if (purchase.ProviderAccountId != action.ProviderAccountId)
            return Error.Conflict("Dispute.ProviderAccountMismatch", "Dispute Provider Account does not match the Purchase.");
        if (purchase.SettlementAmount.Currency != amount.Value.Currency)
            return Error.Conflict("Dispute.CurrencyMismatch", "Dispute currency must match the Purchase settlement currency.");

        var reinstateResult = dispute.RecordFundsReinstated(occurredAt, refundedFee.Value);
        if (reinstateResult.IsError) return reinstateResult.Errors;

        ProviderTransaction effectiveMovement;
        var existingMovement = await repository.FindMovementAsync(
            action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);
        if (existingMovement is not null)
        {
            if (!PurchaseCaptureExecutor.MovementMatches(existingMovement, recordedMovement.Value))
            {
                return Error.Conflict("Webhook.MovementDisagrees",
                    "A Provider Transaction with this identity has different immutable money facts.");
            }
            effectiveMovement = existingMovement;
        }
        else
        {
            effectiveMovement = recordedMovement.Value;
            await repository.AddMovementAsync(effectiveMovement, cancellationToken);
            await repository.FlushPendingRowsAsync(cancellationToken);
        }

        await repository.EnsureAcademyPayableAccountAsync(
            purchase.TenantId, purchase.ProviderAccountId, purchase.SettlementAmount.Currency, now, cancellationToken);
        await aftercareStore.LockAcademyPayableAccountAsync(
            purchase.TenantId, purchase.ProviderAccountId, purchase.SettlementAmount.Currency, cancellationToken);

        var accounts = await aftercareStore.GetReversalAccountsAsync(
            purchase.TenantId, purchase.ProviderAccountId, purchase.SettlementAmount.Currency, cancellationToken);
        if (!accounts.ContainsKey(LedgerAccountRole.ProviderAsset)
            || !accounts.ContainsKey(LedgerAccountRole.AcademyPayable)
            || !accounts.ContainsKey(LedgerAccountRole.PlatformRevenue)
            || !accounts.ContainsKey(LedgerAccountRole.ProviderFees))
        {
            return Error.Conflict("Dispute.StructuralAccountsMissing",
                "Required structural Ledger accounts for DisputeWon are not provisioned.");
        }

        var posting = LedgerPostingFactory.DisputeWon(
            Guid.CreateVersion7(),
            purchase.TenantId,
            purchase.ProviderAccountId,
            effectiveMovement.Id,
            purchase.Id,
            dispute.Id,
            dispute.Amount,
            refundedFee.Value,
            purchase.CommissionShare,
            accounts[LedgerAccountRole.ProviderAsset],
            accounts[LedgerAccountRole.AcademyPayable],
            accounts[LedgerAccountRole.PlatformRevenue],
            accounts[LedgerAccountRole.ProviderFees],
            effectiveMovement.OccurredAt,
            $"Dispute won {dispute.ExternalDisputeId}");
        if (posting.IsError) return posting.Errors;

        var ledgerEntryId = await ledgerWriter.PostAsync(posting.Value, cancellationToken);

        await repository.AddAuditAsync(
            purchase.TenantId,
            dispute.Id,
            "DisputeFundsReinstated",
            JsonSerializer.Serialize(new
            {
                disputeId = dispute.Id,
                purchaseId = purchase.Id,
                externalDisputeId = dispute.ExternalDisputeId,
                incomingProviderTransactionId = effectiveMovement.Id,
                ledgerEntryId,
                amount = dispute.Amount.Amount,
                currency = dispute.Amount.Currency,
                providerFeeRefunded = refundedFee.Value.Amount
            }),
            now,
            cancellationToken);

        await repository.FlushPendingRowsAsync(cancellationToken);
        return true;
    }

    private async Task<ErrorOr<bool>> ApplyDisputeClosedAsync(
        NormalizedWebhookAction.DisputeClosed action,
        CancellationToken cancellationToken)
    {
        if (action.Outcome == DisputeStatus.Open)
            return Error.Validation("Dispute.InvalidOutcome", "Closed dispute outcome must be Won or Lost.");

        var amount = Money.Create(action.Amount, action.Currency);
        if (amount.IsError) return amount.Errors;

        var closedAt = PaymentTimestamps.NormalizeUtc(action.ClosedAt);
        var now = PaymentTimestamps.NormalizeUtc(clock.Now);

        // Global lock order: DisputeIdentity -> Dispute -> Purchase
        await repository.LockMovementIdentityAsync(
            action.ProviderAccountId, $"dispute:{action.ExternalDisputeId}", cancellationToken);

        var existingDispute = await aftercareStore.FindDisputeByExternalIdAsync(
            action.ProviderAccountId, action.ExternalDisputeId, cancellationToken);
        var dispute = existingDispute is not null
            ? await aftercareStore.LockDisputeAsync(existingDispute.Id, cancellationToken)
            : null;

        if (dispute is not null)
        {
            if (dispute.PurchaseId != action.PurchaseId || dispute.ProviderAccountId != action.ProviderAccountId)
                return Error.Conflict("Dispute.PurchaseMismatch", "Dispute does not match the target Purchase.");
            if (dispute.Amount != amount.Value)
                return Error.Conflict("Dispute.AmountMismatch", "Dispute closed amount disagrees with existing Dispute.");

            if (dispute.Status == action.Outcome)
                return false;

            if (dispute.Status != DisputeStatus.Open)
            {
                return Error.Conflict("Dispute.OutcomeConflict",
                    $"Dispute '{dispute.Id}' is already resolved as '{dispute.Status}'.");
            }
        }

        var purchase = await aftercareStore.LockPurchaseAsync(action.PurchaseId, cancellationToken);
        if (purchase is null)
            return Error.NotFound("Purchase.NotFound", "Target Purchase was not found.");
        if (purchase.ProviderAccountId != action.ProviderAccountId)
            return Error.Conflict("Dispute.ProviderAccountMismatch", "Dispute Provider Account does not match the Purchase.");
        if (purchase.SettlementAmount.Currency != amount.Value.Currency)
            return Error.Conflict("Dispute.CurrencyMismatch", "Dispute currency must match the Purchase settlement currency.");

        if (dispute is null)
        {
            var opened = Dispute.OpenFromProvider(
                Guid.CreateVersion7(),
                purchase.Id,
                purchase.TenantId,
                action.ProviderAccountId,
                action.ExternalDisputeId,
                action.Reason,
                amount.Value,
                action.OpenedAt);
            if (opened.IsError) return opened.Errors;

            dispute = opened.Value;
            // TR_Disputes_InitialState requires INSERT as Open + flush before transitioning to Won/Lost.
            await aftercareStore.AddDisputeAsync(dispute, cancellationToken);
            await aftercareStore.FlushPendingRowsAsync(cancellationToken);
        }

        var resolveResult = action.Outcome == DisputeStatus.Won
            ? dispute.ResolveWon(closedAt, outcomeNotes: action.OutcomeNotes)
            : dispute.ResolveLost(closedAt, outcomeNotes: action.OutcomeNotes);
        if (resolveResult.IsError) return resolveResult.Errors;

        await aftercareStore.UpdateDisputeAsync(dispute, cancellationToken);
        await aftercareStore.FlushPendingRowsAsync(cancellationToken);

        var auditId = await repository.AddAuditAsync(
            purchase.TenantId,
            dispute.Id,
            action.Outcome == DisputeStatus.Lost ? "DisputeResolvedLost" : "DisputeResolvedWon",
            JsonSerializer.Serialize(new
            {
                disputeId = dispute.Id,
                purchaseId = purchase.Id,
                externalDisputeId = dispute.ExternalDisputeId,
                outcome = dispute.Status.ToString(),
                amount = dispute.Amount.Amount,
                currency = dispute.Amount.Currency,
                closedAt
            }),
            now,
            cancellationToken);

        if (action.Outcome == DisputeStatus.Lost)
        {
            var hasDisputeLoss = await aftercareStore.FindLedgerEntryIdByDisputeAndTypeAsync(
                dispute.Id, LedgerEntryType.DisputeLoss, cancellationToken) is not null;

            if (hasDisputeLoss)
            {
                var snapshot = await aftercareStore.GetRefundabilitySnapshotAsync(
                    purchase.Id, excludeRefundId: null, cancellationToken);
                var confirmedReversalTotal = snapshot.SucceededRefundsExcludingCurrent
                    + snapshot.LostDisputeWithdrawnTotal;

                if (confirmedReversalTotal > 0m)
                {
                    var purchaseTransition = purchase.RecordLostDispute(
                        dispute.Amount, confirmedReversalTotal, closedAt);
                    if (purchaseTransition.IsError) return purchaseTransition.Errors;
                    await aftercareStore.UpdatePurchaseAsync(purchase, cancellationToken);
                }
            }

            var productArn = await aftercareStore.GetPurchaseProductArnAsync(purchase.ProductId, cancellationToken);
            if (string.IsNullOrWhiteSpace(productArn))
                return Error.NotFound("Product.NotFound", "Target Product mirror was not found.");

            await publisher.Publish(
                new PurchaseAccessRevocationRequestedIntegrationEvent(
                    Guid.NewGuid(),
                    purchase.TenantId,
                    purchase.Id,
                    purchase.UserId,
                    productArn,
                    "Dispute",
                    dispute.Id,
                    auditId),
                cancellationToken);
        }

        await repository.FlushPendingRowsAsync(cancellationToken);
        return true;
    }

    private async Task<ErrorOr<bool>> ApplyProviderPayoutPaidAsync(
        Guid? eventId,
        NormalizedWebhookAction.ProviderPayoutPaid action,
        CancellationToken cancellationToken)
    {
        var amount = Money.Create(action.Amount, action.Currency);
        if (amount.IsError) return amount.Errors;
        var fee = Money.Create(action.ProviderFee, action.Currency, allowZero: true);
        if (fee.IsError) return fee.Errors;

        var now = PaymentTimestamps.NormalizeUtc(clock.Now);
        var occurredAt = PaymentTimestamps.NormalizeUtc(action.OccurredAt);

        await repository.LockMovementIdentityAsync(action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);
        var existing = await repository.FindMovementAsync(action.ProviderAccountId, action.ExternalTransactionId, cancellationToken);

        ProviderTransaction movement;
        if (existing is not null)
        {
            if (existing.Type != ProviderTransactionType.Payout
                || existing.Direction != ProviderTransactionDirection.Outgoing
                || existing.Amount != amount.Value
                || existing.Fee != fee.Value
                || !string.Equals(existing.ExternalObjectId, action.ExternalPayoutId, StringComparison.Ordinal))
            {
                var detail = $"Payout '{action.ExternalPayoutId}' ({action.ExternalTransactionId}) disagrees with existing ProviderTransaction '{existing.Id}'.";
                await repository.AddReconciliationFindingAsync(
                    action.ProviderAccountId,
                    "LedgerVsProvider",
                    "Critical",
                    "ProviderPayoutFieldDisagreement",
                    existing.Id,
                    detail,
                    now,
                    cancellationToken);
                await repository.AddAuditAsync(
                    null,
                    existing.Id,
                    "ProviderPayoutFieldDisagreement",
                    JsonSerializer.Serialize(new
                    {
                        providerAccountId = action.ProviderAccountId,
                        externalPayoutId = action.ExternalPayoutId,
                        externalTransactionId = action.ExternalTransactionId,
                        severity = "Critical",
                        detail
                    }),
                    now,
                    cancellationToken);
                await repository.FlushPendingRowsAsync(cancellationToken);
                // Commit the Critical finding & audit entry instead of returning Error.Conflict,
                // which would trigger TransactionalBehavior.RollbackAsync() and lose the finding
                // (matching the ProviderAnomaly branch in ExecuteBatchAsync).
                return true;
            }

            if (await repository.FindLedgerEntryIdByTransactionAndTypeAsync(
                    existing.Id, LedgerEntryType.ProviderPayout, cancellationToken) is not null)
            {
                return false;
            }

            movement = existing;
        }
        else
        {
            var recorded = ProviderTransaction.Record(
                Guid.CreateVersion7(),
                action.ProviderAccountId,
                eventId,
                action.ExternalTransactionId,
                externalPaymentId: null,
                action.ExternalPayoutId,
                ProviderTransactionType.Payout,
                ProviderTransactionDirection.Outgoing,
                amount.Value,
                fee.Value,
                occurredAt,
                now);
            if (recorded.IsError) return recorded.Errors;

            movement = recorded.Value;
            await repository.AddMovementAsync(movement, cancellationToken);
            await repository.FlushPendingRowsAsync(cancellationToken);
        }

        await repository.EnsureBankLedgerAccountAsync(amount.Value.Currency, now, cancellationToken);
        var accounts = await repository.GetPayoutAccountsAsync(action.ProviderAccountId, amount.Value.Currency, cancellationToken);

        if (!accounts.TryGetValue(LedgerAccountRole.Bank, out var bankAccountId)
            || !accounts.TryGetValue(LedgerAccountRole.ProviderAsset, out var assetAccountId))
        {
            return Error.Conflict("Ledger.AccountsMissing",
                $"Bank or ProviderAsset ledger account for '{amount.Value.Currency}' was not found.");
        }

        accounts.TryGetValue(LedgerAccountRole.ProviderFees, out var feeAccountId);
        if (fee.Value.Amount > 0 && feeAccountId == Guid.Empty)
        {
            return Error.Conflict("Ledger.AccountsMissing",
                $"ProviderFees ledger account for '{amount.Value.Currency}' was not found.");
        }

        var posting = LedgerPostingFactory.ProviderPayout(
            Guid.CreateVersion7(),
            action.ProviderAccountId,
            movement.Id,
            amount.Value,
            fee.Value,
            bankAccountId,
            assetAccountId,
            feeAccountId,
            occurredAt,
            action.Description ?? $"Stripe payout {action.ExternalPayoutId}");
        if (posting.IsError) return posting.Errors;

        var ledgerEntryId = await ledgerWriter.PostAsync(posting.Value, cancellationToken);
        await repository.AddAuditAsync(
            null,
            movement.Id,
            "ProviderPayoutRecorded",
            JsonSerializer.Serialize(new
            {
                providerAccountId = action.ProviderAccountId,
                externalPayoutId = action.ExternalPayoutId,
                externalTransactionId = action.ExternalTransactionId,
                amount = amount.Value.Amount,
                fee = fee.Value.Amount,
                currency = amount.Value.Currency,
                ledgerEntryId
            }),
            occurredAt,
            cancellationToken);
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
