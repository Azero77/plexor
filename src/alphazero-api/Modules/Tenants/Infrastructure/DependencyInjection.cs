using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.Infrastructure.Caching;
using AlphaZero.Modules.Tenants.Infrastructure.Persistance;
using AlphaZero.Modules.Tenants.Infrastructure.Repositories;
using AlphaZero.Modules.Tenants.Infrastructure.Services;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure;
using AlphaZero.Shared.Infrastructure.Repositores;
using AlphaZero.Shared.Infrastructure.SoftDelete;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MediatR;
using AlphaZero.Shared.Presentation.Extensions;
using FluentValidation;

namespace AlphaZero.Modules.Tenants.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddTenantsGlobalInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        DatabaseSettings dbSettings = DatabaseSettings.GetDatabaseSettings(configuration);

        services.AddDbContext<AppDbContext>((sp, opts) =>
        {
            opts.UseNpgsql(dbSettings.ConnectionString, h =>
            {
                h.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName);
                h.MigrationsHistoryTable("__TenantsMigrationHistory", AppDbContext.Schema);
            });
            opts.AddInterceptors(
                sp.GetRequiredService<SoftDeleteInterceptor>(),
                sp.GetRequiredService<EvictionSaveChangesInterceptor>(),
                sp.GetRequiredService<EvictionTransactionInterceptor>());
        });

        services.AddScoped<ITenantLifecycleGuard, TenantLifecycleGuard>();

        return services;
    }

    public static IServiceCollection AddTenantsPrivateInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<ITenantRepository, TenantRepository>();
        services.Decorate<ITenantRepository, CachingTenantRepositoryDecorator>();
        services.AddScoped<IUnitOfWork, UnitOfWork<AppDbContext>>();
        services.AddSingleton<IDbConstraintErrorMapper, TenantsDbConstraintErrorMapper>();
        services.AddScoped<AlphaZero.Modules.Tenants.Application.Queries.ITenantQueryService, AlphaZero.Modules.Tenants.Infrastructure.Queries.TenantQueryService>();
        services.Decorate<AlphaZero.Modules.Tenants.Application.Queries.ITenantQueryService, CachedTenantQueryService>();

        var applicationAssembly = typeof(ITenantsModule).Assembly;

        services.AddValidatorsFromAssembly(applicationAssembly);

        services.AddMediatR(opts =>
        {
            opts.RegisterServicesFromAssemblies(applicationAssembly, typeof(DependencyInjection).Assembly);
            opts.AddOpenBehavior(typeof(ValidationBehavior<,>));
            opts.AddOpenBehavior(typeof(UnitOfWorkDecoratorCommandHandler<,>));
        });

        return services;
    }
}