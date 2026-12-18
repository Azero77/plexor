using AlphaZero.Modules.Payments.Application.Queries;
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
}
