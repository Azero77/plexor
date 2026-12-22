using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

public sealed class PurchaseCaptureRepository(AppDbContext context) : IPurchaseCaptureRepository
{
    public async Task<CheckoutSession?> GetCheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var row = await context.CheckoutSessions
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""CheckoutSessions"" WHERE ""Id"" = {sessionId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public Task<Guid?> GetProviderAccountForRouteAsync(Guid routeId, CancellationToken cancellationToken) =>
        context.ProviderCurrencyRoutes.AsNoTracking().Where(route => route.Id == routeId)
            .Select(route => (Guid?)route.ProviderAccountId).SingleOrDefaultAsync(cancellationToken);

    public async Task<Price?> GetPriceAsync(Guid priceId, CancellationToken cancellationToken)
    {
        var row = await context.Prices.AsNoTracking().SingleOrDefaultAsync(price => price.Id == priceId, cancellationToken);
        return row is null ? null : Price.Reconstitute(row.Id, row.TenantId, row.ProductId,
            Money.Create(row.Amount, row.Currency).Value, row.CreatedByUserId, row.IsActive, row.CreatedAt, row.ArchivedAt);
    }

    public async Task<Product?> GetProductAsync(Guid productId, CancellationToken cancellationToken)
    {
        var row = await context.Products.AsNoTracking().SingleOrDefaultAsync(product => product.Id == productId, cancellationToken);
        return row is null ? null : Product.Reconstitute(row.Id, row.TenantId, row.ItemType, row.ItemId,
            row.ParentContainerId, row.TargetResourceArn, row.Title, Enum.Parse<SourceAvailability>(row.SourceAvailability),
            row.SourceVersion, row.CreatedAt, row.UpdatedAt);
    }

    public async Task<AcademyPaymentSettingsSnapshot?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var commission = await context.AcademyPaymentSettings.AsNoTracking().Where(settings => settings.TenantId == tenantId)
            .Select(settings => (decimal?)settings.CommissionShare).SingleOrDefaultAsync(cancellationToken);
        return commission is null ? null : new AcademyPaymentSettingsSnapshot(commission.Value);
    }

