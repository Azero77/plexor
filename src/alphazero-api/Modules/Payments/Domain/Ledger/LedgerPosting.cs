using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Ledger;

public enum LedgerEntryType { Capture, RefundReversal, Settlement, ProviderPayout, DisputeLoss, DisputeWon, UnappliedReceipt, ApplyUnappliedFunds, ReturnUnappliedFunds, ManualAdjustment }
public enum LedgerDirection { Debit, Credit }
public enum LedgerAccountRole { ProviderAsset, PlatformRevenue, ProviderFees, AcademyPayable, Bank, Cash, UnappliedFunds }

public sealed record LedgerLine
{
    internal LedgerLine(Guid Id, Guid AccountId, LedgerAccountRole AccountRole, LedgerDirection Direction, Money Amount, Guid? TenantId = null)
    {
        this.Id = Id;
        this.AccountId = AccountId;
        this.AccountRole = AccountRole;
        this.Direction = Direction;
        this.Amount = Amount;
        this.TenantId = TenantId;
    }

    public static ErrorOr<LedgerLine> Create(Guid id, Guid accountId, LedgerAccountRole role,
        LedgerDirection direction, Money amount, Guid? tenantId = null) =>
        id == Guid.Empty || accountId == Guid.Empty
            ? Error.Validation("LedgerLine.Identity", "Ledger Line and Account ids are required.")
            : new LedgerLine(id, accountId, role, direction, amount, tenantId);

    public Guid Id { get; init; }
    public Guid AccountId { get; init; }
    public LedgerAccountRole AccountRole { get; init; }
    public LedgerDirection Direction { get; init; }
    public Money Amount { get; init; }
    public Guid? TenantId { get; init; }
}

public sealed class LedgerPosting
{
    private LedgerPosting(Guid id, LedgerEntryType type, Guid? tenantId, Guid? providerAccountId,
        Guid? providerTransactionId, Guid? purchaseId, Guid? refundId, Guid? settlementId,
        Guid? disputeId, Guid? paymentReviewCaseId, string? externalObjectId, DateTime? effectiveAt,
        IReadOnlyList<LedgerLine> lines, string? description = null, Guid? createdByUserId = null)
    {
        Id = id;
        Type = type;
        TenantId = tenantId;
        ProviderAccountId = providerAccountId;
        ProviderTransactionId = providerTransactionId;
        PurchaseId = purchaseId;
        RefundId = refundId;
        SettlementId = settlementId;
        DisputeId = disputeId;
        PaymentReviewCaseId = paymentReviewCaseId;
        ExternalObjectId = externalObjectId;
        EffectiveAt = effectiveAt;
        Lines = lines;
        Description = description;
        CreatedByUserId = createdByUserId;
    }

    public Guid Id { get; }
    public LedgerEntryType Type { get; }
    public Guid? TenantId { get; }
    public Guid? ProviderAccountId { get; }
    public Guid? ProviderTransactionId { get; }
    public Guid? PurchaseId { get; }
    public Guid? RefundId { get; }
    public Guid? SettlementId { get; }
    public Guid? DisputeId { get; }
    public Guid? PaymentReviewCaseId { get; }
    public string? ExternalObjectId { get; }
    public DateTime? EffectiveAt { get; }
    public IReadOnlyList<LedgerLine> Lines { get; }
    public string? Description { get; }
    public Guid? CreatedByUserId { get; }
    public string Currency => Lines[0].Amount.Currency;

