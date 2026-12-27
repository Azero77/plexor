using AlphaZero.Modules.Identity.Infrastructure.Persistance.Seeding;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace AlphaZero.Modules.Identity.UnitTests.Infrastructure.Seeding;

public class PlatformOperatorBootstrapTests
{
    [Fact]
    public void FromConfiguration_Should_ReturnNull_WhenCredentialsMissing()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        PlatformOperatorBootstrapOptions.FromConfiguration(config).Should().BeNull();
    }

    [Fact]
    public void FromConfiguration_Should_ReturnNull_WhenPasswordMissing()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:BootstrapOperator:Username"] = "ops-admin"
            })
            .Build();

        PlatformOperatorBootstrapOptions.FromConfiguration(config).Should().BeNull();
    }

    [Fact]
    public void FromConfiguration_Should_BindValuesWithDefaults()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:BootstrapOperator:Username"] = "ops-admin",
                ["Identity:BootstrapOperator:Password"] = "StrongSecret123!"
            })
            .Build();

        var options = PlatformOperatorBootstrapOptions.FromConfiguration(config);

        options.Should().NotBeNull();
        options!.Username.Should().Be("ops-admin");
        options.Password.Should().Be("StrongSecret123!");
        options.Name.Should().Be("Platform Operator");
        options.PolicyName.Should().Be("SuperAdminAccess");
    }

    [Fact]
    public void FromConfiguration_Should_AllowCustomNameAndTenantsManagerAccess()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:BootstrapOperator:Username"] = "tm-ops",
                ["Identity:BootstrapOperator:Password"] = "StrongSecret123!",
                ["Identity:BootstrapOperator:Name"] = "Tenants Ops",
                ["Identity:BootstrapOperator:PolicyName"] = "TenantsManagerAccess"
            })
            .Build();

        var options = PlatformOperatorBootstrapOptions.FromConfiguration(config);

        options.Should().NotBeNull();
        options!.Name.Should().Be("Tenants Ops");
        options.PolicyName.Should().Be("TenantsManagerAccess");
    }
}
