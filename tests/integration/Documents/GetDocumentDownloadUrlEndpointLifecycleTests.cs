using System.Security.Claims;
using AlphaZero.Modules.Documents.Application.Queries.GetDocumentDownloadUrl;
using AlphaZero.Modules.Documents.Presentation;
using AlphaZero.Modules.Documents.Presentation.Endpoints;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using Autofac;
using ErrorOr;
using FastEndpoints;
using FluentAssertions;
using MassTransit;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Documents.Tests.Integration;

public sealed class GetDocumentDownloadUrlEndpointLifecycleTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid DocumentId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();

    private static async Task<(DefaultHttpContext HttpContext, ITenantLifecycleGuard Guard, IPolicyEvaluatorService PolicyEvaluator)>
        InvokeAsync(bool isPublic, ErrorOr<Success> guardResult, bool authenticated = true, bool bypassIam = false)
    {
        var mediator = Substitute.For<IMediator>();
        mediator.Send(Arg.Any<GetDocumentAccessInfoQuery>(), Arg.Any<CancellationToken>())
            .Returns(new DocumentAccessInfoResponse(DocumentId, TenantId, isPublic));
        mediator.Send(Arg.Any<GetDocumentDownloadUrlQuery>(), Arg.Any<CancellationToken>())
            .Returns(new GetDocumentDownloadUrlResponse("https://cdn.test.local/doc.pdf"));

        var cb = new ContainerBuilder();
        cb.RegisterInstance(mediator).As<IMediator>();
        cb.RegisterInstance(Substitute.For<ILogger<AppModule>>()).As<ILogger<AppModule>>();
        cb.RegisterInstance(Substitute.For<IAuthorizationContextProvider>()).As<IAuthorizationContextProvider>();
        var container = cb.Build();

        var module = new DocumentsModule();
        module.Initialize(container);

        var authProvider = Substitute.For<IAuthorizationContextProvider>();
        authProvider.Get(Arg.Any<CancellationToken>()).Returns(new AuthorizationContext
        {
            Id = UserId,
            TenantId = TenantId,
            AuthenticationMethod = nameof(AuthenticationMethod.Principal)
        });

        var policyEvaluator = Substitute.For<IPolicyEvaluatorService>();
        policyEvaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Result.Success);

        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(TenantId);

        var bus = Substitute.For<IBus>();
        var guard = Substitute.For<ITenantLifecycleGuard>();
        guard.EnsureActiveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(guardResult);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Testing:BypassIAM"] = bypassIam ? "true" : "false"
            })
            .Build();

        var env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns(bypassIam ? Environments.Development : Environments.Production);

        var services = new ServiceCollection()
            .AddFastEndpoints()
            .AddLogging()
            .AddSingleton(guard)
            .AddSingleton(tenantProvider)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() }
        };
        httpContext.Request.Path = $"/documents/{DocumentId}/download-url";
        httpContext.Request.Method = HttpMethods.Get;

        if (authenticated)
        {
            httpContext.User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim("sub", UserId.ToString())], "TestScheme"));
        }

        var endpoint = Factory.Create<GetDocumentDownloadUrlEndpoint>(
            httpContext,
            module,
            authProvider,
            policyEvaluator,
            tenantProvider,
            bus,
            config,
            env);

        await endpoint.HandleAsync(new GetDocumentDownloadUrlRequest { DocumentId = DocumentId }, CancellationToken.None);
        return (httpContext, guard, policyEvaluator);
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task PrivateDocument_WithSuspendedTenant_Returns403TenantSuspended()
    {
        var (httpContext, guard, policyEvaluator) = await InvokeAsync(
            isPublic: false,
            guardResult: TenantLifecycleErrors.Suspended);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        (await ReadBodyAsync(httpContext)).Should().Contain("Tenant.Suspended");
        await guard.Received(1).EnsureActiveAsync(TenantId, Arg.Any<CancellationToken>());
        await policyEvaluator.DidNotReceiveWithAnyArgs().Authorize(default!);
    }

    [Fact]
    public async Task PrivateDocument_WithDeactivatedTenant_Returns404TenantNotFound()
    {
        var (httpContext, guard, policyEvaluator) = await InvokeAsync(
            isPublic: false,
            guardResult: TenantLifecycleErrors.NotFound);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        (await ReadBodyAsync(httpContext)).Should().Contain("Tenant.NotFound");
        await guard.Received(1).EnsureActiveAsync(TenantId, Arg.Any<CancellationToken>());
        await policyEvaluator.DidNotReceiveWithAnyArgs().Authorize(default!);
    }

    [Fact]
    public async Task PrivateDocument_WithActiveTenant_Returns200()
    {
        var (httpContext, guard, _) = await InvokeAsync(
            isPublic: false,
            guardResult: Result.Success);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        (await ReadBodyAsync(httpContext)).Should().Contain("https://cdn.test.local/doc.pdf");
        await guard.Received(1).EnsureActiveAsync(TenantId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PublicDocument_WithSuspendedTenant_RemainsUnaffected()
    {
        var (httpContext, guard, _) = await InvokeAsync(
            isPublic: true,
            guardResult: TenantLifecycleErrors.Suspended,
            authenticated: false);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        (await ReadBodyAsync(httpContext)).Should().Contain("https://cdn.test.local/doc.pdf");
        await guard.DidNotReceiveWithAnyArgs().EnsureActiveAsync(default, default);
    }

    [Fact]
    public async Task PrivateDocument_WithBypassIamAndSuspendedTenant_StillReturns403TenantSuspended()
    {
        var (httpContext, guard, _) = await InvokeAsync(
            isPublic: false,
            guardResult: TenantLifecycleErrors.Suspended,
            authenticated: false,
            bypassIam: true);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        (await ReadBodyAsync(httpContext)).Should().Contain("Tenant.Suspended");
        await guard.Received(1).EnsureActiveAsync(TenantId, Arg.Any<CancellationToken>());
    }
}
