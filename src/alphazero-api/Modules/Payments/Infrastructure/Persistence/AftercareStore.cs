using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

public sealed class AftercareStore(AppDbContext context) : IAftercareStore
{
    public async Task<PurchaseProviderSnapshot?> GetStudentPurchaseWithProviderAsync(
        Guid tenantId,
        Guid userId,
        Guid purchaseId,
        CancellationToken cancellationToken)
    {
        var row = await (
            from p in context.Purchases.AsNoTracking()
            join a in context.ProviderAccounts.AsNoTracking() on p.ProviderAccountId equals a.Id
            where p.Id == purchaseId && p.TenantId == tenantId && p.UserId == userId
            select new { Purchase = p, a.ProviderName })
            .SingleOrDefaultAsync(cancellationToken);

        return row is null ? null : new PurchaseProviderSnapshot(PaymentsPersistenceHelpers.ToDomain(row.Purchase), row.ProviderName);
    }

    public async Task<Purchase?> LockPurchaseAsync(Guid purchaseId, CancellationToken cancellationToken)
    {
        var row = await context.Purchases
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""Purchases"" WHERE ""Id"" = {purchaseId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public async Task UpdatePurchaseAsync(Purchase purchase, CancellationToken cancellationToken)
    {
        if (purchase.ExpectedPreviousStatus is not { } expectedPrev)
            return;

        var expectedStatus = expectedPrev.ToString();
        var nextStatus = purchase.Status.ToString();
        var refundedAt = purchase.RefundedAt is { } ra ? PaymentTimestamps.NormalizeUtc(ra) : (DateTime?)null;

        var affected = await context.Purchases
            .Where(p => p.Id == purchase.Id && p.Status == expectedStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(p => p.Status, nextStatus)
                .SetProperty(p => p.RefundedAt, refundedAt),
                cancellationToken);

        if (affected != 1)
        {
            throw new InvalidOperationException(
                $"Purchase {purchase.Id} transition from '{expectedStatus}' to '{nextStatus}' affected {affected} rows.");
        }
    }

    public async Task<RefundabilitySnapshot> GetRefundabilitySnapshotAsync(
        Guid purchaseId,
        Guid? excludeRefundId,
        CancellationToken cancellationToken)
    {
        var pendingAndSucceeded = await context.Refunds.AsNoTracking()
            .Where(r => r.PurchaseId == purchaseId && (r.Status == "Pending" || r.Status == "Succeeded"))
            .SumAsync(r => (decimal?)r.Amount, cancellationToken) ?? 0m;

        var succeededExcludingCurrent = await context.Refunds.AsNoTracking()
            .Where(r => r.PurchaseId == purchaseId
                && r.Status == "Succeeded"
                && (excludeRefundId == null || r.Id != excludeRefundId.Value))
            .SumAsync(r => (decimal?)r.Amount, cancellationToken) ?? 0m;

        var disputeExposure = await context.Disputes.AsNoTracking()
            .Where(d => d.PurchaseId == purchaseId
                && (d.Status == "Open" || d.Status == "Lost")
                && context.LedgerEntries.Any(le => le.DisputeId == d.Id && le.Type == "DisputeLoss")
                && !context.LedgerEntries.Any(le => le.DisputeId == d.Id && le.Type == "DisputeWon"))
            .SumAsync(d => (decimal?)d.Amount, cancellationToken) ?? 0m;

        var lostDisputeWithdrawnTotal = await context.Disputes.AsNoTracking()
            .Where(d => d.PurchaseId == purchaseId
                && d.Status == "Lost"
                && context.LedgerEntries.Any(le => le.DisputeId == d.Id && le.Type == "DisputeLoss")
                && !context.LedgerEntries.Any(le => le.DisputeId == d.Id && le.Type == "DisputeWon"))
            .SumAsync(d => (decimal?)d.Amount, cancellationToken) ?? 0m;

        return new RefundabilitySnapshot(
            pendingAndSucceeded,
            disputeExposure,
            succeededExcludingCurrent,
            lostDisputeWithdrawnTotal);
    }

    public async Task<int?> GetAcademyRefundWindowDaysAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var days = await context.AcademyPaymentSettings.AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .Select(s => s.RefundWindowDays)
            .SingleOrDefaultAsync(cancellationToken);

        return days;
    }

    public Task<bool> HasOpenDisputeAsync(Guid purchaseId, CancellationToken cancellationToken) =>
        context.Disputes.AsNoTracking()
            .AnyAsync(d => d.PurchaseId == purchaseId && d.Status == "Open", cancellationToken);

    public Task<bool> HasOpenRefundRequestAsync(Guid purchaseId, CancellationToken cancellationToken) =>
        context.RefundRequests.AsNoTracking()
            .AnyAsync(r => r.PurchaseId == purchaseId && r.Status == "Requested", cancellationToken);

    public Task<bool> HasPendingRefundAsync(Guid purchaseId, CancellationToken cancellationToken) =>
        context.Refunds.AsNoTracking()
            .AnyAsync(r => r.PurchaseId == purchaseId && r.Status == "Pending", cancellationToken);

    public async Task<RefundRequest?> LockRefundRequestAsync(Guid refundRequestId, CancellationToken cancellationToken)
    {
        var row = await context.RefundRequests
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""RefundRequests"" WHERE ""Id"" = {refundRequestId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task AddRefundRequestAsync(RefundRequest refundRequest, CancellationToken cancellationToken) =>
        await context.RefundRequests.AddAsync(new RefundRequestDataModel
        {
            Id = refundRequest.Id,
            PurchaseId = refundRequest.PurchaseId,
            TenantId = refundRequest.TenantId,
            RequestedByUserId = refundRequest.RequestedByUserId,
            Reason = refundRequest.Reason,
            Status = refundRequest.Status.ToString(),
            ApprovedAmount = refundRequest.ApprovedAmount,
            Currency = refundRequest.Currency,
            DecidedByUserId = refundRequest.DecidedByUserId,
            DecidedAt = refundRequest.DecidedAt is { } da ? PaymentTimestamps.NormalizeUtc(da) : null,
            DecisionNotes = refundRequest.DecisionNotes,
            RefundId = refundRequest.RefundId,
            CreatedAt = PaymentTimestamps.NormalizeUtc(refundRequest.CreatedAt)
        }, cancellationToken);

    public async Task UpdateRefundRequestAsync(RefundRequest refundRequest, CancellationToken cancellationToken)
    {
        if (refundRequest.ExpectedPreviousStatus is not { } expectedPrev)
            return;

        var expectedStatus = expectedPrev.ToString();
        var nextStatus = refundRequest.Status.ToString();
        var decidedAt = refundRequest.DecidedAt is { } da ? PaymentTimestamps.NormalizeUtc(da) : (DateTime?)null;

        var affected = await context.RefundRequests
            .Where(r => r.Id == refundRequest.Id && r.Status == expectedStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.Status, nextStatus)
                .SetProperty(r => r.ApprovedAmount, refundRequest.ApprovedAmount)
                .SetProperty(r => r.DecidedByUserId, refundRequest.DecidedByUserId)
                .SetProperty(r => r.DecidedAt, decidedAt)
                .SetProperty(r => r.DecisionNotes, refundRequest.DecisionNotes)
                .SetProperty(r => r.RefundId, refundRequest.RefundId),
                cancellationToken);

        if (affected != 1)
        {
            throw new InvalidOperationException(
                $"RefundRequest {refundRequest.Id} transition from '{expectedStatus}' to '{nextStatus}' affected {affected} rows.");
        }
    }

    public async Task<IReadOnlyList<RefundRequestItem>> ListStudentPurchaseRefundRequestsAsync(
        Guid tenantId,
        Guid userId,
        Guid purchaseId,
        CancellationToken cancellationToken)
    {
        var rows = await context.RefundRequests.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.PurchaseId == purchaseId && r.RequestedByUserId == userId)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(cancellationToken);

        return rows.Select(ToItem).ToArray();
    }

    public async Task<IReadOnlyList<RefundRequestItem>> ListStudentRefundRequestsAsync(
        Guid tenantId,
        Guid userId,
        string? status,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = context.RefundRequests.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.RequestedByUserId == userId);

        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalizedStatus = status.Trim();
            query = query.Where(r => r.Status == normalizedStatus);
        }

