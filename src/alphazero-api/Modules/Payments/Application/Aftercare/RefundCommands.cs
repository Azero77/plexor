using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Aftercare;

public sealed record IssueRefundResult(
    Guid RefundId,
    Guid PurchaseId,
    string Status,
    string? ExternalRefundId,
    string? FailureCode = null,
    string? FailureReason = null);

public sealed record IssuePlatformRefund(
    Guid PurchaseId,
    Guid IssuedByUserId,
    decimal? Amount = null,
    string? ReasonCode = null,
    bool RevokeAccess = false,
    string? Reason = null) : ICommand<IssueRefundResult>;

internal sealed record CreatePlatformRefundIntent(
    Guid PurchaseId,
    Guid IssuedByUserId,
    decimal? Amount,
    string? ReasonCode,
    bool RevokeAccess,
    string? Reason) : ICommand<Guid>, ITransactionalCommand;

public sealed record RetryRefund(Guid RefundId) : ICommand<IssueRefundResult>;

public sealed record IssueRefund(Guid RefundId) : ICommand<IssueRefundResult>;

internal enum RefundCallOutcome { Accepted, DefinitiveRejection }

internal sealed record EnsureRefundIntentResult(
    bool IsTerminal,
    Guid RefundId,
    Guid PurchaseId,
    string Status,
    string? ExternalRefundId,
    ProviderRefundRequest? ProviderRequest);

internal sealed record EnsureRefundIntent(Guid RefundId)
    : ICommand<EnsureRefundIntentResult>, ITransactionalCommand;

internal sealed record StampRefundCallResult(
    Guid RefundId,
    RefundCallOutcome Outcome,
    string? ExternalRefundId,
    string? FailureCode,
    string? FailureReason) : ICommand<IssueRefundResult>, ITransactionalCommand;

public sealed class IssuePlatformRefundHandler(ISender sender)
    : IRequestHandler<IssuePlatformRefund, ErrorOr<IssueRefundResult>>
{
    public async Task<ErrorOr<IssueRefundResult>> Handle(
        IssuePlatformRefund request,
        CancellationToken cancellationToken)
    {
        var refundId = await sender.Send(
            new CreatePlatformRefundIntent(
                request.PurchaseId,
                request.IssuedByUserId,
                request.Amount,
                request.ReasonCode,
                request.RevokeAccess,
                request.Reason),
            cancellationToken);
        if (refundId.IsError) return refundId.Errors;

        return await sender.Send(new IssueRefund(refundId.Value), cancellationToken);
    }
}

internal sealed class CreatePlatformRefundIntentHandler(
    IAftercareStore store,
    IProviderCapabilityRegistry capabilities,
    IClock clock) : IRequestHandler<CreatePlatformRefundIntent, ErrorOr<Guid>>
{
    public async Task<ErrorOr<Guid>> Handle(
        CreatePlatformRefundIntent request,
        CancellationToken cancellationToken)
    {
        var reasonCode = RefundReasonCode.Other;
        if (!string.IsNullOrWhiteSpace(request.ReasonCode)
            && !Refund.TryParseReasonCode(request.ReasonCode, out reasonCode))
        {
            return Error.Validation("Refund.ReasonCode", "Invalid refund reason code.");
        }

        var purchase = await store.LockPurchaseAsync(request.PurchaseId, cancellationToken);
        if (purchase is null)
            return Error.NotFound("Purchase.NotFound", "Purchase was not found.");

        var account = await store.GetProviderAccountForRefundAsync(purchase.ProviderAccountId, cancellationToken);
        if (account is null)
            return Error.NotFound("ProviderAccount.NotFound", "Purchase Provider Account was not found.");

        var providerName = ProviderName.Create(account.ProviderName);
        if (providerName.IsError) return providerName.Errors;

        var refundProvider = capabilities.ResolveRefundProvider(providerName.Value);
        if (refundProvider.IsError)
        {
            return Error.Conflict(
                "Refund.ProviderRefundUnsupported",
                $"Direct platform refunds are not supported for '{providerName.Value}' purchases.");
        }

        if (await store.HasOpenRefundRequestAsync(purchase.Id, cancellationToken))
        {
            return Error.Conflict(
                "Refund.OpenRefundRequestExists",
                "An open refund request exists for this Purchase; decide it instead.");
        }

        if (await store.HasOpenDisputeAsync(purchase.Id, cancellationToken))
        {
            return Error.Conflict(
                "Refund.OpenDisputeExists",
                "Cannot issue a refund while a dispute is open on this Purchase.");
        }

        if (await store.HasPendingRefundAsync(purchase.Id, cancellationToken))
        {
            return Error.Conflict(
                "Refund.PendingRefundExists",
                "A refund is already pending for this Purchase.");
        }

        var refundability = await store.GetRefundabilitySnapshotAsync(purchase.Id, excludeRefundId: null, cancellationToken);
        var pendingAndSucceeded = Money.Create(
            refundability.PendingAndSucceededRefunds, purchase.SettlementAmount.Currency, allowZero: true);
        if (pendingAndSucceeded.IsError) return pendingAndSucceeded.Errors;

        var disputeExposure = Money.Create(
            refundability.WithdrawnUnreinstatedDisputeExposure, purchase.SettlementAmount.Currency, allowZero: true);
        if (disputeExposure.IsError) return disputeExposure.Errors;

        var rawRemaining = RefundabilityPolicy.ComputeRawRemainingAmount(
            purchase.SettlementAmount, pendingAndSucceeded.Value, disputeExposure.Value);
        if (rawRemaining.IsError) return rawRemaining.Errors;

        if (rawRemaining.Value <= 0m)
        {
            return Error.Conflict(
                "Refundability.ExceedsRemaining",
                "This Purchase has no remaining refundable balance.");
        }

        var targetAmountValue = request.Amount ?? rawRemaining.Value;
        var targetAmount = Money.Create(targetAmountValue, purchase.SettlementAmount.Currency);
        if (targetAmount.IsError) return targetAmount.Errors;

        var q41 = RefundabilityPolicy.Evaluate(
            purchase.SettlementAmount,
            pendingAndSucceeded.Value,
            disputeExposure.Value,
            targetAmount.Value);
        if (q41.IsError) return q41.Errors;

        var now = PaymentTimestamps.NormalizeUtc(clock.Now);
        var refundResult = Refund.CreateFromPlatform(
            Guid.CreateVersion7(),
            purchase.Id,
            purchase.TenantId,
            purchase.ProviderAccountId,
            request.IssuedByUserId,
            targetAmount.Value,
            reasonCode,
            request.RevokeAccess,
            request.Reason,
            now);
        if (refundResult.IsError) return refundResult.Errors;

        await store.AddRefundAsync(refundResult.Value, cancellationToken);
        await store.FlushPendingRowsAsync(cancellationToken);

        await store.AddAuditAsync(
            purchase.TenantId,
            refundResult.Value.Id,
            "PlatformRefundReserved",
            JsonSerializer.Serialize(new
            {
                refundId = refundResult.Value.Id,
                purchaseId = purchase.Id,
                issuedByUserId = request.IssuedByUserId,
                amount = refundResult.Value.Amount.Amount,
                currency = refundResult.Value.Amount.Currency,
                reasonCode = refundResult.Value.ReasonCode.ToString(),
                revokeAccess = refundResult.Value.RevokeAccess
            }),
            now,
            cancellationToken);

        return refundResult.Value.Id;
    }
}

