using System.Text.Json.Serialization;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Queries;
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

public sealed record ProviderDirectoryRouteDto(
    Guid Id,
    string IntegrationCurrency,
    string SettlementCurrency,
    string PresentmentMode,
    bool IsEnabled);

public sealed record ProviderDirectoryAccountDto(
    Guid Id,
    string ProviderName,
    string Environment,
    string Status,
    IReadOnlyList<ProviderDirectoryRouteDto> Routes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CredentialSecretName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WebhookSecretName = null);

public sealed record LedgerAccountDto(
    Guid Id,
    string Name,
    string Role,
    string Type,
    string Currency,
    Guid? TenantId,
    Guid? ProviderAccountId,
    bool IsActive,
    DateTime CreatedAt);

public sealed record RefundSummaryDto(
    Guid Id,
    Guid PurchaseId,
    Guid TenantId,
    Guid ProviderAccountId,
    Guid? ProviderTransactionId,
    Guid? PaymentReviewCaseId,
    string Source,
    Guid? RequestedByUserId,
    string? Reason,
    string ReasonCode,
    bool RevokeAccess,
    decimal Amount,
    string Currency,
    string? ExternalRefundId,
    decimal ProviderFeeRefunded,
    string Status,
    DateTime CreatedAt,
    DateTime? CompletedAt);

public sealed record WebhookEventSummaryDto(
    Guid Id,
    string ProviderName,
    Guid? ProviderAccountId,
    string ExternalEventId,
    string EventType,
    string? ExternalObjectId,
    bool SignatureVerified,
    string Environment,
    bool? Livemode,
    int DeliveryCount,
    DateTime ReceivedAt,
    DateTime? ProcessedAt,
    string State);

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
    Task<IReadOnlyList<ProviderDirectoryAccountDto>> ListProviderDirectoryAsync(bool includeSecretNames,
        CancellationToken cancellationToken);
    Task<PagedResult<LedgerAccountDto>> ListLedgerAccountsAsync(Guid? tenantId, Guid? providerAccountId,
        string? currency, string? role, int page, int pageSize, CancellationToken cancellationToken);
    Task<PagedResult<RefundSummaryDto>> ListRefundsAsync(Guid? tenantId, Guid? purchaseId,
        Guid? providerAccountId, string? status, int page, int pageSize, CancellationToken cancellationToken);
    Task<PagedResult<WebhookEventSummaryDto>> ListWebhookEventsAsync(string? providerName, string? state,
        DateTime? fromUtc, DateTime? toUtc, int page, int pageSize, CancellationToken cancellationToken);
    Task<PagedResult<SettlementDto>> ListSettlementsAsync(Guid? tenantId, Guid? providerAccountId,
        string? currency, int page, int pageSize, CancellationToken cancellationToken);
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

public sealed record ListProviderDirectory(bool IncludeSecretNames = false)
    : IQuery<IReadOnlyList<ProviderDirectoryAccountDto>>;

public sealed class ListProviderDirectoryHandler(IPaymentsReadStore readStore)
    : IRequestHandler<ListProviderDirectory, ErrorOr<IReadOnlyList<ProviderDirectoryAccountDto>>>
{
    public async Task<ErrorOr<IReadOnlyList<ProviderDirectoryAccountDto>>> Handle(
        ListProviderDirectory request,
        CancellationToken cancellationToken) =>
        ErrorOrFactory.From(await readStore.ListProviderDirectoryAsync(request.IncludeSecretNames, cancellationToken));
}

public sealed record ListLedgerAccounts(
    Guid? TenantId,
    Guid? ProviderAccountId,
    string? Currency,
    string? Role,
    int Page = 1,
    int PageSize = 50) : IQuery<PagedResult<LedgerAccountDto>>;

public sealed class ListLedgerAccountsHandler(IPaymentsReadStore readStore)
    : IRequestHandler<ListLedgerAccounts, ErrorOr<PagedResult<LedgerAccountDto>>>
{
    public async Task<ErrorOr<PagedResult<LedgerAccountDto>>> Handle(
        ListLedgerAccounts request,
        CancellationToken cancellationToken)
    {
        if (request.Page < 1 || request.PageSize is < 1 or > 100)
            return Error.Validation("Payments.Pagination", "Page must be >= 1 and PageSize must be between 1 and 100.");

        string? normalizedCurrency = null;
        if (!string.IsNullOrWhiteSpace(request.Currency))
        {
            normalizedCurrency = request.Currency.Trim().ToUpperInvariant();
            if (normalizedCurrency.Length != 3)
                return Error.Validation("Payments.Currency", "Currency must be a 3-letter ISO code.");
        }

        string? normalizedRole = null;
        if (!string.IsNullOrWhiteSpace(request.Role))
        {
            if (!Enum.TryParse<LedgerAccountRole>(request.Role.Trim(), ignoreCase: true, out var parsedRole)
                || !Enum.IsDefined(parsedRole))
            {
                return Error.Validation("LedgerAccount.Role", $"Invalid ledger account role '{request.Role}'.");
            }

            normalizedRole = parsedRole.ToString();
        }

        return await readStore.ListLedgerAccountsAsync(
            request.TenantId,
            request.ProviderAccountId,
            normalizedCurrency,
            normalizedRole,
            request.Page,
            request.PageSize,
            cancellationToken);
    }
}

