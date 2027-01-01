using System.Net;
using System.Net.Http.Json;
using AlphaZero.Shared.Authorization;
using ErrorOr;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using Xunit;

namespace Payments.Tests.Integration.Security;

[Collection("PaymentsApi")]
public sealed class PaymentsSecurityApiFactory : PaymentsApiFactory
{
    public FakePolicyEvaluatorService Evaluator { get; } = new();

    protected override bool OwnsDatabase => false;

    public void UseSharedDatabase(PaymentsApiFactory primary)
    {
        var connectionString = primary.DbConnectionString;
        Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", connectionString);
        Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", connectionString);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Testing:BypassIAM", "false");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPolicyEvaluatorService>();
            services.AddSingleton<IPolicyEvaluatorService>(Evaluator);
        });
    }
}

public sealed class FakePolicyEvaluatorService : IPolicyEvaluatorService
{
    public ErrorOr<Success> ResultToReturn { get; set; } = Result.Success;
    public HashSet<string>? AllowedPermissions { get; set; }
    public List<AuthorizationContext> EvaluatedContexts { get; } = [];

    public Task<ErrorOr<Success>> Authorize(AuthorizationContext context)
    {
        EvaluatedContexts.Add(context);
        if (AllowedPermissions is not null)
        {
            return Task.FromResult<ErrorOr<Success>>(
                context.RequiredPermission is not null && AllowedPermissions.Contains(context.RequiredPermission)
                    ? Result.Success
                    : Error.Forbidden("Access.Denied", $"Denied {context.RequiredPermission}"));
        }

        return Task.FromResult(ResultToReturn);
    }
}

[Collection("PaymentsApi")]
public sealed class PaymentsPermissionTests : IClassFixture<PaymentsSecurityApiFactory>, IAsyncLifetime, IDisposable
{
    private readonly PaymentsSecurityApiFactory _factory;
    private readonly HttpClient _client;
    private readonly string _connectionString;

    public PaymentsPermissionTests(PaymentsSecurityApiFactory factory, PaymentsApiFactory primaryFactory)
    {
        _factory = factory;
        _factory.UseSharedDatabase(primaryFactory);
        _connectionString = primaryFactory.DbConnectionString;
        _client = factory.CreateClient();
    }

