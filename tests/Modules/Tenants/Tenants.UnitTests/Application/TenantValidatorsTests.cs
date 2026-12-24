using AlphaZero.Modules.Tenants.Application.Tenants.Commands.CreateTenant;
using AlphaZero.Modules.Tenants.Application.Tenants.Queries.GetBySubdomain;
using AlphaZero.Modules.Tenants.Domain;
using FluentAssertions;
using Xunit;

namespace AlphaZero.Modules.Tenants.UnitTests.Application;

public class TenantValidatorsTests
{
    private readonly CreateTenantCommandValidator _createValidator = new();
    private readonly GetTenantBySubdomainQueryValidator _lookupValidator = new();

    [Fact]
    public void Subdomain_MaxLengthWithSurroundingWhitespace_ShouldBeValid()
    {
        var padded64 = $"  {new string('a', Tenant.MaxSubdomainLength)}  ";

        _createValidator.Validate(new CreateTenantCommand("Academy", padded64)).IsValid.Should().BeTrue();
        _lookupValidator.Validate(new GetTenantBySubdomainQuery(padded64)).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Subdomain_ExceedingMaxLengthAfterTrim_ShouldBeInvalid()
    {
        var padded65 = $"  {new string('a', Tenant.MaxSubdomainLength + 1)}  ";

        var createResult = _createValidator.Validate(new CreateTenantCommand("Academy", padded65));
        createResult.IsValid.Should().BeFalse();
        createResult.Errors.Should().Contain(e => e.ErrorMessage == $"Subdomain must not exceed {Tenant.MaxSubdomainLength} characters.");

        var lookupResult = _lookupValidator.Validate(new GetTenantBySubdomainQuery(padded65));
        lookupResult.IsValid.Should().BeFalse();
        lookupResult.Errors.Should().Contain(e => e.ErrorMessage == $"Subdomain must not exceed {Tenant.MaxSubdomainLength} characters.");
    }

    [Theory]
    [InlineData("-alpha")]
    [InlineData("alpha-")]
    [InlineData("  -alpha  ")]
    [InlineData("bad_subdomain")]
    public void Subdomain_InvalidFormat_ShouldFailWithSubdomainErrorMessage(string subdomain)
    {
        var createResult = _createValidator.Validate(new CreateTenantCommand("Academy", subdomain));
        createResult.IsValid.Should().BeFalse();
        createResult.Errors.Should().Contain(e => e.ErrorMessage == Tenant.SubdomainErrorMessage);

        var lookupResult = _lookupValidator.Validate(new GetTenantBySubdomainQuery(subdomain));
        lookupResult.IsValid.Should().BeFalse();
        lookupResult.Errors.Should().Contain(e => e.ErrorMessage == Tenant.SubdomainErrorMessage);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void LookupSubdomain_NullOrWhitespace_ShouldBeInvalid(string? subdomain)
    {
        var result = _lookupValidator.Validate(new GetTenantBySubdomainQuery(subdomain));
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.PropertyName == nameof(GetTenantBySubdomainQuery.Subdomain));
    }

    [Fact]
    public void Subdomain_UppercaseWithWhitespace_ShouldBeValid()
    {
        _createValidator.Validate(new CreateTenantCommand("Academy", "  ALPHA-1  ")).IsValid.Should().BeTrue();
        _lookupValidator.Validate(new GetTenantBySubdomainQuery("  ALPHA-1  ")).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("alphazero")]
    [InlineData("API")]
    [InlineData("  admin  ")]
    [InlineData("www")]
    [InlineData("idsrv")]
    public void CreateSubdomain_WhenReserved_ShouldFailWithSubdomainReservedCode(string subdomain)
    {
        var result = _createValidator.Validate(new CreateTenantCommand("Academy", subdomain));

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorCode == ReservedSubdomains.ErrorCode);
    }

    [Theory]
    [InlineData("api-school")]
    [InlineData("library")]
    [InlineData("academy")]
    [InlineData("portal")]
    [InlineData("lms")]
    [InlineData("courses")]
    [InlineData("exams")]
    [InlineData("math")]
    public void CreateSubdomain_WhenUnreserved_ShouldBeValid(string subdomain)
    {
        _createValidator.Validate(new CreateTenantCommand("Academy", subdomain)).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("alphazero")]
    [InlineData("API")]
    [InlineData("www")]
    public void LookupSubdomain_WhenReserved_ShouldStillBeValid(string subdomain)
    {
        _lookupValidator.Validate(new GetTenantBySubdomainQuery(subdomain)).IsValid.Should().BeTrue();
    }
}
