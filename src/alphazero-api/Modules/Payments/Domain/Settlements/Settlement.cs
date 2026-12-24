using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Settlements;

public sealed class Settlement : Entity
{
    private Settlement() { }

    private Settlement(
        Guid id,
        Guid tenantId,
        Guid providerAccountId,
        Guid paymentReviewCaseId,
        Guid payableAccountId,
        Guid sourceAccountId,
        Guid? providerTransactionId,
        Money amount,
        Guid recordedByUserId,
        Guid approvedByUserId,
        DateTime recordedAt,
        string externalReference,
        string destinationSnapshot,
        string evidenceReference,
        string? notes) : base(id)
    {
        TenantId = tenantId;
        ProviderAccountId = providerAccountId;
        PaymentReviewCaseId = paymentReviewCaseId;
        PayableAccountId = payableAccountId;
        SourceAccountId = sourceAccountId;
        ProviderTransactionId = providerTransactionId;
        Amount = amount;
        RecordedByUserId = recordedByUserId;
        ApprovedByUserId = approvedByUserId;
        RecordedAt = recordedAt;
        ExternalReference = externalReference;
        DestinationSnapshot = destinationSnapshot;
        EvidenceReference = evidenceReference;
        Notes = notes;
    }

    public Guid TenantId { get; private set; }
    public Guid ProviderAccountId { get; private set; }
    public Guid PaymentReviewCaseId { get; private set; }
    public Guid PayableAccountId { get; private set; }
    public Guid SourceAccountId { get; private set; }
    public Guid? ProviderTransactionId { get; private set; }
    public Money Amount { get; private set; } = null!;
    public Guid RecordedByUserId { get; private set; }
    public Guid ApprovedByUserId { get; private set; }
    public DateTime RecordedAt { get; private set; }
    public string ExternalReference { get; private set; } = null!;
    public string DestinationSnapshot { get; private set; } = null!;
    public string EvidenceReference { get; private set; } = null!;
    public string? Notes { get; private set; }

    public static ErrorOr<Settlement> Create(
        Guid id,
        Guid tenantId,
        Guid providerAccountId,
        Guid paymentReviewCaseId,
        Guid payableAccountId,
        Guid sourceAccountId,
        LedgerAccountRole sourceAccountRole,
        Guid? providerTransactionId,
        Money amount,
        Guid recordedByUserId,
        Guid approvedByUserId,
        DateTime recordedAt,
        string externalReference,
        string destinationSnapshot,
        string evidenceReference,
        string? notes)
    {
        if (id == Guid.Empty || tenantId == Guid.Empty || providerAccountId == Guid.Empty
            || paymentReviewCaseId == Guid.Empty || payableAccountId == Guid.Empty
            || sourceAccountId == Guid.Empty || recordedByUserId == Guid.Empty || approvedByUserId == Guid.Empty)
        {
            return Error.Validation("Settlement.Identity", "All Settlement identity fields are required.");
        }

        if (amount.Amount <= 0m)
            return Error.Validation("Settlement.Amount", "Settlement amount must be positive.");

        if (recordedByUserId == approvedByUserId)
        {
            return Error.Forbidden(
                "Settlement.MakerCheckerViolation",
                "RecordedByUserId must differ from ApprovedByUserId.");
        }

        if (sourceAccountRole == LedgerAccountRole.ProviderAsset)
        {
            if (providerTransactionId is null || providerTransactionId == Guid.Empty)
            {
                return Error.Validation(
                    "Settlement.ProviderTransactionRequired",
                    "ProviderAsset settlements require a confirmed outgoing ProviderTransactionId.");
            }
        }
        else if (sourceAccountRole is LedgerAccountRole.Bank or LedgerAccountRole.Cash)
        {
            if (providerTransactionId.HasValue)
            {
                return Error.Validation(
                    "Settlement.ProviderTransactionForbidden",
                    "Bank and Cash settlements must not specify a ProviderTransactionId.");
            }
        }
        else
        {
            return Error.Validation(
                "Settlement.InvalidSourceAccount",
                $"Source account role '{sourceAccountRole}' is not valid for a Settlement.");
        }

        if (string.IsNullOrWhiteSpace(externalReference) || externalReference.Trim().Length > 255)
        {
            return Error.Validation(
                "Settlement.ExternalReference",
                "ExternalReference is required and must be at most 255 characters.");
        }

        if (string.IsNullOrWhiteSpace(destinationSnapshot))
        {
            return Error.Validation(
                "Settlement.DestinationSnapshot",
                "DestinationSnapshot is required.");
        }

        if (string.IsNullOrWhiteSpace(evidenceReference) || evidenceReference.Trim().Length > 512)
        {
            return Error.Validation(
                "Settlement.EvidenceReference",
                "EvidenceReference is required and must be at most 512 characters.");
        }

        if (!string.IsNullOrWhiteSpace(notes) && notes.Trim().Length > 512)
        {
            return Error.Validation(
                "Settlement.Notes",
                "Notes cannot exceed 512 characters.");
        }

        return new Settlement(
            id,
            tenantId,
            providerAccountId,
            paymentReviewCaseId,
            payableAccountId,
            sourceAccountId,
            providerTransactionId,
            amount,
            recordedByUserId,
            approvedByUserId,
            PaymentTimestamps.NormalizeUtc(recordedAt),
            externalReference.Trim(),
            destinationSnapshot.Trim(),
            evidenceReference.Trim(),
            string.IsNullOrWhiteSpace(notes) ? null : notes.Trim());
    }

    public static Settlement Reconstitute(
        Guid id,
        Guid tenantId,
        Guid providerAccountId,
        Guid paymentReviewCaseId,
        Guid payableAccountId,
        Guid sourceAccountId,
        Guid? providerTransactionId,
        Money amount,
        Guid recordedByUserId,
        Guid approvedByUserId,
        DateTime recordedAt,
        string externalReference,
        string destinationSnapshot,
        string evidenceReference,
        string? notes) =>
        new(
            id, tenantId, providerAccountId, paymentReviewCaseId, payableAccountId,
            sourceAccountId, providerTransactionId, amount, recordedByUserId, approvedByUserId,
            recordedAt, externalReference, destinationSnapshot, evidenceReference, notes);
}
