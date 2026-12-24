using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Analytics;

public sealed record RebuildProductDailyPurchases(
    Guid? TenantId = null,
    Guid? ProviderAccountId = null,
    DateOnly? Day = null,
    DateOnly? FromDay = null,
    DateOnly? ToDay = null) : ICommand<RebuildProductDailyPurchasesResult>;

public sealed record GetRevenueAnalytics(
    Guid? TenantId,
    Guid ProviderAccountId,
    string SettlementCurrency,
    DateOnly FromDay,
    DateOnly ToDay,
    Guid? ProductId = null) : IQuery<RevenueAnalyticsResponseDto>;

public sealed record ListAnalyticsTransactions(
    Guid? TenantId,
    Guid ProviderAccountId,
    string SettlementCurrency,
    DateOnly? FromDay = null,
    DateOnly? ToDay = null,
    string? Status = null,
    int Page = 1,
    int PageSize = 25) : IQuery<AnalyticsTransactionsResponseDto>;

public sealed record GetAnalyticsTransactionDetail(
    Guid PurchaseId,
    Guid? TenantId = null) : IQuery<AnalyticsTransactionDetailDto>;

public sealed record GetRefundRateAnalytics(
    Guid? TenantId,
    Guid ProviderAccountId,
    string SettlementCurrency,
    DateOnly FromDay,
    DateOnly ToDay,
    Guid? ProductId = null) : IQuery<RefundRateAnalyticsResponseDto>;

public sealed record GetTopProductsAnalytics(
    Guid? TenantId,
    Guid ProviderAccountId,
    string SettlementCurrency,
    DateOnly FromDay,
    DateOnly ToDay,
    int Limit = 10) : IQuery<TopProductsAnalyticsResponseDto>;

public sealed record GetSettlementPositionAnalytics(
    Guid TenantId,
    Guid ProviderAccountId,
    string SettlementCurrency) : IQuery<SettlementPositionAnalyticsDto>;

public sealed class RebuildProductDailyPurchasesHandler(
    IAnalyticsStore store,
    AnalyticsOptions options,
    IClock clock) : IRequestHandler<RebuildProductDailyPurchases, ErrorOr<RebuildProductDailyPurchasesResult>>
{
    public async Task<ErrorOr<RebuildProductDailyPurchasesResult>> Handle(
        RebuildProductDailyPurchases request,
        CancellationToken cancellationToken)
    {
        var refreshedAt = PaymentTimestamps.NormalizeUtc(clock.Now);
        var todayUtc = DateOnly.FromDateTime(refreshedAt);

        IReadOnlyList<ProductDailyPurchaseSlice> slices;
        if (request.TenantId is { } tenantId && tenantId != Guid.Empty
            && request.ProviderAccountId is { } providerAccountId && providerAccountId != Guid.Empty
            && request.Day is { } exactDay)
        {
            slices = [new ProductDailyPurchaseSlice(tenantId, providerAccountId, exactDay)];
        }
        else if (request.Day is { } singleDay)
        {
            slices = await store.GetSlicesForScopeAsync(
                request.TenantId,
                request.ProviderAccountId,
                singleDay,
                singleDay,
                cancellationToken);
        }
        else if (request.FromDay.HasValue || request.ToDay.HasValue)
        {
            var fromDay = request.FromDay ?? todayUtc.AddDays(-(options.GetEffectiveSlidingWindowDays() - 1));
            var toDay = request.ToDay ?? todayUtc;
            if (fromDay > toDay)
            {
                return Error.Validation("Analytics.InvalidDateRange", "FromDay must be less than or equal to ToDay.");
            }

            slices = await store.GetSlicesForScopeAsync(
                request.TenantId,
                request.ProviderAccountId,
                fromDay,
                toDay,
                cancellationToken);
        }
        else
        {
            var windowEnd = todayUtc;
            var windowStart = todayUtc.AddDays(-(options.GetEffectiveSlidingWindowDays() - 1));
            slices = await store.GetDirtySlicesAsync(windowStart, windowEnd, cancellationToken);
        }

        var rowsWritten = 0;
        DateOnly? minDay = null;
        DateOnly? maxDay = null;

        foreach (var slice in slices)
        {
            rowsWritten += await store.RebuildSliceAsync(
                slice.TenantId,
                slice.ProviderAccountId,
                slice.Day,
                refreshedAt,
                cancellationToken);

            if (minDay is null || slice.Day < minDay.Value)
                minDay = slice.Day;
            if (maxDay is null || slice.Day > maxDay.Value)
                maxDay = slice.Day;
        }

        return new RebuildProductDailyPurchasesResult(
            slices.Count,
            rowsWritten,
            minDay,
            maxDay,
            refreshedAt);
    }
}

