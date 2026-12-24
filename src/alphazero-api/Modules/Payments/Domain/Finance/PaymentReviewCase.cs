using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Finance;

public enum PaymentReviewCaseType
{
    UnappliedReturn,
    ApplyUnappliedFunds,
    ProviderReversal,
    ManualCorrection,
    Settlement
}

public enum PaymentReviewCaseStatus
{
    Open,
    Approved,
    Rejected,
    Resolved
}

public sealed record ManualAdjustmentLine(
    Guid AccountId,
    LedgerDirection Direction,
    Money Amount);

public sealed class PaymentReviewCase : AggregateRoot
{
    private static readonly HashSet<string> AllowedReasonCodes = new(StringComparer.Ordinal)
    {
        "RequestedByCustomer",
        "Duplicate",
        "Fraudulent",
        "Other"
    };

    private PaymentReviewCase() { }

    private PaymentReviewCase(
        Guid id,
        Guid? tenantId,
        Guid providerAccountId,
        Guid? payableAccountId,
        Guid? checkoutSessionId,
        Guid? targetUserId,
        Guid? targetProductId,
        Guid? targetPriceId,
        Guid? targetProviderCurrencyRouteId,
        Guid? purchaseId,
        Guid? providerTransactionId,
        Guid? resolutionProviderTransactionId,
        Money amount,
        Guid? sourceAccountId,
        string? destinationSnapshot,
        string? reasonCode,
        bool? revokeAccess,
        PaymentReviewCaseType type,
        PaymentReviewCaseStatus status,
        Guid openedByUserId,
        Guid? approvedByUserId,
        string? providerSupportReference,
        string evidenceReference,
        string? resolution,
        DateTime createdAt,
        DateTime? resolvedAt,
        IReadOnlyList<ManualAdjustmentLine>? adjustmentLines = null) : base(id)
    {
        TenantId = tenantId;
        ProviderAccountId = providerAccountId;
        PayableAccountId = payableAccountId;
        CheckoutSessionId = checkoutSessionId;
        TargetUserId = targetUserId;
        TargetProductId = targetProductId;
        TargetPriceId = targetPriceId;
        TargetProviderCurrencyRouteId = targetProviderCurrencyRouteId;
        PurchaseId = purchaseId;
        ProviderTransactionId = providerTransactionId;
        ResolutionProviderTransactionId = resolutionProviderTransactionId;
        Amount = amount;
        SourceAccountId = sourceAccountId;
        DestinationSnapshot = destinationSnapshot;
        ReasonCode = reasonCode;
        RevokeAccess = revokeAccess;
        Type = type;
        Status = status;
        OpenedByUserId = openedByUserId;
        ApprovedByUserId = approvedByUserId;
        ProviderSupportReference = providerSupportReference;
        EvidenceReference = evidenceReference;
        Resolution = resolution;
        CreatedAt = createdAt;
        ResolvedAt = resolvedAt;
        AdjustmentLines = adjustmentLines;
    }

