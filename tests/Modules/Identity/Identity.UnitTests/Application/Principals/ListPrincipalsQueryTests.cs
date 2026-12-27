using AlphaZero.Modules.Identity.Application.Principals.Queries.ListPrincipals;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentAssertions;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Application.Principals;

public class ListPrincipalsQueryTests
{
    private readonly IPrincipalQueryService _queryService = Substitute.For<IPrincipalQueryService>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly ListPrincipalsQueryValidator _validator = new();
    private static readonly Guid TenantId = Guid.NewGuid();

    public ListPrincipalsQueryTests()
    {
        _tenantProvider.GetTenant().Returns(TenantId);
    }

    [Fact]
    public void Validator_Should_Pass_WithDefaults()
    {
        var result = _validator.Validate(new ListPrincipalsQuery());
        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(0, 25)]
    [InlineData(-1, 25)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    public void Validator_Should_Fail_OnInvalidPaging(int page, int perPage)
    {
        var result = _validator.Validate(new ListPrincipalsQuery(Page: page, PerPage: perPage));
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void Validator_Should_Fail_OnInvalidPrincipalType()
    {
        var result = _validator.Validate(new ListPrincipalsQuery(PrincipalType: "InvalidType"));
        result.IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("User")]
    [InlineData("user")]
    [InlineData("Role")]
    [InlineData("role")]
    public void Validator_Should_Pass_OnValidPrincipalType(string principalType)
    {
        var result = _validator.Validate(new ListPrincipalsQuery(PrincipalType: principalType));
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validator_Should_Fail_WhenSearchExceeds100Chars()
    {
        var result = _validator.Validate(new ListPrincipalsQuery(Search: new string('a', 101)));
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Handler_Should_ReturnUnauthorized_WhenTenantMissing()
    {
        _tenantProvider.GetTenant().Returns((Guid?)null);
        var handler = new ListPrincipalsQueryHandler(_queryService, _tenantProvider);

        var result = await handler.Handle(new ListPrincipalsQuery(), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
        result.FirstError.Code.Should().Be("Tenant.NotFound");
    }

    [Fact]
    public async Task Handler_Should_ForwardFiltersAndReturnPagedResult()
    {
        var expected = new PagedResult<PrincipalDto>(
            [new PrincipalDto(Guid.NewGuid(), "teacher1", "Teacher 1", PrincipalType.User, $"az:*:{TenantId}:*", false)],
            1, 1, 25);

        _queryService.ListAsync(TenantId, "teach", PrincipalType.User, true, 1, 25, Arg.Any<CancellationToken>())
            .Returns(expected);

        var handler = new ListPrincipalsQueryHandler(_queryService, _tenantProvider);
        var result = await handler.Handle(new ListPrincipalsQuery("teach", "User", true, 1, 25), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Should().BeEquivalentTo(expected);
    }
}
