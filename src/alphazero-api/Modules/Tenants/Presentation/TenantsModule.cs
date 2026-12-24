using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Modules.Tenants.Infrastructure;
using AlphaZero.Modules.Tenants.Infrastructure.Persistance;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Presentation;
using Autofac;
using MassTransit;
using MassTransit.DependencyInjection;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.Extensions.DependencyInjection;
using AlphaZero.Shared.Infrastructure;

namespace AlphaZero.Modules.Tenants.Presentation;

public class TenantsModule : AppModule, ITenantsModule
{
    private void ThrowIfConfigurationMissing(string registrationStage)
    {
        if (Configuration is null)
        {
            throw new InvalidOperationException(
                $"The Tenants module cannot start: persistence configuration is missing " +
                $"(configuration section \"DatabaseSettings\" was not resolved for the module, {registrationStage}). " +
                "No module may run with degraded persistence wiring.");
        }
    }

    public override void RegisterGlobal(IServiceCollection globalServices)
    {
        ThrowIfConfigurationMissing(nameof(RegisterGlobal));
        globalServices.AddTenantsGlobalInfrastructure(Configuration!);
        globalServices.AddSingleton<ITenantsModule>(this);
    }

    public override void RegisterPrivate(IServiceCollection moduleServices, ContainerBuilder builder)
    {
        ThrowIfConfigurationMissing(nameof(RegisterPrivate));
        moduleServices.AddTenantsPrivateInfrastructure(Configuration!);
        moduleServices.AddScoped<IScopedBusContextProvider<IBus>, EntityFrameworkScopedBusContextProvider<IBus, AppDbContext>>();
        moduleServices.AddScoped<IPublishEndpoint>(sp =>
            sp.GetRequiredService<IScopedBusContextProvider<IBus>>().Context.PublishEndpoint);
    }

    public override void ConfigureModuleBus(IBusRegistrationConfigurator configuration)
    {
        configuration.AddEntityFrameworkOutbox<AlphaZero.Modules.Tenants.Infrastructure.Persistance.AppDbContext>(o =>
        {
            o.UsePostgres(false);
            o.UseBusOutbox();
            o.QueryDelay = TimeSpan.FromMinutes(5);
            o.DuplicateDetectionWindow = TimeSpan.FromMinutes(30);
        });
    }
}
