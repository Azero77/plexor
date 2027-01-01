using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FastEndpoints;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Identity.UnitTests;

public sealed class ResourceAuthorizationAndAccessControlAnyTests
{
    private sealed class RecordingPolicyEvaluator(params string[] allowedPermissions) : IPolicyEvaluatorService
    {
        private readonly HashSet<string> _allowed = new(allowedPermissions, StringComparer.Ordinal);
        public List<AuthorizationContext> Evaluated { get; } = [];

        public Task<ErrorOr<Success>> Authorize(AuthorizationContext context)
        {
            Evaluated.Add(context);
            return Task.FromResult<ErrorOr<Success>>(
                context.RequiredPermission is not null && _allowed.Contains(context.RequiredPermission)
                    ? Result.Success
                    : Error.Forbidden("Access.Denied", $"Denied {context.RequiredPermission}"));
        }
    }

    private static AuthorizationContext CreateBaseContext(Guid? tenantId = null) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        AuthenticationMethod = nameof(AuthenticationMethod.Principal),
        DeviceId = "dev-1",
        IpAddress = "127.0.0.1"
    };

    [Fact]
    public async Task AuthorizeAnyAsync_short_circuits_on_first_allow_and_returns_winning_permission_and_resource()
    {
        var tenantId = Guid.NewGuid();
        var tenantArn = ResourceArn.ForTenant(tenantId);
        var evaluator = new RecordingPolicyEvaluator("payments:OpenReview", "payments:AdjustLedger");
        var baseContext = CreateBaseContext(tenantId);

        var result = await ((IPolicyEvaluatorService)evaluator).AuthorizeAnyAsync(
            baseContext,
            [
                new PermissionRequirement("payments:ManageProviders", ResourceArn.AppUrn),
                new PermissionRequirement("payments:OpenReview", tenantArn),
                new PermissionRequirement("payments:AdjustLedger", ResourceArn.AppUrn)
            ]);

        result.IsError.Should().BeFalse();
        result.Value.MatchedPermission.Should().Be("payments:OpenReview");
        result.Value.Resource.Should().Be(tenantArn);
        evaluator.Evaluated.Select(c => c.RequiredPermission)
            .Should().Equal("payments:ManageProviders", "payments:OpenReview");
        evaluator.Evaluated[0].ResourceTenantId.Should().Be(ResourceArn.GlobalTenant);
        evaluator.Evaluated[1].ResourceTenantId.Should().Be(tenantId.ToString("D"));
        evaluator.Evaluated[1].DeviceId.Should().Be("dev-1");
    }

    [Fact]
    public async Task AuthorizeAnyAsync_returns_forbidden_when_empty_or_all_denied()
    {
        var evaluator = new RecordingPolicyEvaluator();
        var baseContext = CreateBaseContext();

        var emptyResult = await ((IPolicyEvaluatorService)evaluator).AuthorizeAnyAsync(baseContext, []);
        emptyResult.IsError.Should().BeTrue();
        emptyResult.FirstError.Code.Should().Be("Access.Denied");

        var deniedResult = await ((IPolicyEvaluatorService)evaluator).AuthorizeAnyAsync(
            baseContext,
            [
                new PermissionRequirement("payments:OpenReview", ResourceArn.AppUrn),
                new PermissionRequirement("payments:AdjustLedger", ResourceArn.AppUrn)
            ]);
        deniedResult.IsError.Should().BeTrue();
        deniedResult.FirstError.Code.Should().Be("Access.Denied");
        evaluator.Evaluated.Should().HaveCount(2);
    }

    [Fact]
    public async Task ResourceAuthorizationService_fails_closed_when_ambient_context_missing_or_empty()
    {
        var provider = Substitute.For<IAuthorizationContextProvider>();
        var evaluator = new RecordingPolicyEvaluator("payments:ViewAnalytics");
        var service = new ResourceAuthorizationService(provider, evaluator);

        provider.Get(Arg.Any<CancellationToken>()).Returns((AuthorizationContext?)null);
        var nullResult = await service.AuthorizeAsync("payments:ViewAnalytics", ResourceArn.AppUrn);
        nullResult.IsError.Should().BeTrue();
        nullResult.FirstError.Type.Should().Be(ErrorType.Unauthorized);
        nullResult.FirstError.Code.Should().Be("Auth.Unauthenticated");

        provider.Get(Arg.Any<CancellationToken>()).Returns(AuthorizationContext.Empty);
        var emptyResult = await service.AuthorizeAnyAsync([new PermissionRequirement("payments:ViewAnalytics", ResourceArn.AppUrn)]);
        emptyResult.IsError.Should().BeTrue();
        emptyResult.FirstError.Type.Should().Be(ErrorType.Unauthorized);
        emptyResult.FirstError.Code.Should().Be("Auth.Unauthenticated");

        evaluator.Evaluated.Should().BeEmpty();
    }

    [Fact]
    public async Task ResourceAuthorizationService_AuthorizeAsync_with_explicit_context_does_not_read_provider()
    {
        var provider = Substitute.For<IAuthorizationContextProvider>();
        var evaluator = new RecordingPolicyEvaluator("video:Stream");
        var service = new ResourceAuthorizationService(provider, evaluator);
        var explicitContext = CreateBaseContext(Guid.NewGuid());
        var resource = ResourceArn.ForTenant(explicitContext.TenantId!.Value);

        var result = await service.AuthorizeAsync(
            explicitContext,
            new PermissionRequirement("video:Stream", resource));

        result.IsError.Should().BeFalse();
        provider.DidNotReceiveWithAnyArgs().Get(default);
        evaluator.Evaluated.Should().ContainSingle()
            .Which.RequiredPermission.Should().Be("video:Stream");
    }

    [Fact]
    public async Task IAMPreprocessor_evaluates_AccessControlAny_and_stashes_matched_permission()
    {
        var baseContext = CreateBaseContext();
        var provider = Substitute.For<IAuthorizationContextProvider>();
        provider.Get(Arg.Any<CancellationToken>()).Returns(baseContext);
        var evaluator = new RecordingPolicyEvaluator("payments:ManageProviders");

        var services = new ServiceCollection()
            .AddSingleton(provider)
            .AddSingleton<IPolicyEvaluatorService>(evaluator)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = services };
        var requirement = new AccessControlAnyRequirement((_, _) =>
        [
            new PermissionRequirement("payments:ViewPlatformAnalytics", ResourceArn.AppUrn),
            new PermissionRequirement("payments:ManageProviders", ResourceArn.AppUrn)
        ]);
        httpContext.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(requirement), "test"));

        var preProcessorContext = Substitute.For<IPreProcessorContext>();
        preProcessorContext.HttpContext.Returns(httpContext);
        preProcessorContext.Request.Returns((object?)null);

        await new IAMPreprocessor().PreProcessAsync(preProcessorContext, CancellationToken.None);

        httpContext.GetMatchedPermission().Should().Be("payments:ManageProviders");
        evaluator.Evaluated.Select(c => c.RequiredPermission)
            .Should().Equal("payments:ViewPlatformAnalytics", "payments:ManageProviders");
    }

    [Fact]
    public async Task IAMDevPreprocessor_never_sets_privileged_matched_permission()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items[EndpointExtensions.MatchedPermissionItemKey] = "payments:ManageProviders";

        var preProcessorContext = Substitute.For<IPreProcessorContext>();
        preProcessorContext.HttpContext.Returns(httpContext);
        preProcessorContext.Request.Returns(new object());

        await new IAMDevPreprocessor().PreProcessAsync(preProcessorContext, CancellationToken.None);

        httpContext.GetMatchedPermission().Should().BeNull();
    }
}