    public static ErrorOr<LedgerPosting> Create(Guid id, LedgerEntryType type, Guid? tenantId,
        Guid? providerAccountId, Guid? providerTransactionId, Guid? purchaseId, Guid? refundId,
        Guid? settlementId, Guid? disputeId, Guid? paymentReviewCaseId, string? externalObjectId,
        DateTime? effectiveAt, IEnumerable<LedgerLine> lines, string? description = null,
        Guid? createdByUserId = null)
    {
        var materialized = lines.ToArray();
        if (id == Guid.Empty || materialized.Length < 2
            || materialized.Any(line => line.Id == Guid.Empty || line.AccountId == Guid.Empty || line.Amount.Amount <= 0))
            return Error.Validation("LedgerPosting.Lines", "A posting needs an identity and at least two positive lines.");
        if (materialized.Select(line => line.Amount.Currency).Distinct(StringComparer.Ordinal).Count() != 1)
            return Error.Validation("LedgerPosting.Currency", "All Ledger lines must use one currency.");
        var debits = materialized.Where(line => line.Direction == LedgerDirection.Debit).Sum(line => line.Amount.Amount);
        var credits = materialized.Where(line => line.Direction == LedgerDirection.Credit).Sum(line => line.Amount.Amount);
        if (debits != credits)
            return Error.Validation("LedgerPosting.Unbalanced", "Ledger debits and credits must balance exactly.");
        if (materialized.Any(line => line.TenantId is not null && line.TenantId != tenantId))
            return Error.Validation("LedgerPosting.Tenant", "Academy Ledger accounts must match the entry tenant.");
        if (type == LedgerEntryType.UnappliedReceipt && string.IsNullOrWhiteSpace(description))
            return Error.Validation("LedgerPosting.Description", "Unapplied receipt postings require a non-empty description.");
        if (type == LedgerEntryType.ManualAdjustment
            && (createdByUserId is null || createdByUserId == Guid.Empty || string.IsNullOrWhiteSpace(description)))
            return Error.Validation("LedgerPosting.ManualAdjustment", "Manual adjustment postings require CreatedByUserId and Description.");
        if (!ReferencesAreExact(type, providerAccountId, providerTransactionId, purchaseId, refundId,
                settlementId, disputeId, paymentReviewCaseId))
            return Error.Validation("LedgerPosting.ReferenceSet", "Ledger typed references must exactly match the entry type.");
        return new LedgerPosting(id, type, tenantId, providerAccountId, providerTransactionId, purchaseId,
            refundId, settlementId, disputeId, paymentReviewCaseId, externalObjectId,
            effectiveAt is { } ea ? PaymentTimestamps.NormalizeUtc(ea) : null,
            materialized, description, createdByUserId);
    }

    private static bool ReferencesAreExact(LedgerEntryType type, Guid? providerAccountId, Guid? providerTransactionId,
        Guid? purchaseId, Guid? refundId, Guid? settlementId, Guid? disputeId, Guid? paymentReviewCaseId)
    {
        var expected = type switch
        {
            LedgerEntryType.Capture => (true, true, true, false, false, false, false),
            LedgerEntryType.RefundReversal => (true, true, true, true, false, false, false),
            LedgerEntryType.Settlement => (true, false, false, false, true, false, true),
            LedgerEntryType.ProviderPayout => (true, true, false, false, false, false, false),
            LedgerEntryType.DisputeLoss or LedgerEntryType.DisputeWon => (true, true, true, false, false, true, false),
            LedgerEntryType.UnappliedReceipt => (true, true, false, false, false, false, false),
            LedgerEntryType.ApplyUnappliedFunds => (true, true, true, false, false, false, true),
            LedgerEntryType.ReturnUnappliedFunds => (true, true, false, false, false, false, true),
            LedgerEntryType.ManualAdjustment => (true, false, false, false, false, false, true),
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        var actual = (providerAccountId.HasValue, providerTransactionId.HasValue, purchaseId.HasValue,
            refundId.HasValue, settlementId.HasValue, disputeId.HasValue, paymentReviewCaseId.HasValue);
        return expected == actual;
    }
}

public static class LedgerPostingFactory
{
    public static ErrorOr<LedgerPosting> Capture(Guid entryId, Guid tenantId, Guid providerAccountId,
        Guid providerTransactionId, Guid purchaseId, Money gross, Money providerFee, decimal commissionShare,
        Guid providerAssetAccountId, Guid payableAccountId, Guid revenueAccountId, Guid feeAccountId,
        DateTime effectiveAt)
    {
        if (gross.Currency != providerFee.Currency || commissionShare is < 0 or > 1)
            return Error.Validation("LedgerPosting.CaptureInputs", "Capture gross, fee and Commission Share are inconsistent.");
        var commission = Money.Round(gross.Amount * commissionShare, gross.Currency);
        var academy = gross.Amount - commission;
        var lines = new List<LedgerLine>
        {
            new(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
                LedgerDirection.Debit, Money.Create(gross.Amount, gross.Currency).Value, tenantId)
        };
        if (academy > 0)
            lines.Add(new LedgerLine(Guid.CreateVersion7(), payableAccountId, LedgerAccountRole.AcademyPayable,
                LedgerDirection.Credit, Money.Create(academy, gross.Currency).Value, tenantId));
        if (commission > 0)
            lines.Add(new LedgerLine(Guid.CreateVersion7(), revenueAccountId, LedgerAccountRole.PlatformRevenue,
                LedgerDirection.Credit, Money.Create(commission, gross.Currency).Value, tenantId));
        if (providerFee.Amount > 0)
        {
            lines.Add(new LedgerLine(Guid.CreateVersion7(), feeAccountId, LedgerAccountRole.ProviderFees,
                LedgerDirection.Debit, providerFee, tenantId));
            lines.Add(new LedgerLine(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
                LedgerDirection.Credit, providerFee, tenantId));
        }
        return LedgerPosting.Create(entryId, LedgerEntryType.Capture, tenantId, providerAccountId,
            providerTransactionId, purchaseId, null, null, null, null, null, effectiveAt, lines, "Purchase capture");
    }

