using AlphaZero.Modules.Assessments.Infrastructure.Persistance;
using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Shared.Infrastructure.Database;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Assessments.Infrastructure.Consumers;

public class AssessmentQueriesConsumer(AppDbContext dbContext) : IConsumer<AssessmentExistsQuery>
{
    public async Task Consume(ConsumeContext<AssessmentExistsQuery> context)
    {
        var assessment = await dbContext.Assessments
            .IgnoreQueryFilters([DbContstants.TenantFilter])
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == context.Message.AssessmentId, context.CancellationToken);

        if (assessment is null || assessment.TenantId != context.Message.TenantId)
        {
            await context.RespondAsync(new AssessmentNotFoundResponse(context.Message.AssessmentId));
            return;
        }

        await context.RespondAsync(new AssessmentExistsResponse(
            true,
            assessment.Title,
            assessment.Type.ToString()));
    }
}
