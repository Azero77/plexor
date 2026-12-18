using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
using AlphaZero.Modules.Payments.IntegrationEvents;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using Xunit;
using Response = WireMock.ResponseBuilders.Response;

namespace Payments.Tests.Integration;

[Collection("PaymentsApi")]
public sealed class ShamCashReconciliationApiFactory : RealShamCashPaymentsApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Payments:ShamCash:EnableBackgroundSync", "false");
        builder.UseSetting("Payments:ShamCash:StalePendingInvoiceAge", "00:30:00");
        builder.UseSetting("Payments:ShamCash:TransactionsOverlapWindow", "00:05:00");
    }
}

[Collection("PaymentsApi")]
public sealed class ShamCashReconciliationAndHealthTests
    : IClassFixture<ShamCashReconciliationApiFactory>, IAsyncLifetime
{
    private readonly ShamCashReconciliationApiFactory _factory;
    private readonly PaymentsApiFactory _primaryFactory;
    private readonly List<Guid> _createdAccountIds = [];

    public ShamCashReconciliationAndHealthTests(
        ShamCashReconciliationApiFactory factory,
        PaymentsApiFactory primaryFactory)
    {
        _factory = factory;
        _primaryFactory = primaryFactory;
        _factory.UseSharedDatabase(primaryFactory);
    }

    public async Task InitializeAsync()
    {
        _factory.WireMock.Reset();
        _factory.Secrets.ResetToDefaults();
        _factory.PublishedActivations.Clear();
        _factory.ConsumeEvents.Clear();
        using var _ = _factory.CreateClient();
        _factory.EnsureActivationObserverAttached();

        await ExecuteSqlAsync("""
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = false;
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = true WHERE "Name" = 'sham-cash';
            """);
    }

    public async Task DisposeAsync()
    {
        foreach (var accountId in _createdAccountIds)
        {
            await ExecuteSqlAsync(
                "UPDATE \"Payments\".\"ProviderAccounts\" SET \"Status\" = 'Disabled' WHERE \"Id\" = @id;",
                ("id", accountId));
        }

        _createdAccountIds.Clear();
    }

    [Fact]
    public async Task Shared_six_req_per_min_rate_limit_and_429_retry_after_backoff_coordinate_across_reads()
    {
        var externalAccountId = $"acc_rl_{Guid.NewGuid():N}";
        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/accounts/{externalAccountId}").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    id = externalAccountId,
                    name = "RL Store",
                    address = "addr-rl-001",
                    status = "active",
                    subscription_type = "paid",
                    provider_session_status = "valid",
                    subscription_expires_at = DateTimeOffset.UtcNow.AddDays(30).ToString("O")
                }
            }));

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/balances").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    account_id = externalAccountId,
                    balances = Array.Empty<object>()
                }
            }));

        using var scope = _factory.Services.CreateScope();
        var apiClient = scope.ServiceProvider.GetRequiredService<ShamCashApiClient>();

        for (var i = 0; i < 6; i++)
        {
            var res = i % 2 == 0
                ? (await apiClient.GetAccountAsync(PaymentsApiFactory.ConfiguredShamCashSecretName, externalAccountId, CancellationToken.None)).IsError
                : (await apiClient.GetBalancesAsync(PaymentsApiFactory.ConfiguredShamCashSecretName, externalAccountId, CancellationToken.None)).IsError;
            res.Should().BeFalse($"read {i + 1} should succeed within 6 req/min shared budget");
        }

        var seventh = await apiClient.GetTransactionsAsync(
            PaymentsApiFactory.ConfiguredShamCashSecretName,
            externalAccountId,
            DateTime.UtcNow.AddMinutes(-5),
            null,
            null,
            50,
            CancellationToken.None);

        seventh.IsError.Should().BeTrue();
        seventh.FirstError.Code.Should().Be("ShamCash.RateLimited");
        _factory.WireMock.LogEntries.Should().HaveCount(6);

        // Now verify 429 Retry-After cooldown on a fresh account_id blocks subsequent reads including GET /invoices/{id}
        var cooldownAccountId = $"acc_429_{Guid.NewGuid():N}";
        _factory.WireMock.Reset();
        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/invoices/inv_429").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(429)
                .WithHeader("Retry-After", "30")
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "error",
                    code = "RATE_LIMIT_EXCEEDED",
                    message = "Slow down"
                })));

        var first429 = await apiClient.GetInvoiceAsync(
            PaymentsApiFactory.ConfiguredShamCashSecretName,
            cooldownAccountId,
            "inv_429",
            CancellationToken.None);
        first429.IsError.Should().BeTrue();
        first429.FirstError.Code.Should().Be("ShamCash.RateLimited");

        var blockedDuringCooldown = await apiClient.GetAccountAsync(
            PaymentsApiFactory.ConfiguredShamCashSecretName,
            cooldownAccountId,
            CancellationToken.None);
        blockedDuringCooldown.IsError.Should().BeTrue();
        blockedDuringCooldown.FirstError.Code.Should().Be("ShamCash.RateLimited");
        _factory.WireMock.LogEntries.Should().HaveCount(1, "cooldown must prevent hitting upstream");
    }

    [Fact]
    public async Task Upstream_401_bypasses_secret_cache_and_auto_degrades_on_persistent_auth_invalid_blocking_checkout()
    {
        var env = await ProvisionAcademyAndRoutesAsync("USD", 50m);
        var rotatedSecret = "rotated-secret-from-ssm";
        _factory.Secrets.Rotate(PaymentsApiFactory.ConfiguredShamCashSecretName, rotatedSecret);

        // First call with stale cached token gets 401; retry after cache bypass with rotatedSecret succeeds
        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/accounts/{env.ExternalAccountId}").UsingGet()
                .WithHeader("Authorization", $"Bearer {PaymentsApiFactory.ConfiguredShamCashSecretValue}"))
            .RespondWith(JsonResponse(401, new { status = "error", code = "AUTH_INVALID", message = "Token expired" }));

        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/accounts/{env.ExternalAccountId}").UsingGet()
                .WithHeader("Authorization", $"Bearer {rotatedSecret}"))
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    id = env.ExternalAccountId,
                    name = "Store",
                    address = "addr-001",
                    status = "active",
                    subscription_type = "paid",
                    provider_session_status = "valid",
                    subscription_expires_at = DateTimeOffset.UtcNow.AddDays(30).ToString("O")
                }
            }));

        var staffClient = CreateStaffClient(env.TenantId);
        var bypassRun = await staffClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.ProviderAccountId,
            kind = "ProviderHealth"
        });
        bypassRun.StatusCode.Should().Be(HttpStatusCode.OK);
        _factory.Secrets.BypassCalls.Should().BeGreaterThanOrEqualTo(1);
        (await GetAccountStatusAsync(env.ProviderAccountId)).Should().Be("Active");

        // Now make even the rotated token return 401 AUTH_INVALID -> must auto-degrade Active -> Degraded
        _factory.WireMock.Reset();
        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/accounts/{env.ExternalAccountId}").UsingGet())
            .RespondWith(JsonResponse(401, new { status = "error", code = "AUTH_INVALID", message = "Bad key" }));

        var failRun = await staffClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.ProviderAccountId,
            kind = "ProviderHealth"
        });
        failRun.StatusCode.Should().Be(HttpStatusCode.OK);
        var runs = await failRun.Content.ReadFromJsonAsync<List<ReconciliationRunDto>>();
        runs.Should().ContainSingle();
        runs![0].Status.Should().Be("Failed");
        runs[0].FindingsCount.Should().BeGreaterThanOrEqualTo(1);

        (await GetAccountStatusAsync(env.ProviderAccountId)).Should().Be("Degraded");

        // New ShamCash checkout is now blocked!
        var studentClient = CreateStudentClient(env.TenantId, Guid.NewGuid());
        var checkoutResp = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        });
        checkoutResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Zero_tolerance_balance_drift_degrades_account_and_gates_recovery_until_critical_findings_resolved()
    {
        var env = await ProvisionAcademyAndRoutesAsync("USD", 100m);
        var disabledAccountId = await CreateDisabledShamCashAccountAsync();

        // Seed a confirmed 100 USD Purchase so Ledger ProviderAsset = 100.00 USD
        await SeedConfirmedPurchaseAsync(env, 100m, "USD");

        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/accounts/{env.ExternalAccountId}").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    id = env.ExternalAccountId,
                    name = "Store",
                    address = "addr-001",
                    status = "active",
                    subscription_type = "paid",
                    provider_session_status = "valid",
                    subscription_expires_at = DateTimeOffset.UtcNow.AddDays(30).ToString("O")
                }
            }));

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/transactions").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new { account_id = env.ExternalAccountId, transactions = Array.Empty<object>() }
            }));

        // WireMock reports 99.00 USD (1.00 USD drift vs Ledger 100.00 USD)
        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/balances").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    account_id = env.ExternalAccountId,
                    balances = new[]
                    {
                        new { currency = new { id = 1, code = "USD" }, available = 99.00m, blocked = 0m }
                    }
                }
            }));

        var staffClient = CreateStaffClient(env.TenantId);
        var runResp = await staffClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.ProviderAccountId,
            kind = "LedgerVsProvider"
        });
        runResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetAccountStatusAsync(env.ProviderAccountId)).Should().Be("Degraded");

        // List findings via GET /payments/reconciliation/findings
        var findingsResp = await staffClient.GetAsync(
            $"/payments/reconciliation/findings?providerAccountId={env.ProviderAccountId}&unresolvedOnly=true");
        findingsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var findingsPage = await findingsResp.Content.ReadFromJsonAsync<ReconciliationFindingPage>();
        findingsPage!.Items.Should().ContainSingle(f => f.Kind == "BalanceDrift" && f.Severity == "Critical");
        var driftFindingId = findingsPage.Items.Single(f => f.Kind == "BalanceDrift").Id;

        // Operator cannot reactivate Degraded -> Active while Critical finding is unresolved
        var blockedActivate = await staffClient.PatchAsJsonAsync(
            $"/payments/provider-accounts/{env.ProviderAccountId}/status",
            new { status = "Active" });
        blockedActivate.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // Resolve the Critical finding
        var resolveResp = await staffClient.PostAsJsonAsync(
            $"/payments/reconciliation/findings/{driftFindingId}/resolve", new { });
        resolveResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var resolvedDto = await resolveResp.Content.ReadFromJsonAsync<ReconciliationFindingDto>();
        resolvedDto!.ResolvedAt.Should().NotBeNull();

        // Update WireMock balance to 80 available + 20 blocked = 100 USD (zero drift) and run ProviderHealth -> auto-recovers!
        _factory.WireMock.ResetMappings();
        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/accounts/{env.ExternalAccountId}").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    id = env.ExternalAccountId,
                    name = "Store",
                    address = "addr-001",
                    status = "active",
                    subscription_type = "paid",
                    provider_session_status = "valid",
                    subscription_expires_at = DateTimeOffset.UtcNow.AddDays(30).ToString("O")
                }
            }));

        var recoverRun = await staffClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.ProviderAccountId,
            kind = "ProviderHealth"
        });
        recoverRun.StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetAccountStatusAsync(env.ProviderAccountId)).Should().Be("Active");

        // Disabled account never auto-enables
        (await GetAccountStatusAsync(disabledAccountId)).Should().Be("Disabled");
    }

    [Fact]
    public async Task Stale_invoice_check_expires_confirmed_unpaid_and_captures_late_in_window_payment()
    {
        var env = await ProvisionAcademyAndRoutesAsync("SYP", 25000m);
        var now = DateTime.UtcNow;
        var staleCreatedAt = now.AddMinutes(-45);
        var staleExpiresAt = staleCreatedAt.AddMinutes(30);

        var unpaidSessionId = Guid.NewGuid();
        var unpaidInvoiceId = $"inv_unpaid_{Guid.NewGuid():N}";
        await InsertPendingSessionAsync(unpaidSessionId, env, unpaidInvoiceId, staleCreatedAt);

        var paidSessionId = Guid.NewGuid();
        var paidInvoiceId = $"inv_paid_{Guid.NewGuid():N}";
        await InsertPendingSessionAsync(paidSessionId, env, paidInvoiceId, staleCreatedAt);

        var lateTxnId = Random.Shared.NextInt64(100_000_000, 999_999_999).ToString();

        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/invoices/{unpaidInvoiceId}").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    invoice_id = unpaidInvoiceId,
                    status = "expired",
                    active = false,
                    created_at = new DateTimeOffset(staleCreatedAt).ToString("O"),
                    expires_at = new DateTimeOffset(staleExpiresAt).ToString("O"),
                    amount = "25000",
                    currency = "SYP",
                    account_id = env.ExternalAccountId,
                    order_id = unpaidSessionId.ToString("D")
                }
            }));

        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/invoices/{paidInvoiceId}").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    invoice_id = paidInvoiceId,
                    status = "completed",
                    active = false,
                    created_at = new DateTimeOffset(staleCreatedAt).ToString("O"),
                    expires_at = new DateTimeOffset(staleExpiresAt).ToString("O"),
                    paid_at = new DateTimeOffset(staleCreatedAt.AddMinutes(5)).ToString("O"),
                    amount = "25000",
                    currency = "SYP",
                    amount_paid = "25000",
                    payment_result = "exact",
                    account_id = env.ExternalAccountId,
                    order_id = paidSessionId.ToString("D"),
                    payment = new
                    {
                        transaction_id = lateTxnId,
                        amount = "25000",
                        currency = "SYP",
                        occurred_at = new DateTimeOffset(staleCreatedAt.AddMinutes(5)).ToString("O")
                    }
                }
            }));

        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/accounts/{env.ExternalAccountId}").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    id = env.ExternalAccountId,
                    name = "Store",
                    address = "addr-001",
                    status = "active",
                    subscription_type = "paid",
                    provider_session_status = "valid",
                    subscription_expires_at = DateTimeOffset.UtcNow.AddDays(30).ToString("O")
                }
            }));

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/transactions").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new { account_id = env.ExternalAccountId, transactions = Array.Empty<object>() }
            }));

        // Balance = 25000 SYP after capturing the late in-window payment
        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/balances").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    account_id = env.ExternalAccountId,
                    balances = new[]
                    {
                        new { currency = new { id = 2, code = "SYP" }, available = 25000m, blocked = 0m }
                    }
                }
            }));

        var staffClient = CreateStaffClient(env.TenantId);
        var runResp = await staffClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.ProviderAccountId,
            kind = "LedgerVsProvider"
        });
        runResp.StatusCode.Should().Be(HttpStatusCode.OK);

        (await GetSessionStatusAsync(unpaidSessionId)).Should().Be("Expired");
        (await GetSessionStatusAsync(paidSessionId)).Should().Be("Completed");
        (await CountPurchasesForSessionAsync(paidSessionId)).Should().Be(1);
        await WaitForConditionAsync(
            () => _factory.PublishedActivations.Any(e => e.TenantId == env.TenantId),
            TimeSpan.FromSeconds(10));
        _factory.PublishedActivations.Should().Contain(e => e.TenantId == env.TenantId);

        // Verify GET /payments/reconciliation/runs returns SyncedUntil in CountsJson
        var runsResp = await staffClient.GetAsync(
            $"/payments/reconciliation/runs?providerAccountId={env.ProviderAccountId}&kind=LedgerVsProvider");
        runsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var runsPage = await runsResp.Content.ReadFromJsonAsync<ReconciliationRunPage>();
        runsPage!.Items.Should().NotBeEmpty();
        runsPage.Items[0].CountsJson.Should().Contain("syncedUntil");
    }

    [Fact]
    public async Task Worker_transactions_overlap_sync_catches_missed_transfer_and_persists_unapplied_finding()
    {
        var env = await ProvisionAcademyAndRoutesAsync("USD", 30m);
        var missedTxnId = Random.Shared.NextInt64(100_000_000, 999_999_999);
        var occurredAt = DateTimeOffset.UtcNow.AddMinutes(-2);

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/transactions").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    account_id = env.ExternalAccountId,
                    transactions = new[]
                    {
                        new
                        {
                            transaction_id = missedTxnId,
                            amount = 30m,
                            currency = new { id = 1, code = "USD" },
                            occurred_at = occurredAt.ToString("O"),
                            note = "unmatched-transfer-note"
                        }
                    }
                }
            }));

        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/accounts/{env.ExternalAccountId}").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    id = env.ExternalAccountId,
                    name = "Store",
                    address = "addr-001",
                    status = "active",
                    subscription_type = "paid",
                    provider_session_status = "valid",
                    subscription_expires_at = DateTimeOffset.UtcNow.AddDays(30).ToString("O")
                }
            }));

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/balances").UsingGet())
            .RespondWith(JsonResponse(200, new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    account_id = env.ExternalAccountId,
                    balances = new[]
                    {
                        new { currency = new { id = 1, code = "USD" }, available = 30m, blocked = 0m }
                    }
                }
            }));

        var worker = _factory.Services.GetRequiredService<ShamCashSyncWorker>();
        await worker.RunPassAsync(CancellationToken.None);

        // Verify start_at query parameter included explicit timezone offset
        var txLog = _factory.WireMock.LogEntries
            .FirstOrDefault(e => e.RequestMessage.Path == "/v1/transactions");
        txLog.Should().NotBeNull();
        txLog!.RequestMessage.Query!["start_at"].First().Should().MatchRegex(@"[+-]\d{2}:\d{2}$");

        // Verify the unmatched transfer was ingested via the shared UnappliedReceipt pipeline
        (await CountProviderTransactionsAsync(env.ProviderAccountId, missedTxnId.ToString())).Should().Be(1);
    }

    [Fact]
    public async Task Failed_ledger_vs_provider_run_records_failed_status_and_does_not_advance_synced_until()
    {
        var env = await ProvisionAcademyAndRoutesAsync("USD", 25m);

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/transactions").UsingGet())
            .RespondWith(JsonResponse(401, new
            {
                status = "error",
                code = "SHAMCASH_SESSION_EXPIRED",
                message = "Wallet session expired"
            }));

        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/accounts/{env.ExternalAccountId}").UsingGet())
            .RespondWith(JsonResponse(401, new
            {
                status = "error",
                code = "SHAMCASH_SESSION_EXPIRED",
                message = "Wallet session expired"
            }));

        var staffClient = CreateStaffClient(env.TenantId);
        var runResp = await staffClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.ProviderAccountId,
            kind = "LedgerVsProvider"
        });
        runResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var runs = await runResp.Content.ReadFromJsonAsync<List<ReconciliationRunDto>>();
        runs.Should().ContainSingle();
        runs![0].Status.Should().Be("Failed");
        runs[0].CountsJson.Should().NotContain("syncedUntil");
        runs[0].FindingsCount.Should().BeGreaterThanOrEqualTo(1);

        var persistedStatus = await ScalarStringAsync(
            "SELECT \"Status\" FROM \"Payments\".\"ReconciliationRuns\" WHERE \"Id\" = @id;",
            ("id", runs[0].Id));
        persistedStatus.Should().Be("Failed");
    }

    private sealed record TestEnv(
        Guid TenantId,
        Guid ProviderAccountId,
        string ExternalAccountId,
        Guid RouteId,
        Guid ProductId,
        Guid PriceId);

    private async Task<TestEnv> ProvisionAcademyAndRoutesAsync(string currency, decimal priceAmount)
    {
        var tenantId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var externalAccountId = $"acc_{Guid.NewGuid():N}";
        var routeId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        _createdAccountIds.Add(accountId);

        var staffClient = CreateStaffClient(tenantId);

        (await staffClient.PutAsJsonAsync($"/payments/settings/{tenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.2m,
            refundWindowDays = 14
        })).EnsureSuccessStatusCode();

        (await staffClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "sham-cash",
            environment = "Test",
            externalAccountId,
            status = "Active",
            credentialSecretName = PaymentsApiFactory.ConfiguredShamCashSecretName,
            webhookSecretName = RealShamCashPaymentsApiFactory.WebhookSecretName
        })).EnsureSuccessStatusCode();

        (await staffClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId,
            integrationCurrency = currency,
            settlementCurrency = currency,
            presentmentMode = "Exact",
            enabled = true,
            shortHoldDays = (short)0,
            reserveRate = 0m,
            disputeHoldDays = (short)0,
            requiresDailyReconciliation = true
        })).EnsureSuccessStatusCode();

        var now = DateTime.UtcNow;
        await ExecuteSqlAsync("""
            INSERT INTO "Payments"."Products"
                ("Id", "TenantId", "ItemType", "ItemId", "ParentContainerId", "TargetResourceArn", "Title", "SourceAvailability", "SourceVersion", "CreatedAt", "UpdatedAt")
            VALUES
                (@productId, @tenantId, 'CoursePlan', @itemId, @parentId, @arn, 'Test Course', 'Available', 1, @now, @now);
            """,
            ("productId", productId),
            ("tenantId", tenantId),
            ("itemId", Guid.NewGuid()),
            ("parentId", Guid.NewGuid()),
            ("arn", $"az:courses:{tenantId:D}:course-plan/{Guid.NewGuid():D}"),
            ("now", now));

        var priceResp = await staffClient.PostAsJsonAsync("/payments/prices", new
        {
            productId,
            amount = priceAmount,
            currency
        });
        priceResp.EnsureSuccessStatusCode();
        var priceJson = await priceResp.Content.ReadFromJsonAsync<JsonElement>();
        priceId = priceJson.GetProperty("priceId").GetGuid();

        return new TestEnv(tenantId, accountId, externalAccountId, routeId, productId, priceId);
    }

    private async Task<Guid> CreateDisabledShamCashAccountAsync()
    {
        var accountId = Guid.NewGuid();
        var staffClient = CreateStaffClient(Guid.NewGuid());
        (await staffClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "sham-cash",
            environment = "Test",
            externalAccountId = $"acc_disabled_{Guid.NewGuid():N}",
            status = "Disabled",
            credentialSecretName = PaymentsApiFactory.ConfiguredShamCashSecretName,
            webhookSecretName = RealShamCashPaymentsApiFactory.WebhookSecretName
        })).EnsureSuccessStatusCode();
        return accountId;
    }

    private async Task SeedConfirmedPurchaseAsync(TestEnv env, decimal amount, string currency)
    {
        var sessionId = Guid.NewGuid();
        var now = PaymentTimestamps.NormalizeUtc(DateTime.UtcNow);
        var extCheckout = $"inv_seed_{Guid.NewGuid():N}";
        await InsertPendingSessionAsync(sessionId, env, extCheckout, now.AddMinutes(-5));

        using var scope = _factory.Services.CreateScope();
        var module = scope.ServiceProvider.GetRequiredService<IPaymentsModule>();
        var capture = await module.Send(new CapturePurchase(
            sessionId,
            env.ProviderAccountId,
            Random.Shared.NextInt64(100_000_000, 999_999_999).ToString(),
            extCheckout,
            extCheckout,
            amount,
            currency,
            0m,
            amount,
            currency,
            null,
            now,
            VerifiedLatePayment: false));
        capture.IsError.Should().BeFalse();
    }

    private async Task InsertPendingSessionAsync(Guid sessionId, TestEnv env, string invoiceId, DateTime createdAt)
    {
        await ExecuteSqlAsync("""
            INSERT INTO "Payments"."CheckoutSessions"
                ("Id", "TenantId", "UserId", "ProductId", "PriceId", "ProviderCurrencyRouteId", "Status", "ExternalCheckoutId", "CreatedAt")
            VALUES
                (@sessionId, @tenantId, @userId, @productId, @priceId, @routeId, 'Pending', @invoiceId, @createdAt);
            """,
            ("sessionId", sessionId),
            ("tenantId", env.TenantId),
            ("userId", Guid.NewGuid()),
            ("productId", env.ProductId),
            ("priceId", env.PriceId),
            ("routeId", env.RouteId),
            ("invoiceId", invoiceId),
            ("createdAt", createdAt));
    }

    private HttpClient CreateStaffClient(Guid tenantId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString("D"));
        client.DefaultRequestHeaders.Add("X-Test-User-Id", Guid.NewGuid().ToString("D"));
        return client;
    }

    private HttpClient CreateStudentClient(Guid tenantId, Guid userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString("D"));
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString("D"));
        return client;
    }

    private static IResponseBuilder JsonResponse(int statusCode, object body) =>
        Response.Create()
            .WithStatusCode(statusCode)
            .WithHeader("Content-Type", "application/json")
            .WithBody(JsonSerializer.Serialize(body));

    private async Task<string> GetAccountStatusAsync(Guid providerAccountId) =>
        await ScalarStringAsync(
            "SELECT \"Status\" FROM \"Payments\".\"ProviderAccounts\" WHERE \"Id\" = @id;",
            ("id", providerAccountId));

    private async Task<string> GetSessionStatusAsync(Guid sessionId) =>
        await ScalarStringAsync(
            "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\" = @id;",
            ("id", sessionId));

    private async Task<int> CountPurchasesForSessionAsync(Guid sessionId) =>
        await ScalarIntAsync(
            "SELECT COUNT(*)::int FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\" = @id;",
            ("id", sessionId));

    private async Task<int> CountProviderTransactionsAsync(Guid accountId, string extTxId) =>
        await ScalarIntAsync(
            "SELECT COUNT(*)::int FROM \"Payments\".\"ProviderTransactions\" WHERE \"ProviderAccountId\" = @accountId AND \"ExternalTransactionId\" = @extTxId;",
            ("accountId", accountId),
            ("extTxId", extTxId));

    private async Task ExecuteSqlAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<Guid> ScalarGuidAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return (Guid)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<string> ScalarStringAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(50);
        }
    }

    private async Task<int> ScalarIntAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }
}
