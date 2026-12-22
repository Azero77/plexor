using System.Data;
using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace AlphaZero.Modules.Payments.Infrastructure.Analytics;

public sealed class AnalyticsStore(
    AppDbContext db,
    IProviderCapabilityRegistry capabilityRegistry) : IAnalyticsStore
{
    private const string RefundRateCohortSemantics =
        "Activity-day ratio on ProductDailyPurchases: RefundCount counts RefundReversal and DisputeLoss entries posted in the UTC range; DisputeWon reinstatements net negatively against RefundedGrossAmount on the reinstatement UTC day with RefundCount unchanged. Excludes unapplied returns.";

    public async Task<int> RebuildSliceAsync(
        Guid tenantId,
        Guid providerAccountId,
        DateOnly day,
        DateTime refreshedAtUtc,
        CancellationToken cancellationToken)
    {
        var normalizedRefreshedAt = PaymentTimestamps.NormalizeUtc(refreshedAtUtc);
        var ownsTransaction = db.Database.CurrentTransaction is null;
        IDbContextTransaction? tx = null;
        if (ownsTransaction)
        {
            tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        }

        try
        {
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            var dbTx = db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction;

            if (connection.State != ConnectionState.Open)
                await connection.OpenAsync(cancellationToken);

            // 1. Delete existing rows for this exact (TenantId, ProviderAccountId, Day) slice.
            await using (var deleteCmd = new NpgsqlCommand("""
                DELETE FROM "Payments"."ProductDailyPurchases"
                WHERE "TenantId" = @tenantId
                  AND "ProviderAccountId" = @providerAccountId
                  AND "Day" = @day;
                """, connection, dbTx))
            {
                deleteCmd.Parameters.AddWithValue("tenantId", tenantId);
                deleteCmd.Parameters.AddWithValue("providerAccountId", providerAccountId);
                deleteCmd.Parameters.AddWithValue("day", day);
                await deleteCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            // 2. Aggregate exact UTC-day Ledger lines (AcademyPayable + PlatformRevenue only; excludes ProviderFees).
            //    - Captures ('Capture', 'ApplyUnappliedFunds'): bucket by ("PaidAt" AT TIME ZONE 'UTC')::date.
            //      Credit - Debit yields positive Gross/Commission/NetAcademy.
            //    - Reversals ('RefundReversal', 'DisputeLoss') & Reinstatements ('DisputeWon'):
            //      bucket by (COALESCE(e."EffectiveAt", e."PostedAt") AT TIME ZONE 'UTC')::date.
            //      Debit - Credit yields positive Refunded* on reversal/loss days and NEGATIVE Refunded* on DisputeWon days!
            //      RefundCount counts only distinct 'RefundReversal' and 'DisputeLoss' entry IDs (DisputeWon leaves RefundCount unchanged).
            var rows = new List<ProductDailyPurchaseAggregationRow>();
            await using (var aggCmd = new NpgsqlCommand("""
                WITH capture_agg AS (
                    SELECT
                        p."ProductId",
                        p."SettlementCurrency",
                        COUNT(DISTINCT p."Id")::int AS "PurchaseCount",
                        COALESCE(SUM(CASE WHEN a."Role" = 'PlatformRevenue'
                            THEN CASE WHEN l."Direction" = 'Credit' THEN l."Amount" ELSE -l."Amount" END
                            ELSE 0 END), 0)::numeric(18,4) AS "CommissionAmount",
                        COALESCE(SUM(CASE WHEN a."Role" = 'AcademyPayable'
                            THEN CASE WHEN l."Direction" = 'Credit' THEN l."Amount" ELSE -l."Amount" END
                            ELSE 0 END), 0)::numeric(18,4) AS "NetAcademyAmount"
                    FROM "Payments"."Purchases" p
                    INNER JOIN "Payments"."LedgerEntries" e
                        ON e."PurchaseId" = p."Id"
                       AND e."Type" IN ('Capture', 'ApplyUnappliedFunds')
                    INNER JOIN "Payments"."LedgerLines" l
                        ON l."EntryId" = e."Id"
                    INNER JOIN "Payments"."LedgerAccounts" a
                        ON a."Id" = l."AccountId"
                       AND a."Role" IN ('AcademyPayable', 'PlatformRevenue')
                    WHERE p."TenantId" = @tenantId
                      AND p."ProviderAccountId" = @providerAccountId
                      AND (p."PaidAt" AT TIME ZONE 'UTC')::date = @day
                    GROUP BY p."ProductId", p."SettlementCurrency"
                ),
                reversal_agg AS (
                    SELECT
                        p."ProductId",
                        p."SettlementCurrency",
                        COUNT(DISTINCT CASE WHEN e."Type" IN ('RefundReversal', 'DisputeLoss') THEN e."Id" END)::int AS "RefundCount",
                        COALESCE(SUM(CASE WHEN a."Role" = 'PlatformRevenue'
                            THEN CASE WHEN l."Direction" = 'Debit' THEN l."Amount" ELSE -l."Amount" END
                            ELSE 0 END), 0)::numeric(18,4) AS "RefundedCommissionAmount",
                        COALESCE(SUM(CASE WHEN a."Role" = 'AcademyPayable'
                            THEN CASE WHEN l."Direction" = 'Debit' THEN l."Amount" ELSE -l."Amount" END
                            ELSE 0 END), 0)::numeric(18,4) AS "RefundedNetAcademyAmount"
                    FROM "Payments"."LedgerEntries" e
                    INNER JOIN "Payments"."Purchases" p
                        ON p."Id" = e."PurchaseId"
                    INNER JOIN "Payments"."LedgerLines" l
                        ON l."EntryId" = e."Id"
                    INNER JOIN "Payments"."LedgerAccounts" a
                        ON a."Id" = l."AccountId"
                       AND a."Role" IN ('AcademyPayable', 'PlatformRevenue')
                    WHERE p."TenantId" = @tenantId
                      AND p."ProviderAccountId" = @providerAccountId
                      AND e."Type" IN ('RefundReversal', 'DisputeLoss', 'DisputeWon')
                      AND (COALESCE(e."EffectiveAt", e."PostedAt") AT TIME ZONE 'UTC')::date = @day
                    GROUP BY p."ProductId", p."SettlementCurrency"
                )
                SELECT
                    COALESCE(c."ProductId", r."ProductId") AS "ProductId",
                    COALESCE(c."SettlementCurrency", r."SettlementCurrency") AS "SettlementCurrency",
                    COALESCE(c."PurchaseCount", 0) AS "PurchaseCount",
                    (COALESCE(c."CommissionAmount", 0) + COALESCE(c."NetAcademyAmount", 0))::numeric(18,4) AS "GrossAmount",
                    COALESCE(c."CommissionAmount", 0)::numeric(18,4) AS "CommissionAmount",
                    COALESCE(c."NetAcademyAmount", 0)::numeric(18,4) AS "NetAcademyAmount",
                    COALESCE(r."RefundCount", 0) AS "RefundCount",
                    (COALESCE(r."RefundedCommissionAmount", 0) + COALESCE(r."RefundedNetAcademyAmount", 0))::numeric(18,4) AS "RefundedGrossAmount",
                    COALESCE(r."RefundedCommissionAmount", 0)::numeric(18,4) AS "RefundedCommissionAmount",
                    COALESCE(r."RefundedNetAcademyAmount", 0)::numeric(18,4) AS "RefundedNetAcademyAmount"
                FROM capture_agg c
                FULL OUTER JOIN reversal_agg r
                    ON c."ProductId" = r."ProductId"
                   AND c."SettlementCurrency" = r."SettlementCurrency"
                ORDER BY "ProductId", "SettlementCurrency";
                """, connection, dbTx))
            {
                aggCmd.Parameters.AddWithValue("tenantId", tenantId);
                aggCmd.Parameters.AddWithValue("providerAccountId", providerAccountId);
                aggCmd.Parameters.AddWithValue("day", day);

                await using var reader = await aggCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    rows.Add(new ProductDailyPurchaseAggregationRow(
                        reader.GetGuid(0),
                        reader.GetString(1),
                        reader.GetInt32(2),
                        reader.GetDecimal(3),
                        reader.GetDecimal(4),
                        reader.GetDecimal(5),
                        reader.GetInt32(6),
                        reader.GetDecimal(7),
                        reader.GetDecimal(8),
                        reader.GetDecimal(9)));
                }
            }

            // 3. Insert rebuilt slice rows inside the same transaction.
            foreach (var row in rows)
            {
                await using var insertCmd = new NpgsqlCommand("""
                    INSERT INTO "Payments"."ProductDailyPurchases"
                        ("Id", "TenantId", "ProviderAccountId", "ProductId", "Day", "SettlementCurrency",
                         "PurchaseCount", "GrossAmount", "CommissionAmount", "NetAcademyAmount",
                         "RefundCount", "RefundedGrossAmount", "RefundedCommissionAmount", "RefundedNetAcademyAmount",
                         "RefreshedAt")
                    VALUES
                        (@id, @tenantId, @providerAccountId, @productId, @day, @currency,
                         @purchaseCount, @grossAmount, @commissionAmount, @netAcademyAmount,
                         @refundCount, @refundedGrossAmount, @refundedCommissionAmount, @refundedNetAcademyAmount,
                         @refreshedAt);
                    """, connection, dbTx);

                insertCmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
                insertCmd.Parameters.AddWithValue("tenantId", tenantId);
                insertCmd.Parameters.AddWithValue("providerAccountId", providerAccountId);
                insertCmd.Parameters.AddWithValue("productId", row.ProductId);
                insertCmd.Parameters.AddWithValue("day", day);
                insertCmd.Parameters.AddWithValue("currency", row.SettlementCurrency);
                insertCmd.Parameters.AddWithValue("purchaseCount", row.PurchaseCount);
                insertCmd.Parameters.AddWithValue("grossAmount", row.GrossAmount);
                insertCmd.Parameters.AddWithValue("commissionAmount", row.CommissionAmount);
                insertCmd.Parameters.AddWithValue("netAcademyAmount", row.NetAcademyAmount);
                insertCmd.Parameters.AddWithValue("refundCount", row.RefundCount);
                insertCmd.Parameters.AddWithValue("refundedGrossAmount", row.RefundedGrossAmount);
                insertCmd.Parameters.AddWithValue("refundedCommissionAmount", row.RefundedCommissionAmount);
                insertCmd.Parameters.AddWithValue("refundedNetAcademyAmount", row.RefundedNetAcademyAmount);
                insertCmd.Parameters.AddWithValue("refreshedAt", normalizedRefreshedAt);
                await insertCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            if (tx is not null)
                await tx.CommitAsync(cancellationToken);

            return rows.Count;
        }
        catch
        {
            if (tx is not null)
                await tx.RollbackAsync(cancellationToken);
            throw;
        }
        finally
        {
            if (tx is not null)
                await tx.DisposeAsync();
        }
    }

    public async Task<IReadOnlyList<ProductDailyPurchaseSlice>> GetDirtySlicesAsync(
        DateOnly windowStartDay,
        DateOnly windowEndDay,
        CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        var slices = new List<ProductDailyPurchaseSlice>();
        await using var cmd = new NpgsqlCommand("""
            WITH slice_activity AS (
                -- Capture activity (sliding window OR unprojected/stale relative to RefreshedAt)
                SELECT
                    p."TenantId",
                    p."ProviderAccountId",
                    (p."PaidAt" AT TIME ZONE 'UTC')::date AS "Day",
                    MAX(e."PostedAt") AS "MaxPostedAt"
                FROM "Payments"."Purchases" p
                INNER JOIN "Payments"."LedgerEntries" e
                    ON e."PurchaseId" = p."Id"
                   AND e."Type" IN ('Capture', 'ApplyUnappliedFunds')
                GROUP BY p."TenantId", p."ProviderAccountId", (p."PaidAt" AT TIME ZONE 'UTC')::date

                UNION ALL

                -- Reversal / reinstatement activity
                SELECT
                    p."TenantId",
                    p."ProviderAccountId",
                    (COALESCE(e."EffectiveAt", e."PostedAt") AT TIME ZONE 'UTC')::date AS "Day",
                    MAX(e."PostedAt") AS "MaxPostedAt"
                FROM "Payments"."LedgerEntries" e
                INNER JOIN "Payments"."Purchases" p
                    ON p."Id" = e."PurchaseId"
                WHERE e."Type" IN ('RefundReversal', 'DisputeLoss', 'DisputeWon')
                GROUP BY p."TenantId", p."ProviderAccountId", (COALESCE(e."EffectiveAt", e."PostedAt") AT TIME ZONE 'UTC')::date
            ),
            aggregated_activity AS (
                SELECT "TenantId", "ProviderAccountId", "Day", MAX("MaxPostedAt") AS "MaxPostedAt"
                FROM slice_activity
                GROUP BY "TenantId", "ProviderAccountId", "Day"
            ),
            projection_watermark AS (
                SELECT "TenantId", "ProviderAccountId", "Day", MAX("RefreshedAt") AS "RefreshedAt"
                FROM "Payments"."ProductDailyPurchases"
                GROUP BY "TenantId", "ProviderAccountId", "Day"
            )
            SELECT DISTINCT a."TenantId", a."ProviderAccountId", a."Day"
            FROM aggregated_activity a
            LEFT JOIN projection_watermark w
                ON w."TenantId" = a."TenantId"
               AND w."ProviderAccountId" = a."ProviderAccountId"
               AND w."Day" = a."Day"
            WHERE (a."Day" BETWEEN @windowStart AND @windowEnd)
               OR w."RefreshedAt" IS NULL
               OR a."MaxPostedAt" > w."RefreshedAt"
            ORDER BY a."Day", a."TenantId", a."ProviderAccountId";
            """, connection, db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction);

        cmd.Parameters.AddWithValue("windowStart", windowStartDay);
        cmd.Parameters.AddWithValue("windowEnd", windowEndDay);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            slices.Add(new ProductDailyPurchaseSlice(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetFieldValue<DateOnly>(2)));
        }

        return slices;
    }

    public async Task<IReadOnlyList<ProductDailyPurchaseSlice>> GetSlicesForScopeAsync(
        Guid? tenantId,
        Guid? providerAccountId,
        DateOnly fromDay,
        DateOnly toDay,
        CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        var slices = new List<ProductDailyPurchaseSlice>();
        await using var cmd = new NpgsqlCommand("""
            SELECT DISTINCT s."TenantId", s."ProviderAccountId", s."Day"
            FROM (
                SELECT p."TenantId", p."ProviderAccountId", (p."PaidAt" AT TIME ZONE 'UTC')::date AS "Day"
                FROM "Payments"."Purchases" p
                WHERE (p."PaidAt" AT TIME ZONE 'UTC')::date BETWEEN @fromDay AND @toDay
                  AND (@tenantId IS NULL OR p."TenantId" = @tenantId)
                  AND (@providerAccountId IS NULL OR p."ProviderAccountId" = @providerAccountId)

                UNION

                SELECT p."TenantId", p."ProviderAccountId", (COALESCE(e."EffectiveAt", e."PostedAt") AT TIME ZONE 'UTC')::date AS "Day"
                FROM "Payments"."LedgerEntries" e
                INNER JOIN "Payments"."Purchases" p ON p."Id" = e."PurchaseId"
                WHERE e."Type" IN ('RefundReversal', 'DisputeLoss', 'DisputeWon')
                  AND (COALESCE(e."EffectiveAt", e."PostedAt") AT TIME ZONE 'UTC')::date BETWEEN @fromDay AND @toDay
                  AND (@tenantId IS NULL OR p."TenantId" = @tenantId)
                  AND (@providerAccountId IS NULL OR p."ProviderAccountId" = @providerAccountId)

                UNION

                SELECT pdp."TenantId", pdp."ProviderAccountId", pdp."Day"
                FROM "Payments"."ProductDailyPurchases" pdp
                WHERE pdp."Day" BETWEEN @fromDay AND @toDay
                  AND (@tenantId IS NULL OR pdp."TenantId" = @tenantId)
                  AND (@providerAccountId IS NULL OR pdp."ProviderAccountId" = @providerAccountId)
            ) s
            ORDER BY s."Day", s."TenantId", s."ProviderAccountId";
            """, connection, db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction);

        cmd.Parameters.AddWithValue("fromDay", fromDay);
        cmd.Parameters.AddWithValue("toDay", toDay);
        cmd.Parameters.Add(new NpgsqlParameter("tenantId", NpgsqlDbType.Uuid) { Value = (object?)tenantId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("providerAccountId", NpgsqlDbType.Uuid) { Value = (object?)providerAccountId ?? DBNull.Value });

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            slices.Add(new ProductDailyPurchaseSlice(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetFieldValue<DateOnly>(2)));
        }

        return slices;
    }

    public Task<bool> ProviderAccountExistsAsync(Guid providerAccountId, CancellationToken cancellationToken) =>
        db.ProviderAccounts.AsNoTracking().AnyAsync(x => x.Id == providerAccountId, cancellationToken);

    public async Task<RevenueAnalyticsResponseDto> GetRevenueAsync(
        Guid? tenantId,
        Guid providerAccountId,
        string settlementCurrency,
        DateOnly fromDay,
        DateOnly toDay,
        Guid? productId,
        CancellationToken cancellationToken)
    {
        var query = db.ProductDailyPurchases.AsNoTracking()
            .Where(x => x.ProviderAccountId == providerAccountId
                        && x.SettlementCurrency == settlementCurrency
                        && x.Day >= fromDay
                        && x.Day <= toDay);

        if (tenantId is { } tid)
            query = query.Where(x => x.TenantId == tid);

        if (productId is { } pid)
            query = query.Where(x => x.ProductId == pid);

        var rawRows = await query
            .OrderBy(x => x.Day)
            .ThenBy(x => x.TenantId)
            .ThenBy(x => x.ProductId)
            .ToListAsync(cancellationToken);

        var rows = rawRows.Select(r => new RevenueAnalyticsRowDto(
            r.Day,
            r.TenantId,
            r.ProviderAccountId,
            r.ProductId,
            r.SettlementCurrency,
            r.PurchaseCount,
            r.GrossAmount,
            r.CommissionAmount,
            r.NetAcademyAmount,
            r.RefundCount,
            r.RefundedGrossAmount,
            r.RefundedCommissionAmount,
            r.RefundedNetAcademyAmount,
            r.GrossAmount - r.RefundedGrossAmount,
            r.CommissionAmount - r.RefundedCommissionAmount,
            r.NetAcademyAmount - r.RefundedNetAcademyAmount)).ToArray();

        var totals = new RevenuePartitionTotalsDto(
            rows.Sum(r => r.PurchaseCount),
            rows.Sum(r => r.GrossAmount),
            rows.Sum(r => r.CommissionAmount),
            rows.Sum(r => r.NetAcademyAmount),
            rows.Sum(r => r.RefundCount),
            rows.Sum(r => r.RefundedGrossAmount),
            rows.Sum(r => r.RefundedCommissionAmount),
            rows.Sum(r => r.RefundedNetAcademyAmount),
            rows.Sum(r => r.NetGrossAmount),
            rows.Sum(r => r.NetCommissionAmount),
            rows.Sum(r => r.NetAcademyAfterRefundsAmount));

        return new RevenueAnalyticsResponseDto(
            providerAccountId,
            settlementCurrency,
            tenantId,
            fromDay,
            toDay,
            rows,
            totals);
    }

    public async Task<AnalyticsTransactionsResponseDto> ListTransactionsAsync(
        Guid? tenantId,
        Guid providerAccountId,
        string settlementCurrency,
        DateOnly? fromDay,
        DateOnly? toDay,
        string? status,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = db.Purchases.AsNoTracking()
            .Where(p => p.ProviderAccountId == providerAccountId
                        && p.SettlementCurrency == settlementCurrency);

        if (tenantId is { } tid)
            query = query.Where(p => p.TenantId == tid);

        if (fromDay is { } from)
        {
            var fromUtc = DateTime.SpecifyKind(from.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
            query = query.Where(p => p.PaidAt >= fromUtc);
        }

        if (toDay is { } to)
        {
            var toExclusiveUtc = DateTime.SpecifyKind(to.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
            query = query.Where(p => p.PaidAt < toExclusiveUtc);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var trimmedStatus = status.Trim();
            query = query.Where(p => p.Status == trimmedStatus);
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var purchases = await query
            .OrderByDescending(p => p.PaidAt)
            .ThenByDescending(p => p.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var purchaseIds = purchases.Select(p => p.Id).ToArray();
        var refundAgg = purchaseIds.Length == 0
            ? new Dictionary<Guid, (int Count, decimal Gross)>()
            : (await db.Refunds.AsNoTracking()
                    .Where(r => purchaseIds.Contains(r.PurchaseId) && r.Status == "Succeeded")
                    .GroupBy(r => r.PurchaseId)
                    .Select(g => new { g.Key, Count = g.Count(), Gross = g.Sum(x => x.Amount) })
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => x.Key, x => (x.Count, x.Gross));

        var disputeCounts = purchaseIds.Length == 0
            ? new Dictionary<Guid, int>()
            : (await db.Disputes.AsNoTracking()
                    .Where(d => purchaseIds.Contains(d.PurchaseId))
                    .GroupBy(d => d.PurchaseId)
                    .Select(g => new { g.Key, Count = g.Count() })
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => x.Key, x => x.Count);

        var items = purchases.Select(p =>
        {
            refundAgg.TryGetValue(p.Id, out var refStats);
            disputeCounts.TryGetValue(p.Id, out var dCount);
            return new AnalyticsTransactionListItemDto(
                p.Id,
                p.TenantId,
                p.UserId,
                p.ProductId,
                p.ItemTitle,
                p.ProviderAccountId,
                p.ProviderTransactionId,
                p.ExternalPaymentId,
                p.PresentmentAmount,
                p.PresentmentCurrency,
                p.SettlementAmount,
                p.SettlementCurrency,
                p.FxRate,
                p.ProviderFee,
                p.CommissionShare,
                p.Status,
                p.PaidAt,
                p.RefundedAt,
                refStats.Gross,
                refStats.Count,
                dCount);
        }).ToArray();

        return new AnalyticsTransactionsResponseDto(
            providerAccountId,
            settlementCurrency,
            tenantId,
            page,
            pageSize,
            totalCount,
            items);
    }

    public async Task<AnalyticsTransactionDetailDto?> GetTransactionDetailAsync(
        Guid purchaseId,
        Guid? tenantId,
        CancellationToken cancellationToken)
    {
        var query = db.Purchases.AsNoTracking()
            .Include(p => p.ProviderAccount)
            .Include(p => p.ProviderTransaction)
            .Where(p => p.Id == purchaseId);

        if (tenantId is { } tid)
            query = query.Where(p => p.TenantId == tid);

        var purchase = await query.SingleOrDefaultAsync(cancellationToken);
        if (purchase is null)
            return null;

        var ledgerEntries = await db.LedgerEntries.AsNoTracking()
            .Include(e => e.LedgerLines)
            .ThenInclude(l => l.Account)
            .Where(e => e.PurchaseId == purchase.Id)
            .OrderBy(e => e.PostedAt)
            .ThenBy(e => e.Id)
            .ToListAsync(cancellationToken);

        var refunds = await db.Refunds.AsNoTracking()
            .Where(r => r.PurchaseId == purchase.Id)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);

        var disputes = await db.Disputes.AsNoTracking()
            .Where(d => d.PurchaseId == purchase.Id)
            .OrderBy(d => d.OpenedAt)
            .ToListAsync(cancellationToken);

        var providerTxIds = new HashSet<Guid> { purchase.ProviderTransactionId };
        foreach (var r in refunds)
        {
            if (r.ProviderTransactionId is { } rtx)
                providerTxIds.Add(rtx);
        }

        foreach (var e in ledgerEntries)
        {
            if (e.ProviderTransactionId is { } etx)
                providerTxIds.Add(etx);
        }

        var webhookEventIds = await db.ProviderTransactions.AsNoTracking()
            .Where(pt => providerTxIds.Contains(pt.Id) && pt.WebhookEventId != null)
            .Select(pt => pt.WebhookEventId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);

        var webhookEvents = webhookEventIds.Count == 0
            ? new List<WebhookEventDataModel>()
            : await db.WebhookEvents.AsNoTracking()
                .Include(w => w.WebhookEventPayload)
                .Where(w => webhookEventIds.Contains(w.Id))
                .OrderBy(w => w.ReceivedAt)
                .ToListAsync(cancellationToken);

        var aggregateIds = new List<Guid> { purchase.Id };
        aggregateIds.AddRange(refunds.Select(r => r.Id));
        aggregateIds.AddRange(disputes.Select(d => d.Id));

        var auditLogs = await db.PaymentsAuditLogs.AsNoTracking()
            .Where(a => a.AggregateId != null && aggregateIds.Contains(a.AggregateId.Value))
            .OrderBy(a => a.OccurredAt)
            .ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);

        var pt = purchase.ProviderTransaction;
        return new AnalyticsTransactionDetailDto(
            purchase.Id,
            purchase.TenantId,
            purchase.UserId,
            purchase.ProductId,
            purchase.PriceId,
            purchase.CheckoutSessionId,
            purchase.ItemTitle,
            purchase.ProviderAccountId,
            purchase.ProviderAccount.ProviderName,
            purchase.ExternalPaymentId,
            purchase.PresentmentAmount,
            purchase.PresentmentCurrency,
            purchase.SettlementAmount,
            purchase.SettlementCurrency,
            purchase.FxRate,
            purchase.ProviderFee,
            purchase.CommissionShare,
            purchase.Status,
            purchase.PaidAt,
            purchase.RefundedAt,
            new TransactionProviderMovementDto(
                pt.Id,
                pt.ExternalTransactionId,
                pt.Type,
                pt.Direction,
                pt.Amount,
                pt.Currency,
                pt.FeeAmount,
                pt.OccurredAt,
                pt.RecordedAt,
                pt.ExternalObjectId),
            ledgerEntries.Select(e => new TransactionLedgerEntryDto(
                e.Id,
                e.Type,
                e.PostedAt,
                e.EffectiveAt,
                e.ExternalObjectId,
                e.Description,
                e.LedgerLines.Select(l => new TransactionLedgerLineDto(
                    l.Id,
                    l.AccountId,
                    l.Account.Role,
                    l.Direction,
                    l.Amount,
                    l.Currency)).ToArray())).ToArray(),
            webhookEvents.Select(w => new TransactionWebhookManifestDto(
                w.Id,
                w.ExternalEventId,
                w.EventType,
                w.ProcessingOutcome ?? "Pending",
                w.ReceivedAt,
                w.ProcessedAt,
                w.WebhookEventPayload?.ArchiveState,
                w.WebhookEventPayload?.ArchiveObjectKey,
                w.WebhookEventPayload?.ContentHash,
                w.WebhookEventPayload?.RawContentHash,
                w.WebhookEventPayload?.ArchivedAt)).ToArray(),
            refunds.Select(r => new TransactionRefundDto(
                r.Id,
                r.Source,
                r.Amount,
                r.Currency,
                r.ProviderFeeRefunded,
                r.Status,
                r.ExternalRefundId,
                r.ReasonCode,
                r.Reason,
                r.CreatedAt,
                r.CompletedAt)).ToArray(),
            disputes.Select(d => new TransactionDisputeDto(
                d.Id,
                d.ExternalDisputeId,
                d.Amount,
                d.Currency,
                d.ProviderDisputeFee,
                d.Reason,
                d.Status,
                d.OutcomeNotes,
                d.OpenedAt,
                d.ResolvedAt)).ToArray(),
            auditLogs.Select(a => new TransactionAuditLogDto(
                a.Id,
                a.EventId,
                a.Action,
                a.ActorUserId,
                a.Payload,
                a.OccurredAt)).ToArray());
    }

    public async Task<RefundRateAnalyticsResponseDto?> GetRefundRateAsync(
        Guid? tenantId,
        Guid providerAccountId,
        string settlementCurrency,
        DateOnly fromDay,
        DateOnly toDay,
        Guid? productId,
        CancellationToken cancellationToken)
    {
        var providerAccount = await db.ProviderAccounts.AsNoTracking()
            .Where(x => x.Id == providerAccountId)
            .Select(x => new { x.ProviderName })
            .SingleOrDefaultAsync(cancellationToken);

        if (providerAccount is null)
            return null;

        var parsedProviderName = ProviderName.Create(providerAccount.ProviderName);
        var supportsProviderRefunds = !parsedProviderName.IsError
            && !capabilityRegistry.ResolveRefundProvider(parsedProviderName.Value).IsError;

        var query = db.ProductDailyPurchases.AsNoTracking()
            .Where(x => x.ProviderAccountId == providerAccountId
                        && x.SettlementCurrency == settlementCurrency
                        && x.Day >= fromDay
                        && x.Day <= toDay);

        if (tenantId is { } tid)
            query = query.Where(x => x.TenantId == tid);

        if (productId is { } pid)
            query = query.Where(x => x.ProductId == pid);

        var grouped = await query
            .GroupBy(x => x.ProductId)
            .Select(g => new
            {
                ProductId = g.Key,
                PurchaseCount = g.Sum(x => x.PurchaseCount),
                GrossAmount = g.Sum(x => x.GrossAmount),
                RefundCount = g.Sum(x => x.RefundCount),
                RefundedGrossAmount = g.Sum(x => x.RefundedGrossAmount)
            })
            .OrderByDescending(x => x.GrossAmount)
            .ThenBy(x => x.ProductId)
            .ToListAsync(cancellationToken);

        var productRows = grouped.Select(g => new RefundRateRowDto(
            g.ProductId,
            g.PurchaseCount,
            g.GrossAmount,
            g.RefundCount,
            g.RefundedGrossAmount,
            g.GrossAmount > 0m ? Math.Round(g.RefundedGrossAmount / g.GrossAmount, 6) : 0m,
            g.PurchaseCount > 0 ? Math.Round((decimal)g.RefundCount / g.PurchaseCount, 6) : 0m)).ToArray();

        var totalPurchases = productRows.Sum(x => x.PurchaseCount);
        var totalGross = productRows.Sum(x => x.GrossAmount);
        var totalRefundEvents = productRows.Sum(x => x.RefundEventCount);
        var totalRefundedGross = productRows.Sum(x => x.RefundedGrossAmount);

        return new RefundRateAnalyticsResponseDto(
            providerAccountId,
            settlementCurrency,
            tenantId,
            fromDay,
            toDay,
            providerAccount.ProviderName,
            supportsProviderRefunds,
            RefundRateCohortSemantics,
            ExcludesUnappliedReturns: true,
            totalPurchases,
            totalGross,
            totalRefundEvents,
            totalRefundedGross,
            totalGross > 0m ? Math.Round(totalRefundedGross / totalGross, 6) : 0m,
            totalPurchases > 0 ? Math.Round((decimal)totalRefundEvents / totalPurchases, 6) : 0m,
            productRows);
    }

    public async Task<TopProductsAnalyticsResponseDto> GetTopProductsAsync(
        Guid? tenantId,
        Guid providerAccountId,
        string settlementCurrency,
        DateOnly fromDay,
        DateOnly toDay,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = db.ProductDailyPurchases.AsNoTracking()
            .Where(x => x.ProviderAccountId == providerAccountId
                        && x.SettlementCurrency == settlementCurrency
                        && x.Day >= fromDay
                        && x.Day <= toDay);

        if (tenantId is { } tid)
            query = query.Where(x => x.TenantId == tid);

        var grouped = await query
            .GroupBy(x => new { x.TenantId, x.ProductId })
            .Select(g => new
            {
                g.Key.TenantId,
                g.Key.ProductId,
                PurchaseCount = g.Sum(x => x.PurchaseCount),
                GrossAmount = g.Sum(x => x.GrossAmount),
                RefundedGrossAmount = g.Sum(x => x.RefundedGrossAmount),
                CommissionAmount = g.Sum(x => x.CommissionAmount),
                NetAcademyAmount = g.Sum(x => x.NetAcademyAmount),
                RefundedNetAcademyAmount = g.Sum(x => x.RefundedNetAcademyAmount)
            })
            .ToListAsync(cancellationToken);

        var ranked = grouped
            .OrderByDescending(x => x.GrossAmount - x.RefundedGrossAmount)
            .ThenByDescending(x => x.PurchaseCount)
            .ThenBy(x => x.ProductId)
            .Take(limit)
            .ToList();

        var productIds = ranked.Select(x => x.ProductId).Distinct().ToArray();
        var titles = productIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Products.AsNoTracking()
                .Where(p => productIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.Title, cancellationToken);

        var items = ranked.Select((x, idx) => new TopProductRowDto(
            idx + 1,
            x.TenantId,
            x.ProductId,
            titles.GetValueOrDefault(x.ProductId, x.ProductId.ToString("D")),
            x.PurchaseCount,
            x.GrossAmount,
            x.RefundedGrossAmount,
            x.GrossAmount - x.RefundedGrossAmount,
            x.CommissionAmount,
            x.NetAcademyAmount,
            x.NetAcademyAmount - x.RefundedNetAcademyAmount)).ToArray();

        return new TopProductsAnalyticsResponseDto(
            providerAccountId,
            settlementCurrency,
            tenantId,
            fromDay,
            toDay,
            limit,
            items);
    }

    public Task<Guid?> FindAcademyPayableAccountIdAsync(
        Guid tenantId,
        Guid providerAccountId,
        string settlementCurrency,
        CancellationToken cancellationToken) =>
        db.LedgerAccounts.AsNoTracking()
            .Where(a => a.TenantId == tenantId
                        && a.ProviderAccountId == providerAccountId
                        && a.Role == "AcademyPayable"
                        && a.Currency == settlementCurrency)
            .Select(a => (Guid?)a.Id)
            .SingleOrDefaultAsync(cancellationToken);
}
