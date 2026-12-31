using AlphaZero.Modules.Assessments.Application.Assessments.Commands.Create;
using AlphaZero.Modules.Assessments.Application.Assessments.Commands.Update;
using AlphaZero.Modules.Assessments.Application.Assessments.Commands.UpdateContent;
using AlphaZero.Modules.Assessments.Application.Assessments.Queries.ListAssessments;
using AlphaZero.Modules.Assessments.Application.Repositories;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments.Servies;
using AlphaZero.Modules.Assessments.Domain.Enums;
using AlphaZero.Modules.Assessments.Domain.Models.Content;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AlphaZero.Modules.Assessments.UnitTests.Application;

public class AssessmentHandlersAndValidatorsTests
{
    private readonly IAssessmentRepository _repository = Substitute.For<IAssessmentRepository>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IAssestmentValidtorFactory _validatorFactory = Substitute.For<IAssestmentValidtorFactory>();
    private readonly IPublishEndpoint _publishEndpoint = Substitute.For<IPublishEndpoint>();
    private readonly Guid _tenantId = Guid.NewGuid();

    public AssessmentHandlersAndValidatorsTests()
    {
        _tenantProvider.GetTenant().Returns(_tenantId);
        _validatorFactory.CreateValidator(AssessmentType.MCQ).Returns(new McqAssessmentValidator());
    }

    [Theory]
    [InlineData("Handwritten")]
    [InlineData("Hybrid")]
    [InlineData("handwritten")]
    [InlineData("hybrid")]
    public async Task CreateAssessment_RejectsUnsupportedTypes_WithUnsupportedTypeError(string type)
    {
        var handler = new CreateAssessmentCommandHandler(
            _repository,
            _tenantProvider,
            NullLogger<CreateAssessmentCommandHandler>.Instance,
            _validatorFactory,
            _publishEndpoint);

        var command = new CreateAssessmentCommand("Exam", "Desc", type, 10m);
        var result = await handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Validation);
        result.FirstError.Code.Should().Be("Assessment.UnsupportedType");
        _repository.DidNotReceive().Add(Arg.Any<Assessment>());
    }

    [Fact]
    public async Task CreateAssessment_PropagatesInitialContentValidationError()
    {
        var handler = new CreateAssessmentCommandHandler(
            _repository,
            _tenantProvider,
            NullLogger<CreateAssessmentCommandHandler>.Instance,
            _validatorFactory,
            _publishEndpoint);

        var invalidContent = new AssessmentContent
        {
            Version = "1.0",
            Items =
            [
                new AssessmentItem
                {
                    Id = "q1",
                    Type = ItemType.Question,
                    QuestionType = QuestionType.Handwritten,
                    RenderData = new { text = "Explain" }
                }
            ]
        };

        var command = new CreateAssessmentCommand("Quiz", null, "MCQ", 5m, invalidContent);
        var result = await handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Validation);
        result.FirstError.Code.Should().Be("Assessment.Content");
        _repository.DidNotReceive().Add(Arg.Any<Assessment>());
    }

    [Theory]
    [InlineData(AssessmentType.Handwritten)]
    [InlineData(AssessmentType.Hybrid)]
    public async Task UpdateContent_RejectsUnsupportedAssessmentTypes_WithUnsupportedTypeError(AssessmentType type)
    {
        var assessment = Assessment.Create(Guid.NewGuid(), _tenantId, "Old", null, type, 10m).Value;
        _repository.GetByIdAsync(assessment.Id, Arg.Any<CancellationToken>()).Returns(assessment);

        var handler = new UpdateAssessmentContentCommandHandler(
            _repository,
            _validatorFactory,
            NullLogger<UpdateAssessmentContentCommandHandler>.Instance);

        var command = new UpdateAssessmentContentCommand(assessment.Id, new AssessmentContent());
        var result = await handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Validation);
        result.FirstError.Code.Should().Be("Assessment.UnsupportedType");
        _validatorFactory.DidNotReceive().CreateValidator(Arg.Any<AssessmentType>());
    }

    [Theory]
    [InlineData(0, 10, null)]
    [InlineData(-1, 10, null)]
    [InlineData(1, 0, null)]
    [InlineData(1, 101, null)]
    [InlineData(1, 10, "InvalidStatus")]
    [InlineData(1, 10, " ")]
    public void ListAssessmentsQueryValidator_RejectsInvalidInputs(int page, int perPage, string? status)
    {
        var validator = new ListAssessmentsQueryValidator();
        var result = validator.Validate(new ListAssessmentsQuery(page, perPage, status));
        result.IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(1, 1, null)]
    [InlineData(2, 100, "Draft")]
    [InlineData(1, 10, "published")]
    [InlineData(1, 10, "ARCHIVED")]
    public void ListAssessmentsQueryValidator_AcceptsValidInputs(int page, int perPage, string? status)
    {
        var validator = new ListAssessmentsQueryValidator();
        var result = validator.Validate(new ListAssessmentsQuery(page, perPage, status));
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void UpdateAssessmentCommandValidator_ValidatesConstraints()
    {
        var validator = new UpdateAssessmentCommandValidator();
        var validId = Guid.NewGuid();

        validator.Validate(new UpdateAssessmentCommand(Guid.Empty, "T", null, 0m)).IsValid.Should().BeFalse();
        validator.Validate(new UpdateAssessmentCommand(validId, "", null, 0m)).IsValid.Should().BeFalse();
        validator.Validate(new UpdateAssessmentCommand(validId, new string('a', 257), null, 0m)).IsValid.Should().BeFalse();
        validator.Validate(new UpdateAssessmentCommand(validId, "Title", new string('d', 1025), 0m)).IsValid.Should().BeFalse();
        validator.Validate(new UpdateAssessmentCommand(validId, "Title", null, -0.01m)).IsValid.Should().BeFalse();
        validator.Validate(new UpdateAssessmentCommand(validId, "Title", new string('d', 1024), 0m)).IsValid.Should().BeTrue();
    }
}