    public static ErrorOr<LedgerPosting> UnappliedReceipt(Guid entryId, Guid providerAccountId,
        Guid providerTransactionId, Money amount, Guid providerAssetAccountId, Guid unappliedFundsAccountId,
        DateTime effectiveAt, string description, string? externalObjectId = null,
        Money? providerFee = null, Guid? feeAccountId = null)
    {
        if (providerAccountId == Guid.Empty || providerTransactionId == Guid.Empty || amount.Amount <= 0)
            return Error.Validation("LedgerPosting.UnappliedReceiptInputs",
                "Unapplied receipt requires a Provider Account, Provider Transaction, and positive amount.");
        if (string.IsNullOrWhiteSpace(description))
            return Error.Validation("LedgerPosting.Description",
                "Unapplied receipt postings require a non-empty description.");
        if (providerFee is not null && (providerFee.Currency != amount.Currency || providerFee.Amount < 0))
            return Error.Validation("LedgerPosting.UnappliedReceiptInputs",
                "Unapplied receipt fee must match currency and be non-negative.");
        if (providerFee is { Amount: > 0 } && (feeAccountId is null || feeAccountId == Guid.Empty))
            return Error.Validation("LedgerPosting.UnappliedReceiptInputs",
                "Unapplied receipt with a positive fee requires a ProviderFees account.");

        var normalizedAmount = Money.Create(amount.Amount, amount.Currency);
        if (normalizedAmount.IsError) return normalizedAmount.Errors;

        var lines = new List<LedgerLine>
        {
            new(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
                LedgerDirection.Debit, normalizedAmount.Value),
            new(Guid.CreateVersion7(), unappliedFundsAccountId, LedgerAccountRole.UnappliedFunds,
                LedgerDirection.Credit, normalizedAmount.Value)
        };

        if (providerFee is { Amount: > 0 })
        {
            var normalizedFee = Money.Create(providerFee.Amount, providerFee.Currency);
            if (normalizedFee.IsError) return normalizedFee.Errors;

            lines.Add(new LedgerLine(Guid.CreateVersion7(), feeAccountId!.Value, LedgerAccountRole.ProviderFees,
                LedgerDirection.Debit, normalizedFee.Value));
            lines.Add(new LedgerLine(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
                LedgerDirection.Credit, normalizedFee.Value));
        }

        return LedgerPosting.Create(entryId, LedgerEntryType.UnappliedReceipt, null, providerAccountId,
            providerTransactionId, null, null, null, null, null, externalObjectId, effectiveAt, lines,
            description.Trim());
    }

