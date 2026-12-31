using AlphaZero.Modules.Courses.Application.Courses.Commands.SyncResourceMetadata;
using AlphaZero.Shared.Domain;
using MassTransit;
using System.Text.Json;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

/// <summary>
/// Base consumer for cross-module metadata change events.
/// Extracts metadata fields from the integration event, serializes them to a JsonElement,
/// and dispatches SyncResourceMetadataCommand to update the Courses module's materialized view.
/// </summary>
public abstract class MetadataChangedConsumerBase<TEvent> : IConsumer<TEvent>
    where TEvent : class
{
    private readonly ICoursesModule _coursesModule;

    protected MetadataChangedConsumerBase(ICoursesModule coursesModule)
    {
        _coursesModule = coursesModule;
    }

    /// <summary>
    /// Extract the owning tenant ID from the integration event.
    /// </summary>
    protected abstract Guid ExtractTenantId(TEvent message);

    /// <summary>
    /// Extract the external resource ARN from the integration event.
    /// </summary>
    protected abstract ResourceArn ExtractResourceArn(TEvent message);

    /// <summary>
    /// Build an anonymous object containing the metadata fields to sync.
    /// The object will be serialized to a JsonElement for the SyncResourceMetadataCommand.
    /// </summary>
    protected abstract object BuildMetadataPayload(TEvent message);

    public async Task Consume(ConsumeContext<TEvent> context)
    {
        var msg = context.Message;
        var tenantId = ExtractTenantId(msg);
        var resourceArn = ExtractResourceArn(msg);
        var metadataJson = JsonSerializer.SerializeToElement(BuildMetadataPayload(msg));
        var command = new SyncResourceMetadataCommand(tenantId, resourceArn, metadataJson);
        await _coursesModule.Send(command, context.CancellationToken);
    }
}
