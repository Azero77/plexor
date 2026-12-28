using System.Security.Claims;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Modules.Payments.Presentation.Endpoints;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Payments.UnitTests.Presentation;

public sealed class PaymentsDiscoveryUnitTests
{
    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "AlphaZero.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class StubTenantProvider(Guid? tenantId) : ITenantProvider
    {
        public Guid? GetTenant() => tenantId;
    }

    private sealed class StubPolicyEvaluator(HashSet<string> allowedPermissions) : IPolicyEvaluatorService
    {
        public List<AuthorizationContext> Evaluated { get; } = [];

        public Task<ErrorOr<Success>> Authorize(AuthorizationContext context)
        {
            Evaluated.Add(context);
            return Task.FromResult<ErrorOr<Success>>(
                context.RequiredPermission is not null && allowedPermissions.Contains(context.RequiredPermission)
                    ? Result.Success
                    : Error.Forbidden("Access.Denied", $"Denied {context.RequiredPermission}"));
        }
    }

    private sealed class StubPaymentsReadStore : IPaymentsReadStore
    {
        public bool? LastIncludeSecretNames { get; private set; }
        public (Guid? TenantId, Guid? ProviderAccountId, string? Currency, string? Role, int Page, int PageSize)? LastLedgerQuery { get; private set; }
        public (Guid? TenantId, Guid? PurchaseId, Guid? ProviderAccountId, string? Status, int Page, int PageSize)? LastRefundQuery { get; private set; }

        public Task<ProductCatalogPage> ListTenantProductsAsync(Guid tenantId, int page, int pageSize, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<AcademyPaymentSettingsDto?> GetAcademyPaymentSettingsAsync(Guid tenantId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<(IReadOnlyList<RegisteredPaymentProviderDto> Providers, IReadOnlyList<ProviderAccountDto> Accounts)> ListPaymentProvidersAsync(CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<PurchasePage> ListStudentPurchasesAsync(Guid tenantId, Guid userId, int page, int pageSize, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<PurchaseDetail?> GetStudentPurchaseAsync(Guid tenantId, Guid userId, Guid purchaseId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<ProviderDirectoryAccountDto>> ListProviderDirectoryAsync(bool includeSecretNames, CancellationToken ct)
        {
            LastIncludeSecretNames = includeSecretNames;
            IReadOnlyList<ProviderDirectoryAccountDto> items =
            [
                new(
                    Guid.CreateVersion7(),
                    "stripe",
                    "Test",
                    "Active",
                    [new(Guid.CreateVersion7(), "USD", "USD", "Exact", true)],
                    includeSecretNames ? "cred-secret" : null,
                    includeSecretNames ? "hook-secret" : null)
            ];
            return Task.FromResult(items);
        }

        public Task<PagedResult<LedgerAccountDto>> ListLedgerAccountsAsync(
            Guid? tenantId, Guid? providerAccountId, string? currency, string? role, int page, int pageSize, CancellationToken ct)
        {
            LastLedgerQuery = (tenantId, providerAccountId, currency, role, page, pageSize);
            return Task.FromResult(new PagedResult<LedgerAccountDto>([], 0, page, pageSize));
        }

        public Task<PagedResult<RefundSummaryDto>> ListRefundsAsync(
            Guid? tenantId, Guid? purchaseId, Guid? providerAccountId, string? status, int page, int pageSize, CancellationToken ct)
        {
            LastRefundQuery = (tenantId, purchaseId, providerAccountId, status, page, pageSize);
            return Task.FromResult(new PagedResult<RefundSummaryDto>([], 0, page, pageSize));
        }

        public Task<PagedResult<WebhookEventSummaryDto>> ListWebhookEventsAsync(
            string? providerName, string? state, DateTime? fromUtc, DateTime? toUtc, int page, int pageSize, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<PagedResult<SettlementDto>> ListSettlementsAsync(
            Guid? tenantId, Guid? providerAccountId, string? currency, int page, int pageSize, CancellationToken ct) =>
            throw new NotImplementedException();
    }

    private static (DefaultHttpContext Context, StubPolicyEvaluator Evaluator) BuildContext(
        string? environmentName,
        bool bypassIam,
        params string[] allowedPermissions)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Testing:BypassIAM"] = bypassIam ? "true" : "false"
            })
            .Build());

        if (environmentName is not null)
            services.AddSingleton<IHostEnvironment>(new StubHostEnvironment(environmentName));

        var evaluator = new StubPolicyEvaluator(new HashSet<string>(allowedPermissions, StringComparer.Ordinal));
        services.AddSingleton<IPolicyEvaluatorService>(evaluator);

        var httpContext = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };

        return (httpContext, evaluator);
    }