    public static ErrorOr<LedgerPosting> ApplyUnappliedFunds(Guid entryId, Guid tenantId, Guid providerAccountId,
        Guid providerTransactionId, Guid purchaseId, Guid paymentReviewCaseId, Money expectedAmount,
        decimal commissionShare, Guid unappliedFundsAccountId, Guid payableAccountId, Guid revenueAccountId,
        DateTime effectiveAt, string? description = null)
    {
        if (tenantId == Guid.Empty || providerAccountId == Guid.Empty || providerTransactionId == Guid.Empty
            || purchaseId == Guid.Empty || paymentReviewCaseId == Guid.Empty || expectedAmount.Amount <= 0
            || commissionShare is < 0 or > 1)
            return Error.Validation("LedgerPosting.ApplyUnappliedInputs",
                "Apply unapplied funds requires valid identities, positive amount, and Commission Share in [0, 1].");

        var normalizedExpected = Money.Create(expectedAmount.Amount, expectedAmount.Currency);
        if (normalizedExpected.IsError) return normalizedExpected.Errors;

        var commission = Money.Round(normalizedExpected.Value.Amount * commissionShare, normalizedExpected.Value.Currency);
        var academy = normalizedExpected.Value.Amount - commission;

        var lines = new List<LedgerLine>
        {
            new(Guid.CreateVersion7(), unappliedFundsAccountId, LedgerAccountRole.UnappliedFunds,
                LedgerDirection.Debit, normalizedExpected.Value, tenantId)
        };
        if (academy > 0)
            lines.Add(new LedgerLine(Guid.CreateVersion7(), payableAccountId, LedgerAccountRole.AcademyPayable,
                LedgerDirection.Credit, Money.Create(academy, normalizedExpected.Value.Currency).Value, tenantId));
        if (commission > 0)
            lines.Add(new LedgerLine(Guid.CreateVersion7(), revenueAccountId, LedgerAccountRole.PlatformRevenue,
                LedgerDirection.Credit, Money.Create(commission, normalizedExpected.Value.Currency).Value, tenantId));

        return LedgerPosting.Create(entryId, LedgerEntryType.ApplyUnappliedFunds, tenantId, providerAccountId,
            providerTransactionId, purchaseId, null, null, null, paymentReviewCaseId, null, effectiveAt, lines,
            string.IsNullOrWhiteSpace(description) ? "Apply unapplied funds" : description.Trim());
    }

    public static ErrorOr<LedgerPosting> ReturnUnappliedFunds(Guid entryId, Guid providerAccountId,
        Guid providerTransactionId, Guid paymentReviewCaseId, Money amount, Guid unappliedFundsAccountId,
        Guid providerAssetAccountId, DateTime effectiveAt, string? description = null)
    {
        if (providerAccountId == Guid.Empty || providerTransactionId == Guid.Empty
            || paymentReviewCaseId == Guid.Empty || amount.Amount <= 0)
            return Error.Validation("LedgerPosting.ReturnUnappliedInputs",
                "Return unapplied funds requires valid identities and a positive amount.");

        var normalizedAmount = Money.Create(amount.Amount, amount.Currency);
        if (normalizedAmount.IsError) return normalizedAmount.Errors;

        LedgerLine[] lines =
        [
            new(Guid.CreateVersion7(), unappliedFundsAccountId, LedgerAccountRole.UnappliedFunds,
                LedgerDirection.Debit, normalizedAmount.Value),
            new(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
                LedgerDirection.Credit, normalizedAmount.Value)
        ];

        return LedgerPosting.Create(entryId, LedgerEntryType.ReturnUnappliedFunds, null, providerAccountId,
            providerTransactionId, null, null, null, null, paymentReviewCaseId, null, effectiveAt, lines,
            string.IsNullOrWhiteSpace(description) ? "Return unapplied funds" : description.Trim());
    }

