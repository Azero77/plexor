using System.Security.Claims;
using AlphaZero.Modules.Payments.Presentation.Endpoints.Analytics;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Payments.UnitTests.Presentation;

public sealed class AnalyticsEndpointAuthTests
{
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

    private static ClaimsPrincipal BuildStaffUser() =>
        new(new ClaimsIdentity(
        [
            new Claim("principalId", Guid.CreateVersion7().ToString("D")),
            new Claim("type", "PlatformAdmin")
        ], "TestAuth"));

    private static AuthorizationContext CreateBaseContext(Guid? tenantId = null) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        AuthenticationMethod = nameof(AuthenticationMethod.Principal)
    };

    private static DefaultHttpContext BuildHttpContext(
        AuthorizationContext? ambientContext,
        IPolicyEvaluatorService evaluator)
    {
        var contextProvider = Substitute.For<IAuthorizationContextProvider>();
        contextProvider.Get(Arg.Any<CancellationToken>()).Returns(ambientContext);

        var services = new ServiceCollection()
            .AddSingleton(contextProvider)
            .AddSingleton(evaluator)
            .AddScoped<ResourceAuthorizationService>()
            .BuildServiceProvider();

        return new DefaultHttpContext { RequestServices = services };
    }

    [Fact]
    public async Task Resolves_ResourceAuthorizationService_directly_from_RequestServices()
    {
        var contextProvider = Substitute.For<IAuthorizationContextProvider>();
        contextProvider.Get(Arg.Any<CancellationToken>()).Returns(CreateBaseContext());
        var services = new ServiceCollection()
            .AddSingleton(contextProvider)
            .AddSingleton<IPolicyEvaluatorService>(new RecordingEvaluator("payments:ViewPlatformAnalytics"))
            .BuildServiceProvider();
        var httpContext = new DefaultHttpContext { RequestServices = services };

        var act = () => AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            httpContext, BuildStaffUser(), requestedTenantId: null, allowImplicitTenantClaim: false, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*ResourceAuthorizationService*");
    }

    [Fact]
    public async Task Fails_closed_when_ambient_authorization_context_is_missing()
    {
        var evaluator = new RecordingEvaluator("payments:ViewPlatformAnalytics");
        var httpContext = BuildHttpContext(ambientContext: null, evaluator);

        var result = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            httpContext, BuildStaffUser(), requestedTenantId: null, allowImplicitTenantClaim: false, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.Denied");
        evaluator.Evaluated.Should().BeEmpty();
    }

    [Fact]
    public async Task AllowIssueRefund_allows_caller_holding_only_IssueRefund()
    {
        var tenantId = Guid.CreateVersion7();
        var evaluator = new RecordingEvaluator("payments:IssueRefund");
        var httpContext = BuildHttpContext(CreateBaseContext(tenantId), evaluator);

        var deniedWithoutFlag = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            httpContext, BuildStaffUser(), tenantId, allowImplicitTenantClaim: false, CancellationToken.None);
        deniedWithoutFlag.IsError.Should().BeTrue();

        var allowedWithFlag = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            httpContext, BuildStaffUser(), tenantId, allowImplicitTenantClaim: false, CancellationToken.None, allowIssueRefund: true);
        allowedWithFlag.IsError.Should().BeFalse();
        allowedWithFlag.Value.Should().Be(tenantId);
    }

    [Fact]
    public async Task Platform_analytics_and_refund_checks_preserve_global_ResourceTenantId_via_ForResource()
    {
        var headerTenantId = Guid.CreateVersion7();
        var scopedTenantId = Guid.CreateVersion7();
        var evaluator = new RecordingEvaluator("payments:IssueRefund");
        var httpContext = BuildHttpContext(CreateBaseContext(headerTenantId), evaluator);

        var result = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            httpContext, BuildStaffUser(), scopedTenantId, allowImplicitTenantClaim: false, CancellationToken.None, allowIssueRefund: true);

        result.IsError.Should().BeFalse();
        evaluator.Evaluated.Should().HaveCount(3);

        var academyCtx = evaluator.Evaluated[0];
        academyCtx.RequiredPermission.Should().Be("payments:ViewAnalytics");
        academyCtx.ResourceTenantId.Should().Be(scopedTenantId.ToString("D"));
        ResourceArn.Create(academyCtx.ResourceType, academyCtx.ResourceTenantId!, academyCtx.ResourcePath).Value.Value
            .Should().Be($"az:tenant:{scopedTenantId:D}:tenants/tenant/{scopedTenantId:D}");

        foreach (var platformCtx in evaluator.Evaluated.Skip(1))
        {
            platformCtx.ResourceTenantId.Should().Be(ResourceArn.GlobalTenant);
            var tenantSegment = PolicyTargetArnHelper.ResolveTenantSegment(platformCtx);
            ResourceArn.Create(platformCtx.ResourceType, tenantSegment, platformCtx.ResourcePath).Value.Value
                .Should().Be("az:platform:global:platform/root");
        }

        evaluator.Evaluated.Select(e => e.RequiredPermission)
            .Should().Equal("payments:ViewAnalytics", "payments:ViewPlatformAnalytics", "payments:IssueRefund");
    }
}
