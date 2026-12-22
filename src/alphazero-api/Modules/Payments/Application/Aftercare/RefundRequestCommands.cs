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

public sealed record CancelRefundRequestResult(
    Guid RefundRequestId,
    Guid PurchaseId,
    string Status);

public sealed record CancelRefundRequest(
    Guid TenantId,
    Guid UserId,
    Guid RefundRequestId) : ICommand<CancelRefundRequestResult>, ITransactionalCommand;

public sealed class CancelRefundRequestHandler(
    IAftercareStore store,
    IClock clock) : IRequestHandler<CancelRefundRequest, ErrorOr<CancelRefundRequestResult>>
{
    public async Task<ErrorOr<CancelRefundRequestResult>> Handle(
        CancelRefundRequest request,
        CancellationToken cancellationToken)
    {
        var refundRequest = await store.LockRefundRequestAsync(request.RefundRequestId, cancellationToken);
        if (refundRequest is null || refundRequest.TenantId != request.TenantId)
            return Error.NotFound("RefundRequest.NotFound", "Refund request was not found.");

        var now = PaymentTimestamps.NormalizeUtc(clock.Now);
        var cancel = refundRequest.Cancel(request.UserId, now);
        if (cancel.IsError) return cancel.Errors;

        await store.UpdateRefundRequestAsync(refundRequest, cancellationToken);
        await store.AddAuditAsync(
            refundRequest.TenantId,
            refundRequest.Id,
            "RefundRequestCancelled",
            JsonSerializer.Serialize(new
            {
                refundRequestId = refundRequest.Id,
                purchaseId = refundRequest.PurchaseId,
                cancelledByUserId = request.UserId
            }),
            now,
            cancellationToken);

        return new CancelRefundRequestResult(
            refundRequest.Id,
            refundRequest.PurchaseId,
            refundRequest.Status.ToString());
    }
}

public sealed record ListStudentPurchaseRefundRequests(
    Guid TenantId,
    Guid UserId,
    Guid PurchaseId) : IQuery<IReadOnlyList<RefundRequestItem>>;

public sealed class ListStudentPurchaseRefundRequestsHandler(IAftercareStore store)
    : IRequestHandler<ListStudentPurchaseRefundRequests, ErrorOr<IReadOnlyList<RefundRequestItem>>>
{
    public async Task<ErrorOr<IReadOnlyList<RefundRequestItem>>> Handle(
        ListStudentPurchaseRefundRequests request,
        CancellationToken cancellationToken)
    {
        if (request.TenantId == Guid.Empty || request.UserId == Guid.Empty || request.PurchaseId == Guid.Empty)
            return Error.Validation("Payments.QueryScope", "Tenant, user, and Purchase identities are required.");

        var items = await store.ListStudentPurchaseRefundRequestsAsync(
            request.TenantId, request.UserId, request.PurchaseId, cancellationToken);
        return ErrorOrFactory.From(items);
    }
}

public sealed record ListStudentRefundRequests(
    Guid TenantId,
    Guid UserId,
    string? Status = null,
    int Limit = 50) : IQuery<IReadOnlyList<RefundRequestItem>>;

public sealed class ListStudentRefundRequestsHandler(IAftercareStore store)
    : IRequestHandler<ListStudentRefundRequests, ErrorOr<IReadOnlyList<RefundRequestItem>>>
{
    public async Task<ErrorOr<IReadOnlyList<RefundRequestItem>>> Handle(
        ListStudentRefundRequests request,
        CancellationToken cancellationToken)
    {
        if (request.TenantId == Guid.Empty || request.UserId == Guid.Empty || request.Limit is < 1 or > 200)
            return Error.Validation("Payments.QueryScope", "Tenant, user, and a limit from 1 to 200 are required.");

        string? normalizedStatus = null;
        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            if (!Enum.TryParse<RefundRequestStatus>(request.Status.Trim(), ignoreCase: true, out var parsed))
                return Error.Validation("RefundRequest.Status", "Invalid refund request status filter.");
            normalizedStatus = parsed.ToString();
        }

        var items = await store.ListStudentRefundRequestsAsync(
            request.TenantId, request.UserId, normalizedStatus, request.Limit, cancellationToken);
        return ErrorOrFactory.From(items);
    }
}

public sealed record ListPlatformRefundRequests(
    Guid? TenantId = null,
    Guid? PurchaseId = null,
    string? Status = null,
    int Limit = 50) : IQuery<IReadOnlyList<RefundRequestItem>>;

