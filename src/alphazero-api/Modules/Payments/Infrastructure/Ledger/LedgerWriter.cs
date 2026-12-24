namespace AlphaZero.Modules.Payments.Infrastructure.Ledger;

using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Ledger;
using AlphaZero.Modules.Payments.Application.Observability;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

public sealed class LedgerWriter(AppDbContext context) : ILedgerWriter
{
    public async Task<Guid> PostAsync(LedgerPosting posting, CancellationToken cancellationToken)
    {
        var description = posting.Description ?? posting.Type switch
        {
            LedgerEntryType.Capture => "Purchase capture",
            LedgerEntryType.RefundReversal => "Refund reversal",
            LedgerEntryType.Settlement => "Settlement",
            LedgerEntryType.ProviderPayout => "Provider payout",
            LedgerEntryType.DisputeLoss => "Dispute loss",
            LedgerEntryType.DisputeWon => "Dispute won",
            LedgerEntryType.UnappliedReceipt => "Unapplied receipt",
            LedgerEntryType.ApplyUnappliedFunds => "Apply unapplied funds",
            LedgerEntryType.ReturnUnappliedFunds => "Return unapplied funds",
            LedgerEntryType.ManualAdjustment => "Manual adjustment",
            _ => $"{posting.Type} ledger entry"
        };

        var payload = JsonSerializer.Serialize(new
        {
            entry = new
            {
                id = posting.Id,
                effectiveAt = posting.EffectiveAt is { } ea ? PaymentTimestamps.NormalizeUtc(ea) : (DateTime?)null,
                type = posting.Type.ToString(),
                tenantId = posting.TenantId,
                providerAccountId = posting.ProviderAccountId,
                providerTransactionId = posting.ProviderTransactionId,
                purchaseId = posting.PurchaseId,
                refundId = posting.RefundId,
                settlementId = posting.SettlementId,
                disputeId = posting.DisputeId,
                paymentReviewCaseId = posting.PaymentReviewCaseId,
                externalObjectId = posting.ExternalObjectId,
                createdByUserId = posting.CreatedByUserId,
                description
            },
            lines = posting.Lines.Select(line => new
            {
                id = line.Id,
                accountId = line.AccountId,
                direction = line.Direction.ToString(),
                amount = line.Amount.Amount,
                currency = line.Amount.Currency,
                tenantId = line.TenantId
            })
        });

        try
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $@"SELECT ""Payments"".post_ledger_entry({payload}::jsonb)", cancellationToken);
        }
        catch (PostgresException pgEx)
        {
            if (pgEx.SqlState is "55P03" or "40P01" or "40001")
                PaymentsTelemetry.LedgerLockWaits.Add(1, new KeyValuePair<string, object?>("sqlstate", pgEx.SqlState));
            else if (pgEx.SqlState is "P0001" or "23514")
                PaymentsTelemetry.LedgerTriggerFailures.Add(1, new KeyValuePair<string, object?>("sqlstate", pgEx.SqlState));
            throw;
        }

        return posting.Id;
    }
}
