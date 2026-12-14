using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Payments.UnitTests.Infrastructure.ShamCash;

public sealed class ShamCashSyncWorkerTests
{
    [Fact]
    public void ShamCashOptions_uses_expected_default_polling_cadence()
    {
        var options = new ShamCashOptions();

        options.WorkerTickInterval.Should().Be(TimeSpan.FromMinutes(1));
        options.TransactionsSyncInterval.Should().Be(TimeSpan.FromMinutes(15));
        options.StaleInvoiceCheckInterval.Should().Be(TimeSpan.FromMinutes(5));
        options.HealthProbeInterval.Should().Be(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public async Task RunPassAsync_skips_idle_ticks_and_triggers_sub_intervals_on_schedule()
    {
        var accountId = Guid.NewGuid();
        var clock = new MutableClock(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
        var module = new RecordingPaymentsModule(accountId);
        var options = new ShamCashOptions
        {
            WorkerTickInterval = TimeSpan.FromMinutes(1),
            TransactionsSyncInterval = TimeSpan.FromMinutes(15),
            StaleInvoiceCheckInterval = TimeSpan.FromMinutes(5),
            HealthProbeInterval = TimeSpan.FromMinutes(15),
            DailyReconciliationInterval = TimeSpan.FromHours(24)
        };
        var worker = new ShamCashSyncWorker(module, options, clock, NullLogger<ShamCashSyncWorker>.Instance);

        // Initial pass triggers daily reconciliation and sets all last-run timestamps.
        await worker.RunPassAsync(CancellationToken.None);
        module.Ticks.Should().BeEmpty();
        module.DailyRuns.Should().HaveCount(2);

        // +1m..+4m: idle ticks must not dispatch ExecuteShamCashSyncTick.
        for (var minute = 1; minute <= 4; minute++)
        {
            clock.Now = clock.Now.AddMinutes(1);
            await worker.RunPassAsync(CancellationToken.None);
        }
        module.Ticks.Should().BeEmpty();

        // +5m: only stale invoice check is due.
        clock.Now = clock.Now.AddMinutes(1);
        await worker.RunPassAsync(CancellationToken.None);
        module.Ticks.Should().ContainSingle();
        module.Ticks[0].SyncTransactions.Should().BeFalse();
        module.Ticks[0].CheckStaleInvoices.Should().BeTrue();
        module.Ticks[0].ProbeHealthAndBalances.Should().BeFalse();

        // +6m..+14m: stale check fires again at +10m; no transactions sync or health probe yet.
        clock.Now = clock.Now.AddMinutes(4);
        await worker.RunPassAsync(CancellationToken.None);
        module.Ticks.Should().HaveCount(1);

        clock.Now = clock.Now.AddMinutes(1); // +10m
        await worker.RunPassAsync(CancellationToken.None);
        module.Ticks.Should().HaveCount(2);
        module.Ticks[1].SyncTransactions.Should().BeFalse();
        module.Ticks[1].CheckStaleInvoices.Should().BeTrue();
        module.Ticks[1].ProbeHealthAndBalances.Should().BeFalse();

        clock.Now = clock.Now.AddMinutes(4); // +14m
        await worker.RunPassAsync(CancellationToken.None);
        module.Ticks.Should().HaveCount(2);

        // +15m: transactions sync, stale check, and health probe are all due.
        clock.Now = clock.Now.AddMinutes(1);
        await worker.RunPassAsync(CancellationToken.None);
        module.Ticks.Should().HaveCount(3);
        module.Ticks[2].SyncTransactions.Should().BeTrue();
        module.Ticks[2].CheckStaleInvoices.Should().BeTrue();
        module.Ticks[2].ProbeHealthAndBalances.Should().BeTrue();
    }

    private sealed class MutableClock(DateTime now) : IClock
    {
        public DateTime Now { get; set; } = now;
    }

    private sealed class RecordingPaymentsModule(Guid accountId) : IPaymentsModule
    {
        public List<ExecuteShamCashSyncTick> Ticks { get; } = [];
        public List<RunProviderReconciliation> DailyRuns { get; } = [];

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
            switch (request)
            {
                case ListActiveShamCashSyncTargets:
                    return Task.FromResult((TResponse)(object)(ErrorOr<IReadOnlyList<Guid>>)new[] { accountId });
                case RunProviderReconciliation run:
                    DailyRuns.Add(run);
                    var dto = new ReconciliationRunDto(
                        Guid.NewGuid(),
                        accountId,
                        "sham-cash",
                        run.Kind,
                        DateTime.UtcNow,
                        DateTime.UtcNow,
                        nameof(ReconciliationRunStatus.Completed),
                        "{}",
                        run.TriggeredBy,
                        0);
                    return Task.FromResult((TResponse)(object)(ErrorOr<IReadOnlyList<ReconciliationRunDto>>)new[] { dto });
                case ExecuteShamCashSyncTick tick:
                    Ticks.Add(tick);
                    return Task.FromResult((TResponse)(object)(ErrorOr<DateTime?>)DateTime.UtcNow);
                default:
                    throw new NotSupportedException($"Unexpected request type: {request.GetType().Name}");
            }
        }

        public Task Send(MediatR.IRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Send(MediatR.IRequest request, AlphaZero.Shared.Authorization.AuthorizationContext? callerContext,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void RegisterPrivate(Microsoft.Extensions.DependencyInjection.IServiceCollection services,
            Autofac.ContainerBuilder builder) => throw new NotSupportedException();

        public void RegisterGlobal(Microsoft.Extensions.DependencyInjection.IServiceCollection services) =>
            throw new NotSupportedException();

        public void Initialize(Autofac.ILifetimeScope scope) => throw new NotSupportedException();

        public void ConfigureModuleBus(MassTransit.IBusRegistrationConfigurator configuration) =>
            throw new NotSupportedException();

        public Autofac.ILifetimeScope CreateScope() => throw new NotSupportedException();

        public T Resolve<T>() where T : notnull => throw new NotSupportedException();
    }
}
