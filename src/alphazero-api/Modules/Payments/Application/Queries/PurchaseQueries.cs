using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Shared.Application;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Queries;

public sealed record ProductPriceSummary(
    Guid PriceId,
    decimal Amount,
    string Currency,
    bool IsActive,
    DateTime CreatedAt,
    DateTime? ArchivedAt);

public sealed record ProductCatalogItem(
    Guid ProductId,
    Guid TenantId,
    string ItemType,
    Guid ItemId,
    Guid? ParentContainerId,
    string TargetResourceArn,
    string Title,
    string SourceAvailability,
    long SourceVersion,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    IReadOnlyList<ProductPriceSummary> Prices);

public sealed record ProductCatalogPage(IReadOnlyList<ProductCatalogItem> Items, int TotalCount, int Page, int PageSize);

public sealed record AcademyPaymentSettingsDto(
    Guid Id,
    Guid TenantId,
    bool OnlineSellingEnabled,
    decimal CommissionShare,
    short? RefundWindowDays,
    Guid? UpdatedByUserId,
    DateTime CreatedAt,
    DateTime? UpdatedAt);

public sealed record ProviderRouteDto(
    Guid Id,
    Guid ProviderAccountId,
    string IntegrationCurrency,
    string SettlementCurrency,
    string PresentmentMode,
    bool IsEnabled,
    short ShortHoldDays,
    decimal ReserveRate,
    short DisputeHoldDays,
    bool RequiresDailyReconciliation);

public sealed record ProviderAccountDto(
    Guid Id,
    string ProviderName,
    string Environment,
    string ExternalAccountId,
    string Status,
    string CredentialSecretName,
    string WebhookSecretName,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    IReadOnlyList<ProviderRouteDto> Routes);

public sealed record RegisteredPaymentProviderDto(
    string Name,
    string DisplayName,
    bool IsEnabled,
    bool AdapterRegistered,
    DateTime CreatedAt);

public sealed record PaymentProvidersCatalog(
    IReadOnlyList<RegisteredPaymentProviderDto> Providers,
    IReadOnlyList<ProviderAccountDto> Accounts);

public sealed record PurchaseSummary(
    Guid PurchaseId,
    Guid ProductId,
    string ItemTitle,
    decimal SettlementAmount,
    string SettlementCurrency,
    string Status,
    DateTime PaidAt);

public sealed record PurchaseDetail(
    Guid PurchaseId,
    Guid ProductId,
    Guid PriceId,
    Guid CheckoutSessionId,
    Guid ProviderAccountId,
    Guid ProviderTransactionId,
    string ItemTitle,
    decimal PresentmentAmount,
    string PresentmentCurrency,
    decimal SettlementAmount,
    string SettlementCurrency,
    decimal? FxRate,
    decimal ProviderFee,
    decimal CommissionShare,
    string ExternalPaymentId,
    string Status,
    DateTime PaidAt,
    DateTime? RefundedAt);

public sealed record PurchasePage(IReadOnlyList<PurchaseSummary> Items, int TotalCount, int Page, int PageSize);

public interface IPaymentsReadStore
{
    Task<ProductCatalogPage> ListTenantProductsAsync(Guid tenantId, int page, int pageSize,
        CancellationToken cancellationToken);
    Task<AcademyPaymentSettingsDto?> GetAcademyPaymentSettingsAsync(Guid tenantId,
        CancellationToken cancellationToken);
    Task<(IReadOnlyList<RegisteredPaymentProviderDto> Providers, IReadOnlyList<ProviderAccountDto> Accounts)>
        ListPaymentProvidersAsync(CancellationToken cancellationToken);
    Task<PurchasePage> ListStudentPurchasesAsync(Guid tenantId, Guid userId, int page, int pageSize,
        CancellationToken cancellationToken);
    Task<PurchaseDetail?> GetStudentPurchaseAsync(Guid tenantId, Guid userId, Guid purchaseId,
        CancellationToken cancellationToken);
}

public sealed record ListTenantProducts(Guid TenantId, int Page = 1, int PageSize = 25)
    : IQuery<ProductCatalogPage>;

