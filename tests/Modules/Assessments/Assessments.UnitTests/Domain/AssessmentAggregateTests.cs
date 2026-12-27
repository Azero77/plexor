using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments.Servies;
using AlphaZero.Modules.Assessments.Domain.Enums;
using AlphaZero.Modules.Assessments.Domain.Models.Content;
using ErrorOr;

namespace AlphaZero.Modules.Assessments.UnitTests.Domain;

public class AssessmentAggregateTests
{
    private static Assessment CreateDraftMcq(Guid? id = null, Guid? tenantId = null)
    {
        var result = Assessment.Create(
            id ?? Guid.NewGuid(),
            tenantId ?? Guid.NewGuid(),
            "Quiz 1",
            "Initial description",
            AssessmentType.MCQ,
            10m);

        result.IsError.Should().BeFalse();
        return result.Value;
    }

    private static AssessmentContent McqContent(params AssessmentItem[] items) =>
        new() { Version = "1.0", Items = items.ToList() };

    private static AssessmentItem McqQuestion(string id = "q1") =>
        new()
        {
            Id = id,
            Type = ItemType.Question,
            RenderData = new { text = "What is 2+2?" },
            QuestionType = QuestionType.MCQ,
            Points = 5m,
            GradingData = new GradingData
            {
                Choices =
                [
                    new Choice { Id = "a", RenderData = new { text = "3" } },
                    new Choice { Id = "b", RenderData = new { text = "4" } }
                ],
                CorrectChoiceId = "b"
            }
        };

    private static AssessmentItem Paragraph(string id = "p1") =>
        new()
        {
            Id = id,
            Type = ItemType.Paragraph,
            RenderData = new { text = "Read carefully." }
        };

    [Fact]
    public void UpdateInformation_Succeeds_ForDraftAndPublished()
    {
        var assessment = CreateDraftMcq();
        assessment.UpdateInformation("Updated Draft", "New desc", 20m).IsError.Should().BeFalse();
        assessment.Title.Should().Be("Updated Draft");
        assessment.Description.Should().Be("New desc");
        assessment.PassingScore.Should().Be(20m);

        assessment.UpdateContent(McqContent(McqQuestion()), new McqAssessmentValidator()).IsError.Should().BeFalse();
        assessment.Publish().IsError.Should().BeFalse();

        assessment.UpdateInformation("Updated Published", null, 30m).IsError.Should().BeFalse();
        assessment.Title.Should().Be("Updated Published");
        assessment.Description.Should().BeNull();
        assessment.PassingScore.Should().Be(30m);
    }

    [Fact]
    public void UpdateInformation_ReturnsConflict_WhenArchived()
    {
        var assessment = CreateDraftMcq();
        assessment.Archive().IsError.Should().BeFalse();

        var result = assessment.UpdateInformation("Nope", "Nope", 5m);
        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Assessment.Status");
    }

    [Fact]
    public void UpdateInformation_ValidatesTitleAndPassingScore()
    {
        var assessment = CreateDraftMcq();

        var badTitle = assessment.UpdateInformation("   ", null, 5m);
        badTitle.IsError.Should().BeTrue();
        badTitle.FirstError.Type.Should().Be(ErrorType.Validation);
        badTitle.FirstError.Code.Should().Be("Assessment.Title");

        var badScore = assessment.UpdateInformation("Valid", null, -1m);
        badScore.IsError.Should().BeTrue();
        badScore.FirstError.Type.Should().Be(ErrorType.Validation);
        badScore.FirstError.Code.Should().Be("Assessment.PassingScore");
    }

    [Fact]
    public void Publish_ReturnsNoContent_WhenNoVersionOrNoQuestions()
    {
        var noVersion = CreateDraftMcq();
        var r1 = noVersion.Publish();
        r1.IsError.Should().BeTrue();
        r1.FirstError.Type.Should().Be(ErrorType.Validation);
        r1.FirstError.Code.Should().Be("Assessment.NoContent");

        var emptyItems = CreateDraftMcq();
        emptyItems.UpdateContent(McqContent(), new McqAssessmentValidator()).IsError.Should().BeFalse();
        var r2 = emptyItems.Publish();
        r2.IsError.Should().BeTrue();
        r2.FirstError.Code.Should().Be("Assessment.NoContent");

        var onlyParagraph = CreateDraftMcq();
        onlyParagraph.UpdateContent(McqContent(Paragraph()), new McqAssessmentValidator()).IsError.Should().BeFalse();
        var r3 = onlyParagraph.Publish();
        r3.IsError.Should().BeTrue();
        r3.FirstError.Code.Should().Be("Assessment.NoContent");
    }

    [Fact]
    public void Publish_SucceedsFromDraft_AndConflictsFromPublishedOrArchived()
    {
        var assessment = CreateDraftMcq();
        assessment.UpdateContent(McqContent(McqQuestion()), new McqAssessmentValidator()).IsError.Should().BeFalse();

        assessment.Publish().IsError.Should().BeFalse();
        assessment.Status.Should().Be(AssessmentStatus.Published);

        var alreadyPublished = assessment.Publish();
        alreadyPublished.IsError.Should().BeTrue();
        alreadyPublished.FirstError.Type.Should().Be(ErrorType.Conflict);
        alreadyPublished.FirstError.Code.Should().Be("Assessment.Status");

        assessment.Archive().IsError.Should().BeFalse();
        var archived = assessment.Publish();
        archived.IsError.Should().BeTrue();
        archived.FirstError.Type.Should().Be(ErrorType.Conflict);
        archived.FirstError.Code.Should().Be("Assessment.Status");
    }

    [Fact]
    public void Archive_SucceedsFromDraftAndPublished_AndConflictsWhenAlreadyArchived()
    {
        var draft = CreateDraftMcq();
        draft.Archive().IsError.Should().BeFalse();
        draft.Status.Should().Be(AssessmentStatus.Archived);

        var twice = draft.Archive();
        twice.IsError.Should().BeTrue();
        twice.FirstError.Type.Should().Be(ErrorType.Conflict);
        twice.FirstError.Code.Should().Be("Assessment.Status");

        var published = CreateDraftMcq();
        published.UpdateContent(McqContent(McqQuestion()), new McqAssessmentValidator()).IsError.Should().BeFalse();
        published.Publish().IsError.Should().BeFalse();
        published.Archive().IsError.Should().BeFalse();
        published.Status.Should().Be(AssessmentStatus.Archived);
    }

    [Fact]
    public void UpdateContent_IncrementsVersionNumberSequentially()
    {
        var assessment = CreateDraftMcq();
        var validator = new McqAssessmentValidator();

        assessment.UpdateContent(McqContent(McqQuestion("q1")), validator).IsError.Should().BeFalse();
        assessment.UpdateContent(McqContent(McqQuestion("q2")), validator).IsError.Should().BeFalse();
        assessment.UpdateContent(McqContent(McqQuestion("q3")), validator).IsError.Should().BeFalse();

        assessment.Versions.Select(v => v.VersionNumber).Should().Equal(1, 2, 3);
    }
}
