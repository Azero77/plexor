namespace AlphaZero.Modules.Assessments.IntegrationEvents;

public sealed record GetAssessmentForLearnerRequest(
    Guid TenantId,
    Guid UserId,
    Guid CourseId,
    Guid CurriculumResourceId,
    Guid AssessmentId,
    string PlacementAssessmentType);

public sealed record GetAssessmentForLearnerResponse(
    bool Found,
    string? Title,
    string? Description,
    decimal PassingScore,
    int VersionNumber,
    string? AttemptState,
    Guid? ActiveSubmissionId,
    SanitizedAssessmentContentDto? Questions,
    string? ErrorCode)
{
    public static GetAssessmentForLearnerResponse NotFound(string errorCode = "Assessment.NotFound") =>
        new(false, null, null, 0m, 0, null, null, null, errorCode);
}

public sealed record SanitizedAssessmentContentDto(
    string Version,
    IReadOnlyList<SanitizedAssessmentItemDto> Items);

public sealed record SanitizedAssessmentItemDto(
    string Id,
    string Type,
    object? RenderData,
    string? QuestionType,
    decimal? Points,
    SanitizedGradingDataDto? GradingData);

public sealed record SanitizedGradingDataDto(
    IReadOnlyList<SanitizedChoiceDto>? Choices,
    bool? ShuffleOptions);

public sealed record SanitizedChoiceDto(
    string Id,
    object? RenderData);
