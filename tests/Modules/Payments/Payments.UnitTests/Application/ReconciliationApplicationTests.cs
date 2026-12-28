using System.Net;
using System.Text;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Settings;
using AlphaZero.Modules.Payments.Infrastructure.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Payments.UnitTests.Application;

public sealed class ReconciliationApplicationTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "SHAMCASH_SESSION_EXPIRED")]
    [InlineData(HttpStatusCode.Forbidden, "SUBSCRIPTION_UNAVAILABLE")]
    [InlineData(HttpStatusCode.Forbidden, "PAID_SUBSCRIPTION_REQUIRED")]
    [InlineData(HttpStatusCode.Conflict, "RECEIVER_ADDRESS_UNAVAILABLE")]
    [InlineData(HttpStatusCode.TooManyRequests, "RATE_LIMIT_EXCEEDED")]
    [InlineData(HttpStatusCode.BadGateway, "UPSTREAM_UNAVAILABLE")]
    public async Task Failed_ledger_vs_provider_reconciliation_records_failed_status_and_does_not_advance_synced_until(
        HttpStatusCode statusCode,
        string upstreamCode)
    {
        var accountId = Guid.NewGuid();
        var externalAccountId = "acc_fail_test";
        var now = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var priorSyncedUntil = now.AddHours(-1);

        var httpHandler = new StubHttpHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/transactions", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent(
                        $$"""{"status":"error","code":"{{upstreamCode}}","message":"upstream failed","data":null}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (path.EndsWith($"/accounts/{externalAccountId}", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent(
                        $$"""{"status":"error","code":"{{upstreamCode}}","message":"upstream failed","data":null}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"status":"success","code":"SUCCESS","message":"ok","data":{"account_id":"acc_fail_test","balances":[]}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var store = new InMemoryReconciliationStore(accountId, "sham-cash", priorSyncedUntil);
        var lookup = new InMemorySessionLookup(new ShamCashAccountSnapshot(
            accountId,
            externalAccountId,
            ProviderEnvironment.Test,
            "shamcash/test/api",
            "shamcash/test/webhook",
            ProviderAccountStatus.Active,
            ["USD"]));

        await using var sp = BuildServiceProvider(httpHandler, store, lookup, now);
        var sender = sp.GetRequiredService<ISender>();

        var result = await sender.Send(new RunProviderReconciliation(
            accountId,
            nameof(ReconciliationRunKind.LedgerVsProvider),
            "UnitTest"));

        result.IsError.Should().BeFalse();
        var run = result.Value.Should().ContainSingle().Subject;
        run.Status.Should().Be(nameof(ReconciliationRunStatus.Failed));
        run.CountsJson.Should().NotContain("syncedUntil");
        (await store.GetLastSyncedUntilAsync(accountId, CancellationToken.None)).Should().Be(priorSyncedUntil);
    }

    private static ServiceProvider BuildServiceProvider(
        HttpMessageHandler httpHandler,
        InMemoryReconciliationStore store,
        IShamCashSessionLookup lookup,
        DateTime utcNow)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IClock>(new FixedClock(utcNow));
        services.AddSingleton(new ShamCashOptions
        {
            BaseUrl = "https://mock.shamcash.local/v1/",
            NoteHmacSecretName = "shamcash/test/note-hmac",
            ReadBudgetPerMinute = 6,
            ReadWindowSeconds = 60
        });
        services.AddSingleton<IPaymentSecretResolver>(new StubSecretResolver());
        services.AddSingleton<ShamCashRateLimitCoordinator>();
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(httpHandler));
        services.AddSingleton<ShamCashApiClient>();
        services.AddSingleton<IShamCashSessionLookup>(lookup);
        services.AddSingleton<ShamCashEventNormalizer>();
        services.AddSingleton<IReconciliationStore>(store);
        services.AddSingleton<IPaymentConfigurationRepository>(new StubConfigRepo(store));
        services.AddScoped<ShamCashReconciler>();
        services.AddScoped<IProviderReconciler>(sp => sp.GetRequiredService<ShamCashReconciler>());
        services.AddScoped<IProviderSyncRunner>(sp => sp.GetRequiredService<ShamCashReconciler>());
        services.AddSingleton<IProviderCapabilityRegistry, ProviderCapabilityRegistry>();
        services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(RunProviderReconciliation).Assembly));
        return services.BuildServiceProvider();
    }

    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime Now => now;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request, cancellationToken));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://mock.shamcash.local/v1/") };
    }

    private sealed class StubSecretResolver : IPaymentSecretResolver
    {
        public Task<ErrorOr<string>> ResolveAsync(string secretName, bool bypassCache = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<ErrorOr<string>>("test-token");
    }

    private sealed class InMemorySessionLookup(ShamCashAccountSnapshot account) : IShamCashSessionLookup
    {
        public Task<IReadOnlyList<ShamCashAccountSnapshot>> GetShamCashAccountsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ShamCashAccountSnapshot>>([account]);

        public Task<ShamCashSessionCandidate?> FindSessionByOrderOrExternalIdAsync(Guid providerAccountId, Guid? orderSessionId, string? externalCheckoutId, CancellationToken cancellationToken) =>
            Task.FromResult<ShamCashSessionCandidate?>(null);

        public Task<IReadOnlyList<ShamCashSessionCandidate>> FindCandidateSessionsInWindowAsync(Guid providerAccountId, DateTime windowStartUtc, DateTime windowEndUtc, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ShamCashSessionCandidate>>([]);

        public Task<IReadOnlyList<ShamCashSessionCandidate>> FindStalePendingSessionsAsync(Guid providerAccountId, DateTime createdBeforeUtc, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ShamCashSessionCandidate>>([]);
    }

    private sealed class InMemoryReconciliationStore(
        Guid accountId,
        string providerName,
        DateTime priorSyncedUntil) : IReconciliationStore
    {
        public Dictionary<Guid, ReconciliationRunDto> Runs { get; } = [];
        public List<ReconciliationFindingDto> Findings { get; } = [];
        public ProviderConfiguration Account { get; } = ProviderConfiguration.ConfigureAccount(
            accountId,
            ProviderName.Create(providerName).Value,
            ProviderEnvironment.Test,
            "acc_fail_test",
            ProviderAccountStatus.Active,
            "shamcash/test/api",
            "shamcash/test/webhook",
            priorSyncedUntil).Value;

        public Task<IReadOnlyList<ReconciliationAccountTarget>> ListActiveOrDegradedAccountsAsync(string? p, Guid? id, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReconciliationAccountTarget>>([new(accountId, providerName)]);

        public Task CreateRunAsync(Guid runId, Guid? providerAccountId, ReconciliationRunKind kind, DateTime startedAt, string triggeredBy, CancellationToken ct)
        {
            Runs[runId] = new ReconciliationRunDto(runId, providerAccountId, providerName, kind.ToString(), startedAt, null, nameof(ReconciliationRunStatus.Running), null, triggeredBy, 0);
            return Task.CompletedTask;
        }

        public Task CompleteRunAsync(Guid runId, ReconciliationRunStatus status, DateTime finishedAt, string? countsJson, CancellationToken ct)
        {
            var existing = Runs[runId];
            var count = Findings.Count(f => f.RunId == runId);
            Runs[runId] = existing with { Status = status.ToString(), FinishedAt = finishedAt, CountsJson = countsJson, FindingsCount = count };
            return Task.CompletedTask;
        }

        public Task AddFindingsAsync(Guid runId, IReadOnlyList<NewReconciliationFinding> findings, CancellationToken ct)
        {
            foreach (var f in findings)
                Findings.Add(new ReconciliationFindingDto(Guid.NewGuid(), runId, accountId, "LedgerVsProvider", f.Severity.ToString(), f.Kind, f.AggregateId, f.Detail, null, null));
            return Task.CompletedTask;
        }

        public Task<Guid> RecordAnomalyRunAsync(Guid providerAccountId, ReconciliationRunKind kind, string triggeredBy, IReadOnlyList<NewReconciliationFinding> findings, DateTime now, CancellationToken ct) =>
            Task.FromResult(Guid.NewGuid());

        public Task<bool> HasUnresolvedCriticalHealthOrDriftFindingsAsync(Guid providerAccountId, CancellationToken ct) =>
            Task.FromResult(Findings.Any(f => f.Severity == "Critical" && f.ResolvedAt is null));

        public Task<DateTime?> GetLastSyncedUntilAsync(Guid providerAccountId, CancellationToken ct)
        {
            var completed = Runs.Values
                .Where(r => r.ProviderAccountId == providerAccountId && r.Status == nameof(ReconciliationRunStatus.Completed) && r.CountsJson is not null && r.CountsJson.Contains("syncedUntil"))
                .OrderByDescending(r => r.FinishedAt)
                .FirstOrDefault();
            return Task.FromResult<DateTime?>(completed is null ? priorSyncedUntil : DateTime.UtcNow);
        }

        public Task<IReadOnlyDictionary<string, decimal>> GetLedgerProviderAssetBalancesAsync(Guid providerAccountId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, decimal>>(new Dictionary<string, decimal>());

        public Task<ReconciliationRunDto?> GetRunAsync(Guid runId, CancellationToken ct) =>
            Task.FromResult(Runs.GetValueOrDefault(runId));

        public Task<ReconciliationRunPage> ListRunsAsync(Guid? p, ReconciliationRunKind? k, int page, int pageSize, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<ReconciliationFindingPage> ListFindingsAsync(Guid? r, Guid? p, ReconciliationFindingSeverity? s, bool? u, int page, int pageSize, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<ReconciliationFindingDto?> ResolveFindingAsync(Guid findingId, Guid resolvedByUserId, DateTime resolvedAt, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<IReadOnlyDictionary<string, StoredMovementSnapshot>> FindMovementsByExternalIdsAsync(
            Guid providerAccountId,
            IReadOnlyCollection<string> externalTransactionIds,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, StoredMovementSnapshot>>(
                new Dictionary<string, StoredMovementSnapshot>(StringComparer.Ordinal));

        public Task<IReadOnlyList<StalePendingCheckoutSnapshot>> ListPendingCheckoutSessionsForProviderAsync(
            Guid providerAccountId,
            DateTime createdBeforeUtc,
            int limit,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StalePendingCheckoutSnapshot>>([]);

        public Task<IReadOnlyList<string>> ListEnabledRouteCurrenciesAsync(
            Guid providerAccountId,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlySet<string>> ListUnresolvedUnappliedCaptureDisputeIdsAsync(
            Guid providerAccountId,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));

        public Task<int> AutoResolveUnappliedCaptureDisputeFindingsAsync(
            Guid providerAccountId,
            IReadOnlyCollection<string> disputeIds,
            DateTime resolvedAt,
            CancellationToken ct) =>
            Task.FromResult(0);

        public Task<int> EscalateStaleUnappliedCaptureDisputeFindingsAsync(
            Guid providerAccountId,
            Guid currentRunId,
            DateTime cycleStartedAtUtc,
            DateTime escalatedAtUtc,
            CancellationToken ct) =>
            Task.FromResult(0);
    }

    private sealed class StubConfigRepo(InMemoryReconciliationStore store) : IPaymentConfigurationRepository
    {
        public Task<AcademyPaymentSettings?> GetSettingsAsync(Guid tenantId, CancellationToken ct) => Task.FromResult<AcademyPaymentSettings?>(null);
        public Task AddSettingsAsync(AcademyPaymentSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateSettingsAsync(AcademyPaymentSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task EnsureAcademyPayableAccountsAsync(Guid tenantId, DateTime now, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> ProviderExistsAsync(ProviderName provider, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<string>> GetEnabledProviderNamesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(["sham-cash"]);
        public Task<ProviderConfiguration?> GetProviderConfigurationAsync(Guid providerAccountId, CancellationToken ct) =>
            Task.FromResult<ProviderConfiguration?>(providerAccountId == store.Account.Id ? store.Account : null);
        public Task AddProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken ct) => Task.CompletedTask;
        public Task EnsureStructuralLedgerAccountsAsync(Guid providerAccountId, ProviderName provider, string currency, DateTime now, CancellationToken ct) => Task.CompletedTask;
        public Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson, DateTime occurredAt, CancellationToken ct) => Task.FromResult(Guid.NewGuid());
    }
}
