using System.Security.Claims;
using AlphaZero.Modules.Identity.Infrastructure.Services;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Infrastructure.Services;

public class AuthorizationContextProviderTests
{
    private static AuthorizationContextProvider CreateProvider(
        Guid? tenantFromProvider,
        ResourceArn endpointArn,
        string action,
        Guid principalId,
        Guid principalTenantId)
    {
        var httpContext = new DefaultHttpContext();
        var claims = new List<Claim>
        {
            new(CustomClaimTypes.Sub, principalId.ToString()),
            new("auth_method", nameof(AuthenticationMethod.Principal)),
            new("username", "operator"),
            new("name", "Operator"),
            new("principal_type", "User"),
            new("is_global", (principalTenantId == Guid.Empty).ToString().ToLowerInvariant()),
            new("tid", principalTenantId.ToString())
        };
        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));

        var requirement = new GlobalAccessControlRequirement(action, _ => endpointArn);
        var endpoint = new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(requirement),
            "TestEndpoint");
        httpContext.SetEndpoint(endpoint);

        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);

        var deviceProvider = Substitute.For<IDeviceProvider>();
        deviceProvider.GetDeviceId().Returns("device-1");

        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(tenantFromProvider);

        return new AuthorizationContextProvider(deviceProvider, accessor, tenantProvider);
    }

    [Fact]
    public void Get_Should_PreserveGlobalResourceTenantId_ForTenantCallerHittingAppUrn()
    {
        var callerTenantId = Guid.NewGuid();
        var provider = CreateProvider(callerTenantId, ResourceArn.AppUrn, "tenants:Manage", Guid.NewGuid(), callerTenantId);

        var result = provider.Get();

        result.IsError.Should().BeFalse();
        result.Value.Should().NotBeNull();
        result.Value!.ResourceType.Should().Be("platform");
        result.Value.ResourcePath.Should().Be("platform/root");
        result.Value.ResourceTenantId.Should().Be("global");
    }

    [Fact]
    public void Get_Should_PreserveRouteTenantId_ForGlobalCallerHittingForTenant()
    {
        var routeTenantId = Guid.NewGuid();
        var provider = CreateProvider(null, ResourceArn.ForTenant(routeTenantId), "tenants:View", Guid.NewGuid(), Guid.Empty);

        var result = provider.Get();

        result.IsError.Should().BeFalse();
        result.Value.Should().NotBeNull();
        result.Value!.ResourceType.Should().Be("tenant");
        result.Value.ResourcePath.Should().Be($"tenants/tenant/{routeTenantId:D}");
        result.Value.ResourceTenantId.Should().Be(routeTenantId.ToString("D"));
        result.Value.TenantId.Should().Be(routeTenantId);
    }
}