public sealed class ListTenantProductsHandler(IPaymentsReadStore readStore)
    : IRequestHandler<ListTenantProducts, ErrorOr<ProductCatalogPage>>
{
    public async Task<ErrorOr<ProductCatalogPage>> Handle(ListTenantProducts request,
        CancellationToken cancellationToken)
    {
        if (request.TenantId == Guid.Empty || request.Page < 1 || request.PageSize is < 1 or > 100)
            return Error.Validation("Payments.QueryScope", "Tenant and a page size from 1 to 100 are required.");
        return await readStore.ListTenantProductsAsync(request.TenantId, request.Page, request.PageSize, cancellationToken);
    }
}

public sealed record GetAcademyPaymentSettings(Guid TenantId) : IQuery<AcademyPaymentSettingsDto>;

public sealed class GetAcademyPaymentSettingsHandler(IPaymentsReadStore readStore)
    : IRequestHandler<GetAcademyPaymentSettings, ErrorOr<AcademyPaymentSettingsDto>>
{
    public async Task<ErrorOr<AcademyPaymentSettingsDto>> Handle(GetAcademyPaymentSettings request,
        CancellationToken cancellationToken)
    {
        if (request.TenantId == Guid.Empty)
            return Error.Validation("Payments.QueryScope", "Tenant identity is required.");
        var settings = await readStore.GetAcademyPaymentSettingsAsync(request.TenantId, cancellationToken);
        return settings is null
            ? Error.NotFound("AcademyPaymentSettings.NotFound", "Academy payment settings were not found.")
            : settings;
    }
}

public sealed record ListPaymentProviders : IQuery<PaymentProvidersCatalog>;

public sealed class ListPaymentProvidersHandler(
    IPaymentsReadStore readStore,
    IProviderCapabilityRegistry capabilities)
    : IRequestHandler<ListPaymentProviders, ErrorOr<PaymentProvidersCatalog>>
{
    public async Task<ErrorOr<PaymentProvidersCatalog>> Handle(ListPaymentProviders request,
        CancellationToken cancellationToken)
    {
        var (providers, accounts) = await readStore.ListPaymentProvidersAsync(cancellationToken);
        var enrichedProviders = providers
            .Select(provider => provider with { AdapterRegistered = capabilities.IsProviderRegistered(provider.Name) })
            .ToArray();
        return new PaymentProvidersCatalog(enrichedProviders, accounts);
    }
}

public sealed record ListStudentPurchases(Guid TenantId, Guid UserId, int Page = 1, int PageSize = 25)
    : IQuery<PurchasePage>;

public sealed class ListStudentPurchasesHandler(IPaymentsReadStore readStore)
    : IRequestHandler<ListStudentPurchases, ErrorOr<PurchasePage>>
{
    public async Task<ErrorOr<PurchasePage>> Handle(ListStudentPurchases request,
        CancellationToken cancellationToken)
    {
        if (request.TenantId == Guid.Empty || request.UserId == Guid.Empty || request.Page < 1
            || request.PageSize is < 1 or > 100)
            return Error.Validation("Payments.QueryScope", "Tenant, user, and a page size from 1 to 100 are required.");
        return await readStore.ListStudentPurchasesAsync(request.TenantId, request.UserId, request.Page,
            request.PageSize, cancellationToken);
    }
}

public sealed record GetStudentPurchase(Guid TenantId, Guid UserId, Guid PurchaseId) : IQuery<PurchaseDetail>;

public sealed class GetStudentPurchaseHandler(IPaymentsReadStore readStore)
    : IRequestHandler<GetStudentPurchase, ErrorOr<PurchaseDetail>>
{
    public async Task<ErrorOr<PurchaseDetail>> Handle(GetStudentPurchase request,
        CancellationToken cancellationToken)
    {
        if (request.TenantId == Guid.Empty || request.UserId == Guid.Empty || request.PurchaseId == Guid.Empty)
            return Error.Validation("Payments.QueryScope", "Tenant, user, and Purchase identities are required.");
        var purchase = await readStore.GetStudentPurchaseAsync(request.TenantId, request.UserId,
            request.PurchaseId, cancellationToken);
        return purchase is null
            ? Error.NotFound("Purchase.NotFound", "Purchase was not found.")
            : purchase;
    }
}
