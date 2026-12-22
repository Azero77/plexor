using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Aftercare;

public enum DisputeStatus { Open, Won, Lost }

public sealed class Dispute : AggregateRoot
{
    private Dispute() { }

    private Dispute(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid providerAccountId,
        string externalDisputeId,
        DisputeStatus status,
        string reason,
        Money amount,
        Money providerDisputeFee,
        DateTime openedAt,
        DateTime? resolvedAt,
        Guid? resolvedByUserId,
        string? outcomeNotes) : base(id)
    {
        PurchaseId = purchaseId;
        TenantId = tenantId;
        ProviderAccountId = providerAccountId;
        ExternalDisputeId = externalDisputeId;
        Status = status;
        Reason = reason;
        Amount = amount;
        ProviderDisputeFee = providerDisputeFee;
        OpenedAt = openedAt;
        ResolvedAt = resolvedAt;
        ResolvedByUserId = resolvedByUserId;
        OutcomeNotes = outcomeNotes;
    }

    public Guid PurchaseId { get; private set; }
    public Guid TenantId { get; private set; }
    public Guid ProviderAccountId { get; private set; }
    public string ExternalDisputeId { get; private set; } = null!;
    public DisputeStatus Status { get; private set; }
    public string Reason { get; private set; } = null!;
    public Money Amount { get; private set; } = null!;
    public Money ProviderDisputeFee { get; private set; } = null!;
    public DateTime OpenedAt { get; private set; }
    public DateTime? ResolvedAt { get; private set; }
    public Guid? ResolvedByUserId { get; private set; }
    public string? OutcomeNotes { get; private set; }
    public DisputeStatus? ExpectedPreviousStatus { get; private set; }
    public bool PendingFeeStamp { get; private set; }

    public static ErrorOr<Dispute> OpenFromProvider(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid providerAccountId,
        string externalDisputeId,
        string reason,
        Money amount,
        DateTime openedAt)
    {
        if (id == Guid.Empty || purchaseId == Guid.Empty || tenantId == Guid.Empty || providerAccountId == Guid.Empty)
        {
            return Error.Validation("Dispute.Identity",
                "Dispute, Purchase, Tenant, and Provider Account ids are required.");
        }

        var normalizedExternalId = NormalizeOptional(externalDisputeId);
        if (normalizedExternalId is null || normalizedExternalId.Length > 255)
        {
            return Error.Validation("Dispute.ExternalId",
                "External dispute id is required and cannot exceed 255 characters.");
        }

        var normalizedReason = NormalizeOptional(reason);
        if (normalizedReason is null || normalizedReason.Length > 64)
        {
            return Error.Validation("Dispute.Reason",
                "Dispute reason is required and cannot exceed 64 characters.");
        }

        if (amount.Amount <= 0)
            return Error.Validation("Dispute.Amount", "Dispute amount must be positive.");

        var zeroFee = Money.Create(0m, amount.Currency, allowZero: true);
        if (zeroFee.IsError) return zeroFee.Errors;

        var normalizedOpenedAt = PaymentTimestamps.NormalizeUtc(openedAt);
        var dispute = new Dispute(
            id,
            purchaseId,
            tenantId,
            providerAccountId,
            normalizedExternalId,
            DisputeStatus.Open,
            normalizedReason,
            amount,
            zeroFee.Value,
            normalizedOpenedAt,
            null,
            null,
            null);

        dispute.AddDomainEvent(new DisputeOpenedDomainEvent(
            id, purchaseId, tenantId, normalizedExternalId, amount, normalizedOpenedAt));
        return dispute;
    }

    public static Dispute Reconstitute(
        Guid id,
        Guid purchaseId,
        Guid tenantId,
        Guid providerAccountId,
        string externalDisputeId,
        DisputeStatus status,
        string reason,
        Money amount,
        Money providerDisputeFee,
        DateTime openedAt,
        DateTime? resolvedAt,
        Guid? resolvedByUserId,
        string? outcomeNotes) =>
        new(
            id,
            purchaseId,
            tenantId,
            providerAccountId,
            externalDisputeId,
            status,
            reason,
            amount,
            providerDisputeFee,
            PaymentTimestamps.NormalizeUtc(openedAt),
            resolvedAt is { } ra ? PaymentTimestamps.NormalizeUtc(ra) : null,
            resolvedByUserId,
            outcomeNotes);

