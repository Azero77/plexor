using AlphaZero.Modules.Assessments.Application.EventHandlers;
using AlphaZero.Modules.Assessments.Application.Repositories;
using AlphaZero.Modules.Assessments.Application.Resolvers;
using AlphaZero.Modules.Assessments.Application.Services;
using AlphaZero.Modules.Assessments.Application.Submissions.Commands.Start;
using AlphaZero.Modules.Assessments.Application.Submissions.Commands.Submit;
using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetMySubmissions;
using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissions;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments.Servies;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Submissions;
using AlphaZero.Modules.Assessments.Domain.Enums;
using AlphaZero.Modules.Assessments.Domain.Events;
using AlphaZero.Modules.Assessments.Domain.Models.Content;
using AlphaZero.Modules.Assessments.Domain.Models.Submissions;
using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AlphaZero.Modules.Assessments.UnitTests.Application;

public class AssessmentSubmissionHandlersTests
{
    private readonly IAssessmentRepository _assessmentRepository = Substitute.For<IAssessmentRepository>();
    private readonly ISubmissionRepository _submissionRepository = Substitute.For<ISubmissionRepository>();
    private readonly ICourseResourceAuthorizationClient _courseResourceAuth = Substitute.For<ICourseResourceAuthorizationClient>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IPublishEndpoint _publishEndpoint = Substitute.For<IPublishEndpoint>();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _studentId = Guid.NewGuid();
    private readonly Guid _courseId = Guid.NewGuid();
    private readonly Guid _sectionId = Guid.NewGuid();
    private readonly Guid _itemId = Guid.NewGuid();
    private readonly Guid _resourceId = Guid.NewGuid();

    public AssessmentSubmissionHandlersTests()
    {
        _tenantProvider.GetTenant().Returns(_tenantId);
    }

    private void AllowCourseResource(Guid assessmentId, Guid? courseId = null, Guid? resourceId = null)
    {
        _courseResourceAuth.AuthorizeAsync(
                _tenantId,
                _studentId,
                Arg.Any<string>(),
                courseId ?? _courseId,
                resourceId ?? _resourceId,
                "assessment",
                Arg.Any<CancellationToken>())
            .Returns(new AuthorizeCourseResourceResult(
                Allowed: true,
                ErrorCode: null,
                CourseAssetId: Guid.NewGuid(),
                ExternalResourceId: assessmentId,
                CanonicalResourceArn: ResourceArn.ForAssessment(_tenantId, assessmentId).Value,
                SectionId: _sectionId,
                CurriculumItemId: _itemId));
    }

    private AssessmentSubmission CreateSubmission(Assessment assessment, decimal? passingScoreSnapshot = null, Guid? studentId = null, Guid? courseId = null, Guid? resourceId = null) =>
        AssessmentSubmission.Create(
            Guid.NewGuid(),
            _tenantId,
            assessment.Id,
            assessment.CurrentVersionId!.Value,
            studentId ?? _studentId,
            courseId ?? _courseId,
            _sectionId,
            _itemId,
            resourceId ?? _resourceId,
            passingScoreSnapshot ?? assessment.PassingScore);

    private Assessment CreatePublishedMcqAssessment(decimal passingScore = 10m)
    {
        var assessment = Assessment.Create(Guid.NewGuid(), _tenantId, "Unit Quiz", "Desc", AssessmentType.MCQ, passingScore).Value;
        var content = new AssessmentContent
        {
            Version = "1.0",
            Items =
            [
                new AssessmentItem
                {
                    Id = "q1",
                    Type = ItemType.Question,
                    QuestionType = QuestionType.MCQ,
                    Points = 10m,
                    RenderData = new { text = "2+2?" },
                    GradingData = new GradingData
                    {
                        Choices =
                        [
                            new Choice { Id = "a", RenderData = new { text = "3" } },
                            new Choice { Id = "b", RenderData = new { text = "4" } }
                        ],
                        CorrectChoiceId = "b",
                        Rubric = "Secret rubric",
                        AiHint = "Secret hint",
                        ShuffleOptions = true
                    }
                }
            ]
        };
        assessment.UpdateContent(content, new McqAssessmentValidator());
        assessment.Publish();
        return assessment;
    }

