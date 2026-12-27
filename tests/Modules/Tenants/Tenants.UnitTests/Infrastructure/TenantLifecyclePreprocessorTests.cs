using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FastEndpoints;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace AlphaZero.Modules.Tenants.UnitTests.Infrastructure;

public sealed class TenantLifecyclePreprocessorTests
{
    private static readonly Guid SuspendedTenantId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();

    private static (DefaultHttpContext HttpContext, IPreProcessorContext PreProcessorContext, ITenantLifecycleGuard Guard)
        BuildContext(string path, object? metadata = null, Guid? tenantId = null, ErrorOr<Success>? guardResult = null)
    {
        var guard = Substitute.For<ITenantLifecycleGuard>();
        guard.EnsureActiveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(guardResult ?? TenantLifecycleErrors.Suspended);

        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(tenantId ?? SuspendedTenantId);

        var services = new ServiceCollection()
            .AddSingleton(guard)
            .AddSingleton(tenantProvider)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() }
        };
        httpContext.Request.Path = path;

        var endpointMetadata = metadata is null
            ? EndpointMetadataCollection.Empty
            : new EndpointMetadataCollection(metadata);
        httpContext.SetEndpoint(new Endpoint(_ => Task.CompletedTask, endpointMetadata, "test"));

        var preContext = Substitute.For<IPreProcessorContext>();
        preContext.HttpContext.Returns(httpContext);
        preContext.Request.Returns(new object());
        preContext.ValidationFailures.Returns(new List<ValidationFailure>());

        return (httpContext, preContext, guard);
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task ForUser_GlobalRequirement_WithSuspendedTenant_Returns403TenantSuspended()
    {
        var requirement = new GlobalAccessControlRequirement("courses:View", _ => ResourceArn.ForUser(UserId));
        var (httpContext, preContext, guard) = BuildContext($"/courses/dashboard/{UserId}", requirement);
        var sut = new TenantLifecyclePreprocessor();

        await sut.PreProcessAsync(preContext, CancellationToken.None);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        (await ReadBodyAsync(httpContext)).Should().Contain("Tenant.Suspended");
        await guard.Received(1).EnsureActiveAsync(SuspendedTenantId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ForUser_GlobalRequirement_WithActiveTenant_AllowsRequest()
    {
        var requirement = new GlobalAccessControlRequirement("courses:View", _ => ResourceArn.ForUser(UserId));
        var (httpContext, preContext, guard) = BuildContext($"/courses/dashboard/{UserId}", requirement, guardResult: Result.Success);
        var sut = new TenantLifecyclePreprocessor();

        await sut.PreProcessAsync(preContext, CancellationToken.None);

        httpContext.Response.HasStarted.Should().BeFalse();
        await guard.Received(1).EnsureActiveAsync(SuspendedTenantId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AppUrn_PlatformRequirement_RemainsExempt()
    {
        var requirement = new GlobalAccessControlRequirement("payments:ManageProviders", _ => ResourceArn.AppUrn);
        var (httpContext, preContext, guard) = BuildContext("/payments/admin/providers", requirement);
        var sut = new TenantLifecyclePreprocessor();

        await sut.PreProcessAsync(preContext, CancellationToken.None);

        httpContext.Response.HasStarted.Should().BeFalse();
        await guard.DidNotReceiveWithAnyArgs().EnsureActiveAsync(default, default);
    }

    [Fact]
    public async Task ForTenant_GlobalRequirement_RemainsExempt()
    {
        var requirement = new GlobalAccessControlRequirement("tenants:Manage", _ => ResourceArn.ForTenant(SuspendedTenantId));
        var (httpContext, preContext, guard) = BuildContext("/internal/tenant-op", requirement);
        var sut = new TenantLifecyclePreprocessor();

        await sut.PreProcessAsync(preContext, CancellationToken.None);

        httpContext.Response.HasStarted.Should().BeFalse();
        await guard.DidNotReceiveWithAnyArgs().EnsureActiveAsync(default, default);
    }

    [Fact]
    public async Task TenantsPath_RemainsExempt()
    {
        var (httpContext, preContext, guard) = BuildContext($"/tenants/{SuspendedTenantId}/activate");
        var sut = new TenantLifecyclePreprocessor();

        await sut.PreProcessAsync(preContext, CancellationToken.None);

        httpContext.Response.HasStarted.Should().BeFalse();
        await guard.DidNotReceiveWithAnyArgs().EnsureActiveAsync(default, default);
    }
}
