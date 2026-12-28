using System.Security.Claims;
using AlphaZero.Modules.Payments.Presentation.Endpoints.Analytics;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Payments.UnitTests.Presentation;

public sealed class AnalyticsEndpointAuthTests
{
    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "AlphaZero.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class DenyingPolicyEvaluator : IPolicyEvaluatorService
    {
        public int CallCount { get; private set; }

        public Task<ErrorOr<Success>> Authorize(AuthorizationContext context)
        {
            CallCount++;
            return Task.FromResult<ErrorOr<Success>>(Error.Forbidden("Access.Denied", "Denied by policy evaluator."));
        }
    }

    private static (DefaultHttpContext Context, DenyingPolicyEvaluator Evaluator) BuildContext(
        string? environmentName,
        bool bypassIam)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Testing:BypassIAM"] = bypassIam ? "true" : "false"
            })
            .Build();
        services.AddSingleton<IConfiguration>(config);

        if (environmentName is not null)
            services.AddSingleton<IHostEnvironment>(new StubHostEnvironment(environmentName));

        var evaluator = new DenyingPolicyEvaluator();
        services.AddSingleton<IPolicyEvaluatorService>(evaluator);

        var httpContext = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };

        return (httpContext, evaluator);
    }

    private static ClaimsPrincipal BuildStaffUser()
    {
        var identity = new ClaimsIdentity(
        [
            new Claim("principalId", Guid.CreateVersion7().ToString("D")),
            new Claim("type", "PlatformAdmin")
        ], "TestAuth");
        return new ClaimsPrincipal(identity);
    }

    [Fact]
    public async Task Production_with_BypassIAM_true_fails_closed_and_invokes_evaluator()
    {
        var (httpContext, evaluator) = BuildContext(Environments.Production, bypassIam: true);
        var tenantId = Guid.CreateVersion7();

        var result = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            httpContext, BuildStaffUser(), tenantId, allowImplicitTenantClaim: false, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.Denied");
        evaluator.CallCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Missing_host_environment_with_BypassIAM_true_fails_closed()
    {
        var (httpContext, evaluator) = BuildContext(environmentName: null, bypassIam: true);

        var result = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            httpContext, BuildStaffUser(), requestedTenantId: null, allowImplicitTenantClaim: false, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.Denied");
        evaluator.CallCount.Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task Development_or_Testing_with_BypassIAM_true_allows_bypass(string envName)
    {
        var (httpContext, evaluator) = BuildContext(envName, bypassIam: true);
        var tenantId = Guid.CreateVersion7();

        var result = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            httpContext, BuildStaffUser(), tenantId, allowImplicitTenantClaim: false, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Should().Be(tenantId);
        evaluator.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task AllowIssueRefund_allows_caller_holding_only_IssueRefund()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Testing:BypassIAM"] = "false" })
            .Build());
        services.AddSingleton<IHostEnvironment>(new StubHostEnvironment(Environments.Production));
        services.AddSingleton<IPolicyEvaluatorService>(new SelectiveEvaluator("payments:IssueRefund"));

        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var tenantId = Guid.CreateVersion7();

        var deniedWithoutFlag = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            httpContext, BuildStaffUser(), tenantId, allowImplicitTenantClaim: false, CancellationToken.None);
        deniedWithoutFlag.IsError.Should().BeTrue();

        var allowedWithFlag = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            httpContext, BuildStaffUser(), tenantId, allowImplicitTenantClaim: false, CancellationToken.None, allowIssueRefund: true);
        allowedWithFlag.IsError.Should().BeFalse();
        allowedWithFlag.Value.Should().Be(tenantId);
    }

    private sealed class StubTenantProvider(Guid? tenantId) : ITenantProvider
    {
        public Guid? GetTenant() => tenantId;
    }

    private sealed class RecordingEvaluator(params string[] allowed) : IPolicyEvaluatorService
    {
        private readonly HashSet<string> _allowed = new(allowed, StringComparer.Ordinal);
        public List<AuthorizationContext> Evaluated { get; } = [];

        public Task<ErrorOr<Success>> Authorize(AuthorizationContext context)
        {
            Evaluated.Add(context);
            return Task.FromResult<ErrorOr<Success>>(
                context.RequiredPermission is not null && _allowed.Contains(context.RequiredPermission)
                    ? Result.Success
                    : Error.Forbidden("Access.Denied", "Denied."));
        }
    }

    [Fact]
    public async Task Platform_analytics_and_refund_checks_preserve_global_ResourceTenantId_when_header_tenant_present()
    {
        var headerTenantId = Guid.CreateVersion7();
        var scopedTenantId = Guid.CreateVersion7();
        var evaluator = new RecordingEvaluator("payments:IssueRefund");
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Testing:BypassIAM"] = "false" })
            .Build());
        services.AddSingleton<IHostEnvironment>(new StubHostEnvironment(Environments.Production));
        services.AddSingleton<IPolicyEvaluatorService>(evaluator);
        services.AddSingleton<ITenantProvider>(new StubTenantProvider(headerTenantId));

        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };

        var result = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            httpContext, BuildStaffUser(), scopedTenantId, allowImplicitTenantClaim: false, CancellationToken.None, allowIssueRefund: true);

        result.IsError.Should().BeFalse();
        evaluator.Evaluated.Should().HaveCount(3);

        var academyCtx = evaluator.Evaluated[0];
        academyCtx.RequiredPermission.Should().Be("payments:ViewAnalytics");
        academyCtx.ResourceTenantId.Should().Be(scopedTenantId.ToString("D"));
        ResourceArn.Create(academyCtx.ResourceType, academyCtx.ResourceTenantId!, academyCtx.ResourcePath).Value.Value
            .Should().Be($"az:tenant:{scopedTenantId:D}:tenant/{scopedTenantId:D}");

        foreach (var platformCtx in evaluator.Evaluated.Skip(1))
        {
            platformCtx.ResourceTenantId.Should().Be("global");
            var tenantSegment = !string.IsNullOrWhiteSpace(platformCtx.ResourceTenantId)
                ? platformCtx.ResourceTenantId
                : platformCtx.TenantId?.ToString() ?? ResourceArn.GlobalTenant;
            ResourceArn.Create(platformCtx.ResourceType, tenantSegment, platformCtx.ResourcePath).Value.Value
                .Should().Be("az:platform:global:root");
        }

        evaluator.Evaluated.Select(e => e.RequiredPermission)
            .Should().Equal("payments:ViewAnalytics", "payments:ViewPlatformAnalytics", "payments:IssueRefund");
    }

    private sealed class SelectiveEvaluator(params string[] allowed) : IPolicyEvaluatorService
    {
        private readonly HashSet<string> _allowed = new(allowed, StringComparer.Ordinal);
        public Task<ErrorOr<Success>> Authorize(AuthorizationContext context) =>
            Task.FromResult<ErrorOr<Success>>(context.RequiredPermission is not null && _allowed.Contains(context.RequiredPermission)
                ? Result.Success
                : Error.Forbidden("Access.Denied", "Denied."));
    }
}