    [Fact]
    public async Task StartSubmission_CreatesInProgress_WithPlacementAndPassingScoreSnapshot_AndStripsAnswerKeys()
    {
        var assessment = CreatePublishedMcqAssessment(passingScore: 7m);
        AllowCourseResource(assessment.Id);
        _submissionRepository.GetInProgressAsync(_tenantId, _studentId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns((AssessmentSubmission?)null);
        _assessmentRepository.GetByIdWithCurrentVersionAsync(assessment.Id, Arg.Any<CancellationToken>())
            .Returns(assessment);

        var handler = new StartSubmissionCommandHandler(_assessmentRepository, _submissionRepository, _courseResourceAuth, _tenantProvider);
        var result = await handler.Handle(new StartSubmissionCommand(_courseId, _resourceId, _studentId, "TenantUser"), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Created.Should().BeTrue();
        result.Value.AssessmentId.Should().Be(assessment.Id);
        result.Value.VersionNumber.Should().Be(1);
        result.Value.Status.Should().Be("InProgress");
        result.Value.Title.Should().Be("Unit Quiz");
        result.Value.Description.Should().Be("Desc");

        var item = result.Value.Content.Items.Single();
        item.GradingData!.CorrectChoiceId.Should().BeNull();
        item.GradingData.Rubric.Should().BeNull();
        item.GradingData.AiHint.Should().BeNull();
        item.GradingData.ShuffleOptions.Should().BeTrue();
        item.GradingData.Choices.Should().HaveCount(2);

        // Original entity MUST remain untouched
        assessment.Versions.Single().Content.Items.Single().GradingData!.CorrectChoiceId.Should().Be("b");
        assessment.Versions.Single().Content.Items.Single().GradingData!.Rubric.Should().Be("Secret rubric");
        assessment.Versions.Single().Content.Items.Single().GradingData!.AiHint.Should().Be("Secret hint");

        _submissionRepository.Received(1).Add(Arg.Is<AssessmentSubmission>(s =>
            s.TenantId == _tenantId &&
            s.AssessmentId == assessment.Id &&
            s.AssessmentVersionId == assessment.CurrentVersionId &&
            s.StudentId == _studentId &&
            s.CourseId == _courseId &&
            s.SectionId == _sectionId &&
            s.CurriculumItemId == _itemId &&
            s.CurriculumResourceId == _resourceId &&
            s.PassingScoreSnapshot == 7m &&
            s.Status == SubmissionStatus.InProgress));
    }

    [Fact]
    public async Task StartSubmission_ReturnsExistingInProgressIdempotently_ByPlacement()
    {
        var assessment = CreatePublishedMcqAssessment();
        AllowCourseResource(assessment.Id);
        var existing = CreateSubmission(assessment);

        _submissionRepository.GetInProgressAsync(_tenantId, _studentId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(existing);
        _assessmentRepository.GetByIdWithVersionAsync(assessment.Id, existing.AssessmentVersionId, Arg.Any<CancellationToken>())
            .Returns(assessment);

        var handler = new StartSubmissionCommandHandler(_assessmentRepository, _submissionRepository, _courseResourceAuth, _tenantProvider);
        var result = await handler.Handle(new StartSubmissionCommand(_courseId, _resourceId, _studentId, "TenantUser"), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Created.Should().BeFalse();
        result.Value.SubmissionId.Should().Be(existing.Id);
        result.Value.Content.Items.Single().GradingData!.CorrectChoiceId.Should().BeNull();
        _submissionRepository.DidNotReceive().Add(Arg.Any<AssessmentSubmission>());
    }

    [Fact]
    public async Task StartSubmission_FailsClosedWith503_WhenCourseAuthorizationUnavailable()
    {
        _courseResourceAuth.AuthorizeAsync(
                _tenantId,
                _studentId,
                "TenantUser",
                _courseId,
                _resourceId,
                "assessment",
                Arg.Any<CancellationToken>())
            .Returns(Error.Custom(503, "CourseResource.AuthorizationUnavailable", "Unavailable"));

        var handler = new StartSubmissionCommandHandler(_assessmentRepository, _submissionRepository, _courseResourceAuth, _tenantProvider);
        var result = await handler.Handle(new StartSubmissionCommand(_courseId, _resourceId, _studentId, "TenantUser"), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.NumericType.Should().Be(503);
        result.FirstError.Code.Should().Be("CourseResource.AuthorizationUnavailable");
        _submissionRepository.DidNotReceive().Add(Arg.Any<AssessmentSubmission>());
    }

    [Fact]
    public async Task StartSubmission_MasksDraftAndArchivedAsNotFound_AndRejectsArchivedOnResume()
    {
        var draft = Assessment.Create(Guid.NewGuid(), _tenantId, "Draft", null, AssessmentType.MCQ, 5m).Value;
        var archived = CreatePublishedMcqAssessment();
        var existingArchived = CreateSubmission(archived);
        archived.Archive();

        _submissionRepository.GetInProgressAsync(_tenantId, _studentId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns((AssessmentSubmission?)null);
        _assessmentRepository.GetByIdWithCurrentVersionAsync(draft.Id, Arg.Any<CancellationToken>()).Returns(draft);
        _assessmentRepository.GetByIdWithCurrentVersionAsync(archived.Id, Arg.Any<CancellationToken>()).Returns(archived);

        var handler = new StartSubmissionCommandHandler(_assessmentRepository, _submissionRepository, _courseResourceAuth, _tenantProvider);

        AllowCourseResource(draft.Id);
        var draftResult = await handler.Handle(new StartSubmissionCommand(_courseId, _resourceId, _studentId, "TenantUser"), CancellationToken.None);
        draftResult.IsError.Should().BeTrue();
        draftResult.FirstError.Type.Should().Be(ErrorType.NotFound);
        draftResult.FirstError.Code.Should().Be("Assessment.NotFound");

        AllowCourseResource(archived.Id);
        var archivedResult = await handler.Handle(new StartSubmissionCommand(_courseId, _resourceId, _studentId, "TenantUser"), CancellationToken.None);
        archivedResult.IsError.Should().BeTrue();
        archivedResult.FirstError.Type.Should().Be(ErrorType.NotFound);
        archivedResult.FirstError.Code.Should().Be("Assessment.NotFound");

        // Resume when archived mid-attempt -> Conflict
        _submissionRepository.GetInProgressAsync(_tenantId, _studentId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(existingArchived);
        _assessmentRepository.GetByIdWithVersionAsync(archived.Id, existingArchived.AssessmentVersionId, Arg.Any<CancellationToken>())
            .Returns(archived);

        var resumeArchived = await handler.Handle(new StartSubmissionCommand(_courseId, _resourceId, _studentId, "TenantUser"), CancellationToken.None);
        resumeArchived.IsError.Should().BeTrue();
        resumeArchived.FirstError.Type.Should().Be(ErrorType.Conflict);
        resumeArchived.FirstError.Code.Should().Be("Assessment.NotPublished");
    }

    [Fact]
    public async Task SubmitAssessment_CrossStudent_ReturnsForbidden()
    {
        var otherStudentId = Guid.NewGuid();
        var assessment = CreatePublishedMcqAssessment();
        var submission = CreateSubmission(assessment, studentId: otherStudentId);

        _submissionRepository.GetByIdAsync(submission.Id, Arg.Any<CancellationToken>()).Returns(submission);

        var handler = new SubmitAssessmentCommandHandler(
            _submissionRepository,
            _assessmentRepository,
            new AssessmentGradingService([new McqQuestionResolver()]),
            _courseResourceAuth,
            NullLogger<SubmitAssessmentCommandHandler>.Instance);

        var result = await handler.Handle(
            new SubmitAssessmentCommand(submission.Id, _studentId, new AssessmentSubmissionResponses { Answers = new() { ["q1"] = "b" } }),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Submission.Forbidden");
    }

    [Fact]
    public async Task SubmitAssessment_ReauthorizesStoredPlacement_DeniesLeavingInProgress()
    {
        var assessment = CreatePublishedMcqAssessment(passingScore: 10m);
        var submission = CreateSubmission(assessment);

        _submissionRepository.GetByIdAsync(submission.Id, Arg.Any<CancellationToken>()).Returns(submission);
        _courseResourceAuth.AuthorizeAsync(
                _tenantId,
                _studentId,
                "TenantUser",
                submission.CourseId,
                submission.CurriculumResourceId,
                "assessment",
                Arg.Any<CancellationToken>())
            .Returns(new AuthorizeCourseResourceResult(false, "Enrollment.Required", null, null, null, null, null));

        var handler = new SubmitAssessmentCommandHandler(
            _submissionRepository,
            _assessmentRepository,
            new AssessmentGradingService([new McqQuestionResolver()]),
            _courseResourceAuth,
            NullLogger<SubmitAssessmentCommandHandler>.Instance);

        var result = await handler.Handle(
            new SubmitAssessmentCommand(submission.Id, _studentId, new AssessmentSubmissionResponses { Answers = new() { ["q1"] = "b" } }),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        submission.Status.Should().Be(SubmissionStatus.InProgress);
        _submissionRepository.DidNotReceive().Update(Arg.Any<AssessmentSubmission>());
    }

    [Fact]
    public async Task SubmitAssessment_RejectsArchivedMidAttempt_LeavingInProgress()
    {
        var assessment = CreatePublishedMcqAssessment(passingScore: 10m);
        var submission = CreateSubmission(assessment);
        assessment.Archive();

        AllowCourseResource(assessment.Id);
        _submissionRepository.GetByIdAsync(submission.Id, Arg.Any<CancellationToken>()).Returns(submission);
        _assessmentRepository.GetByIdWithVersionAsync(assessment.Id, submission.AssessmentVersionId, Arg.Any<CancellationToken>()).Returns(assessment);

        var handler = new SubmitAssessmentCommandHandler(
            _submissionRepository,
            _assessmentRepository,
            new AssessmentGradingService([new McqQuestionResolver()]),
            _courseResourceAuth,
            NullLogger<SubmitAssessmentCommandHandler>.Instance);

        var result = await handler.Handle(
            new SubmitAssessmentCommand(submission.Id, _studentId, new AssessmentSubmissionResponses { Answers = new() { ["q1"] = "b" } }),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Assessment.NotPublished");
        submission.Status.Should().Be(SubmissionStatus.InProgress);
    }

    [Fact]
    public async Task SubmitAssessment_ValidOwner_GradesAgainstSnapshotEvenWhenPassingScoreChanges()
    {
        var assessment = CreatePublishedMcqAssessment(passingScore: 5m);
        var submission = CreateSubmission(assessment, passingScoreSnapshot: 5m);
        // Simulate teacher raising passing score after student started
        assessment.UpdateInformation(assessment.Title, assessment.Description, 15m);

        AllowCourseResource(assessment.Id);
        _submissionRepository.GetByIdAsync(submission.Id, Arg.Any<CancellationToken>()).Returns(submission);
        _assessmentRepository.GetByIdWithVersionAsync(assessment.Id, submission.AssessmentVersionId, Arg.Any<CancellationToken>()).Returns(assessment);

        var handler = new SubmitAssessmentCommandHandler(
            _submissionRepository,
            _assessmentRepository,
            new AssessmentGradingService([new McqQuestionResolver()]),
            _courseResourceAuth,
            NullLogger<SubmitAssessmentCommandHandler>.Instance);

        var result = await handler.Handle(
            new SubmitAssessmentCommand(submission.Id, _studentId, new AssessmentSubmissionResponses { Answers = new() { ["q1"] = "b" } }),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Score.Should().Be(10m);
        result.Value.Passed.Should().BeTrue();
        result.Value.Status.Should().Be("Graded");
    }

    [Fact]
    public void SubmitAssessmentCommandValidator_RejectsNullResponsesOrAnswers()
    {
        var validator = new SubmitAssessmentCommandValidator();
        var id = Guid.NewGuid();

        validator.Validate(new SubmitAssessmentCommand(Guid.Empty, _studentId, new AssessmentSubmissionResponses())).IsValid.Should().BeFalse();
        validator.Validate(new SubmitAssessmentCommand(id, _studentId, null!)).IsValid.Should().BeFalse();
        validator.Validate(new SubmitAssessmentCommand(id, _studentId, new AssessmentSubmissionResponses { Answers = null! })).IsValid.Should().BeFalse();
        validator.Validate(new SubmitAssessmentCommand(id, _studentId, new AssessmentSubmissionResponses { Answers = new() { ["q1"] = "b" } })).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task AssessmentGradingCompletedDomainEventHandler_UsesPassingScoreSnapshot()
    {
        // Current assessment passingScore is 20, but snapshot at start was 8 -> score 10 MUST pass
        var assessment = CreatePublishedMcqAssessment(passingScore: 20m);
        _assessmentRepository.GetByIdAsync(assessment.Id, Arg.Any<CancellationToken>()).Returns(assessment);

        var handler = new AssessmentGradingCompletedDomainEventHandler(
            _assessmentRepository,
            _publishEndpoint,
            NullLogger<AssessmentGradingCompletedDomainEventHandler>.Instance);

        var submissionId = Guid.NewGuid();
        var domainEvent = new AssessmentGradingCompletedDomainEvent(submissionId, assessment.Id, _studentId, 10m, passingScoreSnapshot: 8m);
        await handler.Handle(domainEvent, CancellationToken.None);

        await _publishEndpoint.Received(1).Publish(
            Arg.Is<AssessmentGradingCompletedIntegrationEvent>(e =>
                e.EventId != Guid.Empty &&
                e.TenantId == _tenantId &&
                e.SubmissionId == submissionId &&
                e.AssessmentId == assessment.Id &&
                e.StudentId == _studentId &&
                e.Score == 10m &&
                e.IsSuccess),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0, 10, null)]
    [InlineData(1, 0, null)]
    [InlineData(1, 101, null)]
    [InlineData(1, 10, "Bogus")]
    public void SubmissionsQueryValidators_RejectInvalidPagingAndStatus(int page, int perPage, string? status)
    {
        new GetSubmissionsQueryValidator().Validate(new GetSubmissionsQuery(null, status, page, perPage)).IsValid.Should().BeFalse();
        new GetMySubmissionsQueryValidator().Validate(new GetMySubmissionsQuery(_studentId, null, status, page, perPage)).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(1, 1, null)]
    [InlineData(1, 100, "Graded")]
    [InlineData(2, 10, "inprogress")]
    public void SubmissionsQueryValidators_AcceptValidPagingAndStatus(int page, int perPage, string? status)
    {
        new GetSubmissionsQueryValidator().Validate(new GetSubmissionsQuery(null, status, page, perPage)).IsValid.Should().BeTrue();
        new GetMySubmissionsQueryValidator().Validate(new GetMySubmissionsQuery(_studentId, null, status, page, perPage)).IsValid.Should().BeTrue();
    }
}