    public static ErrorOr<LedgerPosting> RefundReversal(Guid entryId, Guid tenantId, Guid providerAccountId,
        Guid providerTransactionId, Guid purchaseId, Guid refundId, Money grossRefund, Money providerFeeRefunded,
        decimal commissionShare, Guid providerAssetAccountId, Guid payableAccountId, Guid revenueAccountId,
        Guid feeAccountId, DateTime effectiveAt, string? description = null)
    {
        if (tenantId == Guid.Empty || providerAccountId == Guid.Empty || providerTransactionId == Guid.Empty
            || purchaseId == Guid.Empty || refundId == Guid.Empty || grossRefund.Amount <= 0
            || providerFeeRefunded.Amount < 0 || grossRefund.Currency != providerFeeRefunded.Currency
            || commissionShare is < 0 or > 1)
            return Error.Validation("LedgerPosting.RefundReversalInputs",
                "Refund reversal inputs, currency, and Commission Share are inconsistent.");

        var normalizedGross = Money.Create(grossRefund.Amount, grossRefund.Currency);
        if (normalizedGross.IsError) return normalizedGross.Errors;
        var normalizedFee = Money.Create(providerFeeRefunded.Amount, providerFeeRefunded.Currency, allowZero: true);
        if (normalizedFee.IsError) return normalizedFee.Errors;

        var commission = Money.Round(normalizedGross.Value.Amount * commissionShare, normalizedGross.Value.Currency);
        var academy = normalizedGross.Value.Amount - commission;

        var lines = new List<LedgerLine>();
        if (academy > 0)
            lines.Add(new LedgerLine(Guid.CreateVersion7(), payableAccountId, LedgerAccountRole.AcademyPayable,
                LedgerDirection.Debit, Money.Create(academy, normalizedGross.Value.Currency).Value, tenantId));
        if (commission > 0)
            lines.Add(new LedgerLine(Guid.CreateVersion7(), revenueAccountId, LedgerAccountRole.PlatformRevenue,
                LedgerDirection.Debit, Money.Create(commission, normalizedGross.Value.Currency).Value, tenantId));

        lines.Add(new LedgerLine(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
            LedgerDirection.Credit, normalizedGross.Value, tenantId));

        if (normalizedFee.Value.Amount > 0)
        {
            lines.Add(new LedgerLine(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
                LedgerDirection.Debit, normalizedFee.Value, tenantId));
            lines.Add(new LedgerLine(Guid.CreateVersion7(), feeAccountId, LedgerAccountRole.ProviderFees,
                LedgerDirection.Credit, normalizedFee.Value, tenantId));
        }

        return LedgerPosting.Create(entryId, LedgerEntryType.RefundReversal, tenantId, providerAccountId,
            providerTransactionId, purchaseId, refundId, null, null, null, null, effectiveAt, lines,
            string.IsNullOrWhiteSpace(description) ? "Refund reversal" : description.Trim());
    }

    public static ErrorOr<LedgerPosting> DisputeLoss(Guid entryId, Guid tenantId, Guid providerAccountId,
        Guid providerTransactionId, Guid purchaseId, Guid disputeId, Money disputeAmount, Money providerDisputeFee,
        decimal commissionShare, Guid providerAssetAccountId, Guid payableAccountId, Guid revenueAccountId,
        Guid feeAccountId, DateTime effectiveAt, string? description = null)
    {
        if (tenantId == Guid.Empty || providerAccountId == Guid.Empty || providerTransactionId == Guid.Empty
            || purchaseId == Guid.Empty || disputeId == Guid.Empty || disputeAmount.Amount <= 0
            || providerDisputeFee.Amount < 0 || disputeAmount.Currency != providerDisputeFee.Currency
            || commissionShare is < 0 or > 1
            || (providerDisputeFee.Amount > 0 && feeAccountId == Guid.Empty))
        {
            return Error.Validation("LedgerPosting.DisputeLossInputs",
                "Dispute loss inputs, currency, and Commission Share are inconsistent.");
        }

        var normalizedAmount = Money.Create(disputeAmount.Amount, disputeAmount.Currency);
        if (normalizedAmount.IsError) return normalizedAmount.Errors;
        var normalizedFee = Money.Create(providerDisputeFee.Amount, providerDisputeFee.Currency, allowZero: true);
        if (normalizedFee.IsError) return normalizedFee.Errors;

        var commission = Money.Round(normalizedAmount.Value.Amount * commissionShare, normalizedAmount.Value.Currency);
        var academy = normalizedAmount.Value.Amount - commission;

        var lines = new List<LedgerLine>();
        if (academy > 0)
            lines.Add(new LedgerLine(Guid.CreateVersion7(), payableAccountId, LedgerAccountRole.AcademyPayable,
                LedgerDirection.Debit, Money.Create(academy, normalizedAmount.Value.Currency).Value, tenantId));
        if (commission > 0)
            lines.Add(new LedgerLine(Guid.CreateVersion7(), revenueAccountId, LedgerAccountRole.PlatformRevenue,
                LedgerDirection.Debit, Money.Create(commission, normalizedAmount.Value.Currency).Value, tenantId));

        lines.Add(new LedgerLine(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
            LedgerDirection.Credit, normalizedAmount.Value, tenantId));

        if (normalizedFee.Value.Amount > 0)
        {
            lines.Add(new LedgerLine(Guid.CreateVersion7(), feeAccountId, LedgerAccountRole.ProviderFees,
                LedgerDirection.Debit, normalizedFee.Value, tenantId));
            lines.Add(new LedgerLine(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
                LedgerDirection.Credit, normalizedFee.Value, tenantId));
        }

        return LedgerPosting.Create(entryId, LedgerEntryType.DisputeLoss, tenantId, providerAccountId,
            providerTransactionId, purchaseId, null, null, disputeId, null, null, effectiveAt, lines,
            string.IsNullOrWhiteSpace(description) ? "Dispute loss" : description.Trim());
    }

