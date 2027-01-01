using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Shared.Queries;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

public sealed class PaymentsReadStore(AppDbContext context) : IPaymentsReadStore
{
    public async Task<ProductCatalogPage> ListTenantProductsAsync(Guid tenantId, int page, int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.Products.AsNoTracking()
            .Where(product => product.TenantId == tenantId);
        var total = await query.CountAsync(cancellationToken);
        var products = await query.OrderBy(product => product.Title).ThenBy(product => product.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var productIds = products.Select(product => product.Id).ToArray();
        var pricesByProduct = productIds.Length == 0
            ? new Dictionary<Guid, List<ProductPriceSummary>>()
            : (await context.Prices.AsNoTracking()
                    .Where(price => price.TenantId == tenantId && productIds.Contains(price.ProductId))
                    .OrderByDescending(price => price.IsActive)
                    .ThenByDescending(price => price.CreatedAt)
                    .Select(price => new
                    {
                        price.ProductId,
                        Summary = new ProductPriceSummary(price.Id, price.Amount, price.Currency, price.IsActive,
                            price.CreatedAt, price.ArchivedAt)
                    })
                    .ToListAsync(cancellationToken))
                .GroupBy(item => item.ProductId)
                .ToDictionary(group => group.Key, group => group.Select(x => x.Summary).ToList());

        var items = products.Select(product => new ProductCatalogItem(
            product.Id,
            product.TenantId,
            product.ItemType,
            product.ItemId,
            product.ParentContainerId,
            product.TargetResourceArn,
            product.Title,
            product.SourceAvailability,
            product.SourceVersion,
            product.CreatedAt,
            product.UpdatedAt,
            pricesByProduct.TryGetValue(product.Id, out var prices)
                ? prices
                : Array.Empty<ProductPriceSummary>()))
            .ToArray();

        return new ProductCatalogPage(items, total, page, pageSize);
    }

    public Task<AcademyPaymentSettingsDto?> GetAcademyPaymentSettingsAsync(Guid tenantId,
        CancellationToken cancellationToken) =>
        context.AcademyPaymentSettings.AsNoTracking()
            .Where(settings => settings.TenantId == tenantId)
            .Select(settings => new AcademyPaymentSettingsDto(
                settings.Id,
                settings.TenantId,
                settings.OnlineSellingEnabled,
                settings.CommissionShare,
                settings.RefundWindowDays,
                settings.UpdatedByUserId,
                settings.CreatedAt,
                settings.UpdatedAt))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<(IReadOnlyList<RegisteredPaymentProviderDto> Providers, IReadOnlyList<ProviderAccountDto> Accounts)>
        ListPaymentProvidersAsync(CancellationToken cancellationToken)
    {
        var providers = await context.PaymentProviders.AsNoTracking()
            .OrderBy(provider => provider.Name)
            .Select(provider => new RegisteredPaymentProviderDto(
                provider.Name,
                provider.DisplayName,
                provider.IsEnabled,
                false,
                provider.CreatedAt))
            .ToListAsync(cancellationToken);

        var accounts = await context.ProviderAccounts.AsNoTracking()
            .Include(account => account.ProviderCurrencyRoutes)
            .OrderBy(account => account.ProviderName)
            .ThenBy(account => account.Environment)
            .ThenBy(account => account.Id)
            .Select(account => new ProviderAccountDto(
                account.Id,
                account.ProviderName,
                account.Environment,
                account.ExternalAccountId,
                account.Status,
                account.CredentialSecretName,
                account.WebhookSecretName,
                account.CreatedAt,
                account.UpdatedAt,
                account.ProviderCurrencyRoutes
                    .OrderBy(route => route.IntegrationCurrency)
                    .ThenBy(route => route.Id)
                    .Select(route => new ProviderRouteDto(
                        route.Id,
                        route.ProviderAccountId,
                        route.IntegrationCurrency,
                        route.SettlementCurrency,
                        route.PresentmentMode,
                        route.IsEnabled,
                        route.ShortHoldDays,
                        route.ReserveRate,
                        route.DisputeHoldDays,
                        route.RequiresDailyReconciliation))
                    .ToList()))
            .ToListAsync(cancellationToken);

        return (providers, accounts);
    }

    public async Task<PurchasePage> ListStudentPurchasesAsync(Guid tenantId, Guid userId, int page, int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.Purchases.AsNoTracking()
            .Where(purchase => purchase.TenantId == tenantId && purchase.UserId == userId);
        var total = await query.CountAsync(cancellationToken);
        var items = await query.OrderByDescending(purchase => purchase.PaidAt).ThenBy(purchase => purchase.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(purchase => new PurchaseSummary(purchase.Id, purchase.ProductId, purchase.ItemTitle,
                purchase.SettlementAmount, purchase.SettlementCurrency, purchase.Status, purchase.PaidAt))
            .ToListAsync(cancellationToken);
        return new PurchasePage(items, total, page, pageSize);
    }

    public Task<PurchaseDetail?> GetStudentPurchaseAsync(Guid tenantId, Guid userId, Guid purchaseId,
        CancellationToken cancellationToken) =>
        context.Purchases.AsNoTracking()
            .Where(purchase => purchase.Id == purchaseId && purchase.TenantId == tenantId
                && purchase.UserId == userId)
            .Select(purchase => new PurchaseDetail(purchase.Id, purchase.ProductId, purchase.PriceId,
                purchase.CheckoutSessionId, purchase.ProviderAccountId, purchase.ProviderTransactionId,
                purchase.ItemTitle, purchase.PresentmentAmount, purchase.PresentmentCurrency,
                purchase.SettlementAmount, purchase.SettlementCurrency, purchase.FxRate, purchase.ProviderFee,
                purchase.CommissionShare, purchase.ExternalPaymentId, purchase.Status, purchase.PaidAt,
                purchase.RefundedAt))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<ProviderDirectoryAccountDto>> ListProviderDirectoryAsync(
        bool includeSecretNames,
        CancellationToken cancellationToken) =>
        await context.ProviderAccounts.AsNoTracking()
            .Include(account => account.ProviderCurrencyRoutes)
            .OrderBy(account => account.ProviderName)
            .ThenBy(account => account.Environment)
            .ThenBy(account => account.Id)
            .Select(account => new ProviderDirectoryAccountDto(
                account.Id,
                account.ProviderName,
                account.Environment,
                account.Status,
                account.ProviderCurrencyRoutes
                    .OrderBy(route => route.IntegrationCurrency)
                    .ThenBy(route => route.Id)
                    .Select(route => new ProviderDirectoryRouteDto(
                        route.Id,
                        route.IntegrationCurrency,
                        route.SettlementCurrency,
                        route.PresentmentMode,
                        route.IsEnabled))
                    .ToList(),
                includeSecretNames ? account.CredentialSecretName : null,
                includeSecretNames ? account.WebhookSecretName : null))
            .ToListAsync(cancellationToken);

    public async Task<PagedResult<LedgerAccountDto>> ListLedgerAccountsAsync(
        Guid? tenantId,
        Guid? providerAccountId,
        string? currency,
        string? role,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.LedgerAccounts.AsNoTracking();

        if (tenantId is { } t && t != Guid.Empty)
            query = query.Where(a => a.TenantId == t);
        if (providerAccountId is { } pa && pa != Guid.Empty)
            query = query.Where(a => a.ProviderAccountId == pa);
        if (currency is not null)
            query = query.Where(a => a.Currency == currency);
        if (role is not null)
            query = query.Where(a => a.Role == role);

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderBy(a => a.Role)
            .ThenBy(a => a.Currency)
            .ThenBy(a => a.Name)
            .ThenBy(a => a.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(a => new LedgerAccountDto(
                a.Id,
                a.Name,
                a.Role,
                a.Type,
                a.Currency,
                a.TenantId,
                a.ProviderAccountId,
                a.IsActive,
                a.CreatedAt))
            .ToListAsync(cancellationToken);

        return new PagedResult<LedgerAccountDto>(items, total, page, pageSize);
    }

    public async Task<PagedResult<RefundSummaryDto>> ListRefundsAsync(
        Guid? tenantId,
        Guid? purchaseId,
        Guid? providerAccountId,
        string? status,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.Refunds.AsNoTracking();

        if (tenantId is { } t && t != Guid.Empty)
            query = query.Where(r => r.TenantId == t);
        if (purchaseId is { } p && p != Guid.Empty)
            query = query.Where(r => r.PurchaseId == p);
        if (providerAccountId is { } pa && pa != Guid.Empty)
            query = query.Where(r => r.ProviderAccountId == pa);
        if (status is not null)
            query = query.Where(r => r.Status == status);

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(r => r.CreatedAt)
            .ThenBy(r => r.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(r => new RefundSummaryDto(
                r.Id,
                r.PurchaseId,
                r.TenantId,
                r.ProviderAccountId,
                r.ProviderTransactionId,
                r.PaymentReviewCaseId,
                r.Source,
                r.RequestedByUserId,
                r.Reason,
                r.ReasonCode,
                r.RevokeAccess,
                r.Amount,
                r.Currency,
                r.ExternalRefundId,
                r.ProviderFeeRefunded,
                r.Status,
                r.CreatedAt,
                r.CompletedAt))
            .ToListAsync(cancellationToken);

        return new PagedResult<RefundSummaryDto>(items, total, page, pageSize);
    }

    public async Task<PagedResult<WebhookEventSummaryDto>> ListWebhookEventsAsync(
        string? providerName,
        string? state,
        DateTime? fromUtc,
        DateTime? toUtc,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        // Metadata only — MUST NOT join or load WebhookEventPayloads blobs.
        var query = context.WebhookEvents.AsNoTracking();

        if (providerName is not null)
            query = query.Where(w => w.ProviderName == providerName);

        if (state is not null)
        {
            if (string.Equals(state, "Pending", StringComparison.Ordinal))
                query = query.Where(w => w.ProcessingOutcome == null);
            else
                query = query.Where(w => w.ProcessingOutcome == state);
        }

        if (fromUtc.HasValue)
            query = query.Where(w => w.ReceivedAt >= fromUtc.Value);

        if (toUtc.HasValue)
            query = query.Where(w => w.ReceivedAt <= toUtc.Value);

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(w => w.ReceivedAt)
            .ThenBy(w => w.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(w => new WebhookEventSummaryDto(
                w.Id,
                w.ProviderName,
                w.ProviderAccountId,
                w.ExternalEventId,
                w.EventType,
                w.ExternalObjectId,
                w.SignatureVerified,
                w.Environment,
                w.Livemode,
                w.DeliveryCount,
                w.ReceivedAt,
                w.ProcessedAt,
                w.ProcessingOutcome ?? "Pending"))
            .ToListAsync(cancellationToken);

        return new PagedResult<WebhookEventSummaryDto>(items, total, page, pageSize);
    }

    public async Task<PagedResult<SettlementDto>> ListSettlementsAsync(
        Guid? tenantId,
        Guid? providerAccountId,
        string? currency,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.Settlements.AsNoTracking();

        if (tenantId is { } t && t != Guid.Empty)
            query = query.Where(s => s.TenantId == t);
        if (providerAccountId is { } pa && pa != Guid.Empty)
            query = query.Where(s => s.ProviderAccountId == pa);
        if (currency is not null)
            query = query.Where(s => s.Currency == currency);

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(s => s.RecordedAt)
            .ThenBy(s => s.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(s => new
            {
                s.Id,
                s.TenantId,
                s.ProviderAccountId,
                s.PaymentReviewCaseId,
                s.PayableAccountId,
                s.SourceAccountId,
                s.ProviderTransactionId,
                s.Amount,
                s.Currency,
                s.RecordedByUserId,
                s.ApprovedByUserId,
                s.RecordedAt,
                s.ExternalReference,
                s.DestinationSnapshot,
                s.EvidenceReference,
                s.Notes,
                LedgerEntryId = s.LedgerEntry != null ? s.LedgerEntry.Id : (Guid?)null
            })
            .ToListAsync(cancellationToken);

        var settlementIds = rows.Select(r => r.Id).ToArray();
        var staleFindingsBySettlement = new Dictionary<Guid, Guid>();
        if (settlementIds.Length > 0)
        {
            var findings = await context.ReconciliationFindings.AsNoTracking()
                .Where(f => f.Kind == "StaleSettlement"
                    && f.AggregateId != null
                    && settlementIds.Contains(f.AggregateId.Value))
                .OrderByDescending(f => f.Id)
                .Select(f => new { SettlementId = f.AggregateId!.Value, FindingId = f.Id })
                .ToListAsync(cancellationToken);

            foreach (var finding in findings)
                staleFindingsBySettlement.TryAdd(finding.SettlementId, finding.FindingId);
        }

        var items = rows
            .Select(s =>
            {
                var staleFindingId = staleFindingsBySettlement.TryGetValue(s.Id, out var fid)
                    ? fid
                    : (Guid?)null;
                return new SettlementDto(
                    s.Id,
                    s.TenantId,
                    s.ProviderAccountId,
                    s.PaymentReviewCaseId,
                    s.PayableAccountId,
                    s.SourceAccountId,
                    s.ProviderTransactionId,
                    s.Amount,
                    s.Currency,
                    s.RecordedByUserId,
                    s.ApprovedByUserId,
                    s.RecordedAt,
                    s.ExternalReference,
                    s.DestinationSnapshot,
                    s.EvidenceReference,
                    s.Notes,
                    s.LedgerEntryId,
                    staleFindingId,
                    staleFindingId.HasValue);
            })
            .ToArray();

        return new PagedResult<SettlementDto>(items, total, page, pageSize);
    }
}
