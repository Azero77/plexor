using AlphaZero.Modules.Assessments.IntegrationEvents;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Notifications.Consumers;

public sealed class AssessmentGradingCompletedConsumer(
    IRecipientEmailResolver recipientEmailResolver,
    ITenantBrandingLookup brandingLookup,
    INotificationDispatcher dispatcher,
    ILogger<AssessmentGradingCompletedConsumer> logger) : IConsumer<AssessmentGradingCompletedIntegrationEvent>
{
    public async Task Consume(ConsumeContext<AssessmentGradingCompletedIntegrationEvent> context)
    {
        var evt = context.Message;
        var email = await recipientEmailResolver.ResolveStudentEmailAsync(
            evt.TenantId,
            evt.StudentId,
            context.CancellationToken);

        if (string.IsNullOrWhiteSpace(email))
        {
            logger.LogWarning(
                "Skipping AssessmentGradingCompleted notification {EventId} for student {StudentId} in tenant {TenantId}: no recipient email.",
                evt.EventId,
                evt.StudentId,
                evt.TenantId);
            return;
        }

        var branding = await brandingLookup.GetBrandingAsync(evt.TenantId, context.CancellationToken);
        var message = NotificationTemplates.BuildAssessmentGraded(evt, email, branding);
        await dispatcher.DispatchAsync(message, context.CancellationToken);
    }
}

public sealed class AssessmentGradingCompletedConsumerDefinition
    : ConsumerDefinition<AssessmentGradingCompletedConsumer>
{
    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<AssessmentGradingCompletedConsumer> consumerConfigurator,
        IRegistrationContext context)
    {
        endpointConfigurator.UseMessageRetry(r => r.Intervals(NotificationRetryPolicy.Intervals));
    }
}
