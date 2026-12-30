using AlphaZero.Modules.Assessments.Application.Assessments.Queries.GetAssessment;
using AlphaZero.Modules.Assessments.Application.Assessments.Queries.ListAssessments;
using AlphaZero.Modules.Assessments.Application.Queries;
using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissionById;
using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissions;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Submissions;
using AlphaZero.Modules.Assessments.Domain.Enums;
using AlphaZero.Modules.Assessments.Domain.Models.Content;
using AlphaZero.Modules.Assessments.Infrastructure.Persistance;
using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Shared.Queries;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Assessments.Infrastructure.Queries;

public class AssessmentQueryService : IAssessmentQueryService
{
    private readonly AppDbContext _context;

    public AssessmentQueryService(AppDbContext context)
    {
        _context = context;
    }

    public async Task<GetAssessmentForLearnerResponse> GetAssessmentForLearnerAsync(
        Guid tenantId,
        Guid userId,
        Guid courseId,
        Guid curriculumResourceId,
        Guid assessmentId,
        string placementAssessmentType,
        CancellationToken cancellationToken = default)
    {
        var assessment = await _context.Set<Assessment>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(a => a.TenantId == tenantId && a.Id == assessmentId && !a.IsDeleted)
            .Select(a => new
            {
                a.Id,
                a.Title,
                a.Description,
                a.PassingScore,
                a.Status,
                a.CurrentVersionId
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (assessment is null || assessment.Status != AssessmentStatus.Published)
            return GetAssessmentForLearnerResponse.NotFound("Assessment.NotFound");

        var activeSubmission = await _context.Set<AssessmentSubmission>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.TenantId == tenantId
                && s.StudentId == userId
                && s.CourseId == courseId
                && s.CurriculumResourceId == curriculumResourceId
                && s.Status == SubmissionStatus.InProgress)
            .Select(s => new { s.Id, s.AssessmentVersionId, s.PassingScoreSnapshot, s.Status })
            .FirstOrDefaultAsync(cancellationToken);

        string? attemptState = activeSubmission?.Status.ToString();
        Guid? activeSubmissionId = activeSubmission?.Id;

        if (activeSubmission is null)
        {
            var latestStatus = await _context.Set<AssessmentSubmission>()
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(s => s.TenantId == tenantId
                    && s.StudentId == userId
                    && s.CourseId == courseId
                    && s.CurriculumResourceId == curriculumResourceId)
                .OrderByDescending(s => s.SubmittedAt)
                .Select(s => (SubmissionStatus?)s.Status)
                .FirstOrDefaultAsync(cancellationToken);
            attemptState = latestStatus?.ToString();
        }

        var targetVersionId = activeSubmission?.AssessmentVersionId ?? assessment.CurrentVersionId;
        var passingScore = activeSubmission?.PassingScoreSnapshot ?? assessment.PassingScore;

        var version = targetVersionId.HasValue
            ? await _context.Set<AssessmentVersion>()
                .AsNoTracking()
                .Where(v => v.Id == targetVersionId.Value)
                .Select(v => new { v.VersionNumber, v.Content })
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        var isPractice = string.Equals(placementAssessmentType, "Practice", StringComparison.OrdinalIgnoreCase);
        var includeQuestions = isPractice || activeSubmission is not null;

        SanitizedAssessmentContentDto? sanitized = includeQuestions && version?.Content is not null
            ? SanitizeForLearner(version.Content)
            : null;

        return new GetAssessmentForLearnerResponse(
            Found: true,
            Title: assessment.Title,
            Description: assessment.Description,
            PassingScore: passingScore,
            VersionNumber: version?.VersionNumber ?? 0,
            AttemptState: attemptState,
            ActiveSubmissionId: activeSubmissionId,
            Questions: sanitized,
            ErrorCode: null);
    }

    private static SanitizedAssessmentContentDto SanitizeForLearner(AssessmentContent source) =>
        new(
            source.Version,
            source.Items.Select(item => new SanitizedAssessmentItemDto(
                item.Id,
                item.Type.ToString(),
                item.RenderData,
                item.QuestionType?.ToString(),
                item.Points,
                item.GradingData is null
                    ? null
                    : new SanitizedGradingDataDto(
                        item.GradingData.Choices?
                            .Select(c => new SanitizedChoiceDto(c.Id, c.RenderData))
                            .ToList(),
                        item.GradingData.ShuffleOptions)))
                .ToList());

    public async Task<AssessmentDetailsDto?> GetAssessmentAsync(Guid id, int? version, CancellationToken cancellationToken = default)
    {
        var result = await _context.Set<Assessment>()
            .AsNoTracking()
            .Where(a => a.Id == id)
            .Select(a => new
            {
                a.Id,
                a.Title,
                a.Description,
                Type = a.Type.ToString(),
                a.PassingScore,
                Status = a.Status.ToString(),

                Version = version.HasValue
                    ? a.Versions
                        .Where(v => v.VersionNumber == version.Value)
                        .Select(v => new
                        {
                            v.VersionNumber,
                            v.Content
                        })
                        .FirstOrDefault()
                    : a.Versions
                        .Where(v => v.Id == a.CurrentVersionId)
                        .Select(v => new
                        {
                            v.VersionNumber,
                            v.Content
                        })
                        .FirstOrDefault()
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (result is null) return null;

        // If a specific version was requested but not found, we can return a dto with null content,
        // or let the handler check if VersionNumber is 0.
        if (version.HasValue && result.Version is null)
        {
            return new AssessmentDetailsDto(
                result.Id,
                result.Title,
                result.Description,
                result.Type,
                result.PassingScore,
                result.Status,
                -1, // Indicator for version not found
                null);
        }

        return new AssessmentDetailsDto(
            result.Id,
            result.Title,
            result.Description,
            result.Type,
            result.PassingScore,
            result.Status,
            result.Version?.VersionNumber ?? 0,
            result.Version?.Content);
    }

    public async Task<PagedResult<AssessmentDto>> ListAssessmentsAsync(int page, int perPage, string? status = null, CancellationToken cancellationToken = default)
    {
        var query = _context.Set<Assessment>().AsNoTracking();

        if (!string.IsNullOrEmpty(status) && Enum.TryParse<AssessmentStatus>(status, true, out var parsedStatus))
        {
            query = query.Where(a => a.Status == parsedStatus);
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderBy(a => a.Title)
            .Skip((page - 1) * perPage)
            .Take(perPage)
            .Select(a => new AssessmentDto(
                a.Id,
                a.Title,
                a.Description,
                a.Type.ToString(),
                a.PassingScore,
                a.Status.ToString()))
            .ToListAsync(cancellationToken);

        return new PagedResult<AssessmentDto>(items, totalCount, page, perPage);
    }

    public async Task<PagedResult<SubmissionSummaryDto>> GetSubmissionsAsync(
        Guid? assessmentId,
        string? status,
        int page,
        int perPage,
        Guid? studentId = null,
        bool includeInProgress = false,
        CancellationToken cancellationToken = default)
    {
        SubmissionStatus? statusFilter = null;
        if (!string.IsNullOrEmpty(status) && Enum.TryParse<SubmissionStatus>(status, true, out var parsedStatus))
        {
            statusFilter = parsedStatus;
        }

        var query = _context.Set<AssessmentSubmission>()
            .AsNoTracking()
            .Where(s => (assessmentId == null || s.AssessmentId == assessmentId) &&
                        (studentId == null || s.StudentId == studentId) &&
                        (statusFilter == null || s.Status == statusFilter) &&
                        (includeInProgress || s.Status != SubmissionStatus.InProgress));

        var totalCount = await query.CountAsync(cancellationToken);

        var rows = await query
            .OrderByDescending(s => s.SubmittedAt)
            .Skip((page - 1) * perPage)
            .Take(perPage)
            .ToListAsync(cancellationToken);

        var items = rows
            .Select(s =>
            {
                bool? passed = s.Status == SubmissionStatus.Graded && s.TotalScore.HasValue
                    ? s.TotalScore.Value >= s.PassingScoreSnapshot
                    : null;
                DateTime? submittedAt = s.Status == SubmissionStatus.InProgress
                    ? null
                    : s.SubmittedAt;

                return new SubmissionSummaryDto(
                    s.Id,
                    s.AssessmentId,
                    s.StudentId,
                    s.Status.ToString(),
                    s.TotalScore,
                    passed,
                    s.PassingScoreSnapshot,
                    submittedAt);
            })
            .ToList();

        return new PagedResult<SubmissionSummaryDto>(items, totalCount, page, perPage);
    }

    public async Task<SubmissionDetailDto?> GetSubmissionDetailAsync(Guid submissionId, CancellationToken cancellationToken = default)
    {
        var submission = await _context.Set<AssessmentSubmission>()
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == submissionId, cancellationToken);

        if (submission is null)
            return null;

        var assessmentData = await _context.Set<Assessment>()
            .AsNoTracking()
            .Where(a => a.Id == submission.AssessmentId)
            .Select(a => new
            {
                a.PassingScore,
                Version = a.Versions
                    .Where(v => v.Id == submission.AssessmentVersionId)
                    .Select(v => new { v.VersionNumber, v.Content })
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync(cancellationToken);

        var passingScore = submission.PassingScoreSnapshot;
        var versionNumber = assessmentData?.Version?.VersionNumber ?? 0;
        var isGraded = submission.Status == SubmissionStatus.Graded;
        var answers = submission.Responses?.Answers;

        var items = new List<SubmissionDetailItemDto>();
        if (assessmentData?.Version?.Content?.Items is not null)
        {
            foreach (var item in assessmentData.Version.Content.Items.Where(i => i.Type == ItemType.Question))
            {
                string? selectedChoiceId = null;
                if (answers is not null && answers.TryGetValue(item.Id, out var rawAnswer) && rawAnswer is not null)
                {
                    selectedChoiceId = rawAnswer.ToString();
                }

                var maxPoints = item.Points ?? 0m;
                var correctChoiceId = item.GradingData?.CorrectChoiceId;
                bool? isCorrect = null;
                decimal? pointsAwarded = null;

                if (isGraded)
                {
                    var matched = !string.IsNullOrEmpty(correctChoiceId) && selectedChoiceId == correctChoiceId;
                    isCorrect = matched;
                    pointsAwarded = matched ? maxPoints : 0m;
                }

                items.Add(new SubmissionDetailItemDto(
                    item.Id,
                    selectedChoiceId,
                    isCorrect,
                    pointsAwarded,
                    maxPoints,
                    isGraded ? correctChoiceId : null));
            }
        }

        bool? passed = isGraded && submission.TotalScore.HasValue
            ? submission.TotalScore.Value >= passingScore
            : null;
        DateTime? submittedAt = submission.Status == SubmissionStatus.InProgress
            ? null
            : submission.SubmittedAt;

        return new SubmissionDetailDto(
            submission.Id,
            submission.AssessmentId,
            submission.StudentId,
            versionNumber,
            submission.Status.ToString(),
            submission.TotalScore,
            passed,
            passingScore,
            submittedAt,
            items,
            submission.TenantId);
    }
}