    public static ErrorOr<LedgerPosting> DisputeWon(Guid entryId, Guid tenantId, Guid providerAccountId,
        Guid providerTransactionId, Guid purchaseId, Guid disputeId, Money reinstatedAmount, Money providerFeeRefunded,
        decimal commissionShare, Guid providerAssetAccountId, Guid payableAccountId, Guid revenueAccountId,
        Guid feeAccountId, DateTime effectiveAt, string? description = null)
    {
        if (tenantId == Guid.Empty || providerAccountId == Guid.Empty || providerTransactionId == Guid.Empty
            || purchaseId == Guid.Empty || disputeId == Guid.Empty || reinstatedAmount.Amount <= 0
            || providerFeeRefunded.Amount < 0 || reinstatedAmount.Currency != providerFeeRefunded.Currency
            || commissionShare is < 0 or > 1
            || (providerFeeRefunded.Amount > 0 && feeAccountId == Guid.Empty))
        {
            return Error.Validation("LedgerPosting.DisputeWonInputs",
                "Dispute won inputs, currency, and Commission Share are inconsistent.");
        }

        var normalizedAmount = Money.Create(reinstatedAmount.Amount, reinstatedAmount.Currency);
        if (normalizedAmount.IsError) return normalizedAmount.Errors;
        var normalizedFee = Money.Create(providerFeeRefunded.Amount, providerFeeRefunded.Currency, allowZero: true);
        if (normalizedFee.IsError) return normalizedFee.Errors;

        var commission = Money.Round(normalizedAmount.Value.Amount * commissionShare, normalizedAmount.Value.Currency);
        var academy = normalizedAmount.Value.Amount - commission;

        var lines = new List<LedgerLine>
        {
            new(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
                LedgerDirection.Debit, normalizedAmount.Value, tenantId)
        };
        if (academy > 0)
            lines.Add(new LedgerLine(Guid.CreateVersion7(), payableAccountId, LedgerAccountRole.AcademyPayable,
                LedgerDirection.Credit, Money.Create(academy, normalizedAmount.Value.Currency).Value, tenantId));
        if (commission > 0)
            lines.Add(new LedgerLine(Guid.CreateVersion7(), revenueAccountId, LedgerAccountRole.PlatformRevenue,
                LedgerDirection.Credit, Money.Create(commission, normalizedAmount.Value.Currency).Value, tenantId));

        if (normalizedFee.Value.Amount > 0)
        {
            lines.Add(new LedgerLine(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
                LedgerDirection.Debit, normalizedFee.Value, tenantId));
            lines.Add(new LedgerLine(Guid.CreateVersion7(), feeAccountId, LedgerAccountRole.ProviderFees,
                LedgerDirection.Credit, normalizedFee.Value, tenantId));
        }

        return LedgerPosting.Create(entryId, LedgerEntryType.DisputeWon, tenantId, providerAccountId,
            providerTransactionId, purchaseId, null, null, disputeId, null, null, effectiveAt, lines,
            string.IsNullOrWhiteSpace(description) ? "Dispute won" : description.Trim());
    }