public sealed class ListPlatformRefundRequestsHandler(IAftercareStore store)
    : IRequestHandler<ListPlatformRefundRequests, ErrorOr<IReadOnlyList<RefundRequestItem>>>
{
    public async Task<ErrorOr<IReadOnlyList<RefundRequestItem>>> Handle(
        ListPlatformRefundRequests request,
        CancellationToken cancellationToken)
    {
        if (request.Limit is < 1 or > 200)
            return Error.Validation("Payments.QueryScope", "Limit must be between 1 and 200.");

        string? normalizedStatus = null;
        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            if (!Enum.TryParse<RefundRequestStatus>(request.Status.Trim(), ignoreCase: true, out var parsed))
                return Error.Validation("RefundRequest.Status", "Invalid refund request status filter.");
            normalizedStatus = parsed.ToString();
        }

        var items = await store.ListPlatformRefundRequestsAsync(
            request.TenantId, request.PurchaseId, normalizedStatus, request.Limit, cancellationToken);
        return ErrorOrFactory.From(items);
    }
}

public sealed record DecideRefundRequestResult(
    Guid RefundRequestId,
    Guid PurchaseId,
    string RefundRequestStatus,
    Guid? RefundId,
    string? RefundStatus,
    string? ExternalRefundId,
    string? FailureCode = null,
    string? FailureReason = null);

/// <summary>
/// Non-transactional two-phase orchestrator: Phase 1 commits Approved + Pending Refund under locks,
/// Phase 2 dispatches IssueRefund outside the DB transaction.
/// </summary>
public sealed record DecideRefundRequest(
    Guid RefundRequestId,
    bool Approve,
    Guid DecidedByUserId,
    decimal? Amount = null,
    string? ReasonCode = null,
    bool RevokeAccess = false,
    string? DecisionNotes = null) : ICommand<DecideRefundRequestResult>;

internal sealed record RejectRefundRequest(
    Guid RefundRequestId,
    Guid DecidedByUserId,
    string? DecisionNotes) : ICommand<DecideRefundRequestResult>, ITransactionalCommand;

internal sealed record ApproveRefundRequestIntentResult(
    Guid RefundRequestId,
    Guid PurchaseId,
    string RefundRequestStatus,
    Guid RefundId);

internal sealed record ApproveRefundRequestIntent(
    Guid RefundRequestId,
    Guid DecidedByUserId,
    decimal? Amount,
    string? ReasonCode,
    bool RevokeAccess,
    string? DecisionNotes) : ICommand<ApproveRefundRequestIntentResult>, ITransactionalCommand;

public sealed class DecideRefundRequestHandler(ISender sender)
    : IRequestHandler<DecideRefundRequest, ErrorOr<DecideRefundRequestResult>>
{
    public async Task<ErrorOr<DecideRefundRequestResult>> Handle(
        DecideRefundRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.Approve)
        {
            return await sender.Send(
                new RejectRefundRequest(request.RefundRequestId, request.DecidedByUserId, request.DecisionNotes),
                cancellationToken);
        }

        var intent = await sender.Send(
            new ApproveRefundRequestIntent(
                request.RefundRequestId,
                request.DecidedByUserId,
                request.Amount,
                request.ReasonCode,
                request.RevokeAccess,
                request.DecisionNotes),
            cancellationToken);
        if (intent.IsError) return intent.Errors;

        var issued = await sender.Send(new IssueRefund(intent.Value.RefundId), cancellationToken);
        if (issued.IsError) return issued.Errors;

        return new DecideRefundRequestResult(
            intent.Value.RefundRequestId,
            intent.Value.PurchaseId,
            intent.Value.RefundRequestStatus,
            issued.Value.RefundId,
            issued.Value.Status,
            issued.Value.ExternalRefundId,
            issued.Value.FailureCode,
            issued.Value.FailureReason);
    }
}

internal sealed class RejectRefundRequestHandler(
    IAftercareStore store,
    IClock clock) : IRequestHandler<RejectRefundRequest, ErrorOr<DecideRefundRequestResult>>
{
    public async Task<ErrorOr<DecideRefundRequestResult>> Handle(
        RejectRefundRequest request,
        CancellationToken cancellationToken)
    {
        var refundRequest = await store.LockRefundRequestAsync(request.RefundRequestId, cancellationToken);
        if (refundRequest is null)
            return Error.NotFound("RefundRequest.NotFound", "Refund request was not found.");

        var now = PaymentTimestamps.NormalizeUtc(clock.Now);
        var reject = refundRequest.Reject(request.DecidedByUserId, request.DecisionNotes, now);
        if (reject.IsError) return reject.Errors;

        await store.UpdateRefundRequestAsync(refundRequest, cancellationToken);
        await store.AddAuditAsync(
            refundRequest.TenantId,
            refundRequest.Id,
            "RefundRequestRejected",
            JsonSerializer.Serialize(new
            {
                refundRequestId = refundRequest.Id,
                purchaseId = refundRequest.PurchaseId,
                decidedByUserId = request.DecidedByUserId,
                notes = refundRequest.DecisionNotes
            }),
            now,
            cancellationToken);

        return new DecideRefundRequestResult(
            refundRequest.Id,
            refundRequest.PurchaseId,
            refundRequest.Status.ToString(),
            null,
            null,
            null);
    }
}

