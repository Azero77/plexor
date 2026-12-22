using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Modules.Courses.IntegrationEvents;
using MassTransit;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

public sealed class GetCoursePlanCatalogSnapshotsRequestConsumer(ICoursesModule coursesModule)
    : IConsumer<GetCoursePlanCatalogSnapshotsRequest>
{
    public async Task Consume(ConsumeContext<GetCoursePlanCatalogSnapshotsRequest> context)
    {
        var message = context.Message;
        var result = await coursesModule.Send(
            new GetCoursePlanCatalogSnapshotsQuery(message.TenantIds, message.CoursePlanIds),
            context.CancellationToken);

        await context.RespondAsync(result.IsError
            ? new GetCoursePlanCatalogSnapshotsResponse(false, [], result.FirstError.Code)
            : new GetCoursePlanCatalogSnapshotsResponse(true, result.Value));
    }
}
