using AlphaZero.Modules.Assessments.Application.Repositories;
using AlphaZero.Modules.Assessments.Application.Services;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Submissions;
using AlphaZero.Modules.Assessments.Domain.Models.Content;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Assessments.Application.Submissions.Commands.Start;

public record StartSubmissionCommand(
    Guid CourseId,
    Guid ResourceId,
    Guid StudentId,
    string AuthenticationMethod) : ICommand<StartSubmissionResult>;

public record StartSubmissionResult(
    Guid SubmissionId,
    Guid AssessmentId,
    int VersionNumber,
    string Status,
    string Title,
    string? Description,
    AssessmentContent Content,
    bool Created);

public class StartSubmissionCommandValidator : AbstractValidator<StartSubmissionCommand>
{
    public StartSubmissionCommandValidator()
    {
        RuleFor(x => x.CourseId).NotEmpty();
        RuleFor(x => x.ResourceId).NotEmpty();
        RuleFor(x => x.StudentId).NotEmpty();
        RuleFor(x => x.AuthenticationMethod).NotEmpty();
    }
}

public sealed class StartSubmissionCommandHandler : IRequestHandler<StartSubmissionCommand, ErrorOr<StartSubmissionResult>>
{
    private readonly IAssessmentRepository _assessmentRepository;
    private readonly ISubmissionRepository _submissionRepository;
    private readonly ICourseResourceAuthorizationClient _courseResourceAuth;
    private readonly ITenantProvider _tenantProvider;

    public StartSubmissionCommandHandler(
        IAssessmentRepository assessmentRepository,
        ISubmissionRepository submissionRepository,
        ICourseResourceAuthorizationClient courseResourceAuth,
        ITenantProvider tenantProvider)
    {
        _assessmentRepository = assessmentRepository;
        _submissionRepository = submissionRepository;
        _courseResourceAuth = courseResourceAuth;
        _tenantProvider = tenantProvider;
    }

    public async Task<ErrorOr<StartSubmissionResult>> Handle(StartSubmissionCommand request, CancellationToken ct)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return Error.Unauthorized("Tenant.NotFound", "Tenant context is required.");

        var authResult = await _courseResourceAuth.AuthorizeAsync(
            tenantId.Value,
            request.StudentId,
            request.AuthenticationMethod,
            request.CourseId,
            request.ResourceId,
            "assessment",
            ct);

        if (authResult.IsError)
            return authResult.Errors;

        var decision = authResult.Value;
        if (!decision.Allowed)
            return Error.Forbidden(decision.ErrorCode ?? "CourseResource.Forbidden", "Access to course assessment is denied.");

        if (decision.ExternalResourceId is not { } assessmentId || assessmentId == Guid.Empty ||
            decision.SectionId is not { } sectionId || sectionId == Guid.Empty ||
            decision.CurriculumItemId is not { } curriculumItemId || curriculumItemId == Guid.Empty)
        {
            return Error.Custom(503, "CourseResource.AuthorizationUnavailable", "Course resource authorization returned an incomplete decision.");
        }

        var existing = await _submissionRepository.GetInProgressAsync(tenantId.Value, request.StudentId, request.CourseId, request.ResourceId, ct);
        if (existing is not null)
        {
            var existingAssessment = await _assessmentRepository.GetByIdWithVersionAsync(existing.AssessmentId, existing.AssessmentVersionId, ct);
            if (existingAssessment is null)
                return Error.NotFound("Assessment.NotFound", "Assessment not found.");

            if (existingAssessment.Status != AssessmentStatus.Published)
                return Error.Conflict("Assessment.NotPublished", "Assessment is no longer published.");

            var existingVersion = existingAssessment.Versions.FirstOrDefault(v => v.Id == existing.AssessmentVersionId);
            if (existingVersion is null || existingVersion.Content is null || existingVersion.Content.Items.Count == 0)
                return Error.Conflict("Assessment.NoContent", "Assessment has no content.");

            return new StartSubmissionResult(
                existing.Id,
                existing.AssessmentId,
                existingVersion.VersionNumber,
                existing.Status.ToString(),
                existingAssessment.Title,
                existingAssessment.Description,
                SanitizeContentForStudent(existingVersion.Content),
                Created: false);
        }

        var assessment = await _assessmentRepository.GetByIdWithCurrentVersionAsync(assessmentId, ct);
        // Mask unpublished (Draft/Archived) assessments as 404 for students (D3.1).
        if (assessment is null || assessment.Status != AssessmentStatus.Published)
            return Error.NotFound("Assessment.NotFound", "Assessment not found.");

        if (assessment.CurrentVersionId is null)
            return Error.Conflict("Assessment.NoContent", "Assessment has no content.");

        var currentVersion = assessment.Versions.FirstOrDefault(v => v.Id == assessment.CurrentVersionId.Value);
        if (currentVersion is null || currentVersion.Content is null || currentVersion.Content.Items.Count == 0)
            return Error.Conflict("Assessment.NoContent", "Assessment has no content.");

        var submission = AssessmentSubmission.Create(
            Guid.NewGuid(),
            tenantId.Value,
            assessment.Id,
            currentVersion.Id,
            request.StudentId,
            request.CourseId,
            sectionId,
            curriculumItemId,
            request.ResourceId,
            assessment.PassingScore);

        _submissionRepository.Add(submission);

        return new StartSubmissionResult(
            submission.Id,
            submission.AssessmentId,
            currentVersion.VersionNumber,
            submission.Status.ToString(),
            assessment.Title,
            assessment.Description,
            SanitizeContentForStudent(currentVersion.Content),
            Created: true);
    }

    public static AssessmentContent SanitizeContentForStudent(AssessmentContent source) =>
        new()
        {
            Version = source.Version,
            Items = source.Items.Select(item => new AssessmentItem
            {
                Id = item.Id,
                Type = item.Type,
                RenderData = item.RenderData,
                QuestionType = item.QuestionType,
                Points = item.Points,
                GradingData = item.GradingData is null
                    ? null
                    : new GradingData
                    {
                        Choices = item.GradingData.Choices?
                            .Select(c => new Choice { Id = c.Id, RenderData = c.RenderData })
                            .ToList(),
                        CorrectChoiceId = null,
                        ShuffleOptions = item.GradingData.ShuffleOptions,
                        Rubric = null,
                        AiHint = null
                    }
            }).ToList()
        };
}
