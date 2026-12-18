using AlphaZero.Modules.Courses.Application.Enrollments.Commands.GrantCourseAccess;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Payments.IntegrationEvents;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MassTransit;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

/// <summary>
/// Thin adapter mapping Payments' durable activation fact into the shared Courses grant
/// command. PurchaseId is a SourceId, never an AccessCodeId. The plan selector contract
/// ({ "plan": "&lt;planId&gt;" }) is synthesized from the Payments metadata ItemId.
/// </summary>
public class PurchaseActivatedConsumer : IConsumer<PurchaseActivatedIntegrationEvent>
{
    private readonly ICoursesModule _coursesModule;
    private readonly ITenantProvider _tenantProvider;
    private readonly IAmbientTenantContext _ambientTenant;
    private readonly ILogger<PurchaseActivatedConsumer> _logger;

    public PurchaseActivatedConsumer(
        ICoursesModule coursesModule,
        ITenantProvider tenantProvider,
        IAmbientTenantContext ambientTenant,
        ILogger<PurchaseActivatedConsumer> logger)
    {
        _coursesModule = coursesModule;
        _tenantProvider = tenantProvider;
        _ambientTenant = ambientTenant;
        _logger = logger;
    }

    public async Task Consume(ConsumeContext<PurchaseActivatedIntegrationEvent> context)
    {
        var msg = context.Message;

        var tenantId = TenantResolution.Resolve(msg.TenantId, msg.TargetResourceArn, _tenantProvider);

        using var ambientScope = tenantId != Guid.Empty ? _ambientTenant.Push(tenantId) : null;

        var metadata = JsonDocument.Parse(
            $$"""{"plan":"{{msg.Metadata.ItemId}}"}""");

        using (metadata)
        {
            var command = new GrantCourseAccessCommand(
                msg.PurchaseId,
                CourseAccessSourceType.Purchase,
                msg.UserId,
                tenantId,
                msg.TargetResourceArn,
                metadata);

            var result = await _coursesModule.Send(command, context.CancellationToken);

            if (result.IsError)
            {
                _logger.LogError(
                    "Grant failed for Purchase {PurchaseId}, User {UserId}. Errors: {Errors}",
                    msg.PurchaseId, msg.UserId, string.Join(", ", result.Errors.Select(e => e.Description)));
            }
        }
    }
}