public sealed class GetRevenueAnalyticsHandler(IAnalyticsStore store)
    : IRequestHandler<GetRevenueAnalytics, ErrorOr<RevenueAnalyticsResponseDto>>
{
    public async Task<ErrorOr<RevenueAnalyticsResponseDto>> Handle(
        GetRevenueAnalytics request,
        CancellationToken cancellationToken)
    {
        if (request.FromDay > request.ToDay)
            return Error.Validation("Analytics.InvalidDateRange", "FromDay must be less than or equal to ToDay.");

        var currency = request.SettlementCurrency.Trim().ToUpperInvariant();
        if (!await store.ProviderAccountExistsAsync(request.ProviderAccountId, cancellationToken))
            return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        return await store.GetRevenueAsync(
            request.TenantId,
            request.ProviderAccountId,
            currency,
            request.FromDay,
            request.ToDay,
            request.ProductId,
            cancellationToken);
    }
}

public sealed class ListAnalyticsTransactionsHandler(IAnalyticsStore store)
    : IRequestHandler<ListAnalyticsTransactions, ErrorOr<AnalyticsTransactionsResponseDto>>
{
    public async Task<ErrorOr<AnalyticsTransactionsResponseDto>> Handle(
        ListAnalyticsTransactions request,
        CancellationToken cancellationToken)
    {
        if (request.FromDay.HasValue && request.ToDay.HasValue && request.FromDay > request.ToDay)
            return Error.Validation("Analytics.InvalidDateRange", "FromDay must be less than or equal to ToDay.");

        var currency = request.SettlementCurrency.Trim().ToUpperInvariant();
        if (!await store.ProviderAccountExistsAsync(request.ProviderAccountId, cancellationToken))
            return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        return await store.ListTransactionsAsync(
            request.TenantId,
            request.ProviderAccountId,
            currency,
            request.FromDay,
            request.ToDay,
            request.Status,
            request.Page,
            request.PageSize,
            cancellationToken);
    }
}

public sealed class GetAnalyticsTransactionDetailHandler(IAnalyticsStore store)
    : IRequestHandler<GetAnalyticsTransactionDetail, ErrorOr<AnalyticsTransactionDetailDto>>
{
    public async Task<ErrorOr<AnalyticsTransactionDetailDto>> Handle(
        GetAnalyticsTransactionDetail request,
        CancellationToken cancellationToken)
    {
        var detail = await store.GetTransactionDetailAsync(request.PurchaseId, request.TenantId, cancellationToken);
        if (detail is null)
            return Error.NotFound("Purchase.NotFound", "Purchase was not found.");

        return detail;
    }
}

public sealed class GetRefundRateAnalyticsHandler(IAnalyticsStore store)
    : IRequestHandler<GetRefundRateAnalytics, ErrorOr<RefundRateAnalyticsResponseDto>>
{
    public async Task<ErrorOr<RefundRateAnalyticsResponseDto>> Handle(
        GetRefundRateAnalytics request,
        CancellationToken cancellationToken)
    {
        if (request.FromDay > request.ToDay)
            return Error.Validation("Analytics.InvalidDateRange", "FromDay must be less than or equal to ToDay.");

        var currency = request.SettlementCurrency.Trim().ToUpperInvariant();
        var result = await store.GetRefundRateAsync(
            request.TenantId,
            request.ProviderAccountId,
            currency,
            request.FromDay,
            request.ToDay,
            request.ProductId,
            cancellationToken);

        return result is null
            ? Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.")
            : result;
    }
}

