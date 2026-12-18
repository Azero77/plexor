using AlphaZero.Modules.Courses.Application.Enrollments.Commands.RevokeCourseAccess;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Library.IntegrationEvents;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

/// <summary>
/// Thin adapter mapping Library void/revocation into the source-aware Courses revoke command.
/// Library producers and their contract are untouched.
/// </summary>
public class AccessCodeRevokedConsumer : IConsumer<AccessCodeRevokedIntegrationEvent>
{
    private readonly ICoursesModule _coursesModule;
    private readonly ITenantProvider _tenantProvider;
    private readonly IAmbientTenantContext _ambientTenant;
    private readonly ILogger<AccessCodeRevokedConsumer> _logger;

    public AccessCodeRevokedConsumer(
        ICoursesModule coursesModule,
        ITenantProvider tenantProvider,
        IAmbientTenantContext ambientTenant,
        ILogger<AccessCodeRevokedConsumer> logger)
    {
        _coursesModule = coursesModule;
        _tenantProvider = tenantProvider;
        _ambientTenant = ambientTenant;
        _logger = logger;
    }

    public async Task Consume(ConsumeContext<AccessCodeRevokedIntegrationEvent> context)
    {
        var msg = context.Message;
        var resourceArn = msg.Resource?.ToString() ?? string.Empty;

        var tenantId = TenantResolution.Resolve(msg.TenantId, resourceArn, _tenantProvider);

        using var ambientScope = tenantId != Guid.Empty ? _ambientTenant.Push(tenantId) : null;

        var command = new RevokeCourseAccessCommand(
            msg.AccessCodeId,
            CourseAccessSourceType.AccessCode,
            msg.UserId,
            tenantId,
            resourceArn,
            new AccessRevocationCause(
                "LibraryAccessCodeRevocation",
                msg.AccessCodeId,
                msg.EventId));

        var result = await _coursesModule.Send(command, context.CancellationToken);

        if (result.IsError)
        {
            _logger.LogError(
                "Revoke failed for AccessCode {CodeId}, User {UserId}. Errors: {Errors}",
                msg.AccessCodeId, msg.UserId, string.Join(", ", result.Errors.Select(e => e.Description)));
        }
    }
}
