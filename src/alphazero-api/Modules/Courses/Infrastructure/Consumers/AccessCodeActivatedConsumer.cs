using AlphaZero.Modules.Courses.Application.Enrollments.Commands.GrantCourseAccess;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Library.IntegrationEvents;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

/// <summary>
/// Thin MassTransit adapter mapping Library's Access Code activation into the shared,
/// source-aware Courses grant command. All provisioning policy lives in Courses Application.
/// </summary>
public class AccessCodeActivatedConsumer : IConsumer<AccessCodeActivatedIntegrationEvent>
{
    private readonly ICoursesModule _coursesModule;
    private readonly ITenantProvider _tenantProvider;
    private readonly IAmbientTenantContext _ambientTenant;
    private readonly ILogger<AccessCodeActivatedConsumer> _logger;

    public AccessCodeActivatedConsumer(
        ICoursesModule coursesModule,
        ITenantProvider tenantProvider,
        IAmbientTenantContext ambientTenant,
        ILogger<AccessCodeActivatedConsumer> logger)
    {
        _coursesModule = coursesModule;
        _tenantProvider = tenantProvider;
        _ambientTenant = ambientTenant;
        _logger = logger;
    }

    public async Task Consume(ConsumeContext<AccessCodeActivatedIntegrationEvent> context)
    {
        var msg = context.Message;

        var tenantId = TenantResolution.Resolve(
            msg.TenantId, msg.TargetResourceArn?.ToString() ?? string.Empty, _tenantProvider);

        using var ambientScope = tenantId != Guid.Empty ? _ambientTenant.Push(tenantId) : null;

        var command = new GrantCourseAccessCommand(
            msg.AccessCodeId,
            CourseAccessSourceType.AccessCode,
            msg.RedeemingUserId,
            tenantId,
            msg.TargetResourceArn?.ToString() ?? string.Empty,
            msg.Metadata);

        var result = await _coursesModule.Send(command, context.CancellationToken);

        if (result.IsError)
        {
            _logger.LogError(
                "Grant failed for AccessCode {CodeId}, User {UserId}. Errors: {Errors}",
                msg.AccessCodeId,
                msg.RedeemingUserId,
                string.Join(", ", result.Errors.Select(e => e.Description)));
        }
    }
}
