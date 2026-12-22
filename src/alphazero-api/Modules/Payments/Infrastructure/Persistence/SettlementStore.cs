using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Settlements;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

public sealed class SettlementStore(
    AppDbContext context,
    IReconciliationStore reconciliationStore) : ISettlementStore
{
    public async Task<SettlementLedgerAccountSnapshot?> GetLedgerAccountAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        var row = await context.LedgerAccounts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        return row is null ? null : ToSnapshot(row);
    }

    public async Task<SettlementLedgerAccountSnapshot?> LockPayableAccountAsync(
        Guid payableAccountId,
        CancellationToken cancellationToken)
    {
        var row = await context.LedgerAccounts
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""LedgerAccounts"" WHERE ""Id"" = {payableAccountId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToSnapshot(row);
    }

    public async Task<SettlementProviderAccountSnapshot?> GetProviderAccountAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken)
    {
        var row = await context.ProviderAccounts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == providerAccountId, cancellationToken);
        if (row is null) return null;

        var requiresDaily = await context.ProviderCurrencyRoutes.AsNoTracking()
            .AnyAsync(r => r.ProviderAccountId == providerAccountId && r.RequiresDailyReconciliation, cancellationToken);

        return new SettlementProviderAccountSnapshot(
            row.Id,
            row.ProviderName,
            Enum.Parse<ProviderAccountStatus>(row.Status, ignoreCase: true),
            requiresDaily);
    }

    public Task<bool> HasInFlightSettlementCaseAsync(Guid payableAccountId, CancellationToken cancellationToken) =>
        context.PaymentReviewCases.AsNoTracking()
            .AnyAsync(c => c.Type == "Settlement"
                && c.PayableAccountId == payableAccountId
                && (c.Status == "Open" || c.Status == "Approved"), cancellationToken);

    public async Task<SettlementPolicyDataSnapshot?> GetSettlementPolicyDataAsync(
        Guid tenantId,
        Guid providerAccountId,
        Guid payableAccountId,
        string currency,
        CancellationToken cancellationToken)
    {
        var normalizedCurrency = currency.Trim().ToUpperInvariant();

        var providerAccount = await context.ProviderAccounts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == providerAccountId, cancellationToken);
        if (providerAccount is null)
            return null;

        var routes = await context.ProviderCurrencyRoutes.AsNoTracking()
            .Where(r => r.ProviderAccountId == providerAccountId && r.SettlementCurrency == normalizedCurrency)
            .OrderByDescending(r => r.IsEnabled)
            .ThenByDescending(r => r.RequiresDailyReconciliation)
            .ToListAsync(cancellationToken);

        if (routes.Count == 0)
            return null;

        // When multiple routes share a SettlementCurrency, use the strictest defaults and OR daily reconciliation.
        var routeRisk = new SettlementRiskParameters(
            routes.Max(r => r.ShortHoldDays),
            routes.Max(r => r.ReserveRate),
            routes.Max(r => r.DisputeHoldDays));
        var requiresDailyReconciliation = routes.Any(r => r.RequiresDailyReconciliation);

        var routeIds = routes.Select(r => r.Id).ToArray();
        var overrides = await context.AcademyProviderRiskOverrides.AsNoTracking()
            .Where(o => o.TenantId == tenantId && routeIds.Contains(o.ProviderCurrencyRouteId))
            .ToListAsync(cancellationToken);

        SettlementRiskOverride? overrideRisk = null;
        if (overrides.Count > 0)
        {
            short? shortHold = overrides.Any(o => o.ShortHoldDays.HasValue)
                ? overrides.Where(o => o.ShortHoldDays.HasValue).Max(o => o.ShortHoldDays!.Value)
                : null;
            decimal? reserveRate = overrides.Any(o => o.ReserveRate.HasValue)
                ? overrides.Where(o => o.ReserveRate.HasValue).Max(o => o.ReserveRate!.Value)
                : null;
            short? disputeHold = overrides.Any(o => o.DisputeHoldDays.HasValue)
                ? overrides.Where(o => o.DisputeHoldDays.HasValue).Max(o => o.DisputeHoldDays!.Value)
                : null;
            overrideRisk = new SettlementRiskOverride(shortHold, reserveRate, disputeHold);
        }

        // Exact Ledger balance: sum(Credit) - sum(Debit) on AcademyPayable account.
        var credits = await context.LedgerLines.AsNoTracking()
            .Where(l => l.AccountId == payableAccountId && l.Direction == "Credit")
            .SumAsync(l => (decimal?)l.Amount, cancellationToken) ?? 0m;
        var debits = await context.LedgerLines.AsNoTracking()
            .Where(l => l.AccountId == payableAccountId && l.Direction == "Debit")
            .SumAsync(l => (decimal?)l.Amount, cancellationToken) ?? 0m;
        var ledgerBalance = credits - debits;

        // Purchases for (TenantId, ProviderAccountId, SettlementCurrency).
        var purchases = await context.Purchases.AsNoTracking()
            .Where(p => p.TenantId == tenantId
                && p.ProviderAccountId == providerAccountId
                && p.SettlementCurrency == normalizedCurrency)
            .Select(p => new
            {
                p.Id,
                p.PaidAt,
                p.SettlementAmount,
                p.CommissionShare
            })
            .ToListAsync(cancellationToken);

        var purchaseIds = purchases.Select(p => p.Id).ToArray();

        var refundGroups = purchaseIds.Length == 0
            ? []
            : await context.Refunds.AsNoTracking()
                .Where(r => purchaseIds.Contains(r.PurchaseId) && (r.Status == "Pending" || r.Status == "Succeeded"))
                .GroupBy(r => new { r.PurchaseId, r.Status })
                .Select(g => new { g.Key.PurchaseId, g.Key.Status, Total = g.Sum(x => x.Amount) })
                .ToListAsync(cancellationToken);

        var succeededRefundsByPurchase = refundGroups
            .Where(g => g.Status == "Succeeded")
            .ToDictionary(g => g.PurchaseId, g => g.Total);
        var pendingRefundsByPurchase = refundGroups
            .Where(g => g.Status == "Pending")
            .ToDictionary(g => g.PurchaseId, g => g.Total);

        var pendingRefundRows = purchaseIds.Length == 0
            ? []
            : await context.Refunds.AsNoTracking()
                .Where(r => purchaseIds.Contains(r.PurchaseId) && r.Status == "Pending")
                .Select(r => new { r.PurchaseId, r.Amount })
                .ToListAsync(cancellationToken);

        var commissionByPurchase = purchases.ToDictionary(p => p.Id, p => p.CommissionShare);
        var pendingRefundsPayable = pendingRefundRows.Sum(r =>
            SettlementPolicy.ComputeAcademyPayableLeg(r.Amount, commissionByPurchase[r.PurchaseId], normalizedCurrency));

        // Withdrawn, unreinstated dispute exposure per Purchase (DisputeLoss - DisputeWon from LedgerEntries).
        var disputeLossByPurchase = purchaseIds.Length == 0
            ? new Dictionary<Guid, decimal>()
            : await (
                from e in context.LedgerEntries.AsNoTracking()
                join l in context.LedgerLines.AsNoTracking() on e.Id equals l.EntryId
                join a in context.LedgerAccounts.AsNoTracking() on l.AccountId equals a.Id
                where e.PurchaseId.HasValue
                    && purchaseIds.Contains(e.PurchaseId.Value)
                    && (e.Type == "DisputeLoss" || e.Type == "DisputeWon")
                    && (a.Role == "AcademyPayable" || a.Role == "PlatformRevenue")
                group new { e.Type, l.Direction, l.Amount } by e.PurchaseId!.Value into g
                select new
                {
                    PurchaseId = g.Key,
                    NetExposure = g.Sum(x =>
                        x.Type == "DisputeLoss" && x.Direction == "Debit" ? x.Amount
                        : x.Type == "DisputeWon" && x.Direction == "Credit" ? -x.Amount
                        : 0m)
                })
                .ToDictionaryAsync(x => x.PurchaseId, x => Math.Max(0m, x.NetExposure), cancellationToken);

        var openRequestPurchaseIds = purchaseIds.Length == 0
            ? new HashSet<Guid>()
            : (await context.RefundRequests.AsNoTracking()
                .Where(rr => purchaseIds.Contains(rr.PurchaseId) && rr.Status == "Open")
                .Select(rr => rr.PurchaseId)
                .Distinct()
                .ToListAsync(cancellationToken))
                .ToHashSet();

        var captures = purchases.Select(p => new SettlementCaptureSnapshot(
            p.Id,
            PaymentTimestamps.NormalizeUtc(p.PaidAt),
            p.SettlementAmount,
            p.CommissionShare,
            succeededRefundsByPurchase.GetValueOrDefault(p.Id, 0m),
            pendingRefundsByPurchase.GetValueOrDefault(p.Id, 0m),
            disputeLossByPurchase.GetValueOrDefault(p.Id, 0m),
            openRequestPurchaseIds.Contains(p.Id))).ToList();

        var hasCriticalDrift = false;
        DateTime? lastSyncedUntil = null;
        if (requiresDailyReconciliation)
        {
            hasCriticalDrift = await (
                from f in context.ReconciliationFindings.AsNoTracking()
                join r in context.ReconciliationRuns.AsNoTracking() on f.RunId equals r.Id
                where r.ProviderAccountId == providerAccountId
                    && f.ResolvedAt == null
                    && f.Severity == "Critical"
                    && f.Kind == "BalanceDrift"
                select f.Id)
                .AnyAsync(cancellationToken);

            lastSyncedUntil = await reconciliationStore.GetLastSyncedUntilAsync(providerAccountId, cancellationToken);
        }

        var settledStats = await context.Settlements.AsNoTracking()
            .Where(s => s.PayableAccountId == payableAccountId)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Sum(s => s.Amount),
                LastAt = (DateTime?)g.Max(s => s.RecordedAt)
            })
            .SingleOrDefaultAsync(cancellationToken);

        return new SettlementPolicyDataSnapshot(
            normalizedCurrency,
            ledgerBalance,
            pendingRefundsPayable,
            requiresDailyReconciliation,
            Enum.Parse<ProviderAccountStatus>(providerAccount.Status, ignoreCase: true),
            hasCriticalDrift,
            lastSyncedUntil,
            routeRisk,
            overrideRisk,
            captures,
            settledStats?.Total ?? 0m,
            settledStats?.LastAt is { } last ? PaymentTimestamps.NormalizeUtc(last) : null);
    }

    public async Task<ProviderTransaction?> LockOutgoingMovementAsync(
        Guid movementId,
        CancellationToken cancellationToken)
    {
        var row = await context.ProviderTransactions
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""ProviderTransactions"" WHERE ""Id"" = {movementId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public Task<bool> IsMovementLinkedToSettlementAsync(Guid movementId, CancellationToken cancellationToken) =>
        context.Settlements.AsNoTracking()
            .AnyAsync(s => s.ProviderTransactionId == movementId, cancellationToken);

    public async Task<Settlement?> GetSettlementByReviewCaseAsync(
        Guid reviewCaseId,
        CancellationToken cancellationToken)
    {
        var row = await context.Settlements.AsNoTracking()
            .SingleOrDefaultAsync(s => s.PaymentReviewCaseId == reviewCaseId, cancellationToken);
        if (row is null) return null;

        return Settlement.Reconstitute(
            row.Id,
            row.TenantId,
            row.ProviderAccountId,
            row.PaymentReviewCaseId,
            row.PayableAccountId,
            row.SourceAccountId,
            row.ProviderTransactionId,
            Money.Create(row.Amount, row.Currency).Value,
            row.RecordedByUserId,
            row.ApprovedByUserId,
            PaymentTimestamps.NormalizeUtc(row.RecordedAt),
            row.ExternalReference,
            row.DestinationSnapshot,
            row.EvidenceReference,
            row.Notes);
    }

    public async Task AddSettlementAsync(Settlement settlement, CancellationToken cancellationToken)
    {
        await context.Settlements.AddAsync(new SettlementDataModel
        {
            Id = settlement.Id,
            TenantId = settlement.TenantId,
            ProviderAccountId = settlement.ProviderAccountId,
            PaymentReviewCaseId = settlement.PaymentReviewCaseId,
            PayableAccountId = settlement.PayableAccountId,
            SourceAccountId = settlement.SourceAccountId,
            ProviderTransactionId = settlement.ProviderTransactionId,
            Amount = settlement.Amount.Amount,
            Currency = settlement.Amount.Currency,
            RecordedByUserId = settlement.RecordedByUserId,
            ApprovedByUserId = settlement.ApprovedByUserId,
            RecordedAt = settlement.RecordedAt,
            ExternalReference = settlement.ExternalReference,
            DestinationSnapshot = settlement.DestinationSnapshot,
            EvidenceReference = settlement.EvidenceReference,
            Notes = settlement.Notes
        }, cancellationToken);
    }

    public async Task<Guid> AddStaleSettlementFindingAsync(
        Guid providerAccountId,
        Guid settlementId,
        Guid reviewCaseId,
        Guid payableAccountId,
        decimal settledAmount,
        decimal settleableBalance,
        string currency,
        string reason,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var runId = Guid.CreateVersion7();
        var findingId = Guid.CreateVersion7();
        var utcNow = PaymentTimestamps.NormalizeUtc(now);

        await context.ReconciliationRuns.AddAsync(new ReconciliationRunDataModel
        {
            Id = runId,
            ProviderAccountId = providerAccountId,
            Kind = ReconciliationRunKind.LedgerInternal.ToString(),
            StartedAt = utcNow,
            FinishedAt = utcNow,
            Status = ReconciliationRunStatus.Completed.ToString(),
            Counts = JsonSerializer.Serialize(new { staleSettlements = 1, settlementId }),
            TriggeredBy = "SettlementRecorded"
        }, cancellationToken);

        await context.ReconciliationFindings.AddAsync(new ReconciliationFindingDataModel
        {
            Id = findingId,
            RunId = runId,
            Severity = ReconciliationFindingSeverity.Critical.ToString(),
            Kind = "StaleSettlement",
            AggregateId = settlementId,
            Detail = $"Confirmed Settlement {settlementId:D} (case {reviewCaseId:D}, payable {payableAccountId:D}) booked {settledAmount} {currency} while settleable balance was {settleableBalance} {currency} (reason: {reason})."
        }, cancellationToken);

        return findingId;
    }

    public Task<Guid> AddAuditAsync(
        Guid? tenantId,
        Guid aggregateId,
        string action,
        string payloadJson,
        DateTime occurredAt,
        CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.AddAuditAsync(context, tenantId, aggregateId, action, payloadJson, occurredAt, cancellationToken);

    public Task FlushPendingRowsAsync(CancellationToken cancellationToken) =>
        context.SaveChangesAsync(cancellationToken);

    private static SettlementLedgerAccountSnapshot ToSnapshot(LedgerAccountDataModel row) =>
        new(row.Id, row.TenantId, row.ProviderAccountId, Enum.Parse<LedgerAccountRole>(row.Role, ignoreCase: true), row.Currency);
}
