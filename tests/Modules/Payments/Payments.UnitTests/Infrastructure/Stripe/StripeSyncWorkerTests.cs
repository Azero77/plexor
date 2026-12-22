using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Payments.UnitTests.Infrastructure.Stripe;

public sealed class StripeSyncWorkerTests
{
    [Fact]
    public void StripeOptions_uses_expected_default_sync_interval()
    {
        var options = new StripeOptions();

        options.EnableBackgroundSync.Should().BeTrue();
        options.SyncInterval.Should().Be(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public async Task RunPassAsync_is_noop_when_no_active_or_degraded_stripe_accounts_exist()
    {
        var module = new RecordingPaymentsModule([]);
        var worker = new StripeSyncWorker(module, new StripeOptions(), NullLogger<StripeSyncWorker>.Instance);

        await worker.RunPassAsync(CancellationToken.None);

        module.ListTargetsCallCount.Should().Be(1);
        module.ReconciliationRuns.Should().BeEmpty();
    }

    [Fact]
    public async Task RunPassAsync_invokes_ledger_vs_provider_for_active_and_degraded_stripe_accounts()
    {
        var activeAccountId = Guid.NewGuid();
        var degradedAccountId = Guid.NewGuid();
        var module = new RecordingPaymentsModule([activeAccountId, degradedAccountId]);
        var worker = new StripeSyncWorker(module, new StripeOptions(), NullLogger<StripeSyncWorker>.Instance);

        await worker.RunPassAsync(CancellationToken.None);

        module.ReconciliationRuns.Should().HaveCount(2);
        module.ReconciliationRuns.Select(r => r.ProviderAccountId)
            .Should().Equal(activeAccountId, degradedAccountId);
        module.ReconciliationRuns.Should().OnlyContain(r =>
            r.Kind == nameof(ReconciliationRunKind.LedgerVsProvider)
            && r.TriggeredBy == nameof(StripeSyncWorker));
    }

    [Fact]
    public async Task ListActiveStripeSyncTargetsHandler_queries_only_active_or_degraded_stripe_accounts()
    {
        var activeId = Guid.NewGuid();
        var degradedId = Guid.NewGuid();
        var store = new StubReconciliationStore(
        [
            new ReconciliationAccountTarget(activeId, "stripe"),
            new ReconciliationAccountTarget(degradedId, "stripe")
        ]);
        var handler = new ListActiveStripeSyncTargetsHandler(store);

        var result = await handler.Handle(new ListActiveStripeSyncTargets(), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Should().Equal(activeId, degradedId);
        store.LastProviderNameFilter.Should().Be("stripe");
        store.LastProviderAccountIdFilter.Should().BeNull();
    }

    [Fact]
    public async Task RunPassAsync_does_not_overlap_concurrent_executions_and_releases_lock()
    {
        var accountId = Guid.NewGuid();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = 0;
        var maxInFlight = 0;
        var passCount = 0;

        var module = new RecordingPaymentsModule([accountId], async (run, ct) =>
        {
            var current = Interlocked.Increment(ref inFlight);
            int observed;
            do
            {
                observed = Volatile.Read(ref maxInFlight);
            } while (current > observed && Interlocked.CompareExchange(ref maxInFlight, current, observed) != observed);

            var call = Interlocked.Increment(ref passCount);
            if (call == 1)
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct);
            }

            Interlocked.Decrement(ref inFlight);
            return new[]
            {
                new ReconciliationRunDto(
                    Guid.NewGuid(),
                    run.ProviderAccountId,
                    "stripe",
                    run.Kind ?? nameof(ReconciliationRunKind.LedgerVsProvider),
                    DateTime.UtcNow,
                    DateTime.UtcNow,
                    nameof(ReconciliationRunStatus.Completed),
                    "{}",
                    run.TriggeredBy,
                    0)
            };
        });

        var worker = new StripeSyncWorker(module, new StripeOptions(), NullLogger<StripeSyncWorker>.Instance);

        var firstPass = worker.RunPassAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second pass while the first is still running must be skipped immediately.
        await worker.RunPassAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        release.SetResult();
        await firstPass.WaitAsync(TimeSpan.FromSeconds(5));

        maxInFlight.Should().Be(1);
        module.ListTargetsCallCount.Should().Be(1);
        module.ReconciliationRuns.Should().ContainSingle();

        // Subsequent pass after lock release must execute normally.
        await worker.RunPassAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        module.ListTargetsCallCount.Should().Be(2);
        module.ReconciliationRuns.Should().HaveCount(2);
    }

    [Fact]
    public async Task ExecuteAsync_runs_pass_on_configured_sync_interval()
    {
        var accountId = Guid.NewGuid();
        var invoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = new RecordingPaymentsModule([accountId], (run, _) =>
        {
            invoked.TrySetResult();
            return Task.FromResult<ErrorOr<IReadOnlyList<ReconciliationRunDto>>>(new[]
            {
                new ReconciliationRunDto(
                    Guid.NewGuid(),
                    run.ProviderAccountId,
                    "stripe",
                    run.Kind ?? nameof(ReconciliationRunKind.LedgerVsProvider),
                    DateTime.UtcNow,
                    DateTime.UtcNow,
                    nameof(ReconciliationRunStatus.Completed),
                    "{}",
                    run.TriggeredBy,
                    0)
            });
        });

        var options = new StripeOptions { SyncInterval = TimeSpan.FromMilliseconds(25) };
        using var worker = new StripeSyncWorker(module, options, NullLogger<StripeSyncWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await invoked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        module.ReconciliationRuns.Should().NotBeEmpty();
        module.ReconciliationRuns[0].Kind.Should().Be(nameof(ReconciliationRunKind.LedgerVsProvider));
        module.ReconciliationRuns[0].ProviderAccountId.Should().Be(accountId);
    }

    [Fact]
    public async Task ExecuteAsync_exits_without_polling_when_background_sync_is_disabled()
    {
        var module = new RecordingPaymentsModule([Guid.NewGuid()]);
        var options = new StripeOptions
        {
            EnableBackgroundSync = false,
            SyncInterval = TimeSpan.FromMilliseconds(10)
        };
        using var worker = new StripeSyncWorker(module, options, NullLogger<StripeSyncWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(50);
        await worker.StopAsync(CancellationToken.None);

        module.ListTargetsCallCount.Should().Be(0);
        module.ReconciliationRuns.Should().BeEmpty();
    }

    private sealed class StubReconciliationStore(IReadOnlyList<ReconciliationAccountTarget> accounts)
        : IReconciliationStore
    {
        public string? LastProviderNameFilter { get; private set; }
        public Guid? LastProviderAccountIdFilter { get; private set; }

        public Task<IReadOnlyList<ReconciliationAccountTarget>> ListActiveOrDegradedAccountsAsync(
            string? providerName,
            Guid? providerAccountId,
            CancellationToken cancellationToken)
        {
            LastProviderNameFilter = providerName;
            LastProviderAccountIdFilter = providerAccountId;
            return Task.FromResult(accounts);
        }

        public Task CreateRunAsync(Guid runId, Guid? providerAccountId, ReconciliationRunKind kind, DateTime startedAt, string triggeredBy, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CompleteRunAsync(Guid runId, ReconciliationRunStatus status, DateTime finishedAt, string? countsJson, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task AddFindingsAsync(Guid runId, IReadOnlyList<NewReconciliationFinding> findings, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Guid> RecordAnomalyRunAsync(Guid providerAccountId, ReconciliationRunKind kind, string triggeredBy, IReadOnlyList<NewReconciliationFinding> findings, DateTime now, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> HasUnresolvedCriticalHealthOrDriftFindingsAsync(Guid providerAccountId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<DateTime?> GetLastSyncedUntilAsync(Guid providerAccountId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, decimal>> GetLedgerProviderAssetBalancesAsync(Guid providerAccountId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ReconciliationRunDto?> GetRunAsync(Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ReconciliationRunPage> ListRunsAsync(Guid? providerAccountId, ReconciliationRunKind? kind, int page, int pageSize, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ReconciliationFindingPage> ListFindingsAsync(Guid? runId, Guid? providerAccountId, ReconciliationFindingSeverity? severity, bool? unresolvedOnly, int page, int pageSize, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ReconciliationFindingDto?> ResolveFindingAsync(Guid findingId, Guid resolvedByUserId, DateTime resolvedAt, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, StoredMovementSnapshot>> FindMovementsByExternalIdsAsync(Guid providerAccountId, IReadOnlyCollection<string> externalTransactionIds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<StalePendingCheckoutSnapshot>> ListPendingCheckoutSessionsForProviderAsync(Guid providerAccountId, DateTime createdBeforeUtc, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListEnabledRouteCurrenciesAsync(Guid providerAccountId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlySet<string>> ListUnresolvedUnappliedCaptureDisputeIdsAsync(Guid providerAccountId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> AutoResolveUnappliedCaptureDisputeFindingsAsync(Guid providerAccountId, IReadOnlyCollection<string> disputeIds, DateTime resolvedAt, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> EscalateStaleUnappliedCaptureDisputeFindingsAsync(Guid providerAccountId, Guid currentRunId, DateTime cycleStartedAtUtc, DateTime escalatedAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RecordingPaymentsModule(
        IReadOnlyList<Guid> targetAccountIds,
        Func<RunProviderReconciliation, CancellationToken, Task<ErrorOr<IReadOnlyList<ReconciliationRunDto>>>>? onReconcile = null)
        : IPaymentsModule
    {
        private int _listTargetsCallCount;
        public int ListTargetsCallCount => Volatile.Read(ref _listTargetsCallCount);
        public List<RunProviderReconciliation> ReconciliationRuns { get; } = [];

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
            switch (request)
            {
                case ListActiveStripeSyncTargets:
                    Interlocked.Increment(ref _listTargetsCallCount);
                    return (TResponse)(object)(ErrorOr<IReadOnlyList<Guid>>)ErrorOrFactory.From(targetAccountIds);
                case RunProviderReconciliation run:
                    lock (ReconciliationRuns)
                        ReconciliationRuns.Add(run);

                    if (onReconcile is not null)
                        return (TResponse)(object)await onReconcile(run, cancellationToken);

                    var dto = new ReconciliationRunDto(
                        Guid.NewGuid(),
                        run.ProviderAccountId,
                        "stripe",
                        run.Kind ?? nameof(ReconciliationRunKind.LedgerVsProvider),
                        DateTime.UtcNow,
                        DateTime.UtcNow,
                        nameof(ReconciliationRunStatus.Completed),
                        "{}",
                        run.TriggeredBy,
                        0);
                    return (TResponse)(object)(ErrorOr<IReadOnlyList<ReconciliationRunDto>>)new[] { dto };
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
