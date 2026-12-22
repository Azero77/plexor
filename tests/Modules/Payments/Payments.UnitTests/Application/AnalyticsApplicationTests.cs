using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Modules.Payments.Application.Validators;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settlements;
using AlphaZero.Modules.Payments.Infrastructure.Analytics;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Payments.UnitTests.Application;

public sealed class AnalyticsApplicationTests
{
    private static readonly DateTime FixedNow = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AnalyticsOptions_is_dark_safe_by_default_with_3_day_sliding_window()
    {
        var options = new AnalyticsOptions();
        options.RefreshWorkerEnabled.Should().BeFalse();
        options.GetEffectiveSlidingWindowDays().Should().Be(3);
        options.GetEffectiveRefreshInterval().Should().Be(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public async Task Rebuild_handler_rebuilds_exact_slice_when_tenant_provider_and_day_provided()
    {
        var tenantId = Guid.NewGuid();
        var providerId = Guid.NewGuid();
        var day = new DateOnly(2026, 12, 20);
        var store = new FakeAnalyticsStore();
        var handler = new RebuildProductDailyPurchasesHandler(store, new AnalyticsOptions(), new FixedClock(FixedNow));

        var result = await handler.Handle(
            new RebuildProductDailyPurchases(tenantId, providerId, day),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.SlicesRebuilt.Should().Be(1);
        result.Value.RowsWritten.Should().Be(1);
        result.Value.MinDay.Should().Be(day);
        result.Value.MaxDay.Should().Be(day);
        result.Value.RefreshedAt.Should().Be(FixedNow);
        store.RebuiltSlices.Should().ContainSingle().Which.Should().Be((tenantId, providerId, day));
    }

    [Fact]
    public async Task Rebuild_handler_uses_sliding_window_and_dirty_slices_when_unscoped()
    {
        var store = new FakeAnalyticsStore
        {
            DirtySlices =
            [
                new ProductDailyPurchaseSlice(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 12, 10)),
                new ProductDailyPurchaseSlice(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 12, 22))
            ]
        };
        var handler = new RebuildProductDailyPurchasesHandler(store, new AnalyticsOptions { SlidingWindowDays = 3 }, new FixedClock(FixedNow));

        var result = await handler.Handle(new RebuildProductDailyPurchases(), CancellationToken.None);

        result.IsError.Should().BeFalse();
        store.LastWindowStart.Should().Be(new DateOnly(2026, 12, 20));
        store.LastWindowEnd.Should().Be(new DateOnly(2026, 12, 22));
        result.Value.SlicesRebuilt.Should().Be(2);
        result.Value.MinDay.Should().Be(new DateOnly(2026, 12, 10));
        result.Value.MaxDay.Should().Be(new DateOnly(2026, 12, 22));
    }

    [Fact]
    public async Task Settlement_position_handler_evaluates_live_snapshot_via_SettlementPolicy()
    {
        var tenantId = Guid.NewGuid();
        var providerId = Guid.NewGuid();
        var payableId = Guid.NewGuid();
        var analyticsStore = new FakeAnalyticsStore { PayableAccountId = payableId };
        var settlementStore = new FakeSettlementStore(
            new SettlementPolicyDataSnapshot(
                Currency: "USD",
                LedgerBalance: 1000m,
                PendingRefundsPayable: 100m,
                RequiresDailyReconciliation: false,
                ProviderAccountStatus: ProviderAccountStatus.Active,
                HasUnresolvedCriticalBalanceDrift: false,
                LastDailyReconciliationSyncedUntilUtc: null,
                RouteRisk: new SettlementRiskParameters(ShortHoldDays: 7, ReserveRate: 0.10m, DisputeHoldDays: 90),
                OverrideRisk: new SettlementRiskOverride(ShortHoldDays: 14, ReserveRate: null, DisputeHoldDays: null),
                Captures:
                [
                    new SettlementCaptureSnapshot(
                        Guid.NewGuid(),
                        FixedNow.AddDays(-20),
                        1000m,
                        0.10m,
                        0m,
                        0m,
                        0m,
                        HasOpenRefundRequest: false)
                ],
                SettledToDate: 250m,
                LastSettlementRecordedAtUtc: FixedNow.AddDays(-5)));

        var handler = new GetSettlementPositionAnalyticsHandler(
            analyticsStore,
            settlementStore,
            new SettlementOptions(),
            new FixedClock(FixedNow));

        var result = await handler.Handle(
            new GetSettlementPositionAnalytics(tenantId, providerId, "usd"),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Currency.Should().Be("USD");
        result.Value.PayableAccountId.Should().Be(payableId);
        result.Value.LedgerBalance.Should().Be(1000m);
        result.Value.PendingRefundsPayable.Should().Be(100m);
        result.Value.RollingReserveAmount.Should().Be(90m);
        result.Value.SettleableBalance.Should().Be(810m);
        result.Value.EffectiveShortHoldDays.Should().Be(14);
        result.Value.SettledToDate.Should().Be(250m);
        result.Value.LastSettlementRecordedAtUtc.Should().Be(FixedNow.AddDays(-5));
    }

    [Fact]
    public async Task Refresh_worker_skips_when_disabled_and_sends_rebuild_command_on_RunPassAsync()
    {
        var module = new FakePaymentsModule();
        var worker = new ProductDailyPurchasesRefreshWorker(
            module,
            new AnalyticsOptions { RefreshWorkerEnabled = false },
            NullLogger<ProductDailyPurchasesRefreshWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);
        module.SentCount.Should().Be(0);

        await worker.RunPassAsync(CancellationToken.None);
        module.SentCount.Should().Be(1);
    }

    [Fact]
    public void Validators_reject_invalid_date_ranges_currency_and_limits()
    {
        var revValidator = new GetRevenueAnalyticsValidator();
        revValidator.Validate(new GetRevenueAnalytics(
            null, Guid.NewGuid(), "USD", new DateOnly(2026, 12, 22), new DateOnly(2026, 12, 20)))
            .IsValid.Should().BeFalse();

        var topValidator = new GetTopProductsAnalyticsValidator();
        topValidator.Validate(new GetTopProductsAnalytics(
            null, Guid.NewGuid(), "US", new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 22), 101))
            .IsValid.Should().BeFalse();

        var txValidator = new ListAnalyticsTransactionsValidator();
        txValidator.Validate(new ListAnalyticsTransactions(
            null, Guid.NewGuid(), "USD", Page: 0, PageSize: 200))
            .IsValid.Should().BeFalse();
    }

    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime Now => now;
        public DateOnly Today => DateOnly.FromDateTime(now);
    }

