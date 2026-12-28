using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace AlphaZero.Modules.Tenants.UnitTests.Infrastructure;

public sealed class MinimalApiAccessControlFilterTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();

    private static IEndpointRouteBuilder CreateRouteBuilder(IServiceProvider services)
    {
        var builder = Substitute.For<IEndpointRouteBuilder>();
        var dataSources = new List<EndpointDataSource>();
        builder.ServiceProvider.Returns(services);
        builder.DataSources.Returns(dataSources);
        return builder;
    }

    private static async Task<(DefaultHttpContext HttpContext, ITenantLifecycleGuard Guard, bool NextCalled)>
        InvokeMinimalApiAsync(
            string path,
            Action<RouteHandlerBuilder> configureAccessControl,
            ErrorOr<Success>? guardResult = null,
            bool bypassIam = false,
            bool authenticated = true,
            Guid? tenantId = null,
            bool includeGuard = true)
    {
        var guard = Substitute.For<ITenantLifecycleGuard>();
        guard.EnsureActiveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(guardResult ?? TenantLifecycleErrors.Suspended);

        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(tenantId ?? TenantId);

        var authProvider = Substitute.For<IAuthorizationContextProvider>();
        authProvider.Get(Arg.Any<CancellationToken>()).Returns(
            new AuthorizationContext
            {
                Id = UserId,
                TenantId = tenantId ?? TenantId,
                RequiredPermission = "documents:View",
                ResourcePath = ResourceArn.ForTenant(tenantId ?? TenantId).ResourcePath,
                ResourceType = "tenant",
                AuthenticationMethod = nameof(AuthenticationMethod.Principal)
            });

        var evaluator = Substitute.For<IPolicyEvaluatorService>();
        evaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Result.Success);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Testing:BypassIAM"] = bypassIam ? "true" : "false"
            })
            .Build();

        var env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns(Environments.Development);

        var sc = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .AddSingleton(env)
            .AddSingleton(tenantProvider)
            .AddSingleton(authProvider)
            .AddSingleton(evaluator);

        if (includeGuard)
            sc.AddSingleton(guard);

        var services = sc.BuildServiceProvider();

        var routeBuilder = CreateRouteBuilder(services);
        var nextCalled = false;
        var rhb = routeBuilder.MapGet(path, () =>
        {
            nextCalled = true;
            return Results.Ok(new { ok = true });
        });
        configureAccessControl(rhb);

        var endpoint = routeBuilder.DataSources.SelectMany(ds => ds.Endpoints).Single();

        var httpContext = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() }
        };
        httpContext.Request.Path = path;
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.SetEndpoint(endpoint);

        if (authenticated)
        {
            var identity = new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim("sub", UserId.ToString())],
                "TestScheme");
            httpContext.User = new System.Security.Claims.ClaimsPrincipal(identity);
        }

        await endpoint.RequestDelegate!(httpContext);
        return (httpContext, guard, nextCalled);
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task TenantScopedRoute_WithSuspendedTenant_Returns403TenantSuspended()
    {
        var (httpContext, guard, nextCalled) = await InvokeMinimalApiAsync(
            "/api/documents",
            b => b.AccessControl("documents:View", (_, tid) => ResourceArn.ForTenant(tid)),
            guardResult: TenantLifecycleErrors.Suspended);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        (await ReadBodyAsync(httpContext)).Should().Contain("Tenant.Suspended");
        nextCalled.Should().BeFalse();
        await guard.Received(1).EnsureActiveAsync(TenantId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TenantScopedRoute_WithDeactivatedTenant_Returns404TenantNotFound()
    {
        var (httpContext, guard, nextCalled) = await InvokeMinimalApiAsync(
            "/api/video-uploading/debug/videos",
            b => b.AccessControl("video:List", (_, tid) => ResourceArn.ForTenant(tid)),
            guardResult: TenantLifecycleErrors.NotFound);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        (await ReadBodyAsync(httpContext)).Should().Contain("Tenant.NotFound");
        nextCalled.Should().BeFalse();
        await guard.Received(1).EnsureActiveAsync(TenantId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TenantScopedRoute_WithActiveTenant_CallsNext()
    {
        var (httpContext, guard, nextCalled) = await InvokeMinimalApiAsync(
            "/api/documents",
            b => b.AccessControl("documents:View", (_, tid) => ResourceArn.ForTenant(tid)),
            guardResult: Result.Success);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        nextCalled.Should().BeTrue();
        await guard.Received(1).EnsureActiveAsync(TenantId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GlobalPlatformRoute_RemainsExempt()
    {
        var (httpContext, guard, nextCalled) = await InvokeMinimalApiAsync(
            "/api/platform/health",
            b => b.AccessControl("platform:View", _ => ResourceArn.AppUrn),
            guardResult: TenantLifecycleErrors.Suspended);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        nextCalled.Should().BeTrue();
        await guard.DidNotReceiveWithAnyArgs().EnsureActiveAsync(default, default);
    }

    [Fact]
    public async Task BypassIam_WithSuspendedTenant_StillReturns403TenantSuspended()
    {
        var (httpContext, guard, nextCalled) = await InvokeMinimalApiAsync(
            "/api/documents",
            b => b.AccessControl("documents:View", (_, tid) => ResourceArn.ForTenant(tid)),
            guardResult: TenantLifecycleErrors.Suspended,
            bypassIam: true,
            authenticated: false);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        (await ReadBodyAsync(httpContext)).Should().Contain("Tenant.Suspended");
        nextCalled.Should().BeFalse();
        await guard.Received(1).EnsureActiveAsync(TenantId, Arg.Any<CancellationToken>());
    }
}
