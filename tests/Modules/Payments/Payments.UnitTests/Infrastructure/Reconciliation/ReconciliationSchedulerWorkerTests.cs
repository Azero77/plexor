using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Modules.Payments.Infrastructure.Reconciliation;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Payments.UnitTests.Infrastructure.Reconciliation;

public sealed class ReconciliationSchedulerWorkerTests
{
    [Fact]
    public void Options_default_to_disabled_dark_safe()
    {
        var options = new ReconciliationSchedulerOptions();
        options.Enabled.Should().BeFalse();
        options.LedgerInternalInterval.Should().BeGreaterThan(TimeSpan.Zero);
        options.MirrorVsCoursesInterval.Should().BeGreaterThan(TimeSpan.Zero);
        options.StaleSessionsInterval.Should().BeGreaterThan(TimeSpan.Zero);
        options.UnappliedReceiptsInterval.Should().BeGreaterThan(TimeSpan.Zero);
        options.NegativePayablesInterval.Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task ExecuteAsync_is_noop_when_disabled()
    {
        var clock = new MutableClock(new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc));
        var module = new RecordingPaymentsModule();
        var options = new ReconciliationSchedulerOptions
        {
            Enabled = false,
            TickInterval = TimeSpan.FromMilliseconds(15)
        };

        using var worker = new ReconciliationSchedulerWorker(
            module, options, clock, NullLogger<ReconciliationSchedulerWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(50);
        await worker.StopAsync(CancellationToken.None);

        module.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task RunPassAsync_runs_all_five_kinds_and_respects_per_kind_intervals()
    {
        var start = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        var clock = new MutableClock(start);
        var module = new RecordingPaymentsModule();
        var options = new ReconciliationSchedulerOptions
        {
            Enabled = true,
            LedgerInternalInterval = TimeSpan.FromHours(1),
            MirrorVsCoursesInterval = TimeSpan.FromHours(6),
            StaleSessionsInterval = TimeSpan.FromMinutes(30),
            UnappliedReceiptsInterval = TimeSpan.FromHours(1),
            NegativePayablesInterval = TimeSpan.FromMinutes(30)
        };

        using var worker = new ReconciliationSchedulerWorker(
            module, options, clock, NullLogger<ReconciliationSchedulerWorker>.Instance);

        await worker.RunPassAsync(CancellationToken.None);
        module.Commands.Select(c => c.Kind).Should().BeEquivalentTo(ReconciliationSchedulerWorker.ScheduledKinds);
        module.Commands.Should().OnlyContain(c => c.TriggeredBy == nameof(ReconciliationSchedulerWorker));

        module.Commands.Clear();
        clock.UtcNow = start.AddMinutes(10);
        await worker.RunPassAsync(CancellationToken.None);
        module.Commands.Should().BeEmpty();

        clock.UtcNow = start.AddMinutes(31);
        await worker.RunPassAsync(CancellationToken.None);
        module.Commands.Select(c => c.Kind).Should().BeEquivalentTo(
        [
            ReconciliationRunKind.StaleSessions,
            ReconciliationRunKind.NegativePayables
        ]);
    }

    [Fact]
    public async Task RunPassAsync_does_not_overlap_concurrent_executions_and_releases_lock()
    {
        var clock = new MutableClock(new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = 0;
        var maxInFlight = 0;
        var first = true;

        var module = new RecordingPaymentsModule(async (cmd, ct) =>
        {
            var current = Interlocked.Increment(ref inFlight);
            int observed;
            do
            {
                observed = Volatile.Read(ref maxInFlight);
            } while (current > observed && Interlocked.CompareExchange(ref maxInFlight, current, observed) != observed);

            if (first)
            {
                first = false;
                entered.SetResult();
                await release.Task.WaitAsync(ct);
            }

            Interlocked.Decrement(ref inFlight);
            return new ReconciliationRunDto(
                Guid.NewGuid(), cmd.ProviderAccountId, null, cmd.Kind.ToString(),
                clock.UtcNow, clock.UtcNow, nameof(ReconciliationRunStatus.Completed), "{}", cmd.TriggeredBy, 0);
        });

        var options = new ReconciliationSchedulerOptions
        {
            Enabled = true,
            LedgerInternalInterval = TimeSpan.FromSeconds(1),
            MirrorVsCoursesInterval = TimeSpan.Zero,
            StaleSessionsInterval = TimeSpan.Zero,
            UnappliedReceiptsInterval = TimeSpan.Zero,
            NegativePayablesInterval = TimeSpan.Zero
        };

        using var worker = new ReconciliationSchedulerWorker(
            module, options, clock, NullLogger<ReconciliationSchedulerWorker>.Instance);

        var pass1 = worker.RunPassAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second pass while first is active must be skipped immediately.
        await worker.RunPassAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        release.SetResult();
        await pass1.WaitAsync(TimeSpan.FromSeconds(5));

        maxInFlight.Should().Be(1);
        module.Commands.Should().ContainSingle();

        // Advance past interval and verify lock was released cleanly.
        clock.UtcNow = clock.UtcNow.AddSeconds(5);
        await worker.RunPassAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        module.Commands.Should().HaveCount(2);
    }

    private sealed class MutableClock(DateTime utcNow) : IClock
    {
        public DateTime UtcNow { get; set; } = utcNow;
        public DateTime Now => UtcNow;
    }

    private sealed class RecordingPaymentsModule(
        Func<RunNonProviderReconciliation, CancellationToken, Task<ErrorOr<ReconciliationRunDto>>>? onRun = null)
        : IPaymentsModule
    {
        public List<RunNonProviderReconciliation> Commands { get; } = [];
        public Microsoft.Extensions.Configuration.IConfiguration? Configuration { get; set; }

        public Task<TResponse> Send<TRequest, TResponse>(MediatR.IRequest<TResponse> request,
            CancellationToken cancellationToken = default) where TRequest : MediatR.IRequest<TResponse> =>
            Send(request, cancellationToken);

        public Task<TResponse> Send<TResponse>(MediatR.IRequest<TResponse> request,
            AlphaZero.Shared.Authorization.AuthorizationContext? callerContext,
            CancellationToken cancellationToken = default) =>
            Send(request, cancellationToken);

        public async Task<TResponse> Send<TResponse>(MediatR.IRequest<TResponse> request,
            CancellationToken cancellationToken = default)
        {
            if (request is RunNonProviderReconciliation cmd)
            {
                lock (Commands)
                    Commands.Add(cmd);

                if (onRun is not null)
                    return (TResponse)(object)await onRun(cmd, cancellationToken);

                var dto = new ReconciliationRunDto(
                    Guid.NewGuid(), cmd.ProviderAccountId, null, cmd.Kind.ToString(),
                    DateTime.UtcNow, DateTime.UtcNow, nameof(ReconciliationRunStatus.Completed), "{}", cmd.TriggeredBy, 0);
                return (TResponse)(object)(ErrorOr<ReconciliationRunDto>)dto;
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
}
