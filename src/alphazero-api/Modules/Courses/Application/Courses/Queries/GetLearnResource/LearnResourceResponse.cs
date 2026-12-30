using AlphaZero.Modules.Assessments.IntegrationEvents;

namespace AlphaZero.Modules.Courses.Application.Courses.Queries.GetLearnResource;

public sealed record LearnResourceResponse(
    Guid CourseId,
    Guid CurriculumResourceId,
    string Type,
    LearnArticleDto? Article = null,
    LearnDocumentDto? Document = null,
    LearnVideoDto? Video = null,
    LearnAssessmentDto? Assessment = null)
{
    public bool RequiresNoStore =>
        Assessment is not null || Document is { IsPublic: false };
}

public sealed record LearnArticleDto(string Text);

public sealed record LearnDocumentDto(
    bool IsPublic,
    string? FileName,
    string? ContentType,
    long? FileSizeBytes,
    string? DownloadUrl,
    DateTimeOffset? ExpiresAt);

public sealed record LearnVideoDto(
    double DurationSeconds,
    string? ThumbnailUrl);

public sealed record LearnAssessmentDto(
    string? Title,
    string? Description,
    decimal PassingScore,
    int VersionNumber,
    string PlacementAssessmentType,
    string? AttemptState,
    Guid? ActiveSubmissionId,
    SanitizedAssessmentContentDto? Questions);
