using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Identity.Application;
using AlphaZero.Modules.Identity.Application.Principals.Commands.AssignPrincipalToUser;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Identity.Infrastructure.Consumers;

public class EnrollmentCreatedIntegrationEventConsumer : IConsumer<EnrollmentCreatedIntegrationEvent>
{
    private readonly IIdentityModule _identityModule;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<EnrollmentCreatedIntegrationEventConsumer> _logger;

    public EnrollmentCreatedIntegrationEventConsumer(
        IIdentityModule identityModule,
        ITenantProvider tenantProvider,
        ILogger<EnrollmentCreatedIntegrationEventConsumer> logger)
    {
        _identityModule = identityModule;
        _tenantProvider = tenantProvider;
        _logger = logger;
    }

    public async Task Consume(ConsumeContext<EnrollmentCreatedIntegrationEvent> context)
    {
        var msg = context.Message;
        if (msg.CoursePlanPrincipalId is not Guid principalId || principalId == Guid.Empty)
        {
            _logger.LogCritical(
                "EnrollmentCreatedIntegrationEvent for Enrollment {EnrollmentId} (User {UserId}, Course {CourseId}) carries no CoursePlanPrincipalId; skipping principal assignment.",
                msg.EnrollmentId, msg.StudentId, msg.CourseId);
            return;
        }

        var tenantId = msg.TenantId != Guid.Empty ? msg.TenantId : (_tenantProvider.GetTenant() ?? Guid.Empty);
        var courseArn = ResourceArn.ForCourse(tenantId, msg.CourseId).ToString();

        var command = new AssignPrincipalToUserCommand(
            msg.StudentId,
            principalId,
            courseArn,
            msg.ExpiresAt);

        var result = await _identityModule.Send(command, context.CancellationToken);

        if (result.IsError)
        {
            _logger.LogError(
                "Failed to assign plan principal {PrincipalId} to User {UserId} for Course {CourseArn}. Error: {Errors}",
                principalId, msg.StudentId, courseArn, string.Join(", ", result.Errors.Select(e => e.Description)));
            return;
        }

        _logger.LogInformation(
            "Assigned plan principal {PrincipalId} to User {UserId} for Course {CourseArn}.",
            principalId, msg.StudentId, courseArn);
    }
}