    public async Task InitializeAsync()
    {
        // Enable sham-cash explicitly so this class does not depend on another test class running first.
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = true WHERE "Name" = 'sham-cash';""",
            conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _factory.Evaluator.ResultToReturn = Result.Success;
        _factory.Evaluator.AllowedPermissions = null;
        _factory.Evaluator.EvaluatedContexts.Clear();
    }

    private void SetTenant(Guid tenantId)
    {
        _client.DefaultRequestHeaders.Remove("X-TenantId");
        _client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
    }

    [Fact]
    public async Task All_staff_endpoints_return_403_when_policy_denies_and_check_expected_permissions()
    {
        _factory.Evaluator.ResultToReturn = Error.Forbidden("Access.Denied", "Denied");
        var tenantId = Guid.NewGuid();
        SetTenant(tenantId);
        var randomId = Guid.NewGuid();

        var responses = new List<(string Route, HttpResponseMessage Response, string ExpectedPermission, string ExpectedType, string ExpectedPath)>
        {
            ("GET /payments/products", await _client.GetAsync("/payments/products"),
                "payments:ManageCatalog", "tenant", $"tenants/tenant/{tenantId:D}"),
            ("POST /payments/prices", await _client.PostAsJsonAsync("/payments/prices",
                    new { productId = randomId, amount = 10m, currency = "USD" }),
                "payments:ManageCatalog", "tenant", $"tenants/tenant/{tenantId:D}"),
            ("POST /payments/prices/{id}/archive", await _client.PostAsJsonAsync($"/payments/prices/{randomId}/archive", new { }),
                "payments:ManageCatalog", "tenant", $"tenants/tenant/{tenantId:D}"),
            ("GET /payments/settings/{tenantId}", await _client.GetAsync($"/payments/settings/{tenantId}"),
                "payments:ManageAcademySettings", "platform", "platform/root"),
            ("PUT /payments/settings/{tenantId}", await _client.PutAsJsonAsync($"/payments/settings/{tenantId}",
                    new { onlineSellingEnabled = true, commissionShare = 0.2m }),
                "payments:ManageAcademySettings", "platform", "platform/root"),
            ("GET /payments/providers", await _client.GetAsync("/payments/providers"),
                "payments:ManageProviders", "platform", "platform/root"),
            ("POST /payments/provider-accounts", await _client.PostAsJsonAsync("/payments/provider-accounts",
                    new
                    {
                        providerName = "sham-cash",
                        environment = "Test",
                        externalAccountId = "acct-perm",
                        status = "Active",
                        credentialSecretName = "cred",
                        webhookSecretName = "hook"
                    }),
                "payments:ManageProviders", "platform", "platform/root"),
            ("PATCH /payments/provider-accounts/{id}/status", await _client.PatchAsJsonAsync(
                    $"/payments/provider-accounts/{randomId}/status", new { status = "Degraded" }),
                "payments:ManageProviders", "platform", "platform/root"),
            ("PATCH /payments/provider-accounts/{id}", await _client.PatchAsJsonAsync(
                    $"/payments/provider-accounts/{randomId}", new { credentialSecretName = "cred-rotated" }),
                "payments:ManageProviders", "platform", "platform/root"),
            ("POST /payments/provider-accounts/{id}/routes", await _client.PostAsJsonAsync(
                    $"/payments/provider-accounts/{randomId}/routes",
                    new
                    {
                        integrationCurrency = "SYP",
                        settlementCurrency = "SYP",
                        presentmentMode = "Exact",
                        enabled = true
                    }),
                "payments:ManageProviders", "platform", "platform/root"),
            ("POST /payments/provider-accounts/{id}/routes/{routeId}/disable", await _client.PostAsJsonAsync(
                    $"/payments/provider-accounts/{randomId}/routes/{Guid.NewGuid()}/disable", new { }),
                "payments:ManageProviders", "platform", "platform/root"),
            ("POST /payments/webhooks/{eventId}/redrive", await _client.PostAsJsonAsync(
                    $"/payments/webhooks/{randomId}/redrive", new { }),
                "payments:RunReconciliation", "platform", "platform/root"),
            ("GET /payments/webhooks", await _client.GetAsync("/payments/webhooks"),
                "payments:RunReconciliation", "platform", "platform/root"),
            ("POST /payments/reconciliation/run", await _client.PostAsJsonAsync(
                    "/payments/reconciliation/run", new { kind = "ProviderHealth" }),
                "payments:RunReconciliation", "platform", "platform/root"),
            ("GET /payments/reconciliation/runs", await _client.GetAsync(
                    "/payments/reconciliation/runs"),
                "payments:RunReconciliation", "platform", "platform/root"),
            ("GET /payments/reconciliation/findings", await _client.GetAsync(
                    "/payments/reconciliation/findings"),
                "payments:RunReconciliation", "platform", "platform/root"),
            ("POST /payments/reconciliation/findings/{findingId}/resolve", await _client.PostAsJsonAsync(
                    $"/payments/reconciliation/findings/{randomId}/resolve", new { }),
                "payments:RunReconciliation", "platform", "platform/root"),
            ("GET /payments/unapplied-transactions?tenantId=...", await _client.GetAsync(
                    $"/payments/unapplied-transactions?tenantId={tenantId:D}"),
                "payments:OpenReview", "tenant", $"tenants/tenant/{tenantId:D}"),
            ("GET /payments/unapplied-transactions (platform)", await _client.GetAsync(
                    "/payments/unapplied-transactions"),
                "payments:OpenReview", "platform", "platform/root"),
            ("GET /payments/review-cases?tenantId=...", await _client.GetAsync(
                    $"/payments/review-cases?tenantId={tenantId:D}"),
                "payments:OpenReview", "tenant", $"tenants/tenant/{tenantId:D}"),
            ("GET /payments/review-cases/{caseId}?tenantId=...", await _client.GetAsync(
                    $"/payments/review-cases/{randomId}?tenantId={tenantId:D}"),
                "payments:OpenReview", "tenant", $"tenants/tenant/{tenantId:D}"),
            ("POST /payments/review-cases (tenant)", await _client.PostAsJsonAsync(
                    "/payments/review-cases",
                    new
                    {
                        tenantId,
                        type = "ApplyUnappliedFunds",
                        providerAccountId = randomId,
                        providerTransactionId = Guid.NewGuid(),
                        checkoutSessionId = Guid.NewGuid(),
                        amount = 50m,
                        currency = "USD",
                        evidenceReference = "ev-perm-tenant"
                    }),
                "payments:OpenReview", "tenant", $"tenants/tenant/{tenantId:D}"),
            ("POST /payments/review-cases (unmatched platform)", await _client.PostAsJsonAsync(
                    "/payments/review-cases",
                    new
                    {
                        type = "UnappliedReturn",
                        providerAccountId = randomId,
                        providerTransactionId = Guid.NewGuid(),
                        amount = 50m,
                        currency = "USD",
                        evidenceReference = "ev-perm-platform"
                    }),
                "payments:OpenReview", "platform", "platform/root"),
            ("POST /payments/review-cases/{caseId}/decide", await _client.PostAsJsonAsync(
                    $"/payments/review-cases/{randomId}/decide",
                    new { approve = true }),
                "payments:ApproveReview", "platform", "platform/root"),
            ("POST /payments/review-cases/{caseId}/resolve-apply", await _client.PostAsJsonAsync(
                    $"/payments/review-cases/{randomId}/resolve-apply",
                    new { }),
                "payments:ApproveReview", "platform", "platform/root"),
            ("POST /payments/review-cases/{caseId}/resolve-return", await _client.PostAsJsonAsync(
                    $"/payments/review-cases/{randomId}/resolve-return",
                    new
                    {
                        externalTransactionId = "out-perm-1",
                        occurredAt = DateTime.UtcNow,
                        evidenceReference = "ev-perm-return"
                    }),
                "payments:ApproveReview", "platform", "platform/root"),
            ("POST /payments/review-cases/{caseId}/resolve-reversal", await _client.PostAsJsonAsync(
                    $"/payments/review-cases/{randomId}/resolve-reversal",
                    new
                    {
                        externalTransactionId = "out-perm-rev-1",
                        occurredAt = DateTime.UtcNow,
                        evidenceReference = "ev-perm-rev"
                    }),
                "payments:ApproveReview", "platform", "platform/root"),
            ("GET /payments/refund-requests", await _client.GetAsync("/payments/refund-requests"),
                "payments:IssueRefund", "platform", "platform/root"),
            ("POST /payments/refund-requests/{id}/decide", await _client.PostAsJsonAsync(
                    $"/payments/refund-requests/{randomId}/decide",
                    new { approve = false, decisionNotes = "nope" }),
                "payments:IssueRefund", "platform", "platform/root"),
            ("POST /payments/purchases/{id}/refunds", await _client.PostAsJsonAsync(
                    $"/payments/purchases/{randomId}/refunds",
                    new { reasonCode = "Other", reason = "direct" }),
                "payments:IssueRefund", "platform", "platform/root"),
            ("POST /payments/refunds/{id}/retry", await _client.PostAsJsonAsync(
                    $"/payments/refunds/{randomId}/retry", new { }),
                "payments:IssueRefund", "platform", "platform/root"),
            ("GET /payments/refunds", await _client.GetAsync("/payments/refunds"),
                "payments:IssueRefund", "platform", "platform/root"),
            ("POST /payments/reviews/{caseId}/resolve-adjustment", await _client.PostAsJsonAsync(
                    $"/payments/reviews/{randomId}/resolve-adjustment", new { }),
                "payments:AdjustLedger", "platform", "platform/root"),
            ("POST /payments/settlements/review-cases", await _client.PostAsJsonAsync(
                    "/payments/settlements/review-cases",
                    new
                    {
                        tenantId,
                        providerAccountId = randomId,
                        payableAccountId = Guid.NewGuid(),
                        sourceAccountId = Guid.NewGuid(),
                        destinationSnapshot = "{}",
                        amount = 100m,
                        currency = "USD",
                        evidenceReference = "ev-perm-settlement"
                    }),
                "payments:RecordSettlement", "platform", "platform/root"),
            ("POST /payments/settlements/review-cases/{caseId}/revalidate", await _client.PostAsJsonAsync(
                    $"/payments/settlements/review-cases/{randomId}/revalidate", new { }),
                "payments:RecordSettlement", "platform", "platform/root"),
            ("POST /payments/settlements/review-cases/{caseId}/record", await _client.PostAsJsonAsync(
                    $"/payments/settlements/review-cases/{randomId}/record",
                    new { externalReference = "ext-1", evidenceReference = "ev-1" }),
                "payments:RecordSettlement", "platform", "platform/root"),
            ("GET /payments/reconciliation/summary", await _client.GetAsync("/payments/reconciliation/summary"),
                "payments:RunReconciliation", "platform", "platform/root"),
            ("POST /payments/analytics/rebuild", await _client.PostAsJsonAsync(
                    "/payments/analytics/rebuild", new { }),
                "payments:RunReconciliation", "platform", "platform/root"),
            ("GET /payments/webhooks/{eventId}/payload", await _client.GetAsync(
                    $"/payments/webhooks/{randomId}/payload"),
                "payments:RunReconciliation", "platform", "platform/root"),
            ("GET /payments/providers/routes/{routeId}/risk-overrides", await _client.GetAsync(
                    $"/payments/providers/routes/{randomId}/risk-overrides"),
                "payments:ManageAcademySettings", "platform", "platform/root"),
            ("PUT /payments/tenants/{tenantId}/routes/{routeId}/risk-overrides", await _client.PutAsJsonAsync(
                    $"/payments/tenants/{tenantId}/routes/{randomId}/risk-overrides",
                    new { shortHoldDays = (short)1 }),
                "payments:ManageAcademySettings", "platform", "platform/root"),
        };

        foreach (var (route, response, _, _, _) in responses)
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"denied policy must block {route}");

        _factory.Evaluator.EvaluatedContexts.Should().HaveCount(responses.Count);
        for (var i = 0; i < responses.Count; i++)
        {
            var ctx = _factory.Evaluator.EvaluatedContexts[i];
            ctx.RequiredPermission.Should().Be(responses[i].ExpectedPermission);
            ctx.ResourceType.Should().Be(responses[i].ExpectedType);
            ctx.ResourcePath.Should().Be(responses[i].ExpectedPath);
        }
    }

    [Fact]
    public async Task Staff_endpoints_pass_through_IAM_when_policy_allows()
    {
        _factory.Evaluator.ResultToReturn = Result.Success;
        var tenantId = Guid.NewGuid();
        SetTenant(tenantId);
        var missingId = Guid.NewGuid();

        var products = await _client.GetAsync("/payments/products");
        var createPrice = await _client.PostAsJsonAsync("/payments/prices",
            new { productId = missingId, amount = 10m, currency = "USD" });
        var archivePrice = await _client.PostAsJsonAsync($"/payments/prices/{missingId}/archive", new { });
        var getSettings = await _client.GetAsync($"/payments/settings/{tenantId}");
        var getProviders = await _client.GetAsync("/payments/providers");
        var patchStatus = await _client.PatchAsJsonAsync($"/payments/provider-accounts/{missingId}/status",
            new { status = "Degraded" });
        var addRoute = await _client.PostAsJsonAsync($"/payments/provider-accounts/{missingId}/routes",
            new { integrationCurrency = "SYP", settlementCurrency = "SYP", presentmentMode = "Exact", enabled = true });
        var disableRoute = await _client.PostAsJsonAsync(
            $"/payments/provider-accounts/{missingId}/routes/{Guid.NewGuid()}/disable", new { });
        var redrive = await _client.PostAsJsonAsync($"/payments/webhooks/{missingId}/redrive", new { });
        var unapplied = await _client.GetAsync("/payments/unapplied-transactions");
        var reviewCases = await _client.GetAsync("/payments/review-cases");
        var getReviewCase = await _client.GetAsync($"/payments/review-cases/{missingId}");
        var decideCase = await _client.PostAsJsonAsync($"/payments/review-cases/{missingId}/decide", new { approve = true });
        var resolveApply = await _client.PostAsJsonAsync($"/payments/review-cases/{missingId}/resolve-apply", new { });
        var resolveReturn = await _client.PostAsJsonAsync($"/payments/review-cases/{missingId}/resolve-return",
            new { externalTransactionId = "out-missing", occurredAt = DateTime.UtcNow, evidenceReference = "ev" });
        var resolveReversal = await _client.PostAsJsonAsync($"/payments/review-cases/{missingId}/resolve-reversal",
            new { externalTransactionId = "out-missing-rev", occurredAt = DateTime.UtcNow, evidenceReference = "ev" });
        var listRefundRequests = await _client.GetAsync("/payments/refund-requests");
        var decideRefundRequest = await _client.PostAsJsonAsync($"/payments/refund-requests/{missingId}/decide",
            new { approve = false, decisionNotes = "missing" });
        var issuePlatformRefund = await _client.PostAsJsonAsync($"/payments/purchases/{missingId}/refunds",
            new { reasonCode = "Other", reason = "missing" });
        var retryRefund = await _client.PostAsJsonAsync($"/payments/refunds/{missingId}/retry", new { });

        products.StatusCode.Should().Be(HttpStatusCode.OK);
        createPrice.StatusCode.Should().Be(HttpStatusCode.NotFound);
        archivePrice.StatusCode.Should().Be(HttpStatusCode.NotFound);
        getSettings.StatusCode.Should().Be(HttpStatusCode.NotFound);
        getProviders.StatusCode.Should().Be(HttpStatusCode.OK);
        patchStatus.StatusCode.Should().Be(HttpStatusCode.NotFound);
        addRoute.StatusCode.Should().Be(HttpStatusCode.NotFound);
        disableRoute.StatusCode.Should().Be(HttpStatusCode.NotFound);
        redrive.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unapplied.StatusCode.Should().Be(HttpStatusCode.OK);
        reviewCases.StatusCode.Should().Be(HttpStatusCode.OK);
        getReviewCase.StatusCode.Should().Be(HttpStatusCode.NotFound);
        decideCase.StatusCode.Should().Be(HttpStatusCode.NotFound);
        resolveApply.StatusCode.Should().Be(HttpStatusCode.NotFound);
        resolveReturn.StatusCode.Should().Be(HttpStatusCode.NotFound);
        resolveReversal.StatusCode.Should().Be(HttpStatusCode.NotFound);
        listRefundRequests.StatusCode.Should().Be(HttpStatusCode.OK);
        decideRefundRequest.StatusCode.Should().Be(HttpStatusCode.NotFound);
        issuePlatformRefund.StatusCode.Should().Be(HttpStatusCode.NotFound);
        retryRefund.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Student_endpoints_require_authentication_and_reject_anonymous_callers()
    {
        using var anonClient = _factory.CreateClient();
        anonClient.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        anonClient.DefaultRequestHeaders.Add("X-TenantId", Guid.NewGuid().ToString());

        (await anonClient.GetAsync($"/payments/checkout/methods?productId={Guid.NewGuid()}&priceId={Guid.NewGuid()}"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonClient.PostAsJsonAsync("/payments/checkout/sessions",
                new { productId = Guid.NewGuid(), priceId = Guid.NewGuid(), providerCurrencyRouteId = Guid.NewGuid() }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonClient.GetAsync("/payments/purchases"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonClient.GetAsync($"/payments/purchases/{Guid.NewGuid()}"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonClient.PostAsJsonAsync($"/payments/purchases/{Guid.NewGuid()}/refund-requests",
                new { reason = "Changed my mind" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonClient.PostAsJsonAsync($"/payments/refund-requests/{Guid.NewGuid()}/cancel", new { }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonClient.GetAsync("/payments/refund-requests/me"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonClient.GetAsync($"/payments/purchases/{Guid.NewGuid()}/refund-requests"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task OpenReview_allows_AdjustLedger_only_for_ManualCorrection()
    {
        var tenantId = Guid.NewGuid();
        SetTenant(tenantId);
        _factory.Evaluator.AllowedPermissions = ["payments:AdjustLedger"];

        var manualRes = await _client.PostAsJsonAsync("/payments/review-cases", new
        {
            tenantId,
            type = "ManualCorrection",
            providerAccountId = Guid.NewGuid(),
            amount = 10m,
            currency = "USD",
            evidenceReference = "ev-manual"
        });
        manualRes.StatusCode.Should().NotBe(HttpStatusCode.Forbidden);

        var otherRes = await _client.PostAsJsonAsync("/payments/review-cases", new
        {
            tenantId,
            type = "ApplyUnappliedFunds",
            providerAccountId = Guid.NewGuid(),
            providerTransactionId = Guid.NewGuid(),
            checkoutSessionId = Guid.NewGuid(),
            amount = 10m,
            currency = "USD",
            evidenceReference = "ev-other"
        });
        otherRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Analytics_transactions_allows_IssueRefund_and_denies_unrelated_permission()
    {
        var tenantId = Guid.NewGuid();
        SetTenant(tenantId);
        var url = $"/payments/analytics/transactions?providerAccountId={Guid.NewGuid()}&settlementCurrency=USD&tenantId={tenantId}";

        _factory.Evaluator.AllowedPermissions = ["payments:ManageCatalog"];
        (await _client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        _factory.Evaluator.AllowedPermissions = ["payments:IssueRefund"];
        (await _client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Provider_accounts_directory_checks_permissions_and_hides_secret_names()
    {
        var tenantId = Guid.NewGuid();
        SetTenant(tenantId);

        _factory.Evaluator.AllowedPermissions = ["payments:ManageCatalog"];
        (await _client.GetAsync("/payments/provider-accounts/directory"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // TenantAdminAccess-equivalent permission
        _factory.Evaluator.AllowedPermissions = ["payments:ViewAnalytics"];
        var tenantResp = await _client.GetAsync("/payments/provider-accounts/directory");
        tenantResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var tenantBody = await tenantResp.Content.ReadAsStringAsync();
        tenantBody.Should().NotContain("credentialSecretName");
        tenantBody.Should().NotContain("webhookSecretName");

        // PlatformFinanceAccess-equivalent permission
        _factory.Evaluator.AllowedPermissions = ["payments:RecordSettlement"];
        var financeResp = await _client.GetAsync("/payments/provider-accounts/directory");
        financeResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var financeBody = await financeResp.Content.ReadAsStringAsync();
        financeBody.Should().NotContain("credentialSecretName");
        financeBody.Should().NotContain("webhookSecretName");

        // ManageProviders succeeds and includes secret names
        _factory.Evaluator.AllowedPermissions = ["payments:ManageProviders"];
        var createResp = await _client.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = Guid.NewGuid(),
            providerName = "sham-cash",
            environment = "Test",
            externalAccountId = $"sc-dir-{Guid.NewGuid():N}",
            status = "Active",
            credentialSecretName = "shamcash/dir/cred",
            webhookSecretName = "shamcash/dir/hook"
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var managerResp = await _client.GetAsync("/payments/provider-accounts/directory");
        managerResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var managerBody = await managerResp.Content.ReadAsStringAsync();
        managerBody.Should().Contain("credentialSecretName");
        managerBody.Should().Contain("shamcash/dir/cred");
    }

    [Fact]
    public async Task Ledger_accounts_endpoint_allows_expected_permissions_and_validates_filters()
    {
        var tenantId = Guid.NewGuid();
        SetTenant(tenantId);

        _factory.Evaluator.AllowedPermissions = ["payments:IssueRefund"];
        (await _client.GetAsync("/payments/ledger-accounts"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        foreach (var perm in new[] { "payments:RecordSettlement", "payments:AdjustLedger", "payments:OpenReview" })
        {
            _factory.Evaluator.AllowedPermissions = [perm];
            (await _client.GetAsync("/payments/ledger-accounts?page=1&pageSize=50"))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        _factory.Evaluator.AllowedPermissions = ["payments:OpenReview"];
        (await _client.GetAsync("/payments/ledger-accounts?pageSize=101"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.GetAsync("/payments/ledger-accounts?role=Bogus"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Refunds_endpoint_allows_IssueRefund_and_validates_status()
    {
        var tenantId = Guid.NewGuid();
        SetTenant(tenantId);

        _factory.Evaluator.AllowedPermissions = ["payments:IssueRefund"];
        (await _client.GetAsync("/payments/refunds?page=1&pageSize=25&status=Pending"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetAsync("/payments/refunds?status=NotAStatus"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Webhooks_list_endpoint_checks_RunReconciliation_and_validates_filters()
    {
        var tenantId = Guid.NewGuid();
        SetTenant(tenantId);

        _factory.Evaluator.AllowedPermissions = ["payments:IssueRefund"];
        (await _client.GetAsync("/payments/webhooks"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        _factory.Evaluator.AllowedPermissions = ["payments:RunReconciliation"];
        var okResp = await _client.GetAsync("/payments/webhooks?providerName=stripe&state=Pending&page=1&pageSize=25");
        okResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await okResp.Content.ReadAsStringAsync();
        body.Should().NotContain("payloadJson");

        (await _client.GetAsync("/payments/webhooks?state=NotAState"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.GetAsync("/payments/webhooks?pageSize=101"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.GetAsync("/payments/webhooks?fromUtc=2026-12-20T00:00:00Z&toUtc=2026-12-10T00:00:00Z"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Settlements_list_endpoint_allows_RecordSettlement_and_ViewPlatformAnalytics()
    {
        var tenantId = Guid.NewGuid();
        SetTenant(tenantId);

        _factory.Evaluator.AllowedPermissions = ["payments:IssueRefund"];
        (await _client.GetAsync("/payments/settlements"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        foreach (var perm in new[] { "payments:RecordSettlement", "payments:ViewPlatformAnalytics" })
        {
            _factory.Evaluator.AllowedPermissions = [perm];
            (await _client.GetAsync("/payments/settlements?page=1&pageSize=25&currency=USD"))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        _factory.Evaluator.AllowedPermissions = ["payments:RecordSettlement"];
        (await _client.GetAsync("/payments/settlements?currency=US"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.GetAsync("/payments/settlements?pageSize=101"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Provider_account_patch_validates_updates_and_audits()
    {
        var tenantId = Guid.NewGuid();
        SetTenant(tenantId);
        var accountId = Guid.NewGuid();

        // Denied without ManageProviders
        _factory.Evaluator.AllowedPermissions = ["payments:RecordSettlement"];
        (await _client.PatchAsJsonAsync($"/payments/provider-accounts/{accountId}",
                new { credentialSecretName = "shamcash/test/cred-v2" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Empty body -> 400
        _factory.Evaluator.AllowedPermissions = ["payments:ManageProviders"];
        (await _client.PatchAsJsonAsync($"/payments/provider-accounts/{accountId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Unknown account -> 404
        (await _client.PatchAsJsonAsync($"/payments/provider-accounts/{accountId}",
                new { credentialSecretName = "shamcash/test/cred-v2" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Create then patch
        var createResp = await _client.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "sham-cash",
            environment = "Test",
            externalAccountId = "sc-patch-orig",
            status = "Active",
            credentialSecretName = "shamcash/test/cred-v1",
            webhookSecretName = "shamcash/test/hook-v1"
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);

        // Changing externalAccountId -> 409 ProviderAccount.IdentityImmutable
        var conflictResp = await _client.PatchAsJsonAsync($"/payments/provider-accounts/{accountId}", new
        {
            externalAccountId = "sc-patch-changed",
            credentialSecretName = "shamcash/test/cred-v2"
        });
        conflictResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await conflictResp.Content.ReadAsStringAsync()).Should().Contain("ProviderAccount.IdentityImmutable");

        // Rotating secret names (with same externalAccountId as no-op) -> 200 OK
        var patchResp = await _client.PatchAsJsonAsync($"/payments/provider-accounts/{accountId}", new
        {
            externalAccountId = "sc-patch-orig",
            credentialSecretName = "shamcash/test/cred-v2",
            webhookSecretName = "shamcash/test/hook-v2"
        });
        var patchBody = await patchResp.Content.ReadAsStringAsync();
        patchResp.StatusCode.Should().Be(HttpStatusCode.OK, because: patchBody);
        patchBody.Should().Contain("sc-patch-orig");
        patchBody.Should().Contain("shamcash/test/cred-v2");
        patchBody.Should().Contain("shamcash/test/hook-v2");
    }
}