    private sealed class FakePaymentsModule : IPaymentsModule
    {
        public int SentCount { get; private set; }
        public Microsoft.Extensions.Configuration.IConfiguration? Configuration { get; set; }

        public Task<TResponse> Send<TRequest, TResponse>(MediatR.IRequest<TResponse> request,
            CancellationToken cancellationToken = default) where TRequest : MediatR.IRequest<TResponse> =>
            Send(request, cancellationToken);

        public Task<TResponse> Send<TResponse>(MediatR.IRequest<TResponse> request,
            AlphaZero.Shared.Authorization.AuthorizationContext? callerContext,
            CancellationToken cancellationToken = default) =>
            Send(request, cancellationToken);

        public Task<TResponse> Send<TResponse>(MediatR.IRequest<TResponse> request,
            CancellationToken cancellationToken = default)
        {
            SentCount++;
            if (request is RebuildProductDailyPurchases)
            {
                var dto = new RebuildProductDailyPurchasesResult(
                    1, 2, new DateOnly(2026, 12, 22), new DateOnly(2026, 12, 22), FixedNow);
                return Task.FromResult((TResponse)(object)(ErrorOr<RebuildProductDailyPurchasesResult>)dto);
            }

            throw new NotSupportedException($"Unexpected request type: {request.GetType().Name}");
        }

