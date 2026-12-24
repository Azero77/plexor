using AlphaZero.Modules.Tenants.Presentation;
using Autofac;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Tenants.Tests.Integration;

public class TenantsModuleConfigurationTests
{
    [Fact]
    public void RegisterGlobal_WhenConfigurationIsNull_ThrowsInvalidOperationException()
    {
        var module = new TenantsModule();
        var services = new ServiceCollection();

        var act = () => module.RegisterGlobal(services);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Tenants*RegisterGlobal*");
    }

    [Fact]
    public void RegisterPrivate_WhenConfigurationIsNull_ThrowsInvalidOperationException()
    {
        var module = new TenantsModule();
        var services = new ServiceCollection();
        var builder = new ContainerBuilder();

        var act = () => module.RegisterPrivate(services, builder);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Tenants*RegisterPrivate*");
    }
}