        var rows = await query
            .OrderByDescending(r => r.CreatedAt)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return rows.Select(ToItem).ToArray();
    }

    public async Task<IReadOnlyList<RefundRequestItem>> ListPlatformRefundRequestsAsync(
        Guid? tenantId,
        Guid? purchaseId,
        string? status,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = context.RefundRequests.AsNoTracking().AsQueryable();

        if (tenantId is { } tid && tid != Guid.Empty)
            query = query.Where(r => r.TenantId == tid);

        if (purchaseId is { } pid && pid != Guid.Empty)
            query = query.Where(r => r.PurchaseId == pid);

        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalizedStatus = status.Trim();
            query = query.Where(r => r.Status == normalizedStatus);
        }

        var rows = await query
            .OrderByDescending(r => r.CreatedAt)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return rows.Select(ToItem).ToArray();
    }

    public async Task<Refund?> GetRefundByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken)
    {
        var row = await context.Refunds.AsNoTracking()
            .SingleOrDefaultAsync(r => r.PaymentReviewCaseId == reviewCaseId, cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<Refund?> LockRefundByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken)
    {
        var row = await context.Refunds
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""Refunds"" WHERE ""PaymentReviewCaseId"" = {reviewCaseId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<Refund?> LockRefundAsync(Guid refundId, CancellationToken cancellationToken)
    {
        var row = await context.Refunds
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""Refunds"" WHERE ""Id"" = {refundId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<Refund?> FindRefundByIdAsync(Guid refundId, CancellationToken cancellationToken)
    {
        var row = await context.Refunds.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == refundId, cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<Refund?> FindRefundByExternalIdAsync(
        Guid providerAccountId,
        string externalRefundId,
        CancellationToken cancellationToken)
    {
        var row = await context.Refunds.AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.ProviderAccountId == providerAccountId && r.ExternalRefundId == externalRefundId,
                cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task AddRefundAsync(Refund refund, CancellationToken cancellationToken) =>
        await context.Refunds.AddAsync(new RefundDataModel
        {
            Id = refund.Id,
            PurchaseId = refund.PurchaseId,
            TenantId = refund.TenantId,
            ProviderAccountId = refund.ProviderAccountId,
            ProviderTransactionId = refund.ProviderTransactionId,
            PaymentReviewCaseId = refund.PaymentReviewCaseId,
            Source = refund.Source.ToString(),
            RequestedByUserId = refund.RequestedByUserId,
            Reason = refund.Reason,
            ReasonCode = refund.ReasonCode.ToString(),
            RevokeAccess = refund.RevokeAccess,
            Amount = refund.Amount.Amount,
            Currency = refund.Amount.Currency,
            ExternalRefundId = refund.ExternalRefundId,
            ProviderFeeRefunded = refund.ProviderFeeRefunded.Amount,
            Status = refund.Status.ToString(),
            CreatedAt = PaymentTimestamps.NormalizeUtc(refund.CreatedAt),
            CompletedAt = refund.CompletedAt is { } ca ? PaymentTimestamps.NormalizeUtc(ca) : null
        }, cancellationToken);

    public async Task UpdateRefundAsync(Refund refund, CancellationToken cancellationToken)
    {
        if (refund.ExpectedPreviousStatus is { } expectedPrev)
        {
            var expectedStatus = expectedPrev.ToString();
            var nextStatus = refund.Status.ToString();
            var completedAt = refund.CompletedAt is { } ca ? PaymentTimestamps.NormalizeUtc(ca) : (DateTime?)null;

            var affected = await context.Refunds
                .Where(r => r.Id == refund.Id && r.Status == expectedStatus)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(r => r.Status, nextStatus)
                    .SetProperty(r => r.CompletedAt, completedAt)
                    .SetProperty(r => r.ProviderTransactionId, refund.ProviderTransactionId)
                    .SetProperty(r => r.ExternalRefundId, refund.ExternalRefundId)
                    .SetProperty(r => r.ProviderFeeRefunded, refund.ProviderFeeRefunded.Amount),
                    cancellationToken);

            if (affected != 1)
            {
                throw new InvalidOperationException(
                    $"Refund {refund.Id} transition from '{expectedStatus}' to '{nextStatus}' affected {affected} rows.");
            }

            return;
        }

        if (refund.PendingExternalIdStamp && !string.IsNullOrWhiteSpace(refund.ExternalRefundId))
        {
            var affected = await context.Refunds
                .Where(r => r.Id == refund.Id && r.Status == "Pending" && r.ExternalRefundId == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(r => r.ExternalRefundId, refund.ExternalRefundId),
                    cancellationToken);

            if (affected == 0)
            {
                var current = await context.Refunds.AsNoTracking()
                    .Where(r => r.Id == refund.Id)
                    .Select(r => new { r.Status, r.ExternalRefundId })
                    .SingleOrDefaultAsync(cancellationToken);

                if (current is null
                    || (current.Status == "Pending"
                        && !string.Equals(current.ExternalRefundId, refund.ExternalRefundId, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException(
                        $"Refund {refund.Id} external refund id stamp failed (status '{current?.Status}', externalId '{current?.ExternalRefundId}').");
                }
            }
        }
    }

    public async Task<ProviderAccountRefundSnapshot?> GetProviderAccountForRefundAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken) =>
        await context.ProviderAccounts.AsNoTracking()
            .Where(a => a.Id == providerAccountId)
            .Select(a => new ProviderAccountRefundSnapshot(
                a.Id,
                a.ProviderName,
                a.CredentialSecretName,
                a.Environment,
                a.ExternalAccountId))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<string?> GetPurchaseProductArnAsync(Guid productId, CancellationToken cancellationToken) =>
        context.Products.AsNoTracking()
            .Where(p => p.Id == productId)
            .Select(p => p.TargetResourceArn)
            .SingleOrDefaultAsync(cancellationToken);

    public async Task LockAcademyPayableAccountAsync(
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        CancellationToken cancellationToken)
    {
        await context.LedgerAccounts
            .FromSqlInterpolated($@"
                SELECT * FROM ""Payments"".""LedgerAccounts""
                WHERE ""Role"" = 'AcademyPayable'
                  AND ""TenantId"" = {tenantId}
                  AND ""ProviderAccountId"" = {providerAccountId}
                  AND ""Currency"" = {currency}
                FOR NO KEY UPDATE")
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetReversalAccountsAsync(
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        CancellationToken cancellationToken)
    {
        var rows = await context.LedgerAccounts.AsNoTracking()
            .Where(a => a.Currency == currency
                && a.IsActive
                && a.ProviderAccountId == providerAccountId
                && ((a.TenantId == null && (a.Role == "ProviderAsset" || a.Role == "PlatformRevenue" || a.Role == "ProviderFees"))
                    || (a.TenantId == tenantId && a.Role == "AcademyPayable")))
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(r => Enum.Parse<LedgerAccountRole>(r.Role), r => r.Id);
    }

    public Task<Guid?> FindLedgerEntryIdByRefundAsync(Guid refundId, CancellationToken cancellationToken) =>
        context.LedgerEntries.AsNoTracking()
            .Where(e => e.RefundId == refundId && e.Type == "RefundReversal")
            .Select(e => (Guid?)e.Id)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<Dispute?> FindDisputeByExternalIdAsync(
        Guid providerAccountId,
        string externalDisputeId,
        CancellationToken cancellationToken)
    {
        var row = await context.Disputes.AsNoTracking()
            .SingleOrDefaultAsync(
                d => d.ProviderAccountId == providerAccountId && d.ExternalDisputeId == externalDisputeId,
                cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<Dispute?> LockDisputeAsync(Guid disputeId, CancellationToken cancellationToken)
    {
        var row = await context.Disputes
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""Disputes"" WHERE ""Id"" = {disputeId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task AddDisputeAsync(Dispute dispute, CancellationToken cancellationToken) =>
        await context.Disputes.AddAsync(new DisputeDataModel
        {
            Id = dispute.Id,
            PurchaseId = dispute.PurchaseId,
            TenantId = dispute.TenantId,
            ProviderAccountId = dispute.ProviderAccountId,
            ExternalDisputeId = dispute.ExternalDisputeId,
            Status = dispute.Status.ToString(),
            Reason = dispute.Reason,
            Amount = dispute.Amount.Amount,
            Currency = dispute.Amount.Currency,
            ProviderDisputeFee = dispute.ProviderDisputeFee.Amount,
            OpenedAt = PaymentTimestamps.NormalizeUtc(dispute.OpenedAt),
            ResolvedAt = dispute.ResolvedAt is { } ra ? PaymentTimestamps.NormalizeUtc(ra) : null,
            ResolvedByUserId = dispute.ResolvedByUserId,
            OutcomeNotes = dispute.OutcomeNotes
        }, cancellationToken);

    public async Task UpdateDisputeAsync(Dispute dispute, CancellationToken cancellationToken)
    {
        if (dispute.ExpectedPreviousStatus is { } expectedPrev)
        {
            var expectedStatus = expectedPrev.ToString();
            var nextStatus = dispute.Status.ToString();
            var resolvedAt = dispute.ResolvedAt is { } ra ? PaymentTimestamps.NormalizeUtc(ra) : (DateTime?)null;

            var affected = await context.Disputes
                .Where(d => d.Id == dispute.Id && d.Status == expectedStatus)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(d => d.Status, nextStatus)
                    .SetProperty(d => d.ResolvedAt, resolvedAt)
                    .SetProperty(d => d.ResolvedByUserId, dispute.ResolvedByUserId)
                    .SetProperty(d => d.OutcomeNotes, dispute.OutcomeNotes)
                    .SetProperty(d => d.ProviderDisputeFee, dispute.ProviderDisputeFee.Amount),
                    cancellationToken);

            if (affected != 1)
            {
                throw new InvalidOperationException(
                    $"Dispute {dispute.Id} transition from '{expectedStatus}' to '{nextStatus}' affected {affected} rows.");
            }

            return;
        }

        if (dispute.PendingFeeStamp && dispute.ProviderDisputeFee.Amount > 0m)
        {
            var affected = await context.Disputes
                .Where(d => d.Id == dispute.Id
                    && (d.Status == "Open" || d.Status == "Lost")
                    && d.ProviderDisputeFee == 0m)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(d => d.ProviderDisputeFee, dispute.ProviderDisputeFee.Amount),
                    cancellationToken);

            if (affected == 0)
            {
                var current = await context.Disputes.AsNoTracking()
                    .Where(d => d.Id == dispute.Id)
                    .Select(d => new { d.Status, d.ProviderDisputeFee })
                    .SingleOrDefaultAsync(cancellationToken);

                if (current is null || current.ProviderDisputeFee != dispute.ProviderDisputeFee.Amount)
                {
                    throw new InvalidOperationException(
                        $"Dispute {dispute.Id} fee stamp failed (status '{current?.Status}', fee '{current?.ProviderDisputeFee}').");
                }
            }
        }
    }

    public Task<Guid?> FindLedgerEntryIdByDisputeAndTypeAsync(
        Guid disputeId,
        LedgerEntryType entryType,
        CancellationToken cancellationToken)
    {
        var typeName = entryType.ToString();
        return context.LedgerEntries.AsNoTracking()
            .Where(e => e.DisputeId == disputeId && e.Type == typeName)
            .Select(e => (Guid?)e.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public Task<Guid> AddAuditAsync(
        Guid? tenantId,
        Guid aggregateId,
        string action,
        string payloadJson,
        DateTime occurredAt,
        CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.AddAuditAsync(
            context, tenantId, aggregateId, action, payloadJson, occurredAt, cancellationToken);

    public Task AddReconciliationFindingAsync(
        Guid? providerAccountId,
        string runKind,
        string severity,
        string findingKind,
        Guid? aggregateId,
        string detail,
        DateTime now,
        CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.AddReconciliationFindingAsync(
            context, providerAccountId, runKind, severity, findingKind, aggregateId, detail, now, cancellationToken);

    public Task FlushPendingRowsAsync(CancellationToken cancellationToken) =>
        context.SaveChangesAsync(cancellationToken);

    private static Dispute ToDomain(DisputeDataModel row) =>
        Dispute.Reconstitute(
            row.Id,
            row.PurchaseId,
            row.TenantId,
            row.ProviderAccountId,
            row.ExternalDisputeId,
            Enum.Parse<DisputeStatus>(row.Status),
            row.Reason,
            Money.Create(row.Amount, row.Currency).Value,
            Money.Create(row.ProviderDisputeFee, row.Currency, allowZero: true).Value,
            PaymentTimestamps.NormalizeUtc(row.OpenedAt),
            row.ResolvedAt is { } ra ? PaymentTimestamps.NormalizeUtc(ra) : null,
            row.ResolvedByUserId,
            row.OutcomeNotes);

    private static Refund ToDomain(RefundDataModel row) =>
        Refund.Reconstitute(
            row.Id,
            row.PurchaseId,
            row.TenantId,
            row.ProviderAccountId,
            row.ProviderTransactionId,
            row.PaymentReviewCaseId,
            Enum.Parse<RefundSource>(row.Source),
            row.RequestedByUserId,
            row.Reason,
            Enum.Parse<RefundReasonCode>(row.ReasonCode),
            row.RevokeAccess,
            Money.Create(row.Amount, row.Currency).Value,
            row.ExternalRefundId,
            Money.Create(row.ProviderFeeRefunded, row.Currency, allowZero: true).Value,
            Enum.Parse<RefundStatus>(row.Status),
            PaymentTimestamps.NormalizeUtc(row.CreatedAt),
            row.CompletedAt is { } ca ? PaymentTimestamps.NormalizeUtc(ca) : null);

    private static RefundRequest ToDomain(RefundRequestDataModel row) =>
        RefundRequest.Reconstitute(
            row.Id,
            row.PurchaseId,
            row.TenantId,
            row.RequestedByUserId,
            row.Reason,
            Enum.Parse<RefundRequestStatus>(row.Status),
            row.ApprovedAmount,
            row.Currency,
            row.DecidedByUserId,
            row.DecidedAt is { } da ? PaymentTimestamps.NormalizeUtc(da) : null,
            row.DecisionNotes,
            row.RefundId,
            PaymentTimestamps.NormalizeUtc(row.CreatedAt));

    private static RefundRequestItem ToItem(RefundRequestDataModel row) =>
        new(
            row.Id,
            row.PurchaseId,
            row.TenantId,
            row.RequestedByUserId,
            row.Reason,
            row.Status,
            row.ApprovedAmount,
            row.Currency,
            row.DecidedByUserId,
            row.DecidedAt is { } da ? PaymentTimestamps.NormalizeUtc(da) : null,
            row.DecisionNotes,
            row.RefundId,
            PaymentTimestamps.NormalizeUtc(row.CreatedAt));
}
