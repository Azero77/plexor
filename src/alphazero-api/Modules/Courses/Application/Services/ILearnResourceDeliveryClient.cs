using AlphaZero.Modules.Assessments.IntegrationEvents;
using ErrorOr;

namespace AlphaZero.Modules.Courses.Application.Services;

public sealed record CourseDocumentDeliveryResult(
    bool Found,
    bool IsPublic,
    string? FileName,
    string? ContentType,
    long? FileSizeBytes,
    string? DownloadUrl,
    DateTimeOffset? ExpiresAt,
    string? ErrorCode);

public interface ILearnResourceDeliveryClient
{
    Task<ErrorOr<CourseDocumentDeliveryResult>> GetDocumentDeliveryAsync(
        Guid tenantId,
        Guid documentId,
        string? variantName,
        int urlTtlSeconds,
        CancellationToken cancellationToken = default);

    Task<ErrorOr<GetAssessmentForLearnerResponse>> GetAssessmentForLearnerAsync(
        Guid tenantId,
        Guid userId,
        Guid courseId,
        Guid curriculumResourceId,
        Guid assessmentId,
        string placementAssessmentType,
        CancellationToken cancellationToken = default);
}
