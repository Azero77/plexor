using AlphaZero.Modules.Courses.Application.Enrollments.Commands.RevokeCourseAccess;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Payments.IntegrationEvents;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

/// <summary>
/// Thin adapter mapping Payments' revocation request into the source-aware Courses revoke
/// command, carrying Refund/Dispute cause facts and the audit reference verbatim.
/// </summary>
public class PurchaseAccessRevocationRequestedConsumer : IConsumer<PurchaseAccessRevocationRequestedIntegrationEvent>
{
    private readonly ICoursesModule _coursesModule;
    private readonly ITenantProvider _tenantProvider;
    private readonly IAmbientTenantContext _ambientTenant;
    private readonly ILogger<PurchaseAccessRevocationRequestedConsumer> _logger;

    public PurchaseAccessRevocationRequestedConsumer(
        ICoursesModule coursesModule,
        ITenantProvider tenantProvider,
        IAmbientTenantContext ambientTenant,
        ILogger<PurchaseAccessRevocationRequestedConsumer> logger)
    {
        _coursesModule = coursesModule;
        _tenantProvider = tenantProvider;
        _ambientTenant = ambientTenant;
        _logger = logger;
    }

    public async Task Consume(ConsumeContext<PurchaseAccessRevocationRequestedIntegrationEvent> context)
    {
        var msg = context.Message;

        var tenantId = TenantResolution.Resolve(msg.TenantId, msg.TargetResourceArn, _tenantProvider);

        using var ambientScope = tenantId != Guid.Empty ? _ambientTenant.Push(tenantId) : null;

        var command = new RevokeCourseAccessCommand(
            msg.PurchaseId,
            CourseAccessSourceType.Purchase,
            msg.UserId,
            tenantId,
            msg.TargetResourceArn,
            new AccessRevocationCause(msg.CauseType, msg.CauseId, msg.AuditReference));

        var result = await _coursesModule.Send(command, context.CancellationToken);

        if (result.IsError)
        {
            _logger.LogError(
                "Revoke failed for Purchase {PurchaseId}, User {UserId}. Errors: {Errors}",
                msg.PurchaseId, msg.UserId, string.Join(", ", result.Errors.Select(e => e.Description)));
        }
    }
}