    public static ErrorOr<LedgerPosting> ProviderPayout(Guid entryId, Guid providerAccountId,
        Guid providerTransactionId, Money payoutAmount, Money providerFee, Guid bankAccountId,
        Guid providerAssetAccountId, Guid feeAccountId, DateTime effectiveAt, string? description = null)
    {
        if (entryId == Guid.Empty || providerAccountId == Guid.Empty || providerTransactionId == Guid.Empty
            || bankAccountId == Guid.Empty || providerAssetAccountId == Guid.Empty
            || payoutAmount.Amount <= 0 || providerFee.Amount < 0 || payoutAmount.Currency != providerFee.Currency
            || (providerFee.Amount > 0 && feeAccountId == Guid.Empty))
        {
            return Error.Validation("LedgerPosting.ProviderPayoutInputs",
                "Provider payout requires valid accounts, positive amount, and matching currency.");
        }

        var normalizedAmount = Money.Create(payoutAmount.Amount, payoutAmount.Currency);
        if (normalizedAmount.IsError) return normalizedAmount.Errors;
        var normalizedFee = Money.Create(providerFee.Amount, providerFee.Currency, allowZero: true);
        if (normalizedFee.IsError) return normalizedFee.Errors;

        var lines = new List<LedgerLine>
        {
            new(Guid.CreateVersion7(), bankAccountId, LedgerAccountRole.Bank,
                LedgerDirection.Debit, normalizedAmount.Value),
            new(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
                LedgerDirection.Credit, normalizedAmount.Value)
        };

        if (normalizedFee.Value.Amount > 0)
        {
            lines.Add(new LedgerLine(Guid.CreateVersion7(), feeAccountId, LedgerAccountRole.ProviderFees,
                LedgerDirection.Debit, normalizedFee.Value));
            lines.Add(new LedgerLine(Guid.CreateVersion7(), providerAssetAccountId, LedgerAccountRole.ProviderAsset,
                LedgerDirection.Credit, normalizedFee.Value));
        }

        return LedgerPosting.Create(entryId, LedgerEntryType.ProviderPayout, null, providerAccountId,
            providerTransactionId, null, null, null, null, null, null, effectiveAt, lines,
            string.IsNullOrWhiteSpace(description) ? "Provider payout" : description.Trim());
    }

    public static ErrorOr<LedgerPosting> Settlement(Guid entryId, Guid tenantId, Guid providerAccountId,
        Guid settlementId, Guid paymentReviewCaseId, Money amount, Guid payableAccountId,
        Guid sourceAccountId, LedgerAccountRole sourceAccountRole, string? description = null)
    {
        if (entryId == Guid.Empty || tenantId == Guid.Empty || providerAccountId == Guid.Empty
            || settlementId == Guid.Empty || paymentReviewCaseId == Guid.Empty
            || payableAccountId == Guid.Empty || sourceAccountId == Guid.Empty || amount.Amount <= 0)
        {
            return Error.Validation("LedgerPosting.SettlementInputs",
                "Settlement posting requires valid identities and a positive amount.");
        }

        if (sourceAccountRole is not (LedgerAccountRole.ProviderAsset or LedgerAccountRole.Bank or LedgerAccountRole.Cash))
        {
            return Error.Validation("LedgerPosting.SettlementSourceRole",
                $"Source account role '{sourceAccountRole}' is not valid for a Settlement posting.");
        }

        var normalizedAmount = Money.Create(amount.Amount, amount.Currency);
        if (normalizedAmount.IsError) return normalizedAmount.Errors;

        LedgerLine[] lines =
        [
            new(Guid.CreateVersion7(), payableAccountId, LedgerAccountRole.AcademyPayable,
                LedgerDirection.Debit, normalizedAmount.Value, tenantId),
            new(Guid.CreateVersion7(), sourceAccountId, sourceAccountRole,
                LedgerDirection.Credit, normalizedAmount.Value, tenantId)
        ];

        // EffectiveAt must be NULL for Settlement per guard_ledger_entry_reference().
        return LedgerPosting.Create(entryId, LedgerEntryType.Settlement, tenantId, providerAccountId,
            null, null, null, settlementId, null, paymentReviewCaseId, null, null, lines,
            string.IsNullOrWhiteSpace(description) ? "Academy settlement" : description.Trim());
    }

    public static ErrorOr<LedgerPosting> ManualAdjustment(Guid entryId, Guid tenantId, Guid providerAccountId,
        Guid paymentReviewCaseId, Guid createdByUserId, string description, IEnumerable<LedgerLine> lines)
    {
        if (tenantId == Guid.Empty || providerAccountId == Guid.Empty || paymentReviewCaseId == Guid.Empty)
        {
            return Error.Validation("LedgerPosting.ManualAdjustmentInputs",
                "Manual adjustment requires TenantId, ProviderAccountId, and PaymentReviewCaseId.");
        }

        return LedgerPosting.Create(entryId, LedgerEntryType.ManualAdjustment, tenantId, providerAccountId,
            null, null, null, null, null, paymentReviewCaseId, null, null, lines,
            string.IsNullOrWhiteSpace(description) ? string.Empty : description.Trim(),
            createdByUserId);
    }
}
