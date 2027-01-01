using AlphaZero.Modules.Assessments.Application.Repositories;
using AlphaZero.Modules.Assessments.Application.Services;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments;
using AlphaZero.Modules.Assessments.Domain.Models.Submissions;
using AlphaZero.Shared.Application;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Assessments.Application.Submissions.Commands.Submit;

public record SubmitAssessmentResult(decimal? Score, bool? Passed, string Status);

public record SubmitAssessmentCommand(
    Guid SubmissionId,
    Guid StudentId,
    AssessmentSubmissionResponses Responses,
    string AuthenticationMethod = "TenantUser") : ICommand<SubmitAssessmentResult>;

public class SubmitAssessmentCommandValidator : AbstractValidator<SubmitAssessmentCommand>
{
    public SubmitAssessmentCommandValidator()
    {
        RuleFor(x => x.SubmissionId).NotEmpty();
        RuleFor(x => x.StudentId).NotEmpty();
        RuleFor(x => x.Responses)
            .NotNull()
            .WithMessage("Responses payload is required.");
        RuleFor(x => x.Responses.Answers)
            .NotNull()
            .When(x => x.Responses is not null)
            .WithMessage("Responses.Answers is required.");
    }
}

public sealed class SubmitAssessmentCommandHandler : IRequestHandler<SubmitAssessmentCommand, ErrorOr<SubmitAssessmentResult>>
{
    private readonly ISubmissionRepository _submissionRepository;
    private readonly IAssessmentRepository _assessmentRepository;
    private readonly AssessmentGradingService _gradingService;
    private readonly ICourseResourceAuthorizationClient _courseResourceAuth;
    private readonly ILogger<SubmitAssessmentCommandHandler> _logger;

    public SubmitAssessmentCommandHandler(
        ISubmissionRepository submissionRepository,
        IAssessmentRepository assessmentRepository,
        AssessmentGradingService gradingService,
        ICourseResourceAuthorizationClient courseResourceAuth,
        ILogger<SubmitAssessmentCommandHandler> logger)
    {
        _submissionRepository = submissionRepository;
        _assessmentRepository = assessmentRepository;
        _gradingService = gradingService;
        _courseResourceAuth = courseResourceAuth;
        _logger = logger;
    }

    public async Task<ErrorOr<SubmitAssessmentResult>> Handle(SubmitAssessmentCommand request, CancellationToken ct)
    {
        var submission = await _submissionRepository.GetByIdAsync(request.SubmissionId, ct);
        if (submission is null) return Error.NotFound("Submission.NotFound", "Submission not found.");

        if (submission.StudentId != request.StudentId)
            return Error.Forbidden("Submission.Forbidden", "You can only submit your own submission.");

        // Re-authorize against the submission's stored Placement before accepting submission.
        var authResult = await _courseResourceAuth.AuthorizeAsync(
            submission.TenantId,
            request.StudentId,
            request.AuthenticationMethod,
            submission.CourseId,
            submission.CurriculumResourceId,
            "assessment",
            ct);

        if (authResult.IsError)
            return authResult.Errors;

        if (!authResult.Value.Allowed)
            return Error.Forbidden(authResult.Value.ErrorCode ?? "CourseResource.Forbidden", "Access to course assessment is denied.");

        // Optimized load: only fetch the version student used
        var assessment = await _assessmentRepository.GetByIdWithVersionAsync(submission.AssessmentId, submission.AssessmentVersionId, ct);
        if (assessment is null) return Error.NotFound("Assessment.NotFound", "Assessment not found.");

        if (assessment.Status != AssessmentStatus.Published)
            return Error.Conflict("Assessment.NotPublished", "Assessment is no longer published.");

        // 1. Update submission state to Submitted
        var submitResult = submission.Submit(request.Responses);
        if (submitResult.IsError) return submitResult.Errors;

        // 2. Perform Grading against pinned AssessmentVersionId
        decimal totalScore = await _gradingService.CalculateScoreAsync(assessment, submission);

        // 3. Determine if manual review is needed using the loaded version
        var version = assessment.Versions.First();
        bool needsManualReview = assessment.NeedsManualReview(version.Id);

        if (needsManualReview)
        {
            submission.MarkAsUnderReview();
            _logger.LogInformation("Submission {SubmissionId} marked for manual review.", submission.Id);
            _submissionRepository.Update(submission);
            return new SubmitAssessmentResult(null, null, "UnderReview");
        }

        submission.FinalizeGrading(totalScore);
        _logger.LogInformation("Submission {SubmissionId} graded automatically. Score: {Score}", submission.Id, totalScore);

        _submissionRepository.Update(submission);
        var passed = totalScore >= submission.PassingScoreSnapshot;
        return new SubmitAssessmentResult(submission.TotalScore, passed, "Graded");
    }
}