internal sealed class ApproveRefundRequestIntentHandler(
    IAftercareStore store,
    IProviderCapabilityRegistry capabilities,
    IClock clock) : IRequestHandler<ApproveRefundRequestIntent, ErrorOr<ApproveRefundRequestIntentResult>>
{
    public async Task<ErrorOr<ApproveRefundRequestIntentResult>> Handle(
        ApproveRefundRequestIntent request,
        CancellationToken cancellationToken)
    {
        var reasonCode = RefundReasonCode.RequestedByCustomer;
        if (!string.IsNullOrWhiteSpace(request.ReasonCode)
            && !Refund.TryParseReasonCode(request.ReasonCode, out reasonCode))
        {
            return Error.Validation("Refund.ReasonCode", "Invalid refund reason code.");
        }

        var refundRequest = await store.LockRefundRequestAsync(request.RefundRequestId, cancellationToken);
        if (refundRequest is null)
            return Error.NotFound("RefundRequest.NotFound", "Refund request was not found.");

        if (refundRequest.Status != RefundRequestStatus.Requested)
        {
            return Error.Conflict(
                "RefundRequest.InvalidTransition",
                $"Refund request cannot be approved from status '{refundRequest.Status}'.");
        }

        if (request.DecidedByUserId == Guid.Empty)
            return Error.Validation("RefundRequest.DecisionIdentity", "Decider id is required.");

        if (request.DecidedByUserId == refundRequest.RequestedByUserId)
        {
            return Error.Forbidden(
                "RefundRequest.MakerChecker",
                "Refund request approver cannot be the same user who submitted the request.");
        }

        var purchase = await store.LockPurchaseAsync(refundRequest.PurchaseId, cancellationToken);
        if (purchase is null)
            return Error.NotFound("Purchase.NotFound", "Target Purchase was not found.");

        var account = await store.GetProviderAccountForRefundAsync(purchase.ProviderAccountId, cancellationToken);
        if (account is null)
            return Error.NotFound("ProviderAccount.NotFound", "Purchase Provider Account was not found.");

        var providerName = ProviderName.Create(account.ProviderName);
        if (providerName.IsError) return providerName.Errors;

        var refundProvider = capabilities.ResolveRefundProvider(providerName.Value);
        if (refundProvider.IsError)
        {
            return Error.Conflict(
                "RefundRequest.ProviderRefundUnsupported",
                $"Online refunds are not supported for '{providerName.Value}' purchases.");
        }

        if (await store.HasOpenDisputeAsync(purchase.Id, cancellationToken))
        {
            return Error.Conflict(
                "Refund.OpenDisputeExists",
                "Cannot approve a refund while a dispute is open on this Purchase.");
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
        var refundResult = Refund.CreateFromApprovedRequest(
            Guid.CreateVersion7(),
            purchase.Id,
            purchase.TenantId,
            purchase.ProviderAccountId,
            request.DecidedByUserId,
            targetAmount.Value,
            reasonCode,
            request.RevokeAccess,
            request.DecisionNotes ?? refundRequest.Reason,
            now);
        if (refundResult.IsError) return refundResult.Errors;

        var approve = refundRequest.Approve(
            request.DecidedByUserId,
            targetAmount.Value,
            refundResult.Value.Id,
            request.DecisionNotes,
            now);
        if (approve.IsError) return approve.Errors;

        await store.AddRefundAsync(refundResult.Value, cancellationToken);
        // Flush Pending Refund BEFORE updating RefundRequests.RefundId FK.
        await store.FlushPendingRowsAsync(cancellationToken);

        await store.UpdateRefundRequestAsync(refundRequest, cancellationToken);

        await store.AddAuditAsync(
            purchase.TenantId,
            refundRequest.Id,
            "RefundRequestApproved",
            JsonSerializer.Serialize(new
            {
                refundRequestId = refundRequest.Id,
                refundId = refundResult.Value.Id,
                purchaseId = purchase.Id,
                decidedByUserId = request.DecidedByUserId,
                approvedAmount = targetAmount.Value.Amount,
                currency = targetAmount.Value.Currency,
                revokeAccess = request.RevokeAccess,
                notes = refundRequest.DecisionNotes
            }),
            now,
            cancellationToken);

        await store.AddAuditAsync(
            purchase.TenantId,
            refundResult.Value.Id,
            "RefundReserved",
            JsonSerializer.Serialize(new
            {
                refundId = refundResult.Value.Id,
                refundRequestId = refundRequest.Id,
                purchaseId = purchase.Id,
                source = refundResult.Value.Source.ToString(),
                amount = refundResult.Value.Amount.Amount,
                currency = refundResult.Value.Amount.Currency,
                revokeAccess = refundResult.Value.RevokeAccess
            }),
            now,
            cancellationToken);

        return new ApproveRefundRequestIntentResult(
            refundRequest.Id,
            purchase.Id,
            refundRequest.Status.ToString(),
            refundResult.Value.Id);
    }
}
