using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Documents.IntegrationEvents;
using ErrorOr;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Infrastructure.RequestResponseMessaging;

public sealed class LearnResourceDeliveryClient(
    IBus moduleBus,
    ILogger<LearnResourceDeliveryClient> logger)
    : ILearnResourceDeliveryClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly IRequestClient<GetCourseDocumentDeliveryRequest> _documentClient =
        moduleBus.CreateRequestClient<GetCourseDocumentDeliveryRequest>(RequestTimeout);

    private readonly IRequestClient<GetAssessmentForLearnerRequest> _assessmentClient =
        moduleBus.CreateRequestClient<GetAssessmentForLearnerRequest>(RequestTimeout);

    public async Task<ErrorOr<CourseDocumentDeliveryResult>> GetDocumentDeliveryAsync(
        Guid tenantId,
        Guid documentId,
        string? variantName,
        int urlTtlSeconds,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _documentClient.GetResponse<GetCourseDocumentDeliveryResponse>(
                new GetCourseDocumentDeliveryRequest(tenantId, documentId, variantName, urlTtlSeconds),
                cancellationToken);

            var msg = response.Message;
            return new CourseDocumentDeliveryResult(
                msg.Found,
                msg.IsPublic,
                msg.FileName,
                msg.ContentType,
                msg.FileSizeBytes,
                msg.DownloadUrl,
                msg.ExpiresAt,
                msg.ErrorCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Document delivery request failed or timed out for document {DocumentId}, tenant {TenantId}.",
                documentId, tenantId);
            return Error.Custom(503, "Document.DeliveryUnavailable", "Document delivery service is temporarily unavailable.");
        }
    }

    public async Task<ErrorOr<GetAssessmentForLearnerResponse>> GetAssessmentForLearnerAsync(
        Guid tenantId,
        Guid userId,
        Guid courseId,
        Guid curriculumResourceId,
        Guid assessmentId,
        string placementAssessmentType,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _assessmentClient.GetResponse<GetAssessmentForLearnerResponse>(
                new GetAssessmentForLearnerRequest(
                    tenantId, userId, courseId, curriculumResourceId, assessmentId, placementAssessmentType),
                cancellationToken);

            return response.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Assessment learner read failed or timed out for assessment {AssessmentId}, course {CourseId}, tenant {TenantId}.",
                assessmentId, courseId, tenantId);
            return Error.Custom(503, "Assessment.Unavailable", "Assessment service is temporarily unavailable.");
        }
    }
}
