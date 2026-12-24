using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;
using CheckoutRow = AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities.CheckoutSessionDataModel;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

public sealed class FinanceReviewStore(AppDbContext context) : IFinanceReviewStore
{
    public async Task<ProviderTransaction?> GetMovementByIdAsync(Guid movementId, CancellationToken cancellationToken)
    {
        var row = await context.ProviderTransactions.AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == movementId, cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public async Task<ProviderTransaction?> LockIncomingMovementAsync(Guid movementId, CancellationToken cancellationToken)
    {
        var row = await context.ProviderTransactions
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""ProviderTransactions"" WHERE ""Id"" = {movementId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public async Task<ProviderTransaction?> FindMovementByExternalIdAsync(
        Guid providerAccountId,
        string externalTransactionId,
        CancellationToken cancellationToken)
    {
        var row = await context.ProviderTransactions.AsNoTracking()
            .SingleOrDefaultAsync(t =>
                t.ProviderAccountId == providerAccountId
                && t.ExternalTransactionId == externalTransactionId, cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public Task LockMovementIdentityAsync(
        Guid providerAccountId,
        string externalTransactionId,
        CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.LockMovementIdentityAsync(context, providerAccountId, externalTransactionId, cancellationToken);

    public async Task AddMovementAsync(ProviderTransaction movement, CancellationToken cancellationToken) =>
        await context.ProviderTransactions.AddAsync(PaymentsPersistenceHelpers.ToDataModel(movement), cancellationToken);

    public async Task<bool> IsOutgoingMovementLinkedAsync(Guid movementId, CancellationToken cancellationToken)
    {
        if (await context.PaymentReviewCases.AsNoTracking().AnyAsync(
                c => c.ProviderTransactionId == movementId || c.ResolutionProviderTransactionId == movementId,
                cancellationToken))
        {
            return true;
        }

        if (await context.Settlements.AsNoTracking().AnyAsync(s => s.ProviderTransactionId == movementId, cancellationToken))
            return true;

        return await context.Refunds.AsNoTracking().AnyAsync(r => r.ProviderTransactionId == movementId, cancellationToken);
    }

    public async Task<PaymentReviewCase?> GetReviewCaseAsync(Guid caseId, CancellationToken cancellationToken)
    {
        var row = await context.PaymentReviewCases.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == caseId, cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<PaymentReviewCase?> LockReviewCaseAsync(Guid caseId, CancellationToken cancellationToken)
    {
        var row = await context.PaymentReviewCases
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""PaymentReviewCases"" WHERE ""Id"" = {caseId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public Task<bool> HasOpenCaseForMovementAsync(Guid incomingMovementId, CancellationToken cancellationToken) =>
        context.PaymentReviewCases.AsNoTracking()
            .AnyAsync(c => c.ProviderTransactionId == incomingMovementId && c.Status == "Open", cancellationToken);

    public Task<bool> HasApprovedOrResolvedApplyCaseForMovementAsync(Guid incomingMovementId, CancellationToken cancellationToken) =>
        context.PaymentReviewCases.AsNoTracking()
            .AnyAsync(c => c.ProviderTransactionId == incomingMovementId
                && c.Type == "ApplyUnappliedFunds"
                && (c.Status == "Approved" || c.Status == "Resolved"), cancellationToken);

    public async Task AddReviewCaseAsync(PaymentReviewCase reviewCase, CancellationToken cancellationToken) =>
        await context.PaymentReviewCases.AddAsync(new PaymentReviewCaseDataModel
        {
            Id = reviewCase.Id,
            TenantId = reviewCase.TenantId,
            ProviderAccountId = reviewCase.ProviderAccountId,
            PayableAccountId = reviewCase.PayableAccountId,
            CheckoutSessionId = reviewCase.CheckoutSessionId,
            TargetUserId = reviewCase.TargetUserId,
            TargetProductId = reviewCase.TargetProductId,
            TargetPriceId = reviewCase.TargetPriceId,
            TargetProviderCurrencyRouteId = reviewCase.TargetProviderCurrencyRouteId,
            PurchaseId = reviewCase.PurchaseId,
            ProviderTransactionId = reviewCase.ProviderTransactionId,
            ResolutionProviderTransactionId = reviewCase.ResolutionProviderTransactionId,
            Amount = reviewCase.Amount.Amount,
            Currency = reviewCase.Amount.Currency,
            SourceAccountId = reviewCase.SourceAccountId,
            DestinationSnapshot = reviewCase.DestinationSnapshot,
            ReasonCode = reviewCase.ReasonCode,
            RevokeAccess = reviewCase.RevokeAccess,
            Type = reviewCase.Type.ToString(),
            Status = reviewCase.Status.ToString(),
            OpenedByUserId = reviewCase.OpenedByUserId,
            ApprovedByUserId = reviewCase.ApprovedByUserId,
            ProviderSupportReference = reviewCase.ProviderSupportReference,
            EvidenceReference = reviewCase.EvidenceReference,
            Resolution = reviewCase.Resolution,
            CreatedAt = reviewCase.CreatedAt,
            ResolvedAt = reviewCase.ResolvedAt,
            AdjustmentLines = SerializeAdjustmentLines(reviewCase.AdjustmentLines)
        }, cancellationToken);

    public async Task UpdateReviewCaseAsync(PaymentReviewCase reviewCase, CancellationToken cancellationToken)
    {
        if (reviewCase.ExpectedPreviousStatus is not { } expectedPrev)
            return;

        var expectedStatus = expectedPrev.ToString();
        var nextStatus = reviewCase.Status.ToString();

        var affected = await context.PaymentReviewCases
            .Where(c => c.Id == reviewCase.Id && c.Status == expectedStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(c => c.Status, nextStatus)
                .SetProperty(c => c.ApprovedByUserId, reviewCase.ApprovedByUserId)
                .SetProperty(c => c.Resolution, reviewCase.Resolution)
                .SetProperty(c => c.ResolvedAt, reviewCase.ResolvedAt)
                .SetProperty(c => c.ProviderTransactionId, reviewCase.ProviderTransactionId)
                .SetProperty(c => c.ResolutionProviderTransactionId, reviewCase.ResolutionProviderTransactionId),
                cancellationToken);

        if (affected != 1)
        {
            throw new InvalidOperationException(
                $"PaymentReviewCase {reviewCase.Id} transition from '{expectedStatus}' to '{nextStatus}' affected {affected} rows.");
        }
    }

    public async Task<UnappliedBalanceSnapshot> GetUnappliedBalanceSnapshotAsync(
        Guid incomingMovementId,
        Guid? excludeCaseId,
        CancellationToken cancellationToken)
    {
        var credited = await context.LedgerLines.AsNoTracking()
            .Where(l => l.Direction == "Credit"
                && l.Account.Role == "UnappliedFunds"
                && l.Entry.Type == "UnappliedReceipt"
                && l.Entry.ProviderTransactionId == incomingMovementId)
            .SumAsync(l => (decimal?)l.Amount, cancellationToken) ?? 0m;

        var appliedDebited = await context.LedgerLines.AsNoTracking()
            .Where(l => l.Direction == "Debit"
                && l.Account.Role == "UnappliedFunds"
                && l.Entry.Type == "ApplyUnappliedFunds"
                && l.Entry.ProviderTransactionId == incomingMovementId)
            .SumAsync(l => (decimal?)l.Amount, cancellationToken) ?? 0m;

        var caseIdsForMovement = context.PaymentReviewCases.AsNoTracking()
            .Where(c => c.ProviderTransactionId == incomingMovementId)
            .Select(c => c.Id);

        var returnedDebited = await context.LedgerLines.AsNoTracking()
            .Where(l => l.Direction == "Debit"
                && l.Account.Role == "UnappliedFunds"
                && l.Entry.Type == "ReturnUnappliedFunds"
                && l.Entry.PaymentReviewCaseId != null
                && caseIdsForMovement.Contains(l.Entry.PaymentReviewCaseId.Value))
            .SumAsync(l => (decimal?)l.Amount, cancellationToken) ?? 0m;

        var approvedUnresolved = await context.PaymentReviewCases.AsNoTracking()
            .Where(c => c.ProviderTransactionId == incomingMovementId
                && c.Status == "Approved"
                && (excludeCaseId == null || c.Id != excludeCaseId.Value))
            .SumAsync(c => (decimal?)c.Amount, cancellationToken) ?? 0m;

        return new UnappliedBalanceSnapshot(credited - appliedDebited - returnedDebited, approvedUnresolved);
    }

    public Task<bool> HasUnappliedReceiptLedgerEntryAsync(Guid incomingMovementId, CancellationToken cancellationToken) =>
        context.LedgerEntries.AsNoTracking()
            .AnyAsync(e => e.ProviderTransactionId == incomingMovementId && e.Type == "UnappliedReceipt", cancellationToken);

    public async Task<CheckoutSession?> GetCheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var row = await context.CheckoutSessions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public async Task<CheckoutSession?> LockCheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var row = await context.CheckoutSessions
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""CheckoutSessions"" WHERE ""Id"" = {sessionId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public async Task<CheckoutSession?> LockPendingSessionForUserProductAsync(
        Guid userId,
        Guid productId,
        CancellationToken cancellationToken)
    {
        var row = await context.CheckoutSessions
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""CheckoutSessions"" WHERE ""UserId"" = {userId} AND ""ProductId"" = {productId} AND ""Status"" = 'Pending' FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public Task<Guid?> FindSessionTenantByExternalCheckoutAsync(
        Guid providerAccountId,
        string externalCheckoutId,
        CancellationToken cancellationToken) =>
        context.CheckoutSessions.AsNoTracking()
            .Where(s => s.ExternalCheckoutId == externalCheckoutId
                && s.ProviderCurrencyRoute.ProviderAccountId == providerAccountId)
            .Select(s => (Guid?)s.TenantId)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task AddCheckoutSessionAsync(CheckoutSession session, CancellationToken cancellationToken) =>
        await context.CheckoutSessions.AddAsync(new CheckoutRow
        {
            Id = session.Id,
            TenantId = session.TenantId,
            UserId = session.UserId,
            ProductId = session.ProductId,
            PriceId = session.PriceId,
            ProviderCurrencyRouteId = session.ProviderCurrencyRouteId,
            ExternalCheckoutId = session.ExternalCheckoutId,
            Status = session.Status.ToString(),
            CreatedAt = session.CreatedAt,
            CompletedAt = session.CompletedAt,
            ExpiredAt = session.ExpiredAt
        }, cancellationToken);

    public Task UpdateCheckoutSessionAsync(CheckoutSession session, CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.UpdateCheckoutSessionTripwiredAsync(context, session, cancellationToken);

    public async Task<RouteAccountSnapshot?> GetRouteSnapshotAsync(Guid routeId, CancellationToken cancellationToken)
    {
        var row = await context.ProviderCurrencyRoutes.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == routeId, cancellationToken);
        return row is null
            ? null
            : new RouteAccountSnapshot(
                row.Id,
                row.ProviderAccountId,
                row.IntegrationCurrency,
                row.SettlementCurrency,
                Enum.Parse<PresentmentMode>(row.PresentmentMode),
                row.IsEnabled);
    }

    public async Task<Price?> GetPriceAsync(Guid priceId, CancellationToken cancellationToken)
    {
        var row = await context.Prices.AsNoTracking().SingleOrDefaultAsync(p => p.Id == priceId, cancellationToken);
        return row is null
            ? null
            : Price.Reconstitute(row.Id, row.TenantId, row.ProductId,
                Money.Create(row.Amount, row.Currency).Value, row.CreatedByUserId, row.IsActive, row.CreatedAt, row.ArchivedAt);
    }

    public async Task<Product?> GetProductAsync(Guid productId, CancellationToken cancellationToken)
    {
        var row = await context.Products.AsNoTracking().SingleOrDefaultAsync(p => p.Id == productId, cancellationToken);
        return row is null
            ? null
            : Product.Reconstitute(row.Id, row.TenantId, row.ItemType, row.ItemId, row.ParentContainerId,
                row.TargetResourceArn, row.Title, Enum.Parse<SourceAvailability>(row.SourceAvailability),
                row.SourceVersion, row.CreatedAt, row.UpdatedAt);
    }

    public async Task<AcademyPaymentSettingsSnapshot?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var commission = await context.AcademyPaymentSettings.AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .Select(s => (decimal?)s.CommissionShare)
            .SingleOrDefaultAsync(cancellationToken);
        return commission is null ? null : new AcademyPaymentSettingsSnapshot(commission.Value);
    }

    public async Task<Purchase?> GetPurchaseByIdAsync(Guid purchaseId, CancellationToken cancellationToken)
    {
        var row = await context.Purchases.AsNoTracking().SingleOrDefaultAsync(p => p.Id == purchaseId, cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public async Task<Purchase?> LockPurchaseAsync(Guid purchaseId, CancellationToken cancellationToken)
    {
        var row = await context.Purchases
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""Purchases"" WHERE ""Id"" = {purchaseId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public async Task<Purchase?> FindPurchaseByMovementAsync(Guid movementId, CancellationToken cancellationToken)
    {
        var row = await context.Purchases.AsNoTracking()
            .SingleOrDefaultAsync(p => p.ProviderTransactionId == movementId, cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public Task<Guid?> FindLedgerEntryIdByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken) =>
        context.LedgerEntries.AsNoTracking()
            .Where(e => e.PaymentReviewCaseId == reviewCaseId)
            .Select(e => (Guid?)e.Id)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task AddPurchaseAsync(Purchase purchase, CancellationToken cancellationToken) =>
        await context.Purchases.AddAsync(PaymentsPersistenceHelpers.ToDataModel(purchase), cancellationToken);

    public Task EnsureAcademyPayableAccountAsync(
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        DateTime now,
        CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.EnsureAcademyPayableAccountAsync(context, tenantId, providerAccountId, currency, now, cancellationToken);

    public async Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetApplyUnappliedAccountsAsync(
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        CancellationToken cancellationToken)
    {
        var rows = await context.LedgerAccounts.AsNoTracking()
            .Where(a => a.Currency == currency
                && a.IsActive
                && a.ProviderAccountId == providerAccountId
                && ((a.TenantId == null && (a.Role == "UnappliedFunds" || a.Role == "PlatformRevenue"))
                    || (a.TenantId == tenantId && a.Role == "AcademyPayable")))
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(r => Enum.Parse<LedgerAccountRole>(r.Role), r => r.Id);
    }

    public async Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetReturnUnappliedAccountsAsync(
        Guid providerAccountId,
        string currency,
        CancellationToken cancellationToken)
    {
        var rows = await context.LedgerAccounts.AsNoTracking()
            .Where(a => a.Currency == currency
                && a.IsActive
                && a.ProviderAccountId == providerAccountId
                && a.TenantId == null
                && (a.Role == "UnappliedFunds" || a.Role == "ProviderAsset"))
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(r => Enum.Parse<LedgerAccountRole>(r.Role), r => r.Id);
    }

    public async Task<IReadOnlyDictionary<Guid, LedgerAccountSummary>> GetLedgerAccountsAsync(
        Guid providerAccountId,
        IReadOnlyCollection<Guid> accountIds,
        CancellationToken cancellationToken)
    {
        if (accountIds.Count == 0)
            return new Dictionary<Guid, LedgerAccountSummary>();

        var ids = accountIds.Distinct().OrderBy(id => id).ToArray();
        var rows = await context.LedgerAccounts.AsNoTracking()
            .Where(a => ids.Contains(a.Id))
            .OrderBy(a => a.Id)
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(
            r => r.Id,
            r => new LedgerAccountSummary(
                r.Id,
                Enum.Parse<LedgerAccountRole>(r.Role),
                r.TenantId,
                r.ProviderAccountId,
                r.Currency,
                r.IsActive));
    }

    public async Task<IReadOnlyDictionary<Guid, LedgerAccountSummary>> LockLedgerAccountsAsync(
        Guid providerAccountId,
        IReadOnlyCollection<Guid> accountIds,
        CancellationToken cancellationToken)
    {
        if (accountIds.Count == 0)
            return new Dictionary<Guid, LedgerAccountSummary>();

        var ids = accountIds.Distinct().OrderBy(id => id).ToArray();
        var rows = await context.LedgerAccounts
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""LedgerAccounts"" WHERE ""Id"" = ANY({ids}) ORDER BY ""Id"" FOR NO KEY UPDATE")
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(
            r => r.Id,
            r => new LedgerAccountSummary(
                r.Id,
                Enum.Parse<LedgerAccountRole>(r.Role),
                r.TenantId,
                r.ProviderAccountId,
                r.Currency,
                r.IsActive));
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

    public async Task<UnappliedTransactionsPage> ListUnappliedTransactionsAsync(
        Guid? tenantId,
        Guid? providerAccountId,
        bool onlyWithRemainingBalance,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var filtered =
            from t in context.ProviderTransactions.AsNoTracking()
            where context.LedgerEntries.Any(e => e.ProviderTransactionId == t.Id && e.Type == "UnappliedReceipt")
                && (providerAccountId == null || t.ProviderAccountId == providerAccountId.Value)
            let original = context.LedgerLines
                .Where(l => l.Direction == "Credit"
                    && l.Account.Role == "UnappliedFunds"
                    && l.Entry.Type == "UnappliedReceipt"
                    && l.Entry.ProviderTransactionId == t.Id)
                .Select(l => (decimal?)l.Amount)
                .Sum() ?? t.Amount
            let applied = context.LedgerLines
                .Where(l => l.Direction == "Debit"
                    && l.Account.Role == "UnappliedFunds"
                    && l.Entry.Type == "ApplyUnappliedFunds"
                    && l.Entry.ProviderTransactionId == t.Id)
                .Select(l => (decimal?)l.Amount)
                .Sum() ?? 0m
            let returned = context.LedgerLines
                .Where(l => l.Direction == "Debit"
                    && l.Account.Role == "UnappliedFunds"
                    && l.Entry.Type == "ReturnUnappliedFunds"
                    && l.Entry.PaymentReviewCaseId != null
                    && context.PaymentReviewCases
                        .Where(c => c.ProviderTransactionId == t.Id)
                        .Select(c => c.Id)
                        .Contains(l.Entry.PaymentReviewCaseId.Value))
                .Select(l => (decimal?)l.Amount)
                .Sum() ?? 0m
            let sessionIdFromCheckout = context.CheckoutSessions
                .Where(s => t.ExternalPaymentId != null
                    && t.ExternalPaymentId != ""
                    && s.ExternalCheckoutId == t.ExternalPaymentId
                    && s.ProviderCurrencyRoute.ProviderAccountId == t.ProviderAccountId)
                .Select(s => (Guid?)s.Id)
                .FirstOrDefault()
            let tenantIdFromCheckout = context.CheckoutSessions
                .Where(s => t.ExternalPaymentId != null
                    && t.ExternalPaymentId != ""
                    && s.ExternalCheckoutId == t.ExternalPaymentId
                    && s.ProviderCurrencyRoute.ProviderAccountId == t.ProviderAccountId)
                .Select(s => (Guid?)s.TenantId)
                .FirstOrDefault()
            let sessionIdFromCase = context.PaymentReviewCases
                .Where(c => c.ProviderTransactionId == t.Id && c.TenantId != null)
                .Select(c => c.CheckoutSessionId)
                .FirstOrDefault()
            let tenantIdFromCase = context.PaymentReviewCases
                .Where(c => c.ProviderTransactionId == t.Id && c.TenantId != null)
                .Select(c => c.TenantId)
                .FirstOrDefault()
            let linkedSessionId = sessionIdFromCheckout ?? sessionIdFromCase
            let attributableTenantId = tenantIdFromCheckout ?? tenantIdFromCase
            let remaining = original - applied - returned
            where (!onlyWithRemainingBalance || remaining > 0m)
                && (tenantId == null || attributableTenantId == tenantId.Value)
            select new
            {
                t.Id,
                t.ProviderAccountId,
                ProviderName = t.ProviderAccount.ProviderName,
                t.ExternalTransactionId,
                t.ExternalPaymentId,
                t.ExternalObjectId,
                t.Type,
                t.Direction,
                OriginalAmount = original,
                RemainingUnappliedAmount = remaining,
                t.Currency,
                t.OccurredAt,
                t.RecordedAt,
                LinkedSessionId = linkedSessionId,
                AttributableTenantId = attributableTenantId,
            };

        var total = await filtered.CountAsync(cancellationToken);
        var items = await filtered
            .OrderByDescending(x => x.OccurredAt)
            .ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new UnappliedTransactionSummary(
                x.Id,
                x.ProviderAccountId,
                x.ProviderName,
                x.ExternalTransactionId,
                x.ExternalPaymentId,
                x.ExternalObjectId,
                x.Type,
                x.Direction,
                x.OriginalAmount,
                x.RemainingUnappliedAmount,
                context.PaymentReviewCases
                    .Where(c => c.ProviderTransactionId == x.Id && c.Status == "Approved")
                    .Select(c => (decimal?)c.Amount)
                    .Sum() ?? 0m,
                x.Currency,
                x.OccurredAt,
                x.RecordedAt,
                x.LinkedSessionId,
                x.AttributableTenantId,
                context.ReconciliationFindings
                    .Where(f => f.AggregateId == x.Id)
                    .Select(f => f.Kind)
                    .FirstOrDefault()))
            .ToListAsync(cancellationToken);

        return new UnappliedTransactionsPage(items, total, page, pageSize);
    }

    public async Task<PaymentReviewCasesPage> ListReviewCasesAsync(
        Guid? tenantId,
        PaymentReviewCaseStatus? status,
        PaymentReviewCaseType? type,
        Guid? providerAccountId,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.PaymentReviewCases.AsNoTracking();

        if (tenantId is { } tid)
            query = query.Where(c => c.TenantId == tid);
        if (status is { } s)
            query = query.Where(c => c.Status == s.ToString());
        if (type is { } t)
            query = query.Where(c => c.Type == t.ToString());
        if (providerAccountId is { } pid)
            query = query.Where(c => c.ProviderAccountId == pid);

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(c => ToDto(c))
            .ToListAsync(cancellationToken);

        return new PaymentReviewCasesPage(items, total, page, pageSize);
    }

    public Task<PaymentReviewCaseDto?> GetReviewCaseDtoAsync(Guid caseId, CancellationToken cancellationToken) =>
        context.PaymentReviewCases.AsNoTracking()
            .Where(c => c.Id == caseId)
            .Select(c => ToDto(c))
            .SingleOrDefaultAsync(cancellationToken);

    private static PaymentReviewCaseDto ToDto(PaymentReviewCaseDataModel row) => new(
        row.Id,
        row.TenantId,
        row.ProviderAccountId,
        row.PayableAccountId,
        row.CheckoutSessionId,
        row.TargetUserId,
        row.TargetProductId,
        row.TargetPriceId,
        row.TargetProviderCurrencyRouteId,
        row.PurchaseId,
        row.ProviderTransactionId,
        row.ResolutionProviderTransactionId,
        row.Amount,
        row.Currency,
        row.Type,
        row.Status,
        row.OpenedByUserId,
        row.ApprovedByUserId,
        row.ProviderSupportReference,
        row.EvidenceReference,
        row.Resolution,
        row.CreatedAt,
        row.ResolvedAt,
        DeserializeAdjustmentLineDtos(row.AdjustmentLines));

    private static PaymentReviewCase ToDomain(PaymentReviewCaseDataModel row) =>
        PaymentReviewCase.Reconstitute(
            row.Id,
            row.TenantId,
            row.ProviderAccountId,
            row.PayableAccountId,
            row.CheckoutSessionId,
            row.TargetUserId,
            row.TargetProductId,
            row.TargetPriceId,
            row.TargetProviderCurrencyRouteId,
            row.PurchaseId,
            row.ProviderTransactionId,
            row.ResolutionProviderTransactionId,
            Money.Create(row.Amount, row.Currency).Value,
            row.SourceAccountId,
            row.DestinationSnapshot,
            row.ReasonCode,
            row.RevokeAccess,
            Enum.Parse<PaymentReviewCaseType>(row.Type),
            Enum.Parse<PaymentReviewCaseStatus>(row.Status),
            row.OpenedByUserId,
            row.ApprovedByUserId,
            row.ProviderSupportReference,
            row.EvidenceReference,
            row.Resolution,
            row.CreatedAt,
            row.ResolvedAt,
            DeserializeAdjustmentLines(row.AdjustmentLines));

    private static readonly JsonSerializerOptions AdjustmentJsonOptions = new(JsonSerializerDefaults.Web);

    private static string? SerializeAdjustmentLines(IReadOnlyList<ManualAdjustmentLine>? lines)
    {
        if (lines is null) return null;
        var dtos = lines.Select(l => new ManualAdjustmentLineDto(
            l.AccountId, l.Direction.ToString(), l.Amount.Amount, l.Amount.Currency)).ToArray();
        return JsonSerializer.Serialize(dtos, AdjustmentJsonOptions);
    }

    private static IReadOnlyList<ManualAdjustmentLineDto>? DeserializeAdjustmentLineDtos(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<ManualAdjustmentLineDto[]>(json, AdjustmentJsonOptions);
    }

    private static IReadOnlyList<ManualAdjustmentLine>? DeserializeAdjustmentLines(string? json)
    {
        var dtos = DeserializeAdjustmentLineDtos(json);
        if (dtos is null) return null;
        return dtos.Select(d => new ManualAdjustmentLine(
            d.AccountId,
            Enum.Parse<LedgerDirection>(d.Direction),
            Money.Create(d.Amount, d.Currency).Value)).ToArray();
    }
}