        public Task Send(MediatR.IRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Send(MediatR.IRequest request, AlphaZero.Shared.Authorization.AuthorizationContext? callerContext, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void RegisterPrivate(Microsoft.Extensions.DependencyInjection.IServiceCollection services, Autofac.ContainerBuilder builder) => throw new NotSupportedException();
        public void RegisterGlobal(Microsoft.Extensions.DependencyInjection.IServiceCollection services) => throw new NotSupportedException();
        public void Initialize(Autofac.ILifetimeScope scope) => throw new NotSupportedException();
        public void ConfigureModuleBus(MassTransit.IBusRegistrationConfigurator configuration) => throw new NotSupportedException();
        public Autofac.ILifetimeScope CreateScope() => throw new NotSupportedException();
        public T Resolve<T>() where T : notnull => throw new NotSupportedException();
    }

    private sealed class FakeAnalyticsStore : IAnalyticsStore
    {
        public List<(Guid TenantId, Guid ProviderAccountId, DateOnly Day)> RebuiltSlices { get; } = [];
        public IReadOnlyList<ProductDailyPurchaseSlice> DirtySlices { get; set; } = [];
        public DateOnly? LastWindowStart { get; private set; }
        public DateOnly? LastWindowEnd { get; private set; }
        public Guid? PayableAccountId { get; set; }

        public Task<int> RebuildSliceAsync(Guid tenantId, Guid providerAccountId, DateOnly day, DateTime refreshedAtUtc, CancellationToken ct)
        {
            RebuiltSlices.Add((tenantId, providerAccountId, day));
            return Task.FromResult(1);
        }

        public Task<IReadOnlyList<ProductDailyPurchaseSlice>> GetDirtySlicesAsync(DateOnly windowStartDay, DateOnly windowEndDay, CancellationToken ct)
        {
            LastWindowStart = windowStartDay;
            LastWindowEnd = windowEndDay;
            return Task.FromResult(DirtySlices);
        }

        public Task<IReadOnlyList<ProductDailyPurchaseSlice>> GetSlicesForScopeAsync(Guid? tenantId, Guid? providerAccountId, DateOnly fromDay, DateOnly toDay, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProductDailyPurchaseSlice>>([]);

        public Task<bool> ProviderAccountExistsAsync(Guid providerAccountId, CancellationToken ct) => Task.FromResult(true);

        public Task<RevenueAnalyticsResponseDto> GetRevenueAsync(Guid? tenantId, Guid providerAccountId, string settlementCurrency, DateOnly fromDay, DateOnly toDay, Guid? productId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<AnalyticsTransactionsResponseDto> ListTransactionsAsync(Guid? tenantId, Guid providerAccountId, string settlementCurrency, DateOnly? fromDay, DateOnly? toDay, string? status, int page, int pageSize, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<AnalyticsTransactionDetailDto?> GetTransactionDetailAsync(Guid purchaseId, Guid? tenantId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<RefundRateAnalyticsResponseDto?> GetRefundRateAsync(Guid? tenantId, Guid providerAccountId, string settlementCurrency, DateOnly fromDay, DateOnly toDay, Guid? productId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TopProductsAnalyticsResponseDto> GetTopProductsAsync(Guid? tenantId, Guid providerAccountId, string settlementCurrency, DateOnly fromDay, DateOnly toDay, int limit, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Guid?> FindAcademyPayableAccountIdAsync(Guid tenantId, Guid providerAccountId, string settlementCurrency, CancellationToken ct) =>
            Task.FromResult(PayableAccountId);
    }

    private sealed class FakeSettlementStore(SettlementPolicyDataSnapshot snapshot) : ISettlementStore
    {
        public Task<SettlementPolicyDataSnapshot?> GetSettlementPolicyDataAsync(Guid tenantId, Guid providerAccountId, Guid payableAccountId, string currency, CancellationToken ct) =>
            Task.FromResult<SettlementPolicyDataSnapshot?>(snapshot);

        public Task<SettlementLedgerAccountSnapshot?> GetLedgerAccountAsync(Guid accountId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SettlementLedgerAccountSnapshot?> LockPayableAccountAsync(Guid payableAccountId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SettlementProviderAccountSnapshot?> GetProviderAccountAsync(Guid providerAccountId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasInFlightSettlementCaseAsync(Guid payableAccountId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ProviderTransaction?> LockOutgoingMovementAsync(Guid movementId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsMovementLinkedToSettlementAsync(Guid movementId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Settlement?> GetSettlementByReviewCaseAsync(Guid reviewCaseId, CancellationToken ct) => throw new NotSupportedException();
        public Task AddSettlementAsync(Settlement settlement, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid> AddStaleSettlementFindingAsync(Guid providerAccountId, Guid settlementId, Guid reviewCaseId, Guid payableAccountId, decimal settledAmount, decimal settleableBalance, string currency, string reason, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson, DateTime occurredAt, CancellationToken ct) => throw new NotSupportedException();
        public Task FlushPendingRowsAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
