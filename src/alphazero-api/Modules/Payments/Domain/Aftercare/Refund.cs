using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Aftercare;

public enum RefundSource { Platform, Provider, ProviderSupport }
public enum RefundReasonCode { RequestedByCustomer, Duplicate, Fraudulent, Other }
public enum RefundStatus { Pending, Succeeded, Failed }

public sealed class Refund : AggregateRoot
{
    private Refund() { }

    private Refund(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid providerAccountId,
        Guid? providerTransactionId,
        Guid? paymentReviewCaseId,
        RefundSource source,
        Guid? requestedByUserId,
        string? reason,
        RefundReasonCode reasonCode,
        bool revokeAccess,
        Money amount,
        string? externalRefundId,
        Money providerFeeRefunded,
        RefundStatus status,
        DateTime createdAt,
        DateTime? completedAt) : base(id)
    {
        PurchaseId = purchaseId;
        TenantId = tenantId;
        ProviderAccountId = providerAccountId;
        ProviderTransactionId = providerTransactionId;
        PaymentReviewCaseId = paymentReviewCaseId;
        Source = source;
        RequestedByUserId = requestedByUserId;
        Reason = reason;
        ReasonCode = reasonCode;
        RevokeAccess = revokeAccess;
        Amount = amount;
        ExternalRefundId = externalRefundId;
        ProviderFeeRefunded = providerFeeRefunded;
        Status = status;
        CreatedAt = createdAt;
        CompletedAt = completedAt;
    }

    public Guid PurchaseId { get; private set; }
    public Guid TenantId { get; private set; }
    public Guid ProviderAccountId { get; private set; }
    public Guid? ProviderTransactionId { get; private set; }
    public Guid? PaymentReviewCaseId { get; private set; }
    public RefundSource Source { get; private set; }
    public Guid? RequestedByUserId { get; private set; }
    public string? Reason { get; private set; }
    public RefundReasonCode ReasonCode { get; private set; }
    public bool RevokeAccess { get; private set; }
    public Money Amount { get; private set; } = null!;
    public string? ExternalRefundId { get; private set; }
    public Money ProviderFeeRefunded { get; private set; } = null!;
    public RefundStatus Status { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime? CompletedAt { get; private set; }
    public RefundStatus? ExpectedPreviousStatus { get; private set; }
    public bool PendingExternalIdStamp { get; private set; }

    public static bool TryParseReasonCode(string? value, out RefundReasonCode reasonCode)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && Enum.TryParse<RefundReasonCode>(value.Trim(), ignoreCase: false, out reasonCode)
            && Enum.IsDefined(reasonCode))
        {
            return true;
        }