    public ErrorOr<Success> RecordFundsWithdrawn(Money disputeFee, DateTime withdrawnAt)
    {
        if (disputeFee.Currency != Amount.Currency || disputeFee.Amount < 0)
        {
            return Error.Validation("Dispute.Fee",
                "Dispute fee must be non-negative and in the dispute currency.");
        }

        if (Status == DisputeStatus.Won)
        {
            return Error.Conflict("Dispute.InvalidTransition",
                "Cannot record funds withdrawn on an already won Dispute.");
        }

        if (ProviderDisputeFee.Amount > 0)
        {
            if (ProviderDisputeFee.Amount != disputeFee.Amount)
            {
                return Error.Conflict("Dispute.FeeImmutable",
                    $"Dispute fee is already set to {ProviderDisputeFee.Amount} {ProviderDisputeFee.Currency} and cannot change to {disputeFee.Amount} {disputeFee.Currency}.");
            }

            return Result.Success;
        }

        var normalizedWithdrawnAt = PaymentTimestamps.NormalizeUtc(withdrawnAt);
        if (disputeFee.Amount > 0)
        {
            ProviderDisputeFee = disputeFee;
            PendingFeeStamp = true;
        }

        AddDomainEvent(new DisputeFundsWithdrawnDomainEvent(
            Id, PurchaseId, TenantId, Amount, disputeFee, normalizedWithdrawnAt));
        return Result.Success;
    }

    public ErrorOr<Success> RecordFundsReinstated(DateTime reinstatedAt, Money? refundedDisputeFee = null)
    {
        if (Status == DisputeStatus.Lost)
        {
            return Error.Conflict("Dispute.InvalidTransition",
                "Cannot record funds reinstated on a lost Dispute.");
        }

        var effectiveRefundedFee = refundedDisputeFee ?? Money.Create(0m, Amount.Currency, allowZero: true).Value;
        if (effectiveRefundedFee.Currency != Amount.Currency || effectiveRefundedFee.Amount < 0)
        {
            return Error.Validation("Dispute.Fee",
                "Refunded dispute fee must be non-negative and in the dispute currency.");
        }

        var normalizedReinstatedAt = PaymentTimestamps.NormalizeUtc(reinstatedAt);
        AddDomainEvent(new DisputeFundsReinstatedDomainEvent(
            Id, PurchaseId, TenantId, Amount, effectiveRefundedFee, normalizedReinstatedAt));
        return Result.Success;
    }

    public ErrorOr<Success> ResolveWon(DateTime closedAt, Guid? resolvedByUserId = null, string? outcomeNotes = null) =>
        Resolve(DisputeStatus.Won, closedAt, resolvedByUserId, outcomeNotes);

    public ErrorOr<Success> ResolveLost(DateTime closedAt, Guid? resolvedByUserId = null, string? outcomeNotes = null) =>
        Resolve(DisputeStatus.Lost, closedAt, resolvedByUserId, outcomeNotes);

    private ErrorOr<Success> Resolve(
        DisputeStatus outcome,
        DateTime closedAt,
        Guid? resolvedByUserId,
        string? outcomeNotes)
    {
        if (Status != DisputeStatus.Open)
        {
            return Error.Conflict("Dispute.InvalidTransition",
                $"Dispute cannot resolve to '{outcome}' from status '{Status}'.");
        }

        if (resolvedByUserId == Guid.Empty)
            return Error.Validation("Dispute.Actor", "Resolver user id cannot be empty when supplied.");

        var normalizedNotes = NormalizeOptional(outcomeNotes);
        if (normalizedNotes is not null && normalizedNotes.Length > 1024)
            return Error.Validation("Dispute.OutcomeNotes", "Dispute outcome notes cannot exceed 1024 characters.");

        var normalizedClosedAt = PaymentTimestamps.NormalizeUtc(closedAt);
        ExpectedPreviousStatus = Status;
        Status = outcome;
        ResolvedAt = normalizedClosedAt;
        ResolvedByUserId = resolvedByUserId;
        OutcomeNotes = normalizedNotes;

        AddDomainEvent(new DisputeResolvedDomainEvent(Id, PurchaseId, TenantId, outcome, normalizedClosedAt));
        return Result.Success;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record DisputeOpenedDomainEvent(
    Guid DisputeId,
    Guid PurchaseId,
    Guid TenantId,
    string ExternalDisputeId,
    Money Amount,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}

public sealed record DisputeFundsWithdrawnDomainEvent(
    Guid DisputeId,
    Guid PurchaseId,
    Guid TenantId,
    Money Amount,
    Money ProviderDisputeFee,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}

public sealed record DisputeFundsReinstatedDomainEvent(
    Guid DisputeId,
    Guid PurchaseId,
    Guid TenantId,
    Money Amount,
    Money RefundedDisputeFee,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}

public sealed record DisputeResolvedDomainEvent(
    Guid DisputeId,
    Guid PurchaseId,
    Guid TenantId,
    DisputeStatus Outcome,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}
