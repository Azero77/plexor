using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Aftercare;

public enum RefundRequestStatus { Requested, Approved, Rejected, Cancelled }

public sealed class RefundRequest : AggregateRoot
{
    private RefundRequest() { }

    private RefundRequest(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid requestedByUserId,
        string? reason,
        RefundRequestStatus status,
        decimal? approvedAmount,
        string currency,
        Guid? decidedByUserId,
        DateTime? decidedAt,
        string? decisionNotes,
        Guid? refundId,
        DateTime createdAt) : base(id)
    {
        PurchaseId = purchaseId;
        TenantId = tenantId;
        RequestedByUserId = requestedByUserId;
        Reason = reason;
        Status = status;
        ApprovedAmount = approvedAmount;
        Currency = currency;
        DecidedByUserId = decidedByUserId;
        DecidedAt = decidedAt;
        DecisionNotes = decisionNotes;
        RefundId = refundId;
        CreatedAt = createdAt;
    }

    public Guid PurchaseId { get; private set; }
    public Guid TenantId { get; private set; }
    public Guid RequestedByUserId { get; private set; }
    public string? Reason { get; private set; }
    public RefundRequestStatus Status { get; private set; }
    public decimal? ApprovedAmount { get; private set; }
    public string Currency { get; private set; } = null!;
    public Guid? DecidedByUserId { get; private set; }
    public DateTime? DecidedAt { get; private set; }
    public string? DecisionNotes { get; private set; }
    public Guid? RefundId { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public RefundRequestStatus? ExpectedPreviousStatus { get; private set; }

    public static ErrorOr<RefundRequest> Create(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid requestedByUserId,
        string? reason,
        string currency,
        DateTime createdAt)
    {
        if (id == Guid.Empty || purchaseId == Guid.Empty || tenantId == Guid.Empty || requestedByUserId == Guid.Empty)
            return Error.Validation("RefundRequest.Identity",
                "RefundRequest, Purchase, Tenant, and requester ids are required.");

        var normalizedCurrency = string.IsNullOrWhiteSpace(currency) ? string.Empty : currency.Trim().ToUpperInvariant();
        if (!Money.TryGetExponent(normalizedCurrency, out _))
            return Error.Validation("RefundRequest.Currency", "Currency must be a supported ISO 4217 code.");

        var normalizedReason = NormalizeOptional(reason);
        if (normalizedReason is not null && normalizedReason.Length > 512)
            return Error.Validation("RefundRequest.Reason", "Refund request reason cannot exceed 512 characters.");

        var request = new RefundRequest(
            id,
            purchaseId,
            tenantId,
            requestedByUserId,
            normalizedReason,
            RefundRequestStatus.Requested,
            null,
            normalizedCurrency,
            null,
            null,
            null,
            null,
            createdAt);

        request.AddDomainEvent(new RefundRequestedDomainEvent(id, purchaseId, tenantId, requestedByUserId, createdAt));
        return request;
    }

    public static RefundRequest Reconstitute(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid requestedByUserId,
        string? reason,
        RefundRequestStatus status,
        decimal? approvedAmount,
        string currency,
        Guid? decidedByUserId,
        DateTime? decidedAt,
        string? decisionNotes,
        Guid? refundId,
        DateTime createdAt) =>
        new(
            id,
            purchaseId,
            tenantId,
            requestedByUserId,
            reason,
            status,
            approvedAmount,
            currency,
            decidedByUserId,
            decidedAt,
            decisionNotes,
            refundId,
            createdAt);

    public ErrorOr<Success> Approve(
        Guid decidedByUserId,
        Money approvedAmount,
        Guid refundId,
        string? decisionNotes,
        DateTime decidedAt)
    {
        if (Status != RefundRequestStatus.Requested)
            return Error.Conflict("RefundRequest.InvalidTransition",
                $"Refund request cannot be approved from status '{Status}'.");

        if (decidedByUserId == Guid.Empty || refundId == Guid.Empty)
            return Error.Validation("RefundRequest.DecisionIdentity",
                "Decider and Refund ids are required to approve a refund request.");

        if (decidedByUserId == RequestedByUserId)
            return Error.Forbidden("RefundRequest.MakerChecker",
                "Refund request approver cannot be the same user who submitted the request.");

        if (!string.Equals(approvedAmount.Currency, Currency, StringComparison.Ordinal) || approvedAmount.Amount <= 0)
            return Error.Validation("RefundRequest.ApprovedAmount",
                "Approved amount must be positive and match the Purchase settlement currency.");

        var normalizedNotes = NormalizeOptional(decisionNotes);
        if (normalizedNotes is not null && normalizedNotes.Length > 1024)
            return Error.Validation("RefundRequest.DecisionNotes", "Decision notes cannot exceed 1024 characters.");

        ExpectedPreviousStatus = Status;
        Status = RefundRequestStatus.Approved;
        ApprovedAmount = approvedAmount.Amount;
        DecidedByUserId = decidedByUserId;
        DecidedAt = decidedAt;
        DecisionNotes = normalizedNotes;
        RefundId = refundId;

        AddDomainEvent(new RefundRequestDecidedDomainEvent(
            Id, PurchaseId, TenantId, Status, decidedByUserId, approvedAmount.Amount, refundId, decidedAt));
        return Result.Success;
    }

    public ErrorOr<Success> Reject(
        Guid decidedByUserId,
        string? decisionNotes,
        DateTime decidedAt)
    {
        if (Status != RefundRequestStatus.Requested)
            return Error.Conflict("RefundRequest.InvalidTransition",
                $"Refund request cannot be rejected from status '{Status}'.");

        if (decidedByUserId == Guid.Empty)
            return Error.Validation("RefundRequest.DecisionIdentity",
                "Decider id is required to reject a refund request.");

        if (decidedByUserId == RequestedByUserId)
            return Error.Forbidden("RefundRequest.MakerChecker",
                "Refund request rejector cannot be the same user who submitted the request.");

        var normalizedNotes = NormalizeOptional(decisionNotes);
        if (normalizedNotes is not null && normalizedNotes.Length > 1024)
            return Error.Validation("RefundRequest.DecisionNotes", "Decision notes cannot exceed 1024 characters.");

        ExpectedPreviousStatus = Status;
        Status = RefundRequestStatus.Rejected;
        DecidedByUserId = decidedByUserId;
        DecidedAt = decidedAt;
        DecisionNotes = normalizedNotes;

        AddDomainEvent(new RefundRequestDecidedDomainEvent(
            Id, PurchaseId, TenantId, Status, decidedByUserId, null, null, decidedAt));
        return Result.Success;
    }

    public ErrorOr<Success> Cancel(Guid actorUserId, DateTime cancelledAt)
    {
        if (actorUserId == Guid.Empty || actorUserId != RequestedByUserId)
            return Error.Forbidden("RefundRequest.NotOwner",
                "Only the requesting Student can cancel this refund request.");

        if (Status != RefundRequestStatus.Requested)
            return Error.Conflict("RefundRequest.InvalidTransition",
                $"Refund request cannot be cancelled from status '{Status}'.");

        ExpectedPreviousStatus = Status;
        Status = RefundRequestStatus.Cancelled;

        AddDomainEvent(new RefundRequestDecidedDomainEvent(
            Id, PurchaseId, TenantId, Status, null, null, null, cancelledAt));
        return Result.Success;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record RefundRequestedDomainEvent(
    Guid RefundRequestId,
    Guid PurchaseId,
    Guid TenantId,
    Guid RequestedByUserId,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}

public sealed record RefundRequestDecidedDomainEvent(
    Guid RefundRequestId,
    Guid PurchaseId,
    Guid TenantId,
    RefundRequestStatus Outcome,
    Guid? DecidedByUserId,
    decimal? ApprovedAmount,
    Guid? RefundId,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}