    public async Task<ProviderTransaction?> FindMovementAsync(Guid providerAccountId, string externalTransactionId, CancellationToken cancellationToken)
    {
        var row = await context.ProviderTransactions.AsNoTracking().SingleOrDefaultAsync(movement =>
            movement.ProviderAccountId == providerAccountId && movement.ExternalTransactionId == externalTransactionId, cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public Task LockMovementIdentityAsync(Guid providerAccountId, string externalTransactionId,
        CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.LockMovementIdentityAsync(context, providerAccountId, externalTransactionId, cancellationToken);

    public async Task AddMovementAsync(ProviderTransaction movement, CancellationToken cancellationToken) =>
        await context.ProviderTransactions.AddAsync(PaymentsPersistenceHelpers.ToDataModel(movement), cancellationToken);

    public async Task<Purchase?> FindPurchaseByMovementAsync(Guid movementId, CancellationToken cancellationToken)
    {
        var row = await context.Purchases.AsNoTracking().SingleOrDefaultAsync(purchase => purchase.ProviderTransactionId == movementId, cancellationToken);
        return row is null ? null : PaymentsPersistenceHelpers.ToDomain(row);
    }

    public async Task AddPurchaseAsync(Purchase purchase, CancellationToken cancellationToken) =>
        await context.Purchases.AddAsync(PaymentsPersistenceHelpers.ToDataModel(purchase), cancellationToken);

    public Task FlushPendingRowsAsync(CancellationToken cancellationToken) =>
        context.SaveChangesAsync(cancellationToken);

    public Task EnsureAcademyPayableAccountAsync(Guid tenantId, Guid providerAccountId, string currency, DateTime now,
        CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.EnsureAcademyPayableAccountAsync(context, tenantId, providerAccountId, currency, now, cancellationToken);

    public Task EnsureBankLedgerAccountAsync(string currency, DateTime now, CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.EnsureBankLedgerAccountAsync(context, currency, now, cancellationToken);

    public async Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetCaptureAccountsAsync(Guid tenantId,
        Guid providerAccountId, string currency, CancellationToken cancellationToken)
    {
        var rows = await context.LedgerAccounts.AsNoTracking().Where(account => account.Currency == currency
            && account.IsActive && (account.ProviderAccountId == providerAccountId || account.ProviderAccountId == null)
            && (account.TenantId == tenantId || account.TenantId == null))
            .ToListAsync(cancellationToken);
        var roleMap = new Dictionary<string, LedgerAccountRole>(StringComparer.Ordinal)
        {
            ["ProviderAsset"] = LedgerAccountRole.ProviderAsset,
            ["AcademyPayable"] = LedgerAccountRole.AcademyPayable,
            ["PlatformRevenue"] = LedgerAccountRole.PlatformRevenue,
            ["ProviderFees"] = LedgerAccountRole.ProviderFees
        };
        return rows.Where(row => roleMap.ContainsKey(row.Role)).GroupBy(row => roleMap[row.Role])
            .ToDictionary(group => group.Key, group => group.Single().Id);
    }

    public async Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetUnappliedAccountsAsync(
        Guid providerAccountId, string currency, CancellationToken cancellationToken)
    {
        var rows = await context.LedgerAccounts.AsNoTracking()
            .Where(account => account.Currency == currency
                && account.IsActive
                && account.ProviderAccountId == providerAccountId
                && account.TenantId == null
                && (account.Role == "ProviderAsset" || account.Role == "UnappliedFunds" || account.Role == "ProviderFees"))
            .ToListAsync(cancellationToken);

        var result = new Dictionary<LedgerAccountRole, Guid>();
        foreach (var row in rows)
        {
            if (Enum.TryParse<LedgerAccountRole>(row.Role, out var role))
                result[role] = row.Id;
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetPayoutAccountsAsync(
        Guid providerAccountId,
        string currency,
        CancellationToken cancellationToken)
    {
        var rows = await context.LedgerAccounts.AsNoTracking()
            .Where(account => account.Currency == currency
                && account.IsActive
                && account.TenantId == null
                && ((account.Role == "Bank" && account.ProviderAccountId == null)
                    || (account.ProviderAccountId == providerAccountId
                        && (account.Role == "ProviderAsset" || account.Role == "ProviderFees"))))
            .ToListAsync(cancellationToken);

        var result = new Dictionary<LedgerAccountRole, Guid>();
        foreach (var row in rows)
        {
            if (Enum.TryParse<LedgerAccountRole>(row.Role, out var role))
                result[role] = row.Id;
        }
        return result;
    }

    public Task<Guid?> FindLedgerEntryIdByTransactionAndTypeAsync(
        Guid providerTransactionId,
        LedgerEntryType type,
        CancellationToken cancellationToken)
    {
        var typeName = type.ToString();
        return context.LedgerEntries.AsNoTracking()
            .Where(e => e.ProviderTransactionId == providerTransactionId && e.Type == typeName)
            .Select(e => (Guid?)e.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public Task<Guid> AddAuditAsync(Guid tenantId, Guid purchaseId, Guid ledgerEntryId, string action,
        DateTime occurredAt, CancellationToken cancellationToken) =>
        AddAuditAsync(tenantId, purchaseId, action, JsonSerializer.Serialize(new { ledgerEntryId }), occurredAt,
            cancellationToken);

    public Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson,
        DateTime occurredAt, CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.AddAuditAsync(context, tenantId, aggregateId, action, payloadJson, occurredAt, cancellationToken);

    public Task AddReconciliationFindingAsync(Guid? providerAccountId, string runKind, string severity,
        string findingKind, Guid? aggregateId, string detail, DateTime now, CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.AddReconciliationFindingAsync(
            context, providerAccountId, runKind, severity, findingKind, aggregateId, detail, now, cancellationToken);

    public async Task<bool> IsMovementLinkedToApprovedCaseOrSettlementAsync(Guid movementId,
        CancellationToken cancellationToken)
    {
        var linkedCase = await context.PaymentReviewCases.AsNoTracking()
            .AnyAsync(c => (c.ProviderTransactionId == movementId || c.ResolutionProviderTransactionId == movementId)
                && (c.Status == "Approved" || c.Status == "Resolved"), cancellationToken);
        if (linkedCase) return true;

        var linkedSettlement = await context.Settlements.AsNoTracking()
            .AnyAsync(s => s.ProviderTransactionId == movementId, cancellationToken);
        if (linkedSettlement) return true;

        return await context.Refunds.AsNoTracking()
            .AnyAsync(r => r.ProviderTransactionId == movementId, cancellationToken);
    }

    public Task UpdateCheckoutSessionAsync(CheckoutSession session, CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.UpdateCheckoutSessionTripwiredAsync(context, session, cancellationToken);
}