public sealed record ListRefunds(
    Guid? TenantId,
    Guid? PurchaseId,
    Guid? ProviderAccountId,
    string? Status,
    int Page = 1,
    int PageSize = 25) : IQuery<PagedResult<RefundSummaryDto>>;

public sealed class ListRefundsHandler(IPaymentsReadStore readStore)
    : IRequestHandler<ListRefunds, ErrorOr<PagedResult<RefundSummaryDto>>>
{
    public async Task<ErrorOr<PagedResult<RefundSummaryDto>>> Handle(
        ListRefunds request,
        CancellationToken cancellationToken)
    {
        if (request.Page < 1 || request.PageSize is < 1 or > 100)
            return Error.Validation("Payments.Pagination", "Page must be >= 1 and PageSize must be between 1 and 100.");

        string? normalizedStatus = null;
        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            if (!Enum.TryParse<RefundStatus>(request.Status.Trim(), ignoreCase: true, out var parsedStatus)
                || !Enum.IsDefined(parsedStatus))
            {
                return Error.Validation("Refund.Status", $"Invalid refund status '{request.Status}'.");
            }

            normalizedStatus = parsedStatus.ToString();
        }

        return await readStore.ListRefundsAsync(
            request.TenantId,
            request.PurchaseId,
            request.ProviderAccountId,
            normalizedStatus,
            request.Page,
            request.PageSize,
            cancellationToken);
    }
}

public sealed record ListWebhookEvents(
    string? ProviderName,
    string? State,
    DateTime? FromUtc,
    DateTime? ToUtc,
    int Page = 1,
    int PageSize = 25) : IQuery<PagedResult<WebhookEventSummaryDto>>;

public sealed class ListWebhookEventsHandler(IPaymentsReadStore readStore)
    : IRequestHandler<ListWebhookEvents, ErrorOr<PagedResult<WebhookEventSummaryDto>>>
{
    public async Task<ErrorOr<PagedResult<WebhookEventSummaryDto>>> Handle(
        ListWebhookEvents request,
        CancellationToken cancellationToken)
    {
        if (request.Page < 1 || request.PageSize is < 1 or > 100)
            return Error.Validation("Payments.Pagination", "Page must be >= 1 and PageSize must be between 1 and 100.");

        DateTime? fromUtc = request.FromUtc is { } from ? PaymentTimestamps.NormalizeUtc(from) : null;
        DateTime? toUtc = request.ToUtc is { } to ? PaymentTimestamps.NormalizeUtc(to) : null;
        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value > toUtc.Value)
            return Error.Validation("Payments.DateRange", "FromUtc must be less than or equal to ToUtc.");

        string? normalizedProvider = null;
        if (!string.IsNullOrWhiteSpace(request.ProviderName))
        {
            var provider = ProviderName.Create(request.ProviderName.Trim().ToLowerInvariant());
            if (provider.IsError)
                return provider.Errors;
            normalizedProvider = provider.Value.Value;
        }

        string? normalizedState = null;
        if (!string.IsNullOrWhiteSpace(request.State))
        {
            var trimmed = request.State.Trim();
            if (string.Equals(trimmed, "Pending", StringComparison.OrdinalIgnoreCase))
            {
                normalizedState = "Pending";
            }
            else if (Enum.TryParse<WebhookProcessingOutcome>(trimmed, ignoreCase: true, out var parsedOutcome)
                && Enum.IsDefined(parsedOutcome))
            {
                normalizedState = parsedOutcome.ToString();
            }
            else
            {
                return Error.Validation(
                    "Webhook.State",
                    $"Invalid webhook state '{request.State}'. Allowed values: Pending, Processed, Duplicate, Failed, Skipped.");
            }
        }

        return await readStore.ListWebhookEventsAsync(
            normalizedProvider,
            normalizedState,
            fromUtc,
            toUtc,
            request.Page,
            request.PageSize,
            cancellationToken);
    }
}

public sealed record ListSettlements(
    Guid? TenantId,
    Guid? ProviderAccountId,
    string? Currency,
    int Page = 1,
    int PageSize = 25) : IQuery<PagedResult<SettlementDto>>;

public sealed class ListSettlementsHandler(IPaymentsReadStore readStore)
    : IRequestHandler<ListSettlements, ErrorOr<PagedResult<SettlementDto>>>
{
    public async Task<ErrorOr<PagedResult<SettlementDto>>> Handle(
        ListSettlements request,
        CancellationToken cancellationToken)
    {
        if (request.Page < 1 || request.PageSize is < 1 or > 100)
            return Error.Validation("Payments.Pagination", "Page must be >= 1 and PageSize must be between 1 and 100.");

        string? normalizedCurrency = null;
        if (!string.IsNullOrWhiteSpace(request.Currency))
        {
            normalizedCurrency = request.Currency.Trim().ToUpperInvariant();
            if (normalizedCurrency.Length != 3)
                return Error.Validation("Payments.Currency", "Currency must be a 3-letter ISO code.");
        }

        return await readStore.ListSettlementsAsync(
            request.TenantId,
            request.ProviderAccountId,
            normalizedCurrency,
            request.Page,
            request.PageSize,
            cancellationToken);
    }
}
