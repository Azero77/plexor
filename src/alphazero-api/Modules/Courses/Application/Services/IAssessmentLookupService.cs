using ErrorOr;

namespace AlphaZero.Modules.Courses.Application.Services;

public sealed record AssessmentMetadataResult(
    Guid AssessmentId,
    bool Exists,
    string? Title = null,
    string? Type = null);

public interface IAssessmentLookupService
{
    Task<ErrorOr<AssessmentMetadataResult>> GetAssessmentMetadataAsync(
        Guid assessmentId,
        Guid tenantId,
        CancellationToken cancellationToken = default);
}
