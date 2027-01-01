using Autofac;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Notifications;

/// <summary>
/// Thin Notifications module (ADR-0016 P4, ADR-0019 D4.1).
/// No Clean Architecture layers, no DbContext, no repositories, and no HTTP endpoints.
/// Outbound delivery runs from MassTransit integration event consumers only.
/// </summary>
public sealed class NotificationsModule : AppModule
{
    public override void RegisterGlobal(IServiceCollection services)
    {
        if (Configuration is not null)
        {
            services.Configure<EmailSettings>(Configuration.GetSection(EmailSettings.SectionName));
            services.Configure<KeycloakAdminSettings>(options =>
            {
                Configuration.GetSection(KeycloakAdminSettings.SectionName).Bind(options);
                if (string.IsNullOrWhiteSpace(options.Authority))
                {
                    options.Authority = Configuration["Authentication:Authority"] ?? string.Empty;
                }
            });
        }

        services.AddMemoryCache();
        services.AddHttpClient<IEmailSender, ResendEmailSender>();
        services.AddHttpClient<IKeycloakUserEmailLookup, KeycloakUserEmailLookup>();
        services.AddScoped<ITenantBrandingLookup, TenantBrandingLookup>();
        services.AddScoped<IRecipientEmailResolver, RecipientEmailResolver>();
        services.AddScoped<INotificationChannel, EmailNotificationChannel>();
        services.AddScoped<INotificationDispatcher, NotificationDispatcher>();
    }

    public override void RegisterPrivate(IServiceCollection services, ContainerBuilder builder)
    {
        // Intentionally empty: thin module with no private DbContext, repositories, or MediatR handlers.
    }
}