    private static ClaimsPrincipal BuildStaffUser() =>
        new(new ClaimsIdentity(
        [
            new Claim("principalId", Guid.CreateVersion7().ToString("D")),
            new Claim("type", "PlatformAdmin")
        ], "TestAuth"));

    [Fact]
    public async Task MultiPermissionAuth_preserves_global_ResourceTenantId_for_AppUrn_when_header_tenant_present()
    {
        var headerTenantId = Guid.CreateVersion7();
        var (httpContext, evaluator) = BuildContext(Environments.Production, bypassIam: false, "payments:OpenReview");
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(httpContext.RequestServices.GetRequiredService<IConfiguration>());
        services.AddSingleton<IHostEnvironment>(httpContext.RequestServices.GetRequiredService<IHostEnvironment>());
        services.AddSingleton<IPolicyEvaluatorService>(evaluator);
        services.AddSingleton<ITenantProvider>(new StubTenantProvider(headerTenantId));
        httpContext.RequestServices = services.BuildServiceProvider();

        var result = await PaymentsMultiPermissionAuth.AuthorizeAnyAsync(
            httpContext,
            BuildStaffUser(),
            [("payments:OpenReview", ResourceArn.AppUrn)],
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        evaluator.Evaluated.Should().ContainSingle();
        var ctx = evaluator.Evaluated[0];
        ctx.ResourceTenantId.Should().Be("global");
        var tenantSegment = !string.IsNullOrWhiteSpace(ctx.ResourceTenantId)
            ? ctx.ResourceTenantId
            : ctx.TenantId?.ToString() ?? ResourceArn.GlobalTenant;
        ResourceArn.Create(ctx.ResourceType, tenantSegment, ctx.ResourcePath).Value.Value
            .Should().Be("az:platform:global:root");
    }

    [Fact]
    public async Task MultiPermissionAuth_allows_second_permission_when_first_is_denied()
    {
        var (httpContext, evaluator) = BuildContext(Environments.Production, bypassIam: false, "payments:AdjustLedger");

        var result = await PaymentsMultiPermissionAuth.AuthorizeAnyAsync(
            httpContext,
            BuildStaffUser(),
            [("payments:OpenReview", ResourceArn.AppUrn), ("payments:AdjustLedger", ResourceArn.AppUrn)],
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Should().Be("payments:AdjustLedger");
        evaluator.Evaluated.Select(e => e.RequiredPermission)
            .Should().Equal("payments:OpenReview", "payments:AdjustLedger");
    }

    [Fact]
    public async Task MultiPermissionAuth_fails_closed_in_production_even_when_BypassIAM_true()
    {
        var (httpContext, evaluator) = BuildContext(Environments.Production, bypassIam: true);

        var result = await PaymentsMultiPermissionAuth.AuthorizeAnyAsync(
            httpContext,
            BuildStaffUser(),
            [("payments:OpenReview", ResourceArn.AppUrn)],
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.Denied");
        evaluator.Evaluated.Should().HaveCount(1);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void MultiPermissionAuth_bypass_enabled_only_in_dev_or_testing(string envName)
    {
        var (httpContext, _) = BuildContext(envName, bypassIam: true);
        PaymentsMultiPermissionAuth.IsBypassEnabled(httpContext).Should().BeTrue();
    }

    [Fact]
    public void ProviderDirectoryAccountDto_omits_secret_names_from_json_when_null()
    {
        var dto = new ProviderDirectoryAccountDto(
            Guid.CreateVersion7(), "stripe", "Test", "Active",
            [new(Guid.CreateVersion7(), "USD", "USD", "Exact", true)]);

        var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.Should().NotContain("credentialSecretName");
        json.Should().NotContain("webhookSecretName");
    }

    [Fact]
    public async Task ListProviderDirectoryHandler_forwards_includeSecretNames()
    {
        var store = new StubPaymentsReadStore();
        var handler = new ListProviderDirectoryHandler(store);

        var resWithout = await handler.Handle(new ListProviderDirectory(IncludeSecretNames: false), CancellationToken.None);
        resWithout.IsError.Should().BeFalse();
        store.LastIncludeSecretNames.Should().BeFalse();
        resWithout.Value[0].CredentialSecretName.Should().BeNull();
        resWithout.Value[0].WebhookSecretName.Should().BeNull();

        var resWith = await handler.Handle(new ListProviderDirectory(IncludeSecretNames: true), CancellationToken.None);
        resWith.IsError.Should().BeFalse();
        store.LastIncludeSecretNames.Should().BeTrue();
        resWith.Value[0].CredentialSecretName.Should().Be("cred-secret");
        resWith.Value[0].WebhookSecretName.Should().Be("hook-secret");
    }

    [Theory]
    [InlineData(0, 50)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    public async Task ListLedgerAccountsHandler_rejects_invalid_pagination(int page, int pageSize)
    {
        var handler = new ListLedgerAccountsHandler(new StubPaymentsReadStore());
        var res = await handler.Handle(new ListLedgerAccounts(null, null, null, null, page, pageSize), CancellationToken.None);
        res.IsError.Should().BeTrue();
        res.FirstError.Code.Should().Be("Payments.Pagination");
    }

    [Fact]
    public async Task ListLedgerAccountsHandler_validates_currency_and_role_and_normalizes()
    {
        var store = new StubPaymentsReadStore();
        var handler = new ListLedgerAccountsHandler(store);

        var badCurrency = await handler.Handle(new ListLedgerAccounts(null, null, "US", null, 1, 50), CancellationToken.None);
        badCurrency.IsError.Should().BeTrue();
        badCurrency.FirstError.Code.Should().Be("Payments.Currency");

        var badRole = await handler.Handle(new ListLedgerAccounts(null, null, "USD", "NotARole", 1, 50), CancellationToken.None);
        badRole.IsError.Should().BeTrue();
        badRole.FirstError.Code.Should().Be("LedgerAccount.Role");

        var ok = await handler.Handle(new ListLedgerAccounts(null, null, " usd ", "academyPayable", 2, 25), CancellationToken.None);
        ok.IsError.Should().BeFalse();
        store.LastLedgerQuery!.Value.Currency.Should().Be("USD");
        store.LastLedgerQuery!.Value.Role.Should().Be("AcademyPayable");
        store.LastLedgerQuery!.Value.Page.Should().Be(2);
        store.LastLedgerQuery!.Value.PageSize.Should().Be(25);
    }

    [Theory]
    [InlineData(0, 25)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    public async Task ListRefundsHandler_rejects_invalid_pagination(int page, int pageSize)
    {
        var handler = new ListRefundsHandler(new StubPaymentsReadStore());
        var res = await handler.Handle(new ListRefunds(null, null, null, null, page, pageSize), CancellationToken.None);
        res.IsError.Should().BeTrue();
        res.FirstError.Code.Should().Be("Payments.Pagination");
    }

    [Fact]
    public async Task ListRefundsHandler_validates_status_and_normalizes()
    {
        var store = new StubPaymentsReadStore();
        var handler = new ListRefundsHandler(store);

        var badStatus = await handler.Handle(new ListRefunds(null, null, null, "Unknown", 1, 25), CancellationToken.None);
        badStatus.IsError.Should().BeTrue();
        badStatus.FirstError.Code.Should().Be("Refund.Status");

        var ok = await handler.Handle(new ListRefunds(null, null, null, "succeeded", 1, 25), CancellationToken.None);
        ok.IsError.Should().BeFalse();
        store.LastRefundQuery!.Value.Status.Should().Be("Succeeded");
    }
}
