using AlphaZero.Modules.Courses.IntegrationEvents;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Notifications.Consumers;

public sealed class CourseRejectedConsumer(
    IRecipientEmailResolver recipientEmailResolver,
    ITenantBrandingLookup brandingLookup,
    INotificationDispatcher dispatcher,
    ILogger<CourseRejectedConsumer> logger) : IConsumer<CourseRejectedIntegrationEvent>
{
    public async Task Consume(ConsumeContext<CourseRejectedIntegrationEvent> context)
    {
        var evt = context.Message;
        var email = await recipientEmailResolver.ResolveSubmitterEmailAsync(
            evt.TenantId,
            evt.SubmitterId,
            context.CancellationToken);

        if (string.IsNullOrWhiteSpace(email))
        {
            logger.LogWarning(
                "Skipping CourseRejected notification {EventId} for course {CourseId} (submitter {SubmitterId}) in tenant {TenantId}: no recipient email.",
                evt.EventId,
                evt.CourseId,
                evt.SubmitterId,
                evt.TenantId);
            return;
        }

        var branding = await brandingLookup.GetBrandingAsync(evt.TenantId, context.CancellationToken);
        var message = NotificationTemplates.BuildCourseRejected(evt, email, branding);
        await dispatcher.DispatchAsync(message, context.CancellationToken);
    }
}

public sealed class CourseRejectedConsumerDefinition
    : ConsumerDefinition<CourseRejectedConsumer>
{
    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<CourseRejectedConsumer> consumerConfigurator,
        IRegistrationContext context)
    {
        endpointConfigurator.UseMessageRetry(r => r.Intervals(NotificationRetryPolicy.Intervals));
    }
}
