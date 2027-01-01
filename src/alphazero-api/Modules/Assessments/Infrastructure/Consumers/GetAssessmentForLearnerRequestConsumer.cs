using AlphaZero.Modules.Assessments.Application;
using AlphaZero.Modules.Assessments.Application.Assessments.Queries.GetAssessmentForLearner;
using AlphaZero.Modules.Assessments.IntegrationEvents;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Assessments.Infrastructure.Consumers;

public sealed class GetAssessmentForLearnerRequestConsumer(
    IAssessmentsModule module,
    ILogger<GetAssessmentForLearnerRequestConsumer> logger)
    : IConsumer<GetAssessmentForLearnerRequest>
{
    public async Task Consume(ConsumeContext<GetAssessmentForLearnerRequest> context)
    {
        var m = context.Message;
        try
        {
            var result = await module.Send(
                new GetAssessmentForLearnerQuery(
                    m.TenantId,
                    m.UserId,
                    m.CourseId,
                    m.CurriculumResourceId,
                    m.AssessmentId,
                    m.PlacementAssessmentType),
                context.CancellationToken);

            await context.RespondAsync(result.IsError
                ? GetAssessmentForLearnerResponse.NotFound(result.FirstError.Code)
                : result.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Failed to load assessment {AssessmentId} for learner {UserId} in course {CourseId} (tenant {TenantId}).",
                m.AssessmentId, m.UserId, m.CourseId, m.TenantId);
            await context.RespondAsync(GetAssessmentForLearnerResponse.NotFound("Assessment.Unavailable"));
        }
    }
}
