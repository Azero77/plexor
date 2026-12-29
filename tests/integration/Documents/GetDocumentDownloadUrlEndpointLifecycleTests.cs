using AlphaZero.Modules.Documents.Application.Queries.GetDocumentDownloadUrl;
using AlphaZero.Modules.Documents.Presentation;
using AlphaZero.Modules.Documents.Presentation.Endpoints;
using AlphaZero.Shared.Authorization;
using Autofac;
using ErrorOr;
using FastEndpoints;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Documents.Tests.Integration;

public sealed class GetDocumentDownloadUrlEndpointLifecycleTests
{
    private static readonly Guid DocumentId = Guid.NewGuid();

    private static async Task<DefaultHttpContext> InvokeAsync(ErrorOr<GetDocumentDownloadUrlResponse> queryResult)
    {
        var mediator = Substitute.For<IMediator>();
        mediator.Send(Arg.Any<GetDocumentDownloadUrlQuery>(), Arg.Any<CancellationToken>())
            .Returns(queryResult);

        var cb = new ContainerBuilder();
        cb.RegisterInstance(mediator).As<IMediator>();
        cb.RegisterInstance(Substitute.For<ILogger<AppModule>>()).As<ILogger<AppModule>>();
        var container = cb.Build();

        var module = new DocumentsModule();
        module.Initialize(container);

        var services = new ServiceCollection()
            .AddFastEndpoints()
            .AddLogging()
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() }
        };
        httpContext.Request.Path = $"/documents/{DocumentId}/download-url";
        httpContext.Request.Method = HttpMethods.Get;

        var endpoint = Factory.Create<GetDocumentDownloadUrlEndpoint>(httpContext, module);
        await endpoint.HandleAsync(new GetDocumentDownloadUrlRequest { DocumentId = DocumentId }, CancellationToken.None);
        return httpContext;
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public void EndpointConstructor_TakesOnlyDocumentsModule()
    {
        var ctors = typeof(GetDocumentDownloadUrlEndpoint).GetConstructors();
        ctors.Should().ContainSingle();
        ctors[0].GetParameters().Select(p => p.ParameterType).Should().Equal(typeof(DocumentsModule));
    }

    [Fact]
    public async Task QueryReturnsSuspended_MapsTo403TenantSuspended()
    {
        var httpContext = await InvokeAsync(TenantLifecycleErrors.Suspended);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        (await ReadBodyAsync(httpContext)).Should().Contain("Tenant.Suspended");
    }

    [Fact]
    public async Task QueryReturnsDeactivated_MapsTo404TenantNotFound()
    {
        var httpContext = await InvokeAsync(TenantLifecycleErrors.NotFound);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        (await ReadBodyAsync(httpContext)).Should().Contain("Tenant.NotFound");
    }

    [Fact]
    public async Task QueryReturnsUnauthorized_MapsTo401()
    {
        var httpContext = await InvokeAsync(Error.Unauthorized("Auth.Unauthenticated", "Authentication is required."));

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task QueryReturnsForbidden_MapsTo403()
    {
        var httpContext = await InvokeAsync(Error.Forbidden("Document.AccessDenied", "Access denied."));

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task QueryReturnsUrl_MapsTo200()
    {
        var httpContext = await InvokeAsync(new GetDocumentDownloadUrlResponse("https://cdn.test.local/doc.pdf"));

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        (await ReadBodyAsync(httpContext)).Should().Contain("https://cdn.test.local/doc.pdf");
    }
}