        reasonCode = RefundReasonCode.Other;
        return false;
    }

    public static ErrorOr<Refund> CreateFromApprovedRequest(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid providerAccountId,
        Guid approvedByUserId,
        Money amount,
        RefundReasonCode reasonCode,
        bool revokeAccess,
        string? reason,
        DateTime createdAt) =>
        CreatePlatformRefund(id, purchaseId, tenantId, providerAccountId, approvedByUserId,
            amount, reasonCode, revokeAccess, reason, createdAt);

    public static ErrorOr<Refund> CreateFromPlatform(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid providerAccountId,
        Guid issuedByUserId,
        Money amount,
        RefundReasonCode reasonCode,
        bool revokeAccess,
        string? reason,
        DateTime createdAt) =>
        CreatePlatformRefund(id, purchaseId, tenantId, providerAccountId, issuedByUserId,
            amount, reasonCode, revokeAccess, reason, createdAt);

    public static ErrorOr<Refund> CreateFromProviderNotice(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid providerAccountId,
        string externalRefundId,
        Money amount,
        RefundReasonCode reasonCode,
        bool revokeAccess,
        string? reason,
        DateTime createdAt)
    {
        if (id == Guid.Empty || purchaseId == Guid.Empty || tenantId == Guid.Empty || providerAccountId == Guid.Empty)
            return Error.Validation("Refund.Identity",
                "Refund, Purchase, Tenant, and Provider Account ids are required.");

        var normalizedExternalId = NormalizeOptional(externalRefundId);
        if (normalizedExternalId is null || normalizedExternalId.Length > 255)
            return Error.Validation("Refund.ExternalId",
                "Provider-originated refunds require a valid external refund id.");

        return BuildPendingRefund(
            id, purchaseId, tenantId, providerAccountId, null, RefundSource.Provider,
            null, reason, reasonCode, revokeAccess, amount, normalizedExternalId, createdAt);
    }

    public static ErrorOr<Refund> CreateFromProviderSupport(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid providerAccountId,
        Guid paymentReviewCaseId,
        Money amount,
        RefundReasonCode reasonCode,
        bool revokeAccess,
        string? reason,
        DateTime createdAt)
    {
        if (id == Guid.Empty || purchaseId == Guid.Empty || tenantId == Guid.Empty
            || providerAccountId == Guid.Empty || paymentReviewCaseId == Guid.Empty)
            return Error.Validation("Refund.Identity",
                "Refund, Purchase, Tenant, Provider Account, and Payment Review Case ids are required.");

        return BuildPendingRefund(
            id, purchaseId, tenantId, providerAccountId, paymentReviewCaseId, RefundSource.ProviderSupport,
            null, reason, reasonCode, revokeAccess, amount, null, createdAt);
    }

    private static ErrorOr<Refund> CreatePlatformRefund(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid providerAccountId,
        Guid actorUserId,
        Money amount,
        RefundReasonCode reasonCode,
        bool revokeAccess,
        string? reason,
        DateTime createdAt)
    {
        if (id == Guid.Empty || purchaseId == Guid.Empty || tenantId == Guid.Empty
            || providerAccountId == Guid.Empty || actorUserId == Guid.Empty)
            return Error.Validation("Refund.Identity",
                "Refund, Purchase, Tenant, Provider Account, and actor ids are required.");

        return BuildPendingRefund(
            id, purchaseId, tenantId, providerAccountId, null, RefundSource.Platform,
            actorUserId, reason, reasonCode, revokeAccess, amount, null, createdAt);
    }

    private static ErrorOr<Refund> BuildPendingRefund(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid providerAccountId,
        Guid? paymentReviewCaseId,
        RefundSource source,
        Guid? requestedByUserId,
        string? reason,
        RefundReasonCode reasonCode,
        bool revokeAccess,
        Money amount,
        string? externalRefundId,
        DateTime createdAt)
    {
        if (amount.Amount <= 0)
            return Error.Validation("Refund.Amount", "Refund amount must be positive.");

        var normalizedReason = NormalizeOptional(reason);
        if (normalizedReason is not null && normalizedReason.Length > 512)
            return Error.Validation("Refund.Reason", "Refund reason cannot exceed 512 characters.");

        var zeroFee = Money.Create(0m, amount.Currency, allowZero: true);
        if (zeroFee.IsError) return zeroFee.Errors;

        var refund = new Refund(
            id,
            purchaseId,
            tenantId,
            providerAccountId,
            null,
            paymentReviewCaseId,
            source,
            requestedByUserId,
            normalizedReason,
            reasonCode,
            revokeAccess,
            amount,
            externalRefundId,
            zeroFee.Value,
            RefundStatus.Pending,
            createdAt,
            null);

        refund.AddDomainEvent(new RefundCreatedDomainEvent(
            id, purchaseId, tenantId, source, amount, revokeAccess, createdAt));
        return refund;
    }

    public ErrorOr<Success> StampExternalRefundId(string externalRefundId)
    {
        if (Status != RefundStatus.Pending)
            return Error.Conflict("Refund.InvalidTransition",
                $"External refund id cannot be stamped from status '{Status}'.");

        var normalizedExternalId = NormalizeOptional(externalRefundId);
        if (normalizedExternalId is null || normalizedExternalId.Length > 255)
            return Error.Validation("Refund.ExternalId", "External refund id is required and cannot exceed 255 characters.");

        if (ExternalRefundId is not null)
        {
            return string.Equals(ExternalRefundId, normalizedExternalId, StringComparison.Ordinal)
                ? Result.Success
                : Error.Conflict("Refund.ExternalIdConflict",
                    "External refund id is already stamped with a different value.");
        }

        ExternalRefundId = normalizedExternalId;
        PendingExternalIdStamp = true;
        return Result.Success;
    }

    public static Refund Reconstitute(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid providerAccountId,
        Guid? providerTransactionId,
        Guid? paymentReviewCaseId,
        RefundSource source,
        Guid? requestedByUserId,
        string? reason,
        RefundReasonCode reasonCode,
        bool revokeAccess,
        Money amount,
        string? externalRefundId,
        Money providerFeeRefunded,
        RefundStatus status,
        DateTime createdAt,
        DateTime? completedAt) =>
        new(
            id, purchaseId, tenantId, providerAccountId, providerTransactionId, paymentReviewCaseId,
            source, requestedByUserId, reason, reasonCode, revokeAccess, amount, externalRefundId,
            providerFeeRefunded, status, createdAt, completedAt);

    public ErrorOr<Success> Succeed(
        Guid providerTransactionId,
        DateTime completedAt,
        string? externalRefundId = null,
        Money? providerFeeRefunded = null)
    {
        if (Status != RefundStatus.Pending)
            return Error.Conflict("Refund.InvalidTransition",
                $"Refund cannot succeed from status '{Status}'.");

        if (providerTransactionId == Guid.Empty)
            return Error.Validation("Refund.Movement", "Outgoing Provider Transaction id is required.");

        var normalizedExternalId = NormalizeOptional(externalRefundId);
        if (normalizedExternalId is not null && normalizedExternalId.Length > 255)
            return Error.Validation("Refund.ExternalId", "External refund id cannot exceed 255 characters.");

        if (normalizedExternalId is null && !(Source == RefundSource.ProviderSupport && PaymentReviewCaseId.HasValue))
            return Error.Validation("Refund.Evidence",
                "Succeeded refunds require an ExternalRefundId unless linked to a ProviderSupport review case.");

        var effectiveFee = providerFeeRefunded ?? ProviderFeeRefunded;
        if (effectiveFee.Currency != Amount.Currency || effectiveFee.Amount < 0)
            return Error.Validation("Refund.Fee", "Refunded provider fee must be non-negative and in the refund currency.");

        ExpectedPreviousStatus = Status;
        Status = RefundStatus.Succeeded;
        ProviderTransactionId = providerTransactionId;
        if (ExternalRefundId is null) ExternalRefundId = normalizedExternalId;
        ProviderFeeRefunded = effectiveFee;
        CompletedAt = completedAt;

        AddDomainEvent(new RefundSucceededDomainEvent(
            Id, PurchaseId, TenantId, providerTransactionId, Amount, RevokeAccess, completedAt));
        return Result.Success;
    }

    public ErrorOr<Success> Fail(
        DateTime completedAt,
        Guid? providerTransactionId = null,
        string? externalRefundId = null)
    {
        if (Status != RefundStatus.Pending)
            return Error.Conflict("Refund.InvalidTransition",
                $"Refund cannot fail from status '{Status}'.");

        if (providerTransactionId == Guid.Empty)
            return Error.Validation("Refund.Movement", "Provider Transaction id cannot be empty when supplied.");

        var normalizedExternalId = NormalizeOptional(externalRefundId);
        if (normalizedExternalId is not null && normalizedExternalId.Length > 255)
            return Error.Validation("Refund.ExternalId", "External refund id cannot exceed 255 characters.");

        ExpectedPreviousStatus = Status;
        Status = RefundStatus.Failed;
        if (ProviderTransactionId is null) ProviderTransactionId = providerTransactionId;
        if (ExternalRefundId is null) ExternalRefundId = normalizedExternalId;
        CompletedAt = completedAt;

        AddDomainEvent(new RefundFailedDomainEvent(Id, PurchaseId, TenantId, Amount, completedAt));
        return Result.Success;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record RefundCreatedDomainEvent(
    Guid RefundId,
    Guid PurchaseId,
    Guid TenantId,
    RefundSource Source,
    Money Amount,
    bool RevokeAccess,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}

public sealed record RefundSucceededDomainEvent(
    Guid RefundId,
    Guid PurchaseId,
    Guid TenantId,
    Guid ProviderTransactionId,
    Money Amount,
    bool RevokeAccess,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}

public sealed record RefundFailedDomainEvent(
    Guid RefundId,
    Guid PurchaseId,
    Guid TenantId,
    Money Amount,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}