public sealed class GetTopProductsAnalyticsHandler(IAnalyticsStore store)
    : IRequestHandler<GetTopProductsAnalytics, ErrorOr<TopProductsAnalyticsResponseDto>>
{
    public async Task<ErrorOr<TopProductsAnalyticsResponseDto>> Handle(
        GetTopProductsAnalytics request,
        CancellationToken cancellationToken)
    {
        if (request.FromDay > request.ToDay)
            return Error.Validation("Analytics.InvalidDateRange", "FromDay must be less than or equal to ToDay.");

        var currency = request.SettlementCurrency.Trim().ToUpperInvariant();
        if (!await store.ProviderAccountExistsAsync(request.ProviderAccountId, cancellationToken))
            return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        return await store.GetTopProductsAsync(
            request.TenantId,
            request.ProviderAccountId,
            currency,
            request.FromDay,
            request.ToDay,
            request.Limit,
            cancellationToken);
    }
}

public sealed class GetSettlementPositionAnalyticsHandler(
    IAnalyticsStore analyticsStore,
    ISettlementStore settlementStore,
    SettlementOptions settlementOptions,
    IClock clock) : IRequestHandler<GetSettlementPositionAnalytics, ErrorOr<SettlementPositionAnalyticsDto>>
{
    public async Task<ErrorOr<SettlementPositionAnalyticsDto>> Handle(
        GetSettlementPositionAnalytics request,
        CancellationToken cancellationToken)
    {
        var currency = request.SettlementCurrency.Trim().ToUpperInvariant();
        var payableAccountId = await analyticsStore.FindAcademyPayableAccountIdAsync(
            request.TenantId,
            request.ProviderAccountId,
            currency,
            cancellationToken);

        if (payableAccountId is null)
        {
            return Error.NotFound(
                "Settlement.PayableAccountNotFound",
                "AcademyPayable Ledger account was not found for this Tenant, ProviderAccount, and Currency.");
        }

        var snapshot = await settlementStore.GetSettlementPolicyDataAsync(
            request.TenantId,
            request.ProviderAccountId,
            payableAccountId.Value,
            currency,
            cancellationToken);

        if (snapshot is null)
        {
            return Error.NotFound(
                "Settlement.RoutePolicyMissing",
                "Provider currency route policy was not found for this ProviderAccount and Currency.");
        }

        var evaluatedAtUtc = PaymentTimestamps.NormalizeUtc(clock.Now);
        var evaluated = SettlementPolicyEvaluator.EvaluateFromSnapshot(snapshot, settlementOptions, evaluatedAtUtc);
        if (evaluated.IsError)
            return evaluated.Errors;

        var pos = evaluated.Value;
        return new SettlementPositionAnalyticsDto(
            request.TenantId,
            request.ProviderAccountId,
            payableAccountId.Value,
            pos.Currency,
            pos.LedgerBalance,
            pos.PendingRefundsPayable,
            pos.OpenRefundRequestsPayable,
            pos.ShortHoldAmount,
            pos.RollingReserveAmount,
            pos.UncoveredCaptureHoldAmount,
            pos.SettleableBalance,
            pos.IsAccountBlocked,
            pos.AccountBlockReason,
            pos.EffectiveShortHoldDays,
            pos.EffectiveReserveRate,
            pos.EffectiveDisputeHoldDays,
            pos.LastDailyReconciliationSyncedUntilUtc,
            snapshot.SettledToDate,
            snapshot.LastSettlementRecordedAtUtc,
            evaluatedAtUtc);
    }
}
