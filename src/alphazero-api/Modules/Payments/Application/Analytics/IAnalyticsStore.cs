namespace AlphaZero.Modules.Payments.Application.Analytics;

public interface IAnalyticsStore
{
    Task<int> RebuildSliceAsync(
        Guid tenantId,
        Guid providerAccountId,
        DateOnly day,
        DateTime refreshedAtUtc,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ProductDailyPurchaseSlice>> GetDirtySlicesAsync(
        DateOnly windowStartDay,
        DateOnly windowEndDay,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ProductDailyPurchaseSlice>> GetSlicesForScopeAsync(
        Guid? tenantId,
        Guid? providerAccountId,
        DateOnly fromDay,
        DateOnly toDay,
        CancellationToken cancellationToken);

    Task<bool> ProviderAccountExistsAsync(Guid providerAccountId, CancellationToken cancellationToken);

    Task<RevenueAnalyticsResponseDto> GetRevenueAsync(
        Guid? tenantId,
        Guid providerAccountId,
        string settlementCurrency,
        DateOnly fromDay,
        DateOnly toDay,
        Guid? productId,
        CancellationToken cancellationToken);

    Task<AnalyticsTransactionsResponseDto> ListTransactionsAsync(
        Guid? tenantId,
        Guid providerAccountId,
        string settlementCurrency,
        DateOnly? fromDay,
        DateOnly? toDay,
        string? status,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    Task<AnalyticsTransactionDetailDto?> GetTransactionDetailAsync(
        Guid purchaseId,
        Guid? tenantId,
        CancellationToken cancellationToken);

    Task<RefundRateAnalyticsResponseDto?> GetRefundRateAsync(
        Guid? tenantId,
        Guid providerAccountId,
        string settlementCurrency,
        DateOnly fromDay,
        DateOnly toDay,
        Guid? productId,
        CancellationToken cancellationToken);

    Task<TopProductsAnalyticsResponseDto> GetTopProductsAsync(
        Guid? tenantId,
        Guid providerAccountId,
        string settlementCurrency,
        DateOnly fromDay,
        DateOnly toDay,
        int limit,
        CancellationToken cancellationToken);

    Task<Guid?> FindAcademyPayableAccountIdAsync(
        Guid tenantId,
        Guid providerAccountId,
        string settlementCurrency,
        CancellationToken cancellationToken);
}
