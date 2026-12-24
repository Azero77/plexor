using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Modules.Tenants.Application.Tenants.Queries.GetBySubdomain;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Tenants.UnitTests.Application;

public class GetTenantBySubdomainQueryHandlerTests
{
    private readonly ITenantQueryService _tenantQueryService = Substitute.For<ITenantQueryService>();
    private readonly GetTenantBySubdomainQueryHandler _handler;

    public GetTenantBySubdomainQueryHandlerTests()
    {
        _handler = new GetTenantBySubdomainQueryHandler(_tenantQueryService);
    }

    [Fact]
    public async Task Handle_WhenNotFound_ShouldReturnNotFoundError()
    {
        // Arrange
        _tenantQueryService.GetBySubdomainAsync("unknown", Arg.Any<CancellationToken>())
            .Returns((TenantDto?)null);

        var query = new GetTenantBySubdomainQuery("unknown");

        // Act
        var result = await _handler.Handle(query, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Tenant.NotFound");
    }

    [Fact]
    public async Task Handle_WhenFound_ShouldReturnProjectedDto()
    {
        // Arrange
        var expected = new TenantDto(
            Id: Guid.NewGuid(),
            Name: "Damascus Tech",
            Subdomain: "damascus",
            LogoUrl: "https://example.com/logo.png",
            PrimaryColor: "#059669",
            SecondaryColor: "#F97316",
            DarkModeLogoUrl: "https://example.com/dark.png",
            FaviconUrl: "https://example.com/favicon.ico",
            Status: "Active",
            CreatedAt: DateTime.UtcNow);

        _tenantQueryService.GetBySubdomainAsync("damascus", Arg.Any<CancellationToken>())
            .Returns(expected);

        var query = new GetTenantBySubdomainQuery("damascus");

        // Act
        var result = await _handler.Handle(query, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        result.Value.Should().Be(expected);
    }
}