public sealed class RetryRefundHandler(
    IAftercareStore store,
    ISender sender) : IRequestHandler<RetryRefund, ErrorOr<IssueRefundResult>>
{
    public async Task<ErrorOr<IssueRefundResult>> Handle(
        RetryRefund request,
        CancellationToken cancellationToken)
    {
        var refund = await store.FindRefundByIdAsync(request.RefundId, cancellationToken);
        if (refund is null)
            return Error.NotFound("Refund.NotFound", "Refund was not found.");

        if (refund.Status == RefundStatus.Failed)
        {
            return Error.Conflict(
                "Refund.AlreadyFailed",
                "Failed refunds cannot be retried; issue a new refund.");
        }

        if (refund.Status == RefundStatus.Succeeded)
        {
            return new IssueRefundResult(
                refund.Id,
                refund.PurchaseId,
                refund.Status.ToString(),
                refund.ExternalRefundId);
        }

        return await sender.Send(new IssueRefund(refund.Id), cancellationToken);
    }
}

public sealed class IssueRefundHandler(
    ISender sender,
    IProviderCapabilityRegistry capabilities) : IRequestHandler<IssueRefund, ErrorOr<IssueRefundResult>>
{
    public async Task<ErrorOr<IssueRefundResult>> Handle(
        IssueRefund request,
        CancellationToken cancellationToken)
    {
        var intent = await sender.Send(new EnsureRefundIntent(request.RefundId), cancellationToken);
        if (intent.IsError) return intent.Errors;

        if (intent.Value.IsTerminal || intent.Value.ProviderRequest is not { } providerRequest)
        {
            return new IssueRefundResult(
                intent.Value.RefundId,
                intent.Value.PurchaseId,
                intent.Value.Status,
                intent.Value.ExternalRefundId);
        }

        var providerName = ProviderName.Create(providerRequest.ProviderName);
        if (providerName.IsError) return providerName.Errors;

        var refundProvider = capabilities.ResolveRefundProvider(providerName.Value);
        if (refundProvider.IsError) return refundProvider.Errors;

        var callResult = await refundProvider.Value.CreateRefundAsync(providerRequest, cancellationToken);
        if (!callResult.IsError)
        {
            return await sender.Send(
                new StampRefundCallResult(
                    request.RefundId,
                    RefundCallOutcome.Accepted,
                    callResult.Value.ExternalRefundId,
                    null,
                    null),
                cancellationToken);
        }

        if (callResult.Errors.Any(e => e.Code.StartsWith("Refund.ProviderRejected.", StringComparison.Ordinal)))
        {
            var err = callResult.FirstError;
            return await sender.Send(
                new StampRefundCallResult(
                    request.RefundId,
                    RefundCallOutcome.DefinitiveRejection,
                    null,
                    err.Code,
                    err.Description),
                cancellationToken);
        }

        // Ambiguous timeout / 5xx / rate-limit leaves Refund Pending for retry or webhook confirmation.
        var ambiguous = callResult.FirstError;
        return new IssueRefundResult(
            intent.Value.RefundId,
            intent.Value.PurchaseId,
            nameof(RefundStatus.Pending),
            intent.Value.ExternalRefundId,
            ambiguous.Code,
            ambiguous.Description);
    }
}

