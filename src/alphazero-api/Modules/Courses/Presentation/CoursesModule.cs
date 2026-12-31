using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Courses.Infrastructure.Sagas.CourseRedemption;
using AlphaZero.Modules.Courses.Infrastructure.Sagas.CourseRevocation;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Shared.Application;
using Autofac;
using Infrastructure;
using MassTransit;
using MassTransit.DependencyInjection;
using MassTransit.EntityFrameworkCoreIntegration;
using AlphaZero.Shared.Infrastructure;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Presentation;

public class CoursesModule : AppModule, ICoursesModule
{
    public override void RegisterGlobal(IServiceCollection globalServices)
    {
        if (Configuration is not null)
            globalServices.AddCoursesGlobalInfrastructure(Configuration);
        else
            _logger?.LogWarning("Configuration is null in Courses Module");

        globalServices.AddSingleton<ICoursesModule>(this);
    }

    public override void RegisterPrivate(IServiceCollection moduleServices, ContainerBuilder builder)
    {
        if (Configuration is not null)
            moduleServices.AddCoursesPrivateInfrastructure(Configuration);
        else
            _logger?.LogWarning("Configuration is null in Courses Module (Private)");

        moduleServices.AddScoped<IScopedBusContextProvider<IBus>, EntityFrameworkScopedBusContextProvider<IBus, AppDbContext>>();
        moduleServices.AddScoped<IPublishEndpoint>(sp =>
            sp.GetRequiredService<IScopedBusContextProvider<IBus>>().Context.PublishEndpoint);
    }

    public override void ConfigureModuleBus(IBusRegistrationConfigurator configuration)
    {
        configuration.AddSagaStateMachine<CourseRedemptionSaga, CourseRedemptionState>()
            .EntityFrameworkRepository(r =>
            {
                r.ExistingDbContext<AppDbContext>();
                r.UsePostgres();
            });

        configuration.AddSagaStateMachine<CourseRevocationSaga, CourseRevocationState>()
            .EntityFrameworkRepository(r =>
            {
                r.ExistingDbContext<AppDbContext>();
                r.UsePostgres();
            });

        configuration.AddEntityFrameworkOutbox<AppDbContext>(o =>
        {
            o.UsePostgres(false);
            o.UseBusOutbox();
            o.QueryDelay = TimeSpan.FromSeconds(5);
            o.DuplicateDetectionWindow = TimeSpan.FromMinutes(30);
        });

        configuration.AddConsumer<
            AlphaZero.Modules.Courses.Infrastructure.Consumers.AuthorizeContextualActionConsumer,
            AlphaZero.Modules.Courses.Infrastructure.Consumers.AuthorizeContextualActionConsumerDefinition>();

        configuration.AddModuleConsumers<Infrastructure.Persistance.AppDbContext>(
            t => t != typeof(AlphaZero.Modules.Courses.Infrastructure.Consumers.AuthorizeContextualActionConsumer),
            typeof(CoursesModule).Assembly);
        configuration.AddModuleConsumers<Infrastructure.Persistance.AppDbContext>(
            t => t != typeof(AlphaZero.Modules.Courses.Infrastructure.Consumers.AuthorizeContextualActionConsumer),
            typeof(AlphaZero.Modules.Courses.Infrastructure.Consumers.AssessmentMetadataChangedConsumer).Assembly);

        EndpointConvention.Map<EnrollFromSagaCommand>(new Uri("queue:enroll-from-saga"));
        EndpointConvention.Map<AssignRoleFromSagaCommand>(new Uri("queue:assign-role-from-saga"));
        EndpointConvention.Map<RevokeEnrollmentFromSagaCommand>(new Uri("queue:revoke-enrollment-from-saga"));
        EndpointConvention.Map<RemoveRoleFromSagaCommand>(new Uri("queue:remove-role-from-saga"));
    }
}
