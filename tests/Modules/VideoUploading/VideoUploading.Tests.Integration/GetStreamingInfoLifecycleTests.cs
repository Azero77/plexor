using AlphaZero.Modules.VideoUploading.Presentation.Features.Streaming;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace VideoUploading.Tests.Integration;

public sealed class GetStreamingInfoLifecycleTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid VideoId = Guid.NewGuid();

    private static async Task<(DefaultHttpContext HttpContext, ITenantLifecycleGuard Guard)> InvokeGetStreamingInfoAsync(
        ErrorOr<Success> guardResult)
    {
        var guard = Substitute.For<ITenantLifecycleGuard>();
        guard.EnsureActiveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(guardResult);

        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(TenantId);

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(guard)
            .AddSingleton(tenantProvider)
            .AddSingleton(new AlphaZero.Modules.VideoUploading.Presentation.VideoUploadingModule())
            .BuildServiceProvider();

        var routeBuilder = Substitute.For<IEndpointRouteBuilder>();
        var dataSources = new List<EndpointDataSource>();
        routeBuilder.ServiceProvider.Returns(services);
        routeBuilder.DataSources.Returns(dataSources);

        new GetStreamingInfo.Endpoint().MapEndpoint(routeBuilder);
        var endpoint = dataSources.SelectMany(ds => ds.Endpoints).Single();

        var httpContext = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() }
        };
        httpContext.Request.Path = $"/api/video/{VideoId}";
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.RouteValues["videoId"] = VideoId.ToString();
        httpContext.SetEndpoint(endpoint);

        await endpoint.RequestDelegate!(httpContext);
        return (httpContext, guard);
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task GetStreamingInfo_WithSuspendedTenant_Returns403TenantSuspended()
    {
        var (httpContext, guard) = await InvokeGetStreamingInfoAsync(TenantLifecycleErrors.Suspended);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        (await ReadBodyAsync(httpContext)).Should().Contain("Tenant.Suspended");
        await guard.Received(1).EnsureActiveAsync(TenantId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetStreamingInfo_WithDeactivatedTenant_Returns404TenantNotFound()
    {
        var (httpContext, guard) = await InvokeGetStreamingInfoAsync(TenantLifecycleErrors.NotFound);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        (await ReadBodyAsync(httpContext)).Should().Contain("Tenant.NotFound");
        await guard.Received(1).EnsureActiveAsync(TenantId, Arg.Any<CancellationToken>());
    }
}
