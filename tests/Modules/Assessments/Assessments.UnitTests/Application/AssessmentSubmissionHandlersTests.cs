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
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IPublishEndpoint _publishEndpoint = Substitute.For<IPublishEndpoint>();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _studentId = Guid.NewGuid();

    public AssessmentSubmissionHandlersTests()
    {
        _tenantProvider.GetTenant().Returns(_tenantId);
    }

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
    public async Task StartSubmission_CreatesInProgress_AndStripsAnswerKeysWithoutMutatingEntity()
    {
        var assessment = CreatePublishedMcqAssessment();
        _submissionRepository.GetInProgressAsync(_tenantId, assessment.Id, _studentId, Arg.Any<CancellationToken>())
            .Returns((AssessmentSubmission?)null);
        _assessmentRepository.GetByIdWithCurrentVersionAsync(assessment.Id, Arg.Any<CancellationToken>())
            .Returns(assessment);

        var handler = new StartSubmissionCommandHandler(_assessmentRepository, _submissionRepository, _tenantProvider);
        var result = await handler.Handle(new StartSubmissionCommand(assessment.Id, _studentId), CancellationToken.None);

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
            s.Status == SubmissionStatus.InProgress));
    }

    [Fact]
    public async Task StartSubmission_ReturnsExistingInProgressIdempotently()
    {
        var assessment = CreatePublishedMcqAssessment();
        var existing = AssessmentSubmission.Create(
            Guid.NewGuid(),
            _tenantId,
            assessment.Id,
            assessment.CurrentVersionId!.Value,
            _studentId);

        _submissionRepository.GetInProgressAsync(_tenantId, assessment.Id, _studentId, Arg.Any<CancellationToken>())
            .Returns(existing);
        _assessmentRepository.GetByIdWithVersionAsync(assessment.Id, existing.AssessmentVersionId, Arg.Any<CancellationToken>())
            .Returns(assessment);

        var handler = new StartSubmissionCommandHandler(_assessmentRepository, _submissionRepository, _tenantProvider);
        var result = await handler.Handle(new StartSubmissionCommand(assessment.Id, _studentId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Created.Should().BeFalse();
        result.Value.SubmissionId.Should().Be(existing.Id);
        result.Value.Content.Items.Single().GradingData!.CorrectChoiceId.Should().BeNull();
        _submissionRepository.DidNotReceive().Add(Arg.Any<AssessmentSubmission>());
    }

    [Fact]
    public async Task StartSubmission_MasksDraftAndArchivedAsNotFound()
    {
        var draft = Assessment.Create(Guid.NewGuid(), _tenantId, "Draft", null, AssessmentType.MCQ, 5m).Value;
        var archived = CreatePublishedMcqAssessment();
        archived.Archive();

        _submissionRepository.GetInProgressAsync(_tenantId, Arg.Any<Guid>(), _studentId, Arg.Any<CancellationToken>())
            .Returns((AssessmentSubmission?)null);
        _assessmentRepository.GetByIdWithCurrentVersionAsync(draft.Id, Arg.Any<CancellationToken>()).Returns(draft);
        _assessmentRepository.GetByIdWithCurrentVersionAsync(archived.Id, Arg.Any<CancellationToken>()).Returns(archived);

        var handler = new StartSubmissionCommandHandler(_assessmentRepository, _submissionRepository, _tenantProvider);

        var draftResult = await handler.Handle(new StartSubmissionCommand(draft.Id, _studentId), CancellationToken.None);
        draftResult.IsError.Should().BeTrue();
        draftResult.FirstError.Type.Should().Be(ErrorType.NotFound);
        draftResult.FirstError.Code.Should().Be("Assessment.NotFound");

        var archivedResult = await handler.Handle(new StartSubmissionCommand(archived.Id, _studentId), CancellationToken.None);
        archivedResult.IsError.Should().BeTrue();
        archivedResult.FirstError.Type.Should().Be(ErrorType.NotFound);
        archivedResult.FirstError.Code.Should().Be("Assessment.NotFound");
    }

    [Fact]
    public async Task SubmitAssessment_CrossStudent_ReturnsForbidden()
    {
        var otherStudentId = Guid.NewGuid();
        var assessment = CreatePublishedMcqAssessment();
        var submission = AssessmentSubmission.Create(Guid.NewGuid(), _tenantId, assessment.Id, assessment.CurrentVersionId!.Value, otherStudentId);

        _submissionRepository.GetByIdAsync(submission.Id, Arg.Any<CancellationToken>()).Returns(submission);

        var handler = new SubmitAssessmentCommandHandler(
            _submissionRepository,
            _assessmentRepository,
            new AssessmentGradingService([new McqQuestionResolver()]),
            NullLogger<SubmitAssessmentCommandHandler>.Instance);

        var result = await handler.Handle(
            new SubmitAssessmentCommand(submission.Id, _studentId, new AssessmentSubmissionResponses { Answers = new() { ["q1"] = "b" } }),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Submission.Forbidden");
    }

    [Fact]
    public async Task SubmitAssessment_ValidOwner_GradesAndReturnsPassed()
    {
        var assessment = CreatePublishedMcqAssessment(passingScore: 10m);
        var submission = AssessmentSubmission.Create(Guid.NewGuid(), _tenantId, assessment.Id, assessment.CurrentVersionId!.Value, _studentId);

        _submissionRepository.GetByIdAsync(submission.Id, Arg.Any<CancellationToken>()).Returns(submission);
        _assessmentRepository.GetByIdWithVersionAsync(assessment.Id, submission.AssessmentVersionId, Arg.Any<CancellationToken>()).Returns(assessment);

        var handler = new SubmitAssessmentCommandHandler(
            _submissionRepository,
            _assessmentRepository,
            new AssessmentGradingService([new McqQuestionResolver()]),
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
    public async Task AssessmentGradingCompletedDomainEventHandler_PublishesEventWithEventIdAndTenantId()
    {
        var assessment = CreatePublishedMcqAssessment(passingScore: 8m);
        _assessmentRepository.GetByIdAsync(assessment.Id, Arg.Any<CancellationToken>()).Returns(assessment);

        var handler = new AssessmentGradingCompletedDomainEventHandler(
            _assessmentRepository,
            _publishEndpoint,
            NullLogger<AssessmentGradingCompletedDomainEventHandler>.Instance);

        var submissionId = Guid.NewGuid();
        var domainEvent = new AssessmentGradingCompletedDomainEvent(submissionId, assessment.Id, _studentId, 10m);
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