internal sealed class EnsureRefundIntentHandler(IAftercareStore store)
    : IRequestHandler<EnsureRefundIntent, ErrorOr<EnsureRefundIntentResult>>
{
    public async Task<ErrorOr<EnsureRefundIntentResult>> Handle(
        EnsureRefundIntent request,
        CancellationToken cancellationToken)
    {
        // Global lock order: Refund -> Purchase
        var refund = await store.LockRefundAsync(request.RefundId, cancellationToken);
        if (refund is null)
            return Error.NotFound("Refund.NotFound", "Refund was not found.");

        if (refund.Status != RefundStatus.Pending)
        {
            return new EnsureRefundIntentResult(
                IsTerminal: true,
                refund.Id,
                refund.PurchaseId,
                refund.Status.ToString(),
                refund.ExternalRefundId,
                null);
        }

        var purchase = await store.LockPurchaseAsync(refund.PurchaseId, cancellationToken);
        if (purchase is null)
            return Error.NotFound("Purchase.NotFound", "Purchase was not found.");

        var account = await store.GetProviderAccountForRefundAsync(refund.ProviderAccountId, cancellationToken);
        if (account is null)
            return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        if (!Enum.TryParse<ProviderEnvironment>(account.Environment, ignoreCase: true, out var environment))
            return Error.Conflict("ProviderAccount.Environment", $"Invalid provider environment '{account.Environment}'.");

        var providerRequest = new ProviderRefundRequest(
            account.Id,
            account.ProviderName,
            environment,
            account.ExternalAccountId,
            account.CredentialSecretName,
            refund.Id,
            purchase.Id,
            purchase.TenantId,
            purchase.ExternalPaymentId,
            refund.Amount,
            refund.ReasonCode);

        return new EnsureRefundIntentResult(
            IsTerminal: false,
            refund.Id,
            purchase.Id,
            refund.Status.ToString(),
            refund.ExternalRefundId,
            providerRequest);
    }
}

internal sealed class StampRefundCallResultHandler(
    IAftercareStore store,
    IClock clock) : IRequestHandler<StampRefundCallResult, ErrorOr<IssueRefundResult>>
{
    public async Task<ErrorOr<IssueRefundResult>> Handle(
        StampRefundCallResult request,
        CancellationToken cancellationToken)
    {
        var refund = await store.LockRefundAsync(request.RefundId, cancellationToken);
        if (refund is null)
            return Error.NotFound("Refund.NotFound", "Refund was not found.");

        // Webhook already raced and settled Refund -> idempotent no-op.
        if (refund.Status != RefundStatus.Pending)
        {
            return new IssueRefundResult(
                refund.Id,
                refund.PurchaseId,
                refund.Status.ToString(),
                refund.ExternalRefundId);
        }

        var now = PaymentTimestamps.NormalizeUtc(clock.Now);

        if (request.Outcome == RefundCallOutcome.Accepted)
        {
            if (string.IsNullOrWhiteSpace(request.ExternalRefundId))
                return Error.Validation("Refund.ExternalId", "External refund id is required.");

            var stamp = refund.StampExternalRefundId(request.ExternalRefundId);
            if (stamp.IsError) return stamp.Errors;

            if (refund.PendingExternalIdStamp)
            {
                await store.UpdateRefundAsync(refund, cancellationToken);
                await store.AddAuditAsync(
                    refund.TenantId,
                    refund.Id,
                    "RefundProviderAccepted",
                    JsonSerializer.Serialize(new
                    {
                        refundId = refund.Id,
                        purchaseId = refund.PurchaseId,
                        externalRefundId = refund.ExternalRefundId
                    }),
                    now,
                    cancellationToken);
            }

            return new IssueRefundResult(
                refund.Id,
                refund.PurchaseId,
                refund.Status.ToString(),
                refund.ExternalRefundId);
        }

        var fail = refund.Fail(now);
        if (fail.IsError) return fail.Errors;

        await store.UpdateRefundAsync(refund, cancellationToken);
        await store.AddAuditAsync(
            refund.TenantId,
            refund.Id,
            "RefundProviderRejected",
            JsonSerializer.Serialize(new
            {
                refundId = refund.Id,
                purchaseId = refund.PurchaseId,
                failureCode = request.FailureCode,
                failureReason = request.FailureReason
            }),
            now,
            cancellationToken);

        return new IssueRefundResult(
            refund.Id,
            refund.PurchaseId,
            refund.Status.ToString(),
            refund.ExternalRefundId,
            request.FailureCode,
            request.FailureReason);
    }
}