    public Guid? TenantId { get; private set; }
    public Guid ProviderAccountId { get; private set; }
    public Guid? PayableAccountId { get; private set; }
    public Guid? CheckoutSessionId { get; private set; }
    public Guid? TargetUserId { get; private set; }
    public Guid? TargetProductId { get; private set; }
    public Guid? TargetPriceId { get; private set; }
    public Guid? TargetProviderCurrencyRouteId { get; private set; }
    public Guid? PurchaseId { get; private set; }
    public Guid? ProviderTransactionId { get; private set; }
    public Guid? ResolutionProviderTransactionId { get; private set; }
    public Money Amount { get; private set; } = null!;
    public Guid? SourceAccountId { get; private set; }
    public string? DestinationSnapshot { get; private set; }
    public string? ReasonCode { get; private set; }
    public bool? RevokeAccess { get; private set; }
    public PaymentReviewCaseType Type { get; private set; }
    public PaymentReviewCaseStatus Status { get; private set; }
    public Guid OpenedByUserId { get; private set; }
    public Guid? ApprovedByUserId { get; private set; }
    public string? ProviderSupportReference { get; private set; }
    public string EvidenceReference { get; private set; } = null!;
    public string? Resolution { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime? ResolvedAt { get; private set; }
    public IReadOnlyList<ManualAdjustmentLine>? AdjustmentLines { get; private set; }
    public PaymentReviewCaseStatus? ExpectedPreviousStatus { get; private set; }

    public static ErrorOr<PaymentReviewCase> OpenApplyUnappliedFunds(
        Guid id,
        Guid? tenantId,
        Guid providerAccountId,
        Guid providerTransactionId,
        Money amount,
        Guid? checkoutSessionId,
        Guid? targetUserId,
        Guid? targetProductId,
        Guid? targetPriceId,
        Guid? targetProviderCurrencyRouteId,
        Guid openedByUserId,
        string? providerSupportReference,
        string evidenceReference,
        DateTime createdAt)
    {
        var common = ValidateOpenCommon(
            id, providerAccountId, amount, openedByUserId, providerSupportReference, evidenceReference);
        if (common.IsError) return common.Errors;

        if (providerTransactionId == Guid.Empty)
            return Error.Validation("PaymentReviewCase.Movement", "Incoming Provider Transaction id is required.");

        if (tenantId is { } tid && tid == Guid.Empty)
            return Error.Validation("PaymentReviewCase.Tenant", "TenantId cannot be empty when supplied.");

        var hasSession = checkoutSessionId is { } cs && cs != Guid.Empty;
        if (checkoutSessionId == Guid.Empty)
            return Error.Validation("PaymentReviewCase.CheckoutSession", "CheckoutSessionId cannot be empty.");

        var targetIds = new[] { targetUserId, targetProductId, targetPriceId, targetProviderCurrencyRouteId };
        var anyTarget = targetIds.Any(x => x.HasValue);
        var allTargets = targetIds.All(x => x is { } g && g != Guid.Empty);

        if (hasSession && anyTarget)
            return Error.Validation("PaymentReviewCase.TargetIntent",
                "ApplyUnappliedFunds cannot specify both CheckoutSessionId and manual target intent fields.");

        if (!hasSession && (!allTargets || tenantId is null || tenantId == Guid.Empty))
            return Error.Validation("PaymentReviewCase.TargetIntent",
                "ApplyUnappliedFunds requires either CheckoutSessionId or TenantId with all four target intent fields.");

        var reviewCase = new PaymentReviewCase(
            id,
            tenantId,
            providerAccountId,
            null,
            checkoutSessionId,
            targetUserId,
            targetProductId,
            targetPriceId,
            targetProviderCurrencyRouteId,
            null,
            providerTransactionId,
            null,
            amount,
            null,
            null,
            null,
            null,
            PaymentReviewCaseType.ApplyUnappliedFunds,
            PaymentReviewCaseStatus.Open,
            openedByUserId,
            null,
            NormalizeOptional(providerSupportReference),
            evidenceReference.Trim(),
            null,
            createdAt,
            null);

        reviewCase.AddDomainEvent(new PaymentReviewOpenedDomainEvent(
            id, tenantId, providerAccountId, PaymentReviewCaseType.ApplyUnappliedFunds, amount, openedByUserId, createdAt));
        return reviewCase;
    }

    public static ErrorOr<PaymentReviewCase> OpenUnappliedReturn(
        Guid id,
        Guid? tenantId,
        Guid providerAccountId,
        Guid providerTransactionId,
        Money amount,
        Guid openedByUserId,
        string? providerSupportReference,
        string evidenceReference,
        DateTime createdAt)
    {
        var common = ValidateOpenCommon(
            id, providerAccountId, amount, openedByUserId, providerSupportReference, evidenceReference);
        if (common.IsError) return common.Errors;

        if (providerTransactionId == Guid.Empty)
            return Error.Validation("PaymentReviewCase.Movement", "Incoming Provider Transaction id is required.");

        if (tenantId is { } tid && tid == Guid.Empty)
            return Error.Validation("PaymentReviewCase.Tenant", "TenantId cannot be empty when supplied.");

        var reviewCase = new PaymentReviewCase(
            id,
            tenantId,
            providerAccountId,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            providerTransactionId,
            null,
            amount,
            null,
            null,
            null,
            null,
            PaymentReviewCaseType.UnappliedReturn,
            PaymentReviewCaseStatus.Open,
            openedByUserId,
            null,
            NormalizeOptional(providerSupportReference),
            evidenceReference.Trim(),
            null,
            createdAt,
            null);

        reviewCase.AddDomainEvent(new PaymentReviewOpenedDomainEvent(
            id, tenantId, providerAccountId, PaymentReviewCaseType.UnappliedReturn, amount, openedByUserId, createdAt));
        return reviewCase;
    }

    public static ErrorOr<PaymentReviewCase> OpenProviderReversal(
        Guid id,
        Guid tenantId,
        Guid providerAccountId,
        Guid purchaseId,
        Money amount,
        string reasonCode,
        bool revokeAccess,
        Guid openedByUserId,
        string? providerSupportReference,
        string evidenceReference,
        DateTime createdAt)
    {
        var common = ValidateOpenCommon(
            id, providerAccountId, amount, openedByUserId, providerSupportReference, evidenceReference);
        if (common.IsError) return common.Errors;

        if (tenantId == Guid.Empty || purchaseId == Guid.Empty)
            return Error.Validation("PaymentReviewCase.Purchase", "TenantId and PurchaseId are required for ProviderReversal.");

        if (string.IsNullOrWhiteSpace(reasonCode) || !AllowedReasonCodes.Contains(reasonCode.Trim()))
            return Error.Validation("PaymentReviewCase.ReasonCode", "ProviderReversal requires a valid ReasonCode.");

        var reviewCase = new PaymentReviewCase(
            id,
            tenantId,
            providerAccountId,
            null,
            null,
            null,
            null,
            null,
            null,
            purchaseId,
            null,
            null,
            amount,
            null,
            null,
            reasonCode.Trim(),
            revokeAccess,
            PaymentReviewCaseType.ProviderReversal,
            PaymentReviewCaseStatus.Open,
            openedByUserId,
            null,
            NormalizeOptional(providerSupportReference),
            evidenceReference.Trim(),
            null,
            createdAt,
            null);

        reviewCase.AddDomainEvent(new PaymentReviewOpenedDomainEvent(
            id, tenantId, providerAccountId, PaymentReviewCaseType.ProviderReversal, amount, openedByUserId, createdAt));
        return reviewCase;
    }

    public static ErrorOr<PaymentReviewCase> OpenSettlement(
        Guid id,
        Guid tenantId,
        Guid providerAccountId,
        Guid payableAccountId,
        Guid sourceAccountId,
        string destinationSnapshot,
        Money amount,
        Guid openedByUserId,
        string? providerSupportReference,
        string evidenceReference,
        DateTime createdAt)
    {
        var common = ValidateOpenCommon(
            id, providerAccountId, amount, openedByUserId, providerSupportReference, evidenceReference);
        if (common.IsError) return common.Errors;

        if (tenantId == Guid.Empty || payableAccountId == Guid.Empty || sourceAccountId == Guid.Empty)
        {
            return Error.Validation(
                "PaymentReviewCase.SettlementAccounts",
                "TenantId, PayableAccountId, and SourceAccountId are required for Settlement.");
        }

        if (string.IsNullOrWhiteSpace(destinationSnapshot))
        {
            return Error.Validation(
                "PaymentReviewCase.DestinationSnapshot",
                "DestinationSnapshot is required for Settlement.");
        }

        var reviewCase = new PaymentReviewCase(
            id,
            tenantId,
            providerAccountId,
            payableAccountId,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            amount,
            sourceAccountId,
            destinationSnapshot.Trim(),
            null,
            null,
            PaymentReviewCaseType.Settlement,
            PaymentReviewCaseStatus.Open,
            openedByUserId,
            null,
            NormalizeOptional(providerSupportReference),
            evidenceReference.Trim(),
            null,
            createdAt,
            null);

        reviewCase.AddDomainEvent(new PaymentReviewOpenedDomainEvent(
            id, tenantId, providerAccountId, PaymentReviewCaseType.Settlement, amount, openedByUserId, createdAt));
        return reviewCase;
    }

    public static ErrorOr<PaymentReviewCase> OpenManualCorrection(
        Guid id,
        Guid tenantId,
        Guid providerAccountId,
        Money amount,
        IReadOnlyList<ManualAdjustmentLine> adjustmentLines,
        Guid openedByUserId,
        string? providerSupportReference,
        string evidenceReference,
        DateTime createdAt)
    {
        var common = ValidateOpenCommon(
            id, providerAccountId, amount, openedByUserId, providerSupportReference, evidenceReference);
        if (common.IsError) return common.Errors;

        if (tenantId == Guid.Empty)
            return Error.Validation("PaymentReviewCase.Tenant", "TenantId is required for ManualCorrection.");

        if (adjustmentLines is null || adjustmentLines.Count < 2)
            return Error.Validation("PaymentReviewCase.AdjustmentLines",
                "ManualCorrection requires at least two adjustment lines.");

        var normalizedLines = new List<ManualAdjustmentLine>(adjustmentLines.Count);
        foreach (var line in adjustmentLines)
        {
            if (line.AccountId == Guid.Empty)
                return Error.Validation("PaymentReviewCase.AdjustmentLinesAccount",
                    "Every adjustment line must specify a valid AccountId.");

            if (line.Amount is null || line.Amount.Amount <= 0)
                return Error.Validation("PaymentReviewCase.AdjustmentLinesAmount",
                    "Every adjustment line amount must be positive.");

            if (line.Amount.Currency != amount.Currency)
                return Error.Validation("PaymentReviewCase.AdjustmentLinesCurrency",
                    "Every adjustment line currency must match the review case currency.");

            var normalizedAmount = Money.Create(line.Amount.Amount, line.Amount.Currency);
            if (normalizedAmount.IsError) return normalizedAmount.Errors;

            normalizedLines.Add(new ManualAdjustmentLine(line.AccountId, line.Direction, normalizedAmount.Value));
        }

        var debitTotal = normalizedLines
            .Where(l => l.Direction == LedgerDirection.Debit)
            .Sum(l => l.Amount.Amount);
        var creditTotal = normalizedLines
            .Where(l => l.Direction == LedgerDirection.Credit)
            .Sum(l => l.Amount.Amount);

        if (debitTotal <= 0 || creditTotal <= 0 || debitTotal != creditTotal)
            return Error.Validation("PaymentReviewCase.AdjustmentLinesUnbalanced",
                "ManualCorrection adjustment lines must have positive debit and credit totals that balance exactly.");

        var reviewCase = new PaymentReviewCase(
            id,
            tenantId,
            providerAccountId,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            amount,
            null,
            null,
            null,
            null,
            PaymentReviewCaseType.ManualCorrection,
            PaymentReviewCaseStatus.Open,
            openedByUserId,
            null,
            NormalizeOptional(providerSupportReference),
            evidenceReference.Trim(),
            null,
            createdAt,
            null,
            normalizedLines);

        reviewCase.AddDomainEvent(new PaymentReviewOpenedDomainEvent(
            id, tenantId, providerAccountId, PaymentReviewCaseType.ManualCorrection, amount, openedByUserId, createdAt));
        return reviewCase;
    }

    public static PaymentReviewCase Reconstitute(
        Guid id,
        Guid? tenantId,
        Guid providerAccountId,
        Guid? payableAccountId,
        Guid? checkoutSessionId,
        Guid? targetUserId,
        Guid? targetProductId,
        Guid? targetPriceId,
        Guid? targetProviderCurrencyRouteId,
        Guid? purchaseId,
        Guid? providerTransactionId,
        Guid? resolutionProviderTransactionId,
        Money amount,
        Guid? sourceAccountId,
        string? destinationSnapshot,
        string? reasonCode,
        bool? revokeAccess,
        PaymentReviewCaseType type,
        PaymentReviewCaseStatus status,
        Guid openedByUserId,
        Guid? approvedByUserId,
        string? providerSupportReference,
        string evidenceReference,
        string? resolution,
        DateTime createdAt,
        DateTime? resolvedAt,
        IReadOnlyList<ManualAdjustmentLine>? adjustmentLines = null) =>
        new(
            id, tenantId, providerAccountId, payableAccountId, checkoutSessionId,
            targetUserId, targetProductId, targetPriceId, targetProviderCurrencyRouteId,
            purchaseId, providerTransactionId, resolutionProviderTransactionId, amount,
            sourceAccountId, destinationSnapshot, reasonCode, revokeAccess, type, status,
            openedByUserId, approvedByUserId, providerSupportReference, evidenceReference,
            resolution, createdAt, resolvedAt, adjustmentLines);

    public ErrorOr<Success> Approve(Guid approvedByUserId, DateTime occurredAt) =>
        DecideInternal(approve: true, approvedByUserId, null, occurredAt);

    public ErrorOr<Success> Reject(Guid rejectedByUserId, string? notes, DateTime occurredAt) =>
        DecideInternal(approve: false, rejectedByUserId, notes, occurredAt);

    private ErrorOr<Success> DecideInternal(bool approve, Guid actorUserId, string? notes, DateTime occurredAt)
    {
        if (actorUserId == Guid.Empty)
            return Error.Validation("PaymentReviewCase.Checker", "Approving/rejecting actor id is required.");

        if (Status != PaymentReviewCaseStatus.Open)
            return Error.Conflict("PaymentReviewCase.InvalidTransition",
                $"Payment Review Case cannot be decided from status '{Status}'.");

        if (actorUserId == OpenedByUserId)
            return Error.Forbidden("PaymentReviewCase.MakerCheckerViolation",
                "A Payment Review Case must be decided by a different actor than its maker.");

        if (!string.IsNullOrWhiteSpace(notes) && notes.Trim().Length > 1024)
            return Error.Validation("PaymentReviewCase.Resolution", "Decision notes cannot exceed 1024 characters.");

        ExpectedPreviousStatus = Status;
        Status = approve ? PaymentReviewCaseStatus.Approved : PaymentReviewCaseStatus.Rejected;
        ApprovedByUserId = actorUserId;
        Resolution = approve ? null : NormalizeOptional(notes);

        AddDomainEvent(new PaymentReviewDecidedDomainEvent(Id, Type, Status, actorUserId, occurredAt));
        return Result.Success;
    }

    public ErrorOr<Success> ResolveApplyUnappliedFunds(string resolution, DateTime resolvedAt)
    {
        if (Type != PaymentReviewCaseType.ApplyUnappliedFunds)
            return Error.Conflict("PaymentReviewCase.InvalidType",
                "Only ApplyUnappliedFunds cases can be resolved through application.");

        var validation = ValidateResolutionTransition(resolution);
        if (validation.IsError) return validation.Errors;

        ExpectedPreviousStatus = Status;
        Status = PaymentReviewCaseStatus.Resolved;
        Resolution = resolution.Trim();
        ResolvedAt = resolvedAt;

        AddDomainEvent(new PaymentReviewResolvedDomainEvent(Id, Type, ProviderTransactionId, resolvedAt));
        return Result.Success;
    }

    public ErrorOr<Success> ResolveUnappliedReturn(
        Guid resolutionProviderTransactionId,
        string resolution,
        DateTime resolvedAt)
    {
        if (Type != PaymentReviewCaseType.UnappliedReturn)
            return Error.Conflict("PaymentReviewCase.InvalidType",
                "Only UnappliedReturn cases can be resolved through unapplied funds return.");

        if (resolutionProviderTransactionId == Guid.Empty)
            return Error.Validation("PaymentReviewCase.ResolutionMovement",
                "Outgoing resolution Provider Transaction id is required.");

        var validation = ValidateResolutionTransition(resolution);
        if (validation.IsError) return validation.Errors;

        ExpectedPreviousStatus = Status;
        Status = PaymentReviewCaseStatus.Resolved;
        ResolutionProviderTransactionId = resolutionProviderTransactionId;
        Resolution = resolution.Trim();
        ResolvedAt = resolvedAt;

        AddDomainEvent(new PaymentReviewResolvedDomainEvent(Id, Type, resolutionProviderTransactionId, resolvedAt));
        return Result.Success;
    }

    public ErrorOr<Success> ResolveProviderReversal(
        Guid outgoingProviderTransactionId,
        string resolution,
        DateTime resolvedAt)
    {
        if (Type != PaymentReviewCaseType.ProviderReversal)
            return Error.Conflict("PaymentReviewCase.InvalidType",
                "Only ProviderReversal cases can be resolved as reversals.");

        if (outgoingProviderTransactionId == Guid.Empty)
            return Error.Validation("PaymentReviewCase.ResolutionMovement",
                "Outgoing reversal Provider Transaction id is required.");

        var validation = ValidateResolutionTransition(resolution);
        if (validation.IsError) return validation.Errors;

        ExpectedPreviousStatus = Status;
        Status = PaymentReviewCaseStatus.Resolved;
        ProviderTransactionId = outgoingProviderTransactionId;
        Resolution = resolution.Trim();
        ResolvedAt = resolvedAt;

        AddDomainEvent(new PaymentReviewResolvedDomainEvent(Id, Type, outgoingProviderTransactionId, resolvedAt));
        return Result.Success;
    }

    public ErrorOr<Success> ResolveSettlement(
        Guid? outgoingProviderTransactionId,
        string resolution,
        DateTime resolvedAt)
    {
        if (Type != PaymentReviewCaseType.Settlement)
            return Error.Conflict("PaymentReviewCase.InvalidType",
                "Only Settlement cases can be resolved through settlement confirmation.");

        if (outgoingProviderTransactionId == Guid.Empty)
            return Error.Validation("PaymentReviewCase.ResolutionMovement",
                "Outgoing Provider Transaction id cannot be empty when supplied.");

        var validation = ValidateResolutionTransition(resolution);
        if (validation.IsError) return validation.Errors;

        ExpectedPreviousStatus = Status;
        Status = PaymentReviewCaseStatus.Resolved;
        ProviderTransactionId = outgoingProviderTransactionId;
        Resolution = resolution.Trim();
        ResolvedAt = resolvedAt;

        AddDomainEvent(new PaymentReviewResolvedDomainEvent(Id, Type, outgoingProviderTransactionId, resolvedAt));
        return Result.Success;
    }

    public ErrorOr<Success> ResolveManualCorrection(string resolution, DateTime resolvedAt)
    {
        if (Type != PaymentReviewCaseType.ManualCorrection)
            return Error.Conflict("PaymentReviewCase.InvalidType",
                "Only ManualCorrection cases can be resolved as manual adjustments.");

        var validation = ValidateResolutionTransition(resolution);
        if (validation.IsError) return validation.Errors;

        ExpectedPreviousStatus = Status;
        Status = PaymentReviewCaseStatus.Resolved;
        Resolution = resolution.Trim();
        ResolvedAt = resolvedAt;

        AddDomainEvent(new PaymentReviewResolvedDomainEvent(Id, Type, null, resolvedAt));
        return Result.Success;
    }

    private ErrorOr<Success> ValidateResolutionTransition(string resolution)
    {
        if (Status != PaymentReviewCaseStatus.Approved)
            return Error.Conflict("PaymentReviewCase.NotApproved",
                $"Payment Review Case must be Approved before resolving (current status: '{Status}').");

        if (string.IsNullOrWhiteSpace(resolution) || resolution.Trim().Length > 1024)
            return Error.Validation("PaymentReviewCase.Resolution",
                "Resolution summary is required and must be at most 1024 characters.");

        return Result.Success;
    }

    private static ErrorOr<Success> ValidateOpenCommon(
        Guid id,
        Guid providerAccountId,
        Money amount,
        Guid openedByUserId,
        string? providerSupportReference,
        string evidenceReference)
    {
        if (id == Guid.Empty || providerAccountId == Guid.Empty || openedByUserId == Guid.Empty)
            return Error.Validation("PaymentReviewCase.Identity",
                "Case id, ProviderAccountId, and OpenedByUserId are required.");

        if (amount.Amount <= 0)
            return Error.Validation("PaymentReviewCase.Amount", "Review case amount must be positive.");

        if (string.IsNullOrWhiteSpace(evidenceReference) || evidenceReference.Trim().Length > 512)
            return Error.Validation("PaymentReviewCase.Evidence",
                "EvidenceReference is required and must be at most 512 characters.");

        if (!string.IsNullOrWhiteSpace(providerSupportReference) && providerSupportReference.Trim().Length > 255)
            return Error.Validation("PaymentReviewCase.SupportReference",
                "ProviderSupportReference cannot exceed 255 characters.");

        return Result.Success;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record PaymentReviewOpenedDomainEvent(
    Guid CaseId,
    Guid? TenantId,
    Guid ProviderAccountId,
    PaymentReviewCaseType Type,
    Money Amount,
    Guid OpenedByUserId,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}

public sealed record PaymentReviewDecidedDomainEvent(
    Guid CaseId,
    PaymentReviewCaseType Type,
    PaymentReviewCaseStatus Status,
    Guid DecidedByUserId,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}

public sealed record PaymentReviewResolvedDomainEvent(
    Guid CaseId,
    PaymentReviewCaseType Type,
    Guid? MovementId,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}
